using System.ServiceProcess;
using System.Text;
using VeeamDiagCollector.Core;

namespace VeeamDiagCollector.Collectors;

/// <summary>
/// The live state of the Veeam installation: services, component versions,
/// registry tuning values, and — when the Veeam PowerShell module is present —
/// the job/repository/proxy inventory. None of this was in the original script,
/// and it is usually the first thing support asks for.
/// </summary>
public static class VeeamStateCollector
{
    public static void Collect(CollectionContext ctx)
    {
        Services(ctx);
        Components(ctx);
        RegistryDump(ctx);
        Inventory(ctx);
    }

    private static void Services(CollectionContext ctx)
    {
        ctx.Log("Checking Veeam services");
        var result = ProcessRunner.PowerShell(
            "Get-CimInstance Win32_Service | " +
            "Where-Object { $_.Name -like '*Veeam*' -or $_.DisplayName -like '*Veeam*' } | " +
            "Sort-Object DisplayName | " +
            "Select-Object DisplayName, Name, State, StartMode, StartName, ProcessId, PathName | " +
            "Format-List | Out-String -Width 300",
            TimeSpan.FromMinutes(2), ctx.Token);

        if (result.ExitCode == 0 && result.StdOut.Trim().Length > 0)
        {
            FileOps.WriteText(ctx, "veeam_services.txt", result.StdOut);
        }
        else
        {
            // Fall back to the managed API if WMI is unhealthy.
            var sb = new StringBuilder("Veeam services (ServiceController fallback)\r\n");
            try
            {
                foreach (var svc in ServiceController.GetServices()
                             .Where(s => s.ServiceName.Contains("Veeam", StringComparison.OrdinalIgnoreCase) ||
                                         s.DisplayName.Contains("Veeam", StringComparison.OrdinalIgnoreCase))
                             .OrderBy(s => s.DisplayName))
                {
                    sb.AppendLine($"  {svc.DisplayName} ({svc.ServiceName}): {svc.Status}");
                    svc.Dispose();
                }
                FileOps.WriteText(ctx, "veeam_services.txt", sb.ToString());
            }
            catch (Exception ex)
            {
                ctx.Fail("Veeam services", ex);
            }
        }

        // A stopped-but-should-be-running service is worth calling out loudly.
        try
        {
            var stopped = ServiceController.GetServices()
                .Where(s => s.ServiceName.StartsWith("Veeam", StringComparison.OrdinalIgnoreCase) &&
                            s.Status != ServiceControllerStatus.Running)
                .Select(s => $"{s.DisplayName} ({s.ServiceName}) = {s.Status}")
                .ToList();

            if (stopped.Count > 0)
                ctx.Log("!! Veeam services not running: " + string.Join("; ", stopped));
        }
        catch
        {
            // non-fatal
        }
    }

    private static void Components(CollectionContext ctx)
    {
        ctx.Log("Reading Veeam component versions");
        var sb = new StringBuilder();

        sb.AppendLine("Veeam Backup & Replication");
        sb.AppendLine($"  Registry version : {VeeamPaths.BackupVersion ?? "(not found)"}");
        sb.AppendLine($"  Install directory: {VeeamPaths.BackupInstallDir ?? "(not found)"}");
        sb.AppendLine($"  Log directory    : {VeeamPaths.ConfiguredLogDirectory ?? "(default)"}");
        sb.AppendLine();
        sb.AppendLine("Configuration database");
        sb.AppendLine($"  SQL server       : {VeeamPaths.SqlServerName ?? "(not set)"}");
        sb.AppendLine($"  SQL instance     : {VeeamPaths.SqlInstanceName ?? "(not set)"}");
        sb.AppendLine($"  Database         : {VeeamPaths.SqlDatabaseName ?? "(not set)"}");
        sb.AppendLine();
        sb.AppendLine("Binaries");

        var dir = VeeamPaths.BackupInstallDir;
        if (dir is not null)
        {
            string[] binaries =
            {
                "Veeam.Backup.Service.exe", "Veeam.Backup.Manager.exe", "Veeam.Backup.Shell.exe",
                "Veeam.Backup.CatalogDataService.exe", "Veeam.Backup.MountService.exe",
                "Veeam.Backup.Core.dll", "Veeam.Backup.Common.dll"
            };
            foreach (var b in binaries)
                sb.AppendLine(SystemInfoCollector.DescribeBinary(Path.Combine(dir, b)));
        }
        else
        {
            sb.AppendLine("  (install directory unknown — skipped)");
        }

        FileOps.WriteText(ctx, "veeam_components.txt", sb.ToString());
    }

    private static void RegistryDump(CollectionContext ctx)
    {
        ctx.Log("Exporting Veeam registry keys");
        FileOps.EnsureDirectory(ctx.CurrentDestRoot);

        var exports = new (string Key, string File)[]
        {
            (@"HKLM\SOFTWARE\Veeam", "HKLM_SOFTWARE_Veeam.reg"),
            (@"HKLM\SYSTEM\CurrentControlSet\Services\VeeamBackupSvc", "HKLM_Service_VeeamBackupSvc.reg")
        };

        foreach (var (key, file) in exports)
        {
            ctx.Token.ThrowIfCancellationRequested();
            var dest = Path.Combine(ctx.CurrentDestRoot, file);
            var result = ProcessRunner.Run("reg.exe", $"export \"{key}\" \"{dest}\" /y", TimeSpan.FromMinutes(1), ctx.Token);

            if (result.ExitCode == 0) FileOps.RegisterExternal(ctx, file, key);
            else ctx.Skip(key, $"registry key not exported (reg.exe exit {result.ExitCode})");
        }
    }

    /// <summary>
    /// Job / repository / proxy inventory via Veeam's PowerShell module. Silently
    /// skipped when the module is absent, which is the case on proxy-only or
    /// agent-only machines.
    /// </summary>
    private static void Inventory(CollectionContext ctx)
    {
        ctx.Log("Querying Veeam PowerShell module (this can take a minute)");

        const string script = """
            $ErrorActionPreference = 'Stop'
            try {
                if (Get-Module -ListAvailable -Name Veeam.Backup.PowerShell) {
                    Import-Module Veeam.Backup.PowerShell -DisableNameChecking
                } elseif (Get-PSSnapin -Registered -Name VeeamPSSnapIn -ErrorAction SilentlyContinue) {
                    Add-PSSnapin VeeamPSSnapIn
                } else {
                    Write-Output 'VEEAM_PS_NOT_AVAILABLE'
                    exit 0
                }
                Connect-VBRServer -Server localhost | Out-Null
            } catch {
                Write-Output "VEEAM_PS_CONNECT_FAILED: $($_.Exception.Message)"
                exit 0
            }

            function Section($title, $block) {
                Write-Output ''
                Write-Output ("=" * 78)
                Write-Output $title
                Write-Output ("=" * 78)
                try { & $block | Out-String -Width 300 | Write-Output }
                catch { Write-Output "  (failed: $($_.Exception.Message))" }
            }

            Section 'License' { Get-VBRInstalledLicense | Format-List * }
            Section 'Backup jobs' {
                Get-VBRJob | Sort-Object Name |
                    Select-Object Name, JobType, IsScheduleEnabled,
                        @{n='LastResult';e={$_.GetLastResult()}},
                        @{n='LastRun';e={$_.FindLastSession().EndTime}} |
                    Format-Table -AutoSize
            }
            Section 'Repositories' {
                Get-VBRBackupRepository | Sort-Object Name |
                    Select-Object Name, Type, Path,
                        @{n='CapacityGB';e={[math]::Round($_.GetContainer().CachedTotalSpace.InGigabytes,1)}},
                        @{n='FreeGB';e={[math]::Round($_.GetContainer().CachedFreeSpace.InGigabytes,1)}} |
                    Format-Table -AutoSize
            }
            Section 'Scale-out repositories' { Get-VBRBackupRepository -ScaleOut | Format-Table -AutoSize }
            Section 'Proxies' { Get-VBRViProxy | Select-Object Name, Host, Type, IsDisabled | Format-Table -AutoSize }
            Section 'Managed servers' { Get-VBRServer | Select-Object Name, Type, Description, ApiVersion | Format-Table -AutoSize }
            Section 'Sessions (last 7 days)' {
                Get-VBRBackupSession |
                    Where-Object { $_.CreationTime -gt (Get-Date).AddDays(-7) } |
                    Sort-Object CreationTime -Descending |
                    Select-Object JobName, CreationTime, EndTime, Result, State |
                    Format-Table -AutoSize
            }

            try { Disconnect-VBRServer } catch { }
            """;

        var result = ProcessRunner.PowerShell(script, TimeSpan.FromMinutes(5), ctx.Token);

        if (result.TimedOut)
        {
            ctx.Fail("Veeam PowerShell inventory", "timed out after 5 minutes");
            return;
        }

        var output = result.StdOut;
        if (output.Contains("VEEAM_PS_NOT_AVAILABLE"))
        {
            ctx.Skip("Veeam PowerShell inventory", "Veeam PowerShell module/snap-in not installed on this machine");
            return;
        }

        if (output.Contains("VEEAM_PS_CONNECT_FAILED"))
        {
            var line = output.Split('\n').FirstOrDefault(l => l.Contains("VEEAM_PS_CONNECT_FAILED"))?.Trim();
            ctx.Fail("Veeam PowerShell inventory", line ?? "could not connect to the local backup server");
            return;
        }

        if (output.Trim().Length == 0)
        {
            ctx.Fail("Veeam PowerShell inventory", result.Combined.Trim() is { Length: > 0 } m ? m : "no output");
            return;
        }

        FileOps.WriteText(ctx, "veeam_inventory.txt", output);
    }
}

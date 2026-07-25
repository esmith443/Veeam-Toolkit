using System.Diagnostics;
using System.Text;
using Microsoft.Win32;
using VeeamDiagCollector.Core;

namespace VeeamDiagCollector.Collectors;

public static class SystemInfoCollector
{
    public static void Collect(CollectionContext ctx)
    {
        OperatingSystem(ctx);
        DotNet(ctx);
        InstalledSoftware(ctx);
        Storage(ctx);
        Hotfixes(ctx);
        SystemInfoDump(ctx);
    }

    private static void OperatingSystem(CollectionContext ctx)
    {
        ctx.Log("Collecting OS and hardware info");
        var sb = new StringBuilder();

        try
        {
            using var cv = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64)
                .OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");

            sb.AppendLine("Operating system");
            sb.AppendLine($"  Product        : {cv?.GetValue("ProductName")}");
            sb.AppendLine($"  Display version: {cv?.GetValue("DisplayVersion")}");
            sb.AppendLine($"  Build          : {cv?.GetValue("CurrentBuildNumber")}.{cv?.GetValue("UBR")}");
            sb.AppendLine($"  Install type   : {cv?.GetValue("InstallationType")}");
            sb.AppendLine($"  Edition        : {cv?.GetValue("EditionID")}");
        }
        catch (Exception ex)
        {
            sb.AppendLine($"  (registry read failed: {ex.Message})");
        }

        sb.AppendLine();
        sb.AppendLine("Machine");
        sb.AppendLine($"  Name           : {Environment.MachineName}");
        sb.AppendLine($"  Domain/user    : {Environment.UserDomainName}\\{Environment.UserName}");
        sb.AppendLine($"  Processors     : {Environment.ProcessorCount}");
        sb.AppendLine($"  64-bit OS      : {Environment.Is64BitOperatingSystem}");
        sb.AppendLine($"  CLR version    : {Environment.Version}");
        sb.AppendLine($"  Uptime         : {TimeSpan.FromMilliseconds(Environment.TickCount64):d\\.hh\\:mm\\:ss}");
        sb.AppendLine($"  Local time     : {DateTime.Now:yyyy-MM-dd HH:mm:ss zzz}");
        sb.AppendLine($"  Time zone      : {TimeZoneInfo.Local.DisplayName}");

        var memory = ProcessRunner.PowerShell(
            "$os = Get-CimInstance Win32_OperatingSystem; " +
            "'  Total RAM      : {0:N1} GB' -f ($os.TotalVisibleMemorySize/1MB); " +
            "'  Free RAM       : {0:N1} GB' -f ($os.FreePhysicalMemory/1MB); " +
            "'  Last boot      : {0}' -f $os.LastBootUpTime",
            TimeSpan.FromSeconds(60), ctx.Token);
        if (memory.ExitCode == 0) sb.Append(memory.StdOut);

        FileOps.WriteText(ctx, "os_and_machine.txt", sb.ToString());
    }

    private static void DotNet(CollectionContext ctx)
    {
        ctx.Log("Collecting .NET versions");
        var sb = new StringBuilder();

        sb.AppendLine(".NET Framework (HKLM\\SOFTWARE\\Microsoft\\NET Framework Setup\\NDP)");
        try
        {
            using var ndp = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64)
                .OpenSubKey(@"SOFTWARE\Microsoft\NET Framework Setup\NDP");
            if (ndp is not null) WalkNdp(ndp, "", sb);
        }
        catch (Exception ex)
        {
            sb.AppendLine($"  (failed: {ex.Message})");
        }

        sb.AppendLine();
        sb.AppendLine(".NET (Core) runtimes — 'dotnet --list-runtimes'");
        var runtimes = ProcessRunner.Run("dotnet", "--list-runtimes", TimeSpan.FromSeconds(45), ctx.Token);
        sb.AppendLine(runtimes.ExitCode == 0 && runtimes.StdOut.Trim().Length > 0
            ? runtimes.StdOut
            : "  (dotnet CLI not on PATH — this is normal on a server with only the runtime installed)");

        sb.AppendLine();
        sb.AppendLine("Installed shared frameworks on disk");
        foreach (var root in new[]
                 {
                     @"C:\Program Files\dotnet\shared\Microsoft.NETCore.App",
                     @"C:\Program Files\dotnet\shared\Microsoft.WindowsDesktop.App",
                     @"C:\Program Files\dotnet\shared\Microsoft.AspNetCore.App"
                 })
        {
            if (!Directory.Exists(root)) continue;
            sb.AppendLine($"  {Path.GetFileName(root)}:");
            foreach (var dir in Directory.EnumerateDirectories(root).OrderBy(d => d))
                sb.AppendLine($"    {Path.GetFileName(dir)}");
        }

        FileOps.WriteText(ctx, "dotnet_versions.txt", sb.ToString());

        static void WalkNdp(RegistryKey key, string prefix, StringBuilder sb)
        {
            foreach (var subName in key.GetSubKeyNames())
            {
                using var sub = key.OpenSubKey(subName);
                if (sub is null) continue;

                var version = sub.GetValue("Version") as string;
                var release = sub.GetValue("Release");
                if (version is not null)
                    sb.AppendLine($"  {prefix}{subName}: Version={version}{(release is null ? "" : $", Release={release}")}");

                if (subName.StartsWith("v", StringComparison.OrdinalIgnoreCase) || subName is "Full" or "Client")
                    WalkNdp(sub, prefix + subName + "\\", sb);
            }
        }
    }

    private static void InstalledSoftware(CollectionContext ctx)
    {
        ctx.Log("Enumerating installed software");
        var rows = new List<(string Name, string Version, string Publisher, string Date)>();

        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            try
            {
                using var uninstall = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view)
                    .OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                if (uninstall is null) continue;

                foreach (var name in uninstall.GetSubKeyNames())
                {
                    using var app = uninstall.OpenSubKey(name);
                    if (app?.GetValue("DisplayName") is not string display) continue;

                    rows.Add((display,
                        app.GetValue("DisplayVersion") as string ?? "",
                        app.GetValue("Publisher") as string ?? "",
                        app.GetValue("InstallDate") as string ?? ""));
                }
            }
            catch (Exception ex)
            {
                ctx.Fail($"uninstall registry ({view})", ex);
            }
        }

        var all = rows.Distinct().OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();

        FileOps.WriteText(ctx, "installed_software_all.csv", ToCsv(all));

        var relevant = all.Where(r =>
            r.Name.Contains("Veeam", StringComparison.OrdinalIgnoreCase) ||
            r.Name.Contains("Visual C++", StringComparison.OrdinalIgnoreCase) ||
            r.Name.Contains("SQL Server", StringComparison.OrdinalIgnoreCase) ||
            r.Name.Contains("PostgreSQL", StringComparison.OrdinalIgnoreCase) ||
            r.Name.Contains(".NET", StringComparison.OrdinalIgnoreCase) ||
            r.Name.Contains("ODBC", StringComparison.OrdinalIgnoreCase) ||
            r.Name.Contains("OLE DB", StringComparison.OrdinalIgnoreCase))
            .ToList();

        FileOps.WriteText(ctx, "installed_software_veeam_prereqs.csv", ToCsv(relevant));

        static string ToCsv(List<(string Name, string Version, string Publisher, string Date)> items)
        {
            var sb = new StringBuilder("DisplayName,DisplayVersion,Publisher,InstallDate\r\n");
            foreach (var r in items)
                sb.Append(Csv.Escape(r.Name)).Append(',')
                  .Append(Csv.Escape(r.Version)).Append(',')
                  .Append(Csv.Escape(r.Publisher)).Append(',')
                  .Append(Csv.Escape(r.Date)).AppendLine();
            return sb.ToString();
        }
    }

    private static void Storage(CollectionContext ctx)
    {
        ctx.Log("Collecting volume info");
        var sb = new StringBuilder();
        sb.AppendLine("Volumes");
        sb.AppendLine("Drive  Label                Format  Total        Free         Free %");

        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (!d.IsReady) { sb.AppendLine($"{d.Name,-6} (not ready)"); continue; }
                var pct = d.TotalSize == 0 ? 0 : 100.0 * d.AvailableFreeSpace / d.TotalSize;
                sb.AppendLine($"{d.Name,-6} {Trunc(d.VolumeLabel, 20),-20} {d.DriveFormat,-7} " +
                              $"{Format.Bytes(d.TotalSize),-12} {Format.Bytes(d.AvailableFreeSpace),-12} {pct,5:0.0}%");
            }
            catch (Exception ex)
            {
                sb.AppendLine($"{d.Name,-6} (error: {ex.Message})");
            }
        }

        FileOps.WriteText(ctx, "volumes.txt", sb.ToString());

        static string Trunc(string s, int n) => s.Length <= n ? s : s.Substring(0, n);
    }

    private static void Hotfixes(CollectionContext ctx)
    {
        ctx.Log("Collecting installed updates");
        var result = ProcessRunner.PowerShell(
            "Get-HotFix | Sort-Object InstalledOn -Descending | " +
            "Select-Object HotFixID, Description, InstalledOn | Format-Table -AutoSize | Out-String -Width 200",
            TimeSpan.FromMinutes(2), ctx.Token);

        if (result.ExitCode == 0 && result.StdOut.Trim().Length > 0)
            FileOps.WriteText(ctx, "windows_updates.txt", result.StdOut);
        else
            ctx.Fail("Get-HotFix", result.TimedOut ? "timed out after 2 minutes" : result.Combined.Trim());
    }

    private static void SystemInfoDump(CollectionContext ctx)
    {
        ctx.Log("Running systeminfo.exe");
        var result = ProcessRunner.Run("systeminfo.exe", "", TimeSpan.FromMinutes(3), ctx.Token);
        if (result.ExitCode == 0 && result.StdOut.Trim().Length > 0)
            FileOps.WriteText(ctx, "systeminfo.txt", result.StdOut);
        else
            ctx.Fail("systeminfo.exe", result.TimedOut ? "timed out after 3 minutes" : $"exit {result.ExitCode}");
    }

    /// <summary>Version banner for a Veeam binary, used by the Veeam state collector.</summary>
    internal static string DescribeBinary(string path)
    {
        try
        {
            if (!File.Exists(path)) return $"  {Path.GetFileName(path)}: not present";
            var vi = FileVersionInfo.GetVersionInfo(path);
            var size = new FileInfo(path).Length;
            return $"  {Path.GetFileName(path)}: {vi.FileVersion} " +
                   $"({vi.ProductName}), {Format.Bytes(size)}, modified {File.GetLastWriteTime(path):yyyy-MM-dd HH:mm}";
        }
        catch (Exception ex)
        {
            return $"  {Path.GetFileName(path)}: error reading version ({ex.Message})";
        }
    }
}

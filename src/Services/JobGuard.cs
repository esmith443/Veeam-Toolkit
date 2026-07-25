using System.Diagnostics;
using VeeamDiagCollector.Core;

namespace VeeamDiagCollector.Services;

public sealed record RunningJob(string Name, string Type, string State, string StartTime);

public sealed record JobGuardResult(
    bool ModuleAvailable,
    IReadOnlyList<RunningJob> Jobs,
    int ManagerProcessCount,
    string? Note)
{
    /// <summary>True when there is any reason to believe work is in flight.</summary>
    public bool ActivityDetected => Jobs.Count > 0 || ManagerProcessCount > 0;

    public string Describe()
    {
        if (Jobs.Count > 0)
        {
            var lines = Jobs.Select(j => $"  • {j.Name}  ({j.Type}, {j.State}, started {j.StartTime})");
            return string.Join(Environment.NewLine, lines);
        }

        if (ManagerProcessCount > 0)
            return $"  • {ManagerProcessCount} Veeam.Backup.Manager process(es) are running, " +
                   "which usually means a job is active.";

        return "  (none detected)";
    }
}

/// <summary>
/// Checks whether backup work is in flight before services get torn out from
/// under it. Stopping VeeamBackupSvc mid-job aborts the job and can leave an
/// incomplete restore point, so this runs before every Stop and Restart.
/// </summary>
public static class JobGuard
{
    /// <summary>
    /// Cheap, dependency-free signal: Veeam spawns a Veeam.Backup.Manager.exe
    /// per running job task. Works even when the PowerShell module is absent.
    /// </summary>
    public static int CountManagerProcesses()
    {
        try
        {
            return Process.GetProcessesByName("Veeam.Backup.Manager").Length;
        }
        catch
        {
            return 0;
        }
    }

    public static JobGuardResult Check(CancellationToken token)
    {
        var processCount = CountManagerProcesses();

        const string script = """
            $ErrorActionPreference = 'Stop'
            try {
                if (Get-Module -ListAvailable -Name Veeam.Backup.PowerShell) {
                    Import-Module Veeam.Backup.PowerShell -DisableNameChecking
                } elseif (Get-PSSnapin -Registered -Name VeeamPSSnapIn -ErrorAction SilentlyContinue) {
                    Add-PSSnapin VeeamPSSnapIn
                } else {
                    Write-Output 'NO_MODULE'
                    exit 0
                }
                Connect-VBRServer -Server localhost | Out-Null
            } catch {
                Write-Output "CONNECT_FAILED: $($_.Exception.Message)"
                exit 0
            }

            try {
                Get-VBRJob | Where-Object { $_.IsRunning } | ForEach-Object {
                    $session = $_.FindLastSession()
                    $start = if ($session) { $session.CreationTime.ToString('yyyy-MM-dd HH:mm') } else { 'unknown' }
                    $state = if ($session) { $session.State } else { 'Running' }
                    Write-Output ("JOB`t{0}`t{1}`t{2}`t{3}" -f $_.Name, $_.JobType, $state, $start)
                }
            } catch {
                Write-Output "QUERY_FAILED: $($_.Exception.Message)"
            }

            try { Disconnect-VBRServer } catch { }
            """;

        var result = ProcessRunner.PowerShell(script, TimeSpan.FromMinutes(2), token);
        var output = result.StdOut ?? "";

        if (result.TimedOut)
            return new JobGuardResult(false, Array.Empty<RunningJob>(), processCount,
                "The Veeam job query timed out, so running jobs could not be confirmed.");

        if (output.Contains("NO_MODULE"))
            return new JobGuardResult(false, Array.Empty<RunningJob>(), processCount,
                "The Veeam PowerShell module is not installed here, so job state could not be confirmed.");

        if (output.Contains("CONNECT_FAILED"))
            return new JobGuardResult(false, Array.Empty<RunningJob>(), processCount,
                "Could not connect to the local backup server, so job state could not be confirmed.");

        if (output.Contains("QUERY_FAILED"))
            return new JobGuardResult(true, Array.Empty<RunningJob>(), processCount,
                "The job query returned an error, so running jobs could not be confirmed.");

        var jobs = new List<RunningJob>();
        foreach (var line in output.Split('\n'))
        {
            var trimmed = line.Trim();
            if (!trimmed.StartsWith("JOB\t", StringComparison.Ordinal)) continue;

            var parts = trimmed.Split('\t');
            if (parts.Length >= 5)
                jobs.Add(new RunningJob(parts[1], parts[2], parts[3], parts[4]));
        }

        return new JobGuardResult(true, jobs, processCount, null);
    }
}

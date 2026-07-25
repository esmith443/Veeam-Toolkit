using System.Diagnostics;
using System.Text;

namespace VeeamDiagCollector.Core;

public sealed record ProcessResult(int ExitCode, string StdOut, string StdErr, bool TimedOut)
{
    public string Combined =>
        string.IsNullOrWhiteSpace(StdErr) ? StdOut : StdOut + Environment.NewLine + "--- stderr ---" + Environment.NewLine + StdErr;
}

/// <summary>
/// Runs the handful of things that are genuinely easier to shell out for
/// (wevtutil, reg.exe, and Veeam's own PowerShell module) with hard timeouts,
/// so one hung query cannot stall the whole collection.
/// </summary>
public static class ProcessRunner
{
    public static ProcessResult Run(string fileName, string arguments, TimeSpan timeout, CancellationToken token)
    {
        var psi = new ProcessStartInfo(fileName, arguments)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        using var proc = new Process { StartInfo = psi };
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        using var outDone = new ManualResetEventSlim(false);
        using var errDone = new ManualResetEventSlim(false);

        proc.OutputDataReceived += (_, e) => { if (e.Data is null) outDone.Set(); else stdout.AppendLine(e.Data); };
        proc.ErrorDataReceived += (_, e) => { if (e.Data is null) errDone.Set(); else stderr.AppendLine(e.Data); };

        proc.Start();
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        var deadline = DateTime.UtcNow + timeout;
        var timedOut = false;
        while (!proc.WaitForExit(200))
        {
            if (token.IsCancellationRequested || DateTime.UtcNow > deadline)
            {
                timedOut = !token.IsCancellationRequested;
                try { proc.Kill(entireProcessTree: true); } catch { /* already gone */ }
                break;
            }
        }

        // Give the async readers a moment to flush after exit.
        outDone.Wait(TimeSpan.FromSeconds(2));
        errDone.Wait(TimeSpan.FromSeconds(2));

        int exitCode;
        try { exitCode = proc.HasExited ? proc.ExitCode : -1; } catch { exitCode = -1; }

        return new ProcessResult(exitCode, stdout.ToString(), stderr.ToString(), timedOut);
    }

    /// <summary>Run a PowerShell snippet via the in-box Windows PowerShell 5.1 host.</summary>
    public static ProcessResult PowerShell(string script, TimeSpan timeout, CancellationToken token)
    {
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        return Run("powershell.exe",
            $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}",
            timeout, token);
    }
}

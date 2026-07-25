using System.Diagnostics.Eventing.Reader;
using System.Text;
using VeeamDiagCollector.Core;

namespace VeeamDiagCollector.Collectors;

public static class EventLogCollector
{
    private static readonly string[] ApplicationProviders =
        { "Veeam", "MsiInstaller", ".NET Runtime", "Application Error", "Application Hang", "SQLSERVER", "MSSQL", "Windows Error Reporting" };

    private static readonly string[] SystemProviders =
        { "Veeam", "Service Control Manager", "MsiInstaller", "Disk", "Ntfs", "volsnap", "VSS", "Schannel" };

    /// <summary>
    /// Exports both a human-readable CSV (fast to skim) and the native .evtx
    /// (so Veeam support can open it in Event Viewer with full detail).
    /// </summary>
    public static void Collect(CollectionContext ctx)
    {
        var days = Math.Max(1, ctx.Options.EventLogDays);

        ExportChannel(ctx, "Application", ApplicationProviders, days);
        ExportChannel(ctx, "System", SystemProviders, days);

        // Veeam's own operational channels, when the product registered them.
        foreach (var channel in new[] { "Veeam Backup", "Veeam Agent" })
            ExportChannel(ctx, channel, Array.Empty<string>(), days, optional: true);
    }

    private static void ExportChannel(
        CollectionContext ctx, string channel, string[] providerFilter, int days, bool optional = false)
    {
        ctx.Token.ThrowIfCancellationRequested();
        ctx.Log($"Reading event log: {channel}");

        var safeName = channel.Replace(' ', '_');
        var milliseconds = (long)TimeSpan.FromDays(days).TotalMilliseconds;
        var xpath = $"*[System[TimeCreated[timediff(@SystemTime) <= {milliseconds}]]]";

        // 1. Native export, straight from the service. Preserves everything.
        var evtxPath = Path.Combine(ctx.CurrentDestRoot, $"{safeName}.evtx");
        FileOps.EnsureDirectory(ctx.CurrentDestRoot);
        var result = ProcessRunner.Run(
            "wevtutil.exe",
            $"epl \"{channel}\" \"{evtxPath}\" /q:\"{xpath}\" /ow:true",
            TimeSpan.FromMinutes(3), ctx.Token);

        if (result.ExitCode == 0)
        {
            FileOps.RegisterExternal(ctx, $"{safeName}.evtx", $"event channel {channel}");
        }
        else if (optional)
        {
            ctx.Skip($"event channel {channel}", "channel not present on this machine");
            return;
        }
        else
        {
            ctx.Fail($"event channel {channel} (.evtx)", result.Combined.Trim() is { Length: > 0 } m ? m : $"wevtutil exit {result.ExitCode}");
        }

        // 2. Filtered CSV for quick reading.
        try
        {
            var csv = ReadToCsv(ctx, channel, xpath, providerFilter);
            FileOps.WriteText(ctx, $"{safeName}_filtered.csv", csv);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (EventLogNotFoundException)
        {
            if (!optional) ctx.Fail($"event channel {channel} (csv)", "channel not found");
        }
        catch (Exception ex)
        {
            ctx.Fail($"event channel {channel} (csv)", ex);
        }
    }

    private static string ReadToCsv(CollectionContext ctx, string channel, string xpath, string[] providerFilter)
    {
        var sb = new StringBuilder();
        sb.AppendLine("TimeCreated,Level,EventId,Provider,Message");

        var query = new EventLogQuery(channel, PathType.LogName, xpath) { ReverseDirection = true };
        using var reader = new EventLogReader(query);

        const int maxRows = 20000;
        var rows = 0;

        while (rows < maxRows)
        {
            ctx.Token.ThrowIfCancellationRequested();

            EventRecord? record;
            try { record = reader.ReadEvent(); }
            catch { break; }
            if (record is null) break;

            using (record)
            {
                var provider = record.ProviderName ?? "";
                if (providerFilter.Length > 0 &&
                    !providerFilter.Any(p => provider.Contains(p, StringComparison.OrdinalIgnoreCase)))
                    continue;

                string message;
                try { message = record.FormatDescription() ?? ""; }
                catch { message = "(message template unavailable)"; }

                sb.Append(record.TimeCreated?.ToString("yyyy-MM-dd HH:mm:ss") ?? "").Append(',')
                  .Append(SafeLevel(record)).Append(',')
                  .Append(record.Id).Append(',')
                  .Append(Csv.Escape(provider)).Append(',')
                  .Append(Csv.Escape(Collapse(message)))
                  .AppendLine();
                rows++;
            }
        }

        if (rows >= maxRows)
            sb.AppendLine($",,,,\"(truncated at {maxRows} matching events - see the .evtx for the complete log)\"");

        return sb.ToString();
    }

    private static string SafeLevel(EventRecord record)
    {
        try { return record.LevelDisplayName ?? record.Level?.ToString() ?? ""; }
        catch { return ""; }
    }

    private static string Collapse(string message)
    {
        var flat = message.Replace("\r\n", " | ").Replace('\n', '|').Replace('\r', '|').Trim();
        return flat.Length > 4000 ? flat.Substring(0, 4000) + " …(truncated)" : flat;
    }
}

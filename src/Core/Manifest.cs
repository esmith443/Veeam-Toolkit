using System.Text;

namespace VeeamDiagCollector.Core;

public enum ItemStatus
{
    Collected,
    Skipped,
    Failed
}

public sealed record ManifestEntry(
    string Category,
    string Source,
    string? Destination,
    long SizeBytes,
    DateTime? LastWriteUtc,
    ItemStatus Status,
    string? Note);

/// <summary>
/// Running record of everything a collection touched. The point is that support
/// can tell the difference between "this log does not exist on the server" and
/// "the tool could not read it" — the original script silently swallowed both.
/// </summary>
public sealed class CollectionManifest
{
    private readonly List<ManifestEntry> _entries = new();
    private readonly object _gate = new();

    public DateTime StartedUtc { get; } = DateTime.UtcNow;
    public DateTime? FinishedUtc { get; set; }

    public void Add(ManifestEntry entry)
    {
        lock (_gate) _entries.Add(entry);
    }

    public IReadOnlyList<ManifestEntry> Entries
    {
        get { lock (_gate) return _entries.ToArray(); }
    }

    public int CountOf(ItemStatus status) => Entries.Count(e => e.Status == status);

    public long TotalCollectedBytes =>
        Entries.Where(e => e.Status == ItemStatus.Collected).Sum(e => e.SizeBytes);

    public string ToCsv()
    {
        var sb = new StringBuilder();
        sb.AppendLine("Category,Status,SizeBytes,LastWriteUtc,Source,Destination,Note");
        foreach (var e in Entries)
        {
            sb.Append(Csv.Escape(e.Category)).Append(',')
              .Append(e.Status).Append(',')
              .Append(e.SizeBytes).Append(',')
              .Append(e.LastWriteUtc?.ToString("yyyy-MM-dd HH:mm:ss") ?? "").Append(',')
              .Append(Csv.Escape(e.Source)).Append(',')
              .Append(Csv.Escape(e.Destination ?? "")).Append(',')
              .Append(Csv.Escape(e.Note ?? ""))
              .AppendLine();
        }
        return sb.ToString();
    }

    public string ToSummary(CollectionOptions options, IEnumerable<string> selectedCategories)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Veeam Toolkit - collection summary");
        sb.AppendLine("==================================");
        sb.AppendLine($"Machine          : {Environment.MachineName}");
        sb.AppendLine($"Collected by     : {Environment.UserDomainName}\\{Environment.UserName}");
        sb.AppendLine($"Started (UTC)    : {StartedUtc:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"Finished (UTC)   : {FinishedUtc:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"Local time zone  : {TimeZoneInfo.Local.DisplayName}");
        sb.AppendLine($"Tool version     : {typeof(CollectionManifest).Assembly.GetName().Version}");
        sb.AppendLine();
        sb.AppendLine("Limits applied");
        sb.AppendLine($"  Max file size  : {Describe(options.MaxFileSizeMB, "MB")}");
        sb.AppendLine($"  Max file age   : {Describe(options.MaxAgeDays, "days")}");
        sb.AppendLine($"  Max total size : {Describe(options.MaxTotalSizeMB, "MB")}");
        sb.AppendLine($"  Event log range: last {options.EventLogDays} days");
        sb.AppendLine();
        sb.AppendLine("Categories selected");
        foreach (var c in selectedCategories) sb.AppendLine($"  - {c}");
        sb.AppendLine();
        sb.AppendLine("Results");
        sb.AppendLine($"  Files collected: {CountOf(ItemStatus.Collected)} ({Format.Bytes(TotalCollectedBytes)})");
        sb.AppendLine($"  Skipped        : {CountOf(ItemStatus.Skipped)}");
        sb.AppendLine($"  Failed         : {CountOf(ItemStatus.Failed)}");
        sb.AppendLine();

        var failures = Entries.Where(e => e.Status == ItemStatus.Failed).ToList();
        if (failures.Count > 0)
        {
            sb.AppendLine("Failures (these were NOT collected)");
            foreach (var f in failures.Take(200))
                sb.AppendLine($"  [{f.Category}] {f.Source} -- {f.Note}");
            if (failures.Count > 200) sb.AppendLine($"  ... and {failures.Count - 200} more, see manifest.csv");
            sb.AppendLine();
        }

        sb.AppendLine("Per-category breakdown");
        foreach (var g in Entries.GroupBy(e => e.Category).OrderBy(g => g.Key))
        {
            var ok = g.Count(e => e.Status == ItemStatus.Collected);
            var bytes = g.Where(e => e.Status == ItemStatus.Collected).Sum(e => e.SizeBytes);
            sb.AppendLine($"  {g.Key}: {ok} files, {Format.Bytes(bytes)}, " +
                          $"{g.Count(e => e.Status == ItemStatus.Skipped)} skipped, " +
                          $"{g.Count(e => e.Status == ItemStatus.Failed)} failed");
        }
        sb.AppendLine();
        sb.AppendLine("Full detail: manifest.csv");
        return sb.ToString();

        static string Describe(int value, string unit) => value <= 0 ? "unlimited" : $"{value} {unit}";
    }
}

internal static class Csv
{
    public static string Escape(string value)
    {
        if (value.IndexOfAny(new[] { ',', '"', '\r', '\n' }) < 0) return value;
        return '"' + value.Replace("\"", "\"\"") + '"';
    }
}

internal static class Format
{
    public static string Bytes(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double v = bytes;
        int i = 0;
        while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
        return i == 0 ? $"{bytes} B" : $"{v:0.##} {units[i]}";
    }
}

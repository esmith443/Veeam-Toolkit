namespace VeeamDiagCollector.Core;

/// <summary>
/// Tunables that bound how much a collection is allowed to pull in. Veeam log
/// trees on a busy server can run to many gigabytes, so every collector is
/// expected to honour these before touching a file.
/// </summary>
public sealed class CollectionOptions
{
    /// <summary>Skip individual files larger than this. 0 = no limit.</summary>
    public int MaxFileSizeMB { get; set; } = 150;

    /// <summary>Skip files not modified within this many days. 0 = no limit.</summary>
    public int MaxAgeDays { get; set; } = 30;

    /// <summary>Stop collecting once the staging folder reaches this size. 0 = no limit.</summary>
    public int MaxTotalSizeMB { get; set; } = 4096;

    /// <summary>How far back to reach in the Windows event logs.</summary>
    public int EventLogDays { get; set; } = 14;

    /// <summary>Where the finished zip is written.</summary>
    public string OutputFolder { get; set; } =
        Environment.GetFolderPath(Environment.SpecialFolder.Desktop);

    public long MaxFileSizeBytes => MaxFileSizeMB <= 0 ? long.MaxValue : MaxFileSizeMB * 1024L * 1024L;
    public long MaxTotalSizeBytes => MaxTotalSizeMB <= 0 ? long.MaxValue : MaxTotalSizeMB * 1024L * 1024L;

    public DateTime? OldestAllowedUtc =>
        MaxAgeDays <= 0 ? null : DateTime.UtcNow.AddDays(-MaxAgeDays);
}

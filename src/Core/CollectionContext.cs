namespace VeeamDiagCollector.Core;

/// <summary>
/// Everything a collector needs: where to stage, what the limits are, how to
/// report progress, and how to bail out when the user cancels.
/// </summary>
public sealed class CollectionContext
{
    private long _reservedBytes;

    public CollectionContext(
        string stagingRoot,
        CollectionOptions options,
        CollectionManifest manifest,
        CancellationToken token,
        Action<string> log)
    {
        StagingRoot = stagingRoot;
        Options = options;
        Manifest = manifest;
        Token = token;
        Log = log;
    }

    public string StagingRoot { get; }
    public CollectionOptions Options { get; }
    public CollectionManifest Manifest { get; }
    public CancellationToken Token { get; }
    public Action<string> Log { get; }

    /// <summary>Set by the runner before each collector so manifest rows are attributed.</summary>
    public string CurrentCategory { get; set; } = "";

    /// <summary>Folder for the category currently running; created on first use.</summary>
    public string CurrentDestRoot { get; set; } = "";

    public long ReservedBytes => Interlocked.Read(ref _reservedBytes);

    public bool BudgetExhausted => ReservedBytes >= Options.MaxTotalSizeBytes;

    /// <summary>Claim space against the global budget. False means the budget is spent.</summary>
    public bool TryReserve(long bytes)
    {
        var updated = Interlocked.Add(ref _reservedBytes, bytes);
        if (updated <= Options.MaxTotalSizeBytes) return true;
        Interlocked.Add(ref _reservedBytes, -bytes);
        return false;
    }

    public void Record(string source, string? dest, long size, DateTime? lastWriteUtc, ItemStatus status, string? note = null)
        => Manifest.Add(new ManifestEntry(CurrentCategory, source, dest, size, lastWriteUtc, status, note));

    public void Skip(string source, string reason) => Record(source, null, 0, null, ItemStatus.Skipped, reason);

    public void Fail(string source, Exception ex) =>
        Record(source, null, 0, null, ItemStatus.Failed, $"{ex.GetType().Name}: {ex.Message}");

    public void Fail(string source, string reason) =>
        Record(source, null, 0, null, ItemStatus.Failed, reason);
}

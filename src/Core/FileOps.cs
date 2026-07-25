using System.Text;

namespace VeeamDiagCollector.Core;

/// <summary>
/// File plumbing shared by every collector: long-path handling, enumeration
/// that survives ACL denials, and a copy that can read logs Veeam still has
/// open for writing.
/// </summary>
public static class FileOps
{
    /// <summary>
    /// Prefix a path for the Win32 extended-length namespace when it is long
    /// enough to matter. longPathAware in the manifest covers most cases, but
    /// UNC and deeply nested Veeam job folders still benefit.
    /// </summary>
    public static string Long(string path)
    {
        if (path.Length < 248 || path.StartsWith(@"\\?\", StringComparison.Ordinal))
            return path;
        if (path.StartsWith(@"\\", StringComparison.Ordinal))
            return @"\\?\UNC\" + path.Substring(2);
        return @"\\?\" + path;
    }

    public static void EnsureDirectory(string path)
    {
        if (!string.IsNullOrEmpty(path)) Directory.CreateDirectory(Long(path));
    }

    private static readonly EnumerationOptions RecurseSafe = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint,   // don't chase junctions into loops
        MatchCasing = MatchCasing.CaseInsensitive
    };

    private static readonly EnumerationOptions TopSafe = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
        MatchCasing = MatchCasing.CaseInsensitive
    };

    public static IEnumerable<FileInfo> Enumerate(string root, string pattern, bool recurse)
    {
        if (!Directory.Exists(Long(root))) yield break;

        IEnumerator<FileInfo> it;
        try
        {
            it = new DirectoryInfo(Long(root))
                .EnumerateFiles(pattern, recurse ? RecurseSafe : TopSafe)
                .GetEnumerator();
        }
        catch
        {
            yield break;
        }

        using (it)
        {
            while (true)
            {
                FileInfo current;
                try
                {
                    // MoveNext is where per-directory ACL and transient IO errors surface.
                    if (!it.MoveNext()) break;
                    current = it.Current;
                }
                catch
                {
                    break;
                }
                yield return current;
            }
        }
    }

    /// <summary>
    /// Copy one file into the current category folder, honouring size/age/budget
    /// limits and recording the outcome in the manifest. Returns true if copied.
    /// </summary>
    public static bool Collect(CollectionContext ctx, FileInfo file, string relativeDest)
    {
        ctx.Token.ThrowIfCancellationRequested();

        try
        {
            var lastWriteUtc = file.LastWriteTimeUtc;
            var size = file.Length;

            var oldest = ctx.Options.OldestAllowedUtc;
            if (oldest.HasValue && lastWriteUtc < oldest.Value)
            {
                ctx.Skip(file.FullName, $"older than {ctx.Options.MaxAgeDays} days ({lastWriteUtc:yyyy-MM-dd})");
                return false;
            }

            if (size > ctx.Options.MaxFileSizeBytes)
            {
                ctx.Skip(file.FullName, $"larger than {ctx.Options.MaxFileSizeMB} MB ({Format.Bytes(size)})");
                return false;
            }

            if (!ctx.TryReserve(size))
            {
                ctx.Skip(file.FullName, $"total size budget of {ctx.Options.MaxTotalSizeMB} MB reached");
                return false;
            }

            var destFull = Path.Combine(ctx.CurrentDestRoot, relativeDest);
            EnsureDirectory(Path.GetDirectoryName(destFull)!);
            CopyShared(file.FullName, destFull);

            ctx.Record(file.FullName, relativeDest, size, lastWriteUtc, ItemStatus.Collected);
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            ctx.Fail(file.FullName, ex);
            return false;
        }
    }

    /// <summary>
    /// Stream copy opened with FileShare.ReadWrite|Delete. This is the reason the
    /// tool can grab logs that Veeam services currently hold open — File.Copy and
    /// PowerShell's Copy-Item both fail on those with a sharing violation.
    /// </summary>
    public static void CopyShared(string source, string destination)
    {
        using var src = new FileStream(
            Long(source), FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.SequentialScan);
        using var dst = new FileStream(
            Long(destination), FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024);
        src.CopyTo(dst);
    }

    /// <summary>Write generated text (reports, exports) into the current category folder.</summary>
    public static void WriteText(CollectionContext ctx, string relativeDest, string content)
    {
        try
        {
            var destFull = Path.Combine(ctx.CurrentDestRoot, relativeDest);
            EnsureDirectory(Path.GetDirectoryName(destFull)!);
            File.WriteAllText(Long(destFull), content, new UTF8Encoding(false));
            var size = new FileInfo(Long(destFull)).Length;
            ctx.TryReserve(size);
            ctx.Record($"(generated) {relativeDest}", relativeDest, size, DateTime.UtcNow, ItemStatus.Collected);
        }
        catch (Exception ex)
        {
            ctx.Fail($"(generated) {relativeDest}", ex);
        }
    }

    /// <summary>Register a file a helper process (wevtutil, reg.exe) wrote directly.</summary>
    public static void RegisterExternal(CollectionContext ctx, string relativeDest, string sourceLabel)
    {
        var destFull = Path.Combine(ctx.CurrentDestRoot, relativeDest);
        if (File.Exists(Long(destFull)))
        {
            var size = new FileInfo(Long(destFull)).Length;
            ctx.TryReserve(size);
            ctx.Record(sourceLabel, relativeDest, size, DateTime.UtcNow, ItemStatus.Collected);
        }
        else
        {
            ctx.Fail(sourceLabel, "helper process produced no output file");
        }
    }
}

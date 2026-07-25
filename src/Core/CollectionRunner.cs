using System.IO.Compression;

namespace VeeamDiagCollector.Core;

public sealed record ProgressUpdate(int Completed, int Total, string CategoryName, string Message);

public sealed record CollectionResult(
    bool Succeeded,
    string? ZipPath,
    string? StagingPath,
    CollectionManifest Manifest,
    string? Error);

/// <summary>
/// Drives the selected collectors on a background thread, stages to a temp
/// folder, then zips. Every step is cancellable and a failure in one category
/// never aborts the rest.
/// </summary>
public sealed class CollectionRunner
{
    private readonly CollectionOptions _options;
    private readonly IReadOnlyList<Category> _categories;

    public CollectionRunner(CollectionOptions options, IReadOnlyList<Category> categories)
    {
        _options = options;
        _categories = categories;
    }

    public async Task<CollectionResult> RunAsync(
        IProgress<ProgressUpdate> progress,
        Action<string> log,
        CancellationToken token)
    {
        return await Task.Run(() => Run(progress, log, token), token).ConfigureAwait(false);
    }

    private CollectionResult Run(IProgress<ProgressUpdate> progress, Action<string> log, CancellationToken token)
    {
        var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        var stagingRoot = Path.Combine(Path.GetTempPath(), $"VeeamDiag_{stamp}");
        Directory.CreateDirectory(stagingRoot);

        var manifest = new CollectionManifest();
        var ctx = new CollectionContext(stagingRoot, _options, manifest, token, log);

        var total = _categories.Count;
        var completed = 0;

        foreach (var category in _categories)
        {
            token.ThrowIfCancellationRequested();

            progress.Report(new ProgressUpdate(completed, total, category.Name, $"Collecting: {category.Name}"));
            log($"── {category.Name} ─────────────────────────");

            ctx.CurrentCategory = category.Name;
            ctx.CurrentDestRoot = Path.Combine(stagingRoot, category.Folder);

            var started = DateTime.UtcNow;
            try
            {
                FileOps.EnsureDirectory(ctx.CurrentDestRoot);
                category.Run(ctx);
                log($"   done in {(DateTime.UtcNow - started).TotalSeconds:0.0}s");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // One bad category must not cost the operator the whole collection.
                ctx.Fail($"category '{category.Name}'", ex);
                log($"   !! {category.Name} failed: {ex.Message}");
            }

            completed++;
            progress.Report(new ProgressUpdate(completed, total, category.Name, $"Finished: {category.Name}"));
        }

        manifest.FinishedUtc = DateTime.UtcNow;

        // Manifest and summary go in at the root so they are the first things seen.
        progress.Report(new ProgressUpdate(completed, total, "", "Writing manifest…"));
        TryWrite(Path.Combine(stagingRoot, "manifest.csv"), manifest.ToCsv(), log);
        TryWrite(Path.Combine(stagingRoot, "SUMMARY.txt"),
            manifest.ToSummary(_options, _categories.Select(c => c.Name)), log);

        progress.Report(new ProgressUpdate(completed, total, "", "Compressing archive…"));
        var zipName = $"VeeamDiag_{Environment.MachineName}_{stamp}.zip";
        var zipPath = Path.Combine(_options.OutputFolder, zipName);

        try
        {
            if (File.Exists(zipPath)) File.Delete(zipPath);
            ZipFile.CreateFromDirectory(stagingRoot, zipPath, CompressionLevel.Optimal, includeBaseDirectory: false);

            try { Directory.Delete(stagingRoot, recursive: true); }
            catch (Exception ex) { log($"Note: could not remove staging folder: {ex.Message}"); }

            log($"Archive written: {zipPath} ({Format.Bytes(new FileInfo(zipPath).Length)})");
            return new CollectionResult(true, zipPath, null, manifest, null);
        }
        catch (Exception ex)
        {
            log($"!! Failed to create the zip: {ex.Message}");
            log($"   Collected files are still available at: {stagingRoot}");
            return new CollectionResult(false, null, stagingRoot, manifest, ex.Message);
        }
    }

    private static void TryWrite(string path, string content, Action<string> log)
    {
        try { File.WriteAllText(path, content); }
        catch (Exception ex) { log($"Note: could not write {Path.GetFileName(path)}: {ex.Message}"); }
    }
}

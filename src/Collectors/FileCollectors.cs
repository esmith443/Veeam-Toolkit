using Microsoft.Win32;
using VeeamDiagCollector.Core;

namespace VeeamDiagCollector.Collectors;

public static class FileCollectors
{
    /// <summary>
    /// Veeam service logs from every discovered log root. Files keep their
    /// folder structure, prefixed with the root they came from so two roots
    /// with a Backup\Job_X folder don't collide.
    /// </summary>
    public static void VeeamLogs(CollectionContext ctx)
    {
        var roots = VeeamPaths.LogRoots();
        if (roots.Count == 0)
        {
            ctx.Fail("Veeam log roots", "no Veeam log directory found (is B&R installed on this machine?)");
            return;
        }

        string[] patterns = { "*.log", "*.log.*", "*.err", "*.trace" };

        foreach (var root in roots)
        {
            ctx.Token.ThrowIfCancellationRequested();
            ctx.Log($"Scanning {root}");
            var label = SafeFolderName(root);
            var copied = 0;

            foreach (var pattern in patterns)
            {
                foreach (var file in FileOps.Enumerate(root, pattern, recurse: true))
                {
                    ctx.Token.ThrowIfCancellationRequested();
                    if (ctx.BudgetExhausted) { ctx.Log("Size budget reached, stopping log scan."); return; }

                    var relative = Path.Combine(label, RelativeTo(root, file.FullName));
                    if (FileOps.Collect(ctx, file, relative)) copied++;
                }
            }

            ctx.Log($"  {copied} files from {root}");
        }
    }

    /// <summary>Upgrade/update/hotfix configs plus the service .exe.config files.</summary>
    public static void ConfigFiles(CollectionContext ctx)
    {
        var files = VeeamPaths.ConfigFiles();
        if (files.Count == 0)
        {
            ctx.Fail("Veeam config files", "Veeam install directory not found in registry and not at the default path");
            return;
        }

        foreach (var path in files)
        {
            ctx.Token.ThrowIfCancellationRequested();
            FileOps.Collect(ctx, new FileInfo(FileOps.Long(path)), Path.GetFileName(path));
        }
    }

    /// <summary>
    /// Installer and prerequisite logs. These live in temp folders, so the scan
    /// is pattern-driven and non-recursive beyond one level to stay quick.
    /// </summary>
    public static void InstallerLogs(CollectionContext ctx)
    {
        string[] patterns =
        {
            "cv_debug.log", "VeeamSystemRequirements.log", "dd_*.log",
            "Microsoft_Windows_Desktop_Runtime*.log", "veeam_backup_*.log",
            "Veeam*Setup*.log", "Veeam*Install*.log", "silconfig.log",
            "vdagent.log", "vdservice.log", "MSI*.LOG", "*_MsiInstaller.log"
        };

        var roots = new[]
        {
            Path.GetTempPath(),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Logs")
        }
        .Where(Directory.Exists)
        .Distinct(StringComparer.OrdinalIgnoreCase);

        foreach (var root in roots)
        {
            ctx.Token.ThrowIfCancellationRequested();
            ctx.Log($"Scanning {root}");
            var label = SafeFolderName(root);

            foreach (var pattern in patterns)
            {
                foreach (var file in FileOps.Enumerate(root, pattern, recurse: true))
                {
                    ctx.Token.ThrowIfCancellationRequested();
                    if (ctx.BudgetExhausted) return;
                    FileOps.Collect(ctx, file, Path.Combine(label, RelativeTo(root, file.FullName)));
                }
            }
        }
    }

    /// <summary>The Veeam Setup tree — install and patch history.</summary>
    public static void SetupFolder(CollectionContext ctx)
    {
        var roots = VeeamPaths.SetupRoots();
        if (roots.Count == 0)
        {
            ctx.Fail("Veeam setup folders", "no Veeam Setup directory present");
            return;
        }

        foreach (var root in roots)
        {
            ctx.Token.ThrowIfCancellationRequested();
            ctx.Log($"Scanning {root}");
            var label = SafeFolderName(root);

            foreach (var file in FileOps.Enumerate(root, "*", recurse: true))
            {
                ctx.Token.ThrowIfCancellationRequested();
                if (ctx.BudgetExhausted) return;

                // The setup tree carries installer payloads; only the text matters.
                var ext = file.Extension.ToLowerInvariant();
                if (ext is ".msi" or ".cab" or ".exe" or ".dll" or ".iso")
                {
                    ctx.Skip(file.FullName, $"installer payload ({ext}), not diagnostic");
                    continue;
                }

                FileOps.Collect(ctx, file, Path.Combine(label, RelativeTo(root, file.FullName)));
            }
        }
    }

    /// <summary>
    /// SQL Server ERRORLOG files for every local instance, resolved from the
    /// registry rather than guessed from a list of default paths.
    /// </summary>
    public static void SqlErrorLogs(CollectionContext ctx)
    {
        var found = false;

        foreach (var (instanceName, instanceId) in EnumerateSqlInstances(ctx))
        {
            ctx.Token.ThrowIfCancellationRequested();

            var logDir = ResolveInstanceLogDir(instanceId);
            if (logDir is null || !Directory.Exists(logDir))
            {
                ctx.Skip($"SQL instance {instanceName}", "log directory not resolvable from registry");
                continue;
            }

            ctx.Log($"SQL instance {instanceName}: {logDir}");
            foreach (var file in FileOps.Enumerate(logDir, "ERRORLOG*", recurse: false))
            {
                ctx.Token.ThrowIfCancellationRequested();
                FileOps.Collect(ctx, file, Path.Combine(SafeFolderName(instanceName), file.Name));
                found = true;
            }
        }

        // Postgres has been the default B&R backend since v12, so check it too.
        CollectPostgresLogs(ctx, ref found);

        if (!found)
            ctx.Skip("SQL/Postgres error logs", "no local database engine logs found (remote database server?)");
    }

    private static IEnumerable<(string Name, string Id)> EnumerateSqlInstances(CollectionContext ctx)
    {
        RegistryKey? key = null;
        try
        {
            key = RegistryKey
                .OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64)
                .OpenSubKey(@"SOFTWARE\Microsoft\Microsoft SQL Server\Instance Names\SQL");
        }
        catch (Exception ex)
        {
            ctx.Fail("SQL instance registry", ex);
        }

        if (key is null) yield break;

        using (key)
        {
            foreach (var name in key.GetValueNames())
            {
                if (key.GetValue(name) is string id)
                    yield return (name, id);
            }
        }
    }

    private static string? ResolveInstanceLogDir(string instanceId)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);

            // The startup parameter -l points straight at the ERRORLOG path.
            using (var paramsKey = baseKey.OpenSubKey(
                       $@"SOFTWARE\Microsoft\Microsoft SQL Server\{instanceId}\MSSQLServer\Parameters"))
            {
                if (paramsKey is not null)
                {
                    foreach (var valueName in paramsKey.GetValueNames())
                    {
                        if (paramsKey.GetValue(valueName) is string v &&
                            v.StartsWith("-e", StringComparison.OrdinalIgnoreCase))
                        {
                            var errorLogPath = v.Substring(2);
                            var dir = Path.GetDirectoryName(errorLogPath);
                            if (!string.IsNullOrEmpty(dir)) return dir;
                        }
                    }
                }
            }

            using var setupKey = baseKey.OpenSubKey(
                $@"SOFTWARE\Microsoft\Microsoft SQL Server\{instanceId}\Setup");
            if (setupKey?.GetValue("SQLDataRoot") is string dataRoot)
                return Path.Combine(dataRoot, "MSSQL", "Log");
        }
        catch
        {
            // fall through
        }
        return null;
    }

    private static void CollectPostgresLogs(CollectionContext ctx, ref bool found)
    {
        var roots = new[]
        {
            @"C:\Program Files\PostgreSQL",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Veeam", "Backup", "PostgreSQL")
        }.Where(Directory.Exists);

        foreach (var root in roots)
        {
            ctx.Token.ThrowIfCancellationRequested();
            foreach (var file in FileOps.Enumerate(root, "postgresql-*.log", recurse: true))
            {
                if (ctx.BudgetExhausted) return;
                FileOps.Collect(ctx, file, Path.Combine("PostgreSQL", file.Name));
                found = true;
            }
        }
    }

    private static string RelativeTo(string root, string fullPath)
    {
        var trimmedRoot = root.StartsWith(@"\\?\", StringComparison.Ordinal) ? root.Substring(4) : root;
        var trimmedFull = fullPath.StartsWith(@"\\?\", StringComparison.Ordinal) ? fullPath.Substring(4) : fullPath;

        if (trimmedFull.StartsWith(trimmedRoot, StringComparison.OrdinalIgnoreCase))
        {
            var rel = trimmedFull.Substring(trimmedRoot.Length).TrimStart(Path.DirectorySeparatorChar);
            if (!string.IsNullOrEmpty(rel)) return rel;
        }
        return Path.GetFileName(trimmedFull);
    }

    /// <summary>Turn a path into something usable as a single folder name.</summary>
    private static string SafeFolderName(string path)
    {
        var name = path.Replace(":", "").Replace(Path.DirectorySeparatorChar, '_').Replace('/', '_');
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        return name.Trim('_');
    }
}

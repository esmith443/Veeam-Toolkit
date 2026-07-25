using Microsoft.Win32;

namespace VeeamDiagCollector.Collectors;

/// <summary>
/// Locates Veeam on this machine instead of assuming C:\. Installations get
/// redirected to D:\ often enough that hard-coded paths are the single most
/// common reason a collection comes back empty.
/// </summary>
public static class VeeamPaths
{
    private const string BrKey = @"SOFTWARE\Veeam\Veeam Backup and Replication";
    private const string AgentKey = @"SOFTWARE\Veeam\Veeam Endpoint Backup";

    private static string? ReadHklm(string subKey, string value)
    {
        try
        {
            using var key = RegistryKey
                .OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64)
                .OpenSubKey(subKey);
            return key?.GetValue(value) as string;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Install root, e.g. C:\Program Files\Veeam\Backup and Replication\Backup.</summary>
    public static string? BackupInstallDir =>
        ReadHklm(BrKey, "CorePath")
        ?? Fallback(@"Veeam\Backup and Replication\Backup");

    /// <summary>The log root Veeam is actually configured to write to.</summary>
    public static string? ConfiguredLogDirectory => ReadHklm(BrKey, "LogDirectory");

    public static string? AgentLogDirectory => ReadHklm(AgentKey, "LogDirectory");

    public static string? BackupVersion => ReadHklm(BrKey, "CurrentVersion");

    public static string? SqlServerName => ReadHklm(BrKey, "SqlServerName");
    public static string? SqlInstanceName => ReadHklm(BrKey, "SqlInstanceName");
    public static string? SqlDatabaseName => ReadHklm(BrKey, "SqlDatabaseName");

    private static string? Fallback(string relative)
    {
        foreach (var root in new[]
                 {
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
                 })
        {
            if (string.IsNullOrEmpty(root)) continue;
            var candidate = Path.Combine(root, relative);
            if (Directory.Exists(candidate)) return candidate;
        }
        return null;
    }

    /// <summary>Every plausible root that holds Veeam component logs, de-duplicated.</summary>
    public static IReadOnlyList<string> LogRoots()
    {
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        var candidates = new List<string?>
        {
            ConfiguredLogDirectory,
            AgentLogDirectory,
            Path.Combine(programData, "Veeam"),
            Path.Combine(programData, "Veeam", "Backup"),
            Path.Combine(programData, "Veeam", "Endpoint"),
            Path.Combine(programData, "Veeam", "Setup"),
            Path.Combine(programData, "Veeam", "Backup365"),
            Path.Combine(programData, "Veeam", "EnterpriseManager")
        };

        return Dedupe(candidates);
    }

    public static IReadOnlyList<string> SetupRoots()
    {
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        return Dedupe(new List<string?>
        {
            Path.Combine(programData, "Veeam", "Setup"),
            Path.Combine(programData, "Veeam", "Backup", "Setup")
        });
    }

    public static IReadOnlyList<string> ConfigFiles()
    {
        var dir = BackupInstallDir;
        if (string.IsNullOrEmpty(dir)) return Array.Empty<string>();

        string[] names =
        {
            "ServerUpgrade.config", "ServerUpdate.config", "ServerHotFix.config",
            "ClientUpdate.config", "Veeam.Backup.Service.exe.config",
            "Veeam.Backup.Manager.exe.config", "Veeam.Backup.Shell.exe.config",
            "Veeam.Backup.CatalogDataService.exe.config", "DatabaseConfig.xml"
        };

        return names.Select(n => Path.Combine(dir, n)).Where(File.Exists).ToArray();
    }

    /// <summary>Collapse duplicates and nested roots so files are not copied twice.</summary>
    private static IReadOnlyList<string> Dedupe(IEnumerable<string?> candidates)
    {
        var existing = candidates
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => Path.TrimEndingDirectorySeparator(Path.GetFullPath(p!)))
            .Where(Directory.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(p => p.Length)
            .ToList();

        var result = new List<string>();
        foreach (var path in existing)
        {
            var nested = result.Any(kept =>
                path.StartsWith(kept + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
            if (!nested) result.Add(path);
        }
        return result;
    }
}

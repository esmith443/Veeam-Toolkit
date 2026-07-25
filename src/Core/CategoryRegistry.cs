using VeeamDiagCollector.Collectors;

namespace VeeamDiagCollector.Core;

public sealed record Category(
    string Id,
    string Name,
    string Description,
    string Folder,
    Action<CollectionContext> Run,
    bool DefaultEnabled = true);

public static class CategoryRegistry
{
    public static IReadOnlyList<Category> All { get; } = new[]
    {
        new Category(
            "veeam-logs",
            "Veeam service logs",
            "Every *.log under the configured Veeam log directories, structure preserved. Usually the bulk of the archive.",
            "01_Veeam_Logs",
            FileCollectors.VeeamLogs),

        new Category(
            "veeam-state",
            "Veeam state & inventory",
            "Services, component versions, registry settings, and — if the Veeam PowerShell module is present — jobs, repositories, proxies and recent sessions.",
            "02_Veeam_State",
            VeeamStateCollector.Collect),

        new Category(
            "config",
            "Veeam config files",
            "Upgrade/update/hotfix configs plus the service .exe.config files from the install directory.",
            "03_Config_Files",
            FileCollectors.ConfigFiles),

        new Category(
            "installer",
            "Installer & prerequisite logs",
            "Setup, MSI and prerequisite logs from the temp folders. The place to look when an install or upgrade failed.",
            "04_Installer_Logs",
            FileCollectors.InstallerLogs),

        new Category(
            "setup",
            "Veeam setup folder",
            "The ProgramData Veeam Setup tree — install and patch history (installer payloads excluded).",
            "05_Setup_Folder",
            FileCollectors.SetupFolder),

        new Category(
            "database",
            "Database engine logs",
            "SQL Server ERRORLOG files for every local instance, and PostgreSQL logs for v12+ deployments.",
            "06_Database_Logs",
            FileCollectors.SqlErrorLogs),

        new Category(
            "eventlog",
            "Windows event logs",
            "Application and System channels exported as native .evtx plus a filtered CSV, over the configured window.",
            "07_Event_Logs",
            EventLogCollector.Collect),

        new Category(
            "systeminfo",
            "System & version info",
            "OS build, .NET versions, installed software, volumes, free space and Windows updates.",
            "08_System_Info",
            SystemInfoCollector.Collect)
    };
}

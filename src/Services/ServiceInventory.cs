using System.ServiceProcess;
using Microsoft.Win32;

namespace VeeamDiagCollector.Services;

/// <summary>
/// Discovers the Veeam services present on this machine and reads their current
/// state. Deliberately registry-first so a refresh is cheap enough to run on a
/// timer while the grid is open.
/// </summary>
public static class ServiceInventory
{
    private const string ServicesKey = @"SYSTEM\CurrentControlSet\Services";

    /// <summary>
    /// Database engines Veeam depends on. Not Veeam-branded, so they are matched
    /// separately and only included when the caller asks for them.
    /// </summary>
    private static bool IsVeeamDatabaseEngine(string serviceName) =>
        serviceName.StartsWith("MSSQL$", StringComparison.OrdinalIgnoreCase) ||
        serviceName.StartsWith("SQLAgent$", StringComparison.OrdinalIgnoreCase) ||
        serviceName.StartsWith("SQLTELEMETRY$", StringComparison.OrdinalIgnoreCase) ||
        serviceName.StartsWith("MSSQLSERVER", StringComparison.OrdinalIgnoreCase) ||
        serviceName.StartsWith("postgresql", StringComparison.OrdinalIgnoreCase);

    public static List<VeeamServiceInfo> Load(bool includeDatabaseEngines)
    {
        var result = new List<VeeamServiceInfo>();

        ServiceController[] controllers;
        try { controllers = ServiceController.GetServices(); }
        catch { return result; }

        using var servicesRoot = RegistryKey
            .OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64)
            .OpenSubKey(ServicesKey);

        foreach (var controller in controllers)
        {
            using (controller)
            {
                var isDb = IsVeeamDatabaseEngine(controller.ServiceName);

                // Database engines are decided purely by the checkbox. They must be
                // tested first: a Veeam-hosted instance is named MSSQL$VEEAMSQL2016,
                // which contains "Veeam", so a name test alone would let it through
                // regardless of the checkbox.
                if (isDb)
                {
                    if (!includeDatabaseEngines) continue;
                }
                else
                {
                    var isVeeam =
                        controller.ServiceName.Contains("Veeam", StringComparison.OrdinalIgnoreCase) ||
                        controller.DisplayName.Contains("Veeam", StringComparison.OrdinalIgnoreCase);

                    if (!isVeeam) continue;
                }

                ServiceControllerStatus status;
                try { status = controller.Status; }
                catch { continue; }

                using var key = servicesRoot?.OpenSubKey(controller.ServiceName);

                result.Add(new VeeamServiceInfo
                {
                    Name = controller.ServiceName,
                    DisplayName = controller.DisplayName,
                    Status = status,
                    StartMode = ReadStartMode(key),
                    Account = key?.GetValue("ObjectName") as string ?? "",
                    ImagePath = key?.GetValue("ImagePath") as string ?? "",
                    Description = key?.GetValue("Description") as string ?? "",
                    IsDatabaseEngine = isDb
                });
            }
        }

        // Core services first, then anything unexpectedly stopped, then alphabetical —
        // so the thing that is probably broken is near the top.
        return result
            .OrderByDescending(s => s.IsCore)
            .ThenByDescending(s => s.IsUnexpectedlyStopped)
            .ThenBy(s => s.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static ServiceStartMode ReadStartMode(RegistryKey? key)
    {
        if (key?.GetValue("Start") is not int start) return ServiceStartMode.Unknown;

        return start switch
        {
            0 => ServiceStartMode.Boot,
            1 => ServiceStartMode.System,
            2 => key.GetValue("DelayedAutostart") is int d && d == 1
                    ? ServiceStartMode.AutomaticDelayed
                    : ServiceStartMode.Automatic,
            3 => ServiceStartMode.Manual,
            4 => ServiceStartMode.Disabled,
            _ => ServiceStartMode.Unknown
        };
    }

    /// <summary>Cheap status-only refresh for services already discovered.</summary>
    public static void RefreshStatus(IEnumerable<VeeamServiceInfo> services)
    {
        foreach (var service in services)
        {
            try
            {
                using var controller = new ServiceController(service.Name);
                service.Status = controller.Status;
            }
            catch
            {
                // Service was uninstalled between refreshes; leave the last known status.
            }
        }
    }
}

using System.ServiceProcess;
using Microsoft.Win32;

namespace VeeamDiagCollector.Services;

public enum ServiceStartMode
{
    Unknown,
    Boot,
    System,
    Automatic,
    AutomaticDelayed,
    Manual,
    Disabled
}

/// <summary>
/// A snapshot of one service. Status comes from the SCM; start mode, account and
/// image path come straight from the registry, which is far quicker than WMI when
/// the grid refreshes every few seconds.
/// </summary>
public sealed class VeeamServiceInfo
{
    public required string Name { get; init; }
    public required string DisplayName { get; init; }
    public ServiceControllerStatus Status { get; set; }
    public ServiceStartMode StartMode { get; init; }
    public string Account { get; init; } = "";
    public string ImagePath { get; init; } = "";
    public string Description { get; init; } = "";

    /// <summary>Services whose loss takes the whole product down — flagged in the UI.</summary>
    public bool IsCore => CoreServices.Contains(Name);

    /// <summary>True for the database engine backing the configuration DB.</summary>
    public bool IsDatabaseEngine { get; init; }

    public bool IsRunning => Status == ServiceControllerStatus.Running;
    public bool IsStopped => Status == ServiceControllerStatus.Stopped;
    public bool IsTransitional =>
        Status is ServiceControllerStatus.StartPending or ServiceControllerStatus.StopPending
               or ServiceControllerStatus.ContinuePending or ServiceControllerStatus.PausePending;

    /// <summary>A service set to Automatic but sitting Stopped is almost always the fault.</summary>
    public bool IsUnexpectedlyStopped =>
        IsStopped && StartMode is ServiceStartMode.Automatic or ServiceStartMode.AutomaticDelayed;

    public string StatusText => Status switch
    {
        ServiceControllerStatus.Running => "Running",
        ServiceControllerStatus.Stopped => "Stopped",
        ServiceControllerStatus.StartPending => "Starting…",
        ServiceControllerStatus.StopPending => "Stopping…",
        ServiceControllerStatus.Paused => "Paused",
        _ => Status.ToString()
    };

    public string StartModeText => StartMode switch
    {
        ServiceStartMode.AutomaticDelayed => "Automatic (Delayed)",
        ServiceStartMode.Unknown => "",
        _ => StartMode.ToString()
    };

    private static readonly HashSet<string> CoreServices = new(StringComparer.OrdinalIgnoreCase)
    {
        "VeeamBackupSvc",           // Veeam Backup Service — the anchor
        "VeeamCatalogSvc",          // Guest Catalog Service
        "VeeamBrokerSvc",           // Broker Service
        "VeeamTransportSvc",        // Data Mover
        "VeeamMountSvc",            // Mount Service
        "VeeamDistributionSvc"      // Installer Service
    };
}

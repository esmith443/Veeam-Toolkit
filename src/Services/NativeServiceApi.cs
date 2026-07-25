using System.ComponentModel;
using System.Runtime.InteropServices;
using System.ServiceProcess;

namespace VeeamDiagCollector.Services;

/// <summary>
/// Minimal SCM interop, needed for one thing the managed ServiceController does
/// not expose: the process ID hosting a service. Without it there is no way to
/// force-kill a service that refuses to stop.
/// </summary>
internal static class NativeServiceApi
{
    private const uint SC_MANAGER_CONNECT = 0x0001;
    private const uint SERVICE_QUERY_STATUS = 0x0004;
    private const int SC_STATUS_PROCESS_INFO = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS_PROCESS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
        public uint dwProcessId;
        public uint dwServiceFlags;
    }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenSCManager(string? machineName, string? databaseName, uint access);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenService(IntPtr scManager, string serviceName, uint access);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatusEx(
        IntPtr service, int infoLevel, IntPtr buffer, int bufferSize, out int bytesNeeded);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr handle);

    /// <summary>Process ID hosting the service, or 0 if it is not running / not resolvable.</summary>
    public static int GetServiceProcessId(string serviceName)
    {
        var scManager = OpenSCManager(null, null, SC_MANAGER_CONNECT);
        if (scManager == IntPtr.Zero) return 0;

        try
        {
            var service = OpenService(scManager, serviceName, SERVICE_QUERY_STATUS);
            if (service == IntPtr.Zero) return 0;

            try
            {
                var size = Marshal.SizeOf<SERVICE_STATUS_PROCESS>();
                var buffer = Marshal.AllocHGlobal(size);
                try
                {
                    if (!QueryServiceStatusEx(service, SC_STATUS_PROCESS_INFO, buffer, size, out _))
                        return 0;

                    var status = Marshal.PtrToStructure<SERVICE_STATUS_PROCESS>(buffer);
                    return (int)status.dwProcessId;
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
            finally
            {
                CloseServiceHandle(service);
            }
        }
        finally
        {
            CloseServiceHandle(scManager);
        }
    }

    /// <summary>
    /// Other services running inside the same process. Shared svchost hosts are
    /// the reason force-kill has to be gated: killing one takes down every
    /// service in the host, including ones the operator never selected.
    /// </summary>
    public static List<string> GetServicesSharingProcess(int processId, string exceptServiceName)
    {
        var sharing = new List<string>();
        if (processId <= 0) return sharing;

        ServiceController[] all;
        try { all = ServiceController.GetServices(); }
        catch { return sharing; }

        foreach (var controller in all)
        {
            using (controller)
            {
                if (string.Equals(controller.ServiceName, exceptServiceName, StringComparison.OrdinalIgnoreCase))
                    continue;

                try
                {
                    if (controller.Status == ServiceControllerStatus.Stopped) continue;
                    if (GetServiceProcessId(controller.ServiceName) == processId)
                        sharing.Add(controller.ServiceName);
                }
                catch
                {
                    // Service disappeared mid-enumeration; ignore.
                }
            }
        }

        return sharing;
    }
}

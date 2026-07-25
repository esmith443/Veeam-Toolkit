using System.Security.Principal;
using VeeamDiagCollector.UI;

namespace VeeamDiagCollector;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();

        Application.ThreadException += (_, e) => ShowFatal(e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => ShowFatal(e.ExceptionObject as Exception);

        // The manifest already demands elevation, but a machine with UAC policy
        // overrides can still launch us unelevated — say so instead of silently
        // collecting a half-empty archive.
        if (!IsElevated())
        {
            MessageBox.Show(
                "This tool needs to run as Administrator.\n\n" +
                "Veeam service logs, SQL error logs and the event channels are not " +
                "readable otherwise, and the archive would be incomplete.\n\n" +
                "Close this window and relaunch with 'Run as administrator'.",
                "Elevation required", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        Application.Run(new MainForm());
    }

    private static bool IsElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    private static void ShowFatal(Exception? ex)
    {
        MessageBox.Show(
            $"An unexpected error occurred:\n\n{ex?.Message}\n\n{ex?.StackTrace}",
            "Veeam Toolkit", MessageBoxButtons.OK, MessageBoxIcon.Error);
    }
}

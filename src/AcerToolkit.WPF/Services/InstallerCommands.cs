using System.Diagnostics;
using System.IO;
using System.Threading;
using AcerToolkit.Lib;
using AcerToolkit.Lib.Platform;

namespace AcerToolkit.WPF.Services;

/// <summary>
/// Commands the installer runs before it removes or replaces the app (as SYSTEM, in another session):
/// <c>--quit</c> stops the keyboard service and asks a running Acer Toolkit to exit (so it hands the fans back), closing it
/// if it doesn't; <c>--uninstall</c> does the same and also removes the autostart task and the service.
/// </summary>
public static class InstallerCommands
{
    /// <summary>Signalled to make the running app quit. Global, so the installer's session can reach it.</summary>
    public const string QuitEventName = @"Global\AcerToolkit.Quit";

    public static bool TryRun(string[] args)
    {
        var quit = args.Any(a => a.Equals("--quit", StringComparison.OrdinalIgnoreCase));
        var uninstall = args.Any(a => a.Equals("--uninstall", StringComparison.OrdinalIgnoreCase));
        if (!quit && !uninstall)
            return false;

        Log.Write(uninstall ? "Installer: uninstalling" : "Installer: closing the app");
        // Stopped through Windows, not killed below, which would make Windows restart it from the exe being replaced.
        Autostart.StopService();
        CloseRunningApp();
        if (uninstall)
            Log.Write(Autostart.Disable() ? "Installer: autostart task removed" : "Installer: autostart task could not be removed");
        return true;
    }

    private static void CloseRunningApp()
    {
        try
        {
            using var quit = EventWaitHandle.OpenExisting(QuitEventName);
            quit.Set();
        }
        catch (Exception ex) when (ex is WaitHandleCannotBeOpenedException or UnauthorizedAccessException or IOException)
        {
        }

        var self = Environment.ProcessId;
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline && Others().Count > 0)
            Thread.Sleep(250);
        foreach (var process in Others())
        {
            try
            {
                Log.Write($"Installer: closing process {process.Id} by force");
                process.Kill();
                process.WaitForExit(5000);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
            }
        }

        List<Process> Others() => [.. Process.GetProcessesByName("AcerToolkit").Where(p => p.Id != self)];
    }
}

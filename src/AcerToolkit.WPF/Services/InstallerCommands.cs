using System.Diagnostics;
using System.IO;
using System.Threading;
using AcerToolkit.Lib;
using AcerToolkit.Lib.Platform;

namespace AcerToolkit.WPF.Services;

/// <summary>
/// Commands Setup runs, elevated, in the signed-in user's session:
/// <c>--quit</c> stops the service (which hands the fans back) and asks a running Acer Toolkit to exit, closing it if it
/// doesn't, so the files can be replaced; <c>--install-service</c> installs the service from this folder (or points it here)
/// and starts it; <c>--uninstall</c> closes everything and removes the service and "Start with Windows".
/// <c>--start-service</c> is the app's own "Start the service" button, run elevated.
/// </summary>
public static class InstallerCommands
{
    /// <summary>Signalled to make the running app quit. Created by the app in its own session, which Setup's is.</summary>
    public const string QuitEventName = @"Local\AcerToolkit.Quit";

    public const string StartService = "--start-service";

    /// <returns>The exit code, or null when the arguments hold no installer command.</returns>
    public static int? TryRun(string[] args)
    {
        bool Has(string name) => args.Any(a => a.Equals(name, StringComparison.OrdinalIgnoreCase));

        if (Has("--install-service"))
        {
            Log.Write("Installer: installing the service");
            return ToolkitService.Install(AppContext.BaseDirectory) ? 0 : 1;
        }
        if (Has(StartService))
        {
            Log.Write("Starting the service");
            return ToolkitService.Start() ? 0 : 1;
        }

        var quit = Has("--quit");
        var uninstall = Has("--uninstall");
        if (!quit && !uninstall)
            return null;

        Log.Write(uninstall ? "Installer: uninstalling" : "Installer: closing the app and the service");
        // Stopped through Windows, not killed, which would make Windows restart it from the exe being replaced.
        ToolkitService.Stop();
        CloseRunningApp();
        if (uninstall)
        {
            ToolkitService.Remove();
            Log.Write(Autostart.Disable() ? "Installer: Start with Windows removed" : "Installer: Start with Windows could not be removed");
        }
        return 0;
    }

    private static void CloseRunningApp()
    {
        foreach (var name in new[] { QuitEventName, @"Global\AcerToolkit.Quit" }) // and 1.0's
        {
            try
            {
                using var quit = EventWaitHandle.OpenExisting(name);
                quit.Set();
            }
            catch (Exception ex) when (ex is WaitHandleCannotBeOpenedException or UnauthorizedAccessException or IOException)
            {
            }
        }

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline && CountOthers() > 0)
            Thread.Sleep(250);
        foreach (var process in Process.GetProcessesByName("AcerToolkit"))
        {
            using (process)
            {
                if (process.Id == Environment.ProcessId)
                    continue;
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
        }

        static int CountOthers()
        {
            var processes = Process.GetProcessesByName("AcerToolkit");
            foreach (var process in processes)
                process.Dispose();
            return processes.Length - 1; // this one
        }
    }
}

// Follows OpenSense's service (https://github.com/archivesteak/opensense), GPL-3.0-or-later.
using System.Diagnostics;
using System.ServiceProcess;
using AcerToolkit.Lib;
using AcerToolkit.Lib.Ipc;
using AcerToolkit.Lib.Platform;
using AcerToolkit.Lib.Settings;

namespace AcerToolkit.Service;

/// <summary>
/// The Acer Toolkit service, as OpenSense's: a LocalSystem service that Windows starts automatically at boot (after WMI).
/// It serves the pipe at once, starts the engine off the start thread, passes Windows' power events to it (services hear
/// no SystemEvents), and when it stops the engine hands the fans back to Auto.
/// </summary>
internal sealed class ServiceHost : ServiceBase
{
    private readonly ToolkitEngine _engine;
    private readonly CancellationTokenSource _stop = new();
    private Task? _serving;
    private Timer? _memory;

    private ServiceHost(ToolkitEngine engine)
    {
        _engine = engine;
        ServiceName = ToolkitService.Name;
        CanHandlePowerEvent = true;
        CanShutdown = true;
        CanStop = true;
        AutoLog = false;
    }

    /// <summary>Runs as the service; only the Service Control Manager can start it this way.</summary>
    /// <returns>The process exit code.</returns>
    public static int Run()
    {
        if (Environment.UserInteractive)
        {
            Console.Error.WriteLine("AcerToolkit.Service.exe runs as the Acer Toolkit service, which Windows starts.");
            return 1;
        }
        try
        {
            SettingsPaths.SecureMachineDirectory();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Written as SYSTEM, a folder others can change could send the log or the settings anywhere: don't run. The
            // Service Control Manager starts the service again 5 s later, which tries again. (This goes to SYSTEM's own log.)
            Log.Write("Service: the settings folder can't be made safe, so the service won't run", ex);
            return 1;
        }
        Log.UseDirectory(SettingsPaths.MachineDirectory);
        try
        {
            var store = new SettingsStore<MachineSettings>(SettingsPaths.MachineFile, MachineSettings.LoadFixes,
                s => s.SettingsVersion = MachineSettings.CurrentVersion);
            ServiceBase.Run(new ServiceHost(new ToolkitEngine(store)));
            return 0;
        }
        catch (Exception ex)
        {
            Log.Write("Service failed", ex);
            return 1;
        }
    }

    protected override void OnStart(string[] args)
    {
        using (var process = Process.GetCurrentProcess())
            Log.Write($"Service: started, {(DateTime.Now - process.StartTime).TotalSeconds:0.0} s after its process, version {typeof(ToolkitEngine).Assembly.GetName().Version}");

        // Serve right away: an app connecting at sign-in waits for the snapshot while the engine starts, and is told when
        // the laptop is unsupported.
        _serving = Task.Run(async () =>
        {
            try
            {
                await new PipeServer(_engine).RunAsync(_stop.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                Log.Write("Service: the pipe can't be served; another process may own it", ex);
                Stop();
            }
        });

        // Finding the firmware talks to WMI and may wait for it at boot: off the Service Control Manager's thread.
        _ = Task.Run(_engine.Start);

        // Commit size and working set once, 5 minutes in, to compare the services' RAM.
        _memory = new Timer(_ => LogMemory(), null, TimeSpan.FromMinutes(5), Timeout.InfiniteTimeSpan);
    }

    /// <summary>"Memory: commit N MB, working set M MB" (commit: the private bytes Task Manager shows as Commit size).</summary>
    private static void LogMemory()
    {
        using var process = Process.GetCurrentProcess();
        Log.Write($"Memory: commit {process.PrivateMemorySize64 / (1024 * 1024)} MB, working set {process.WorkingSet64 / (1024 * 1024)} MB");
    }

    protected override bool OnPowerEvent(PowerBroadcastStatus powerStatus)
    {
        switch (powerStatus)
        {
            case PowerBroadcastStatus.Suspend:
                _engine.NotifySuspend();
                break;
            // Sent on every resume (ResumeSuspend only follows when someone is there).
            case PowerBroadcastStatus.ResumeAutomatic:
                _engine.NotifyResume();
                break;
            case PowerBroadcastStatus.PowerStatusChange:
                _engine.NotifyPowerSourceChanged();
                break;
        }
        return true;
    }

    protected override void OnStop() => Finish("stop");

    protected override void OnShutdown() => Finish("shutdown");

    /// <param name="reason">"stop" (Services, Setup, uninstall) or "shutdown" (power-off or restart).</param>
    private void Finish(string reason)
    {
        Log.Write($"Service: stopping ({reason})");
        _memory?.Dispose();
        RequestAdditionalTime(15000);
        _stop.Cancel();
        _engine.Dispose(); // hands the fans back, resets the GPU clocks, writes the settings
        _serving?.Wait(TimeSpan.FromSeconds(3));
        Log.Write("Service: stopped");
    }
}

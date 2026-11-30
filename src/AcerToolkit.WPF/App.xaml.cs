using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using AcerToolkit.Lib;
using AcerToolkit.Lib.Hardware;
using AcerToolkit.Lib.Ipc;
using AcerToolkit.Lib.Platform;
using AcerToolkit.Lib.Settings;
using AcerToolkit.Lib.Updates;
using AcerToolkit.WPF.Services;
using AcerToolkit.WPF.Windows;

namespace AcerToolkit.WPF;

public partial class App : Application
{
    private const string MutexName = "AcerToolkit.SingleInstance";
    private const string ShowEventName = "AcerToolkit.Show";

    private Mutex? _mutex;
    private EventWaitHandle? _showEvent;
    private RegisteredWaitHandle? _showWait;
    private EventWaitHandle? _quitEvent;
    private RegisteredWaitHandle? _quitWait;

    public static new App Current => (App)Application.Current;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);


        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) => Log.Write($"Unhandled exception: {args.ExceptionObject}");
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log.Write("Unobserved task exception", args.Exception);
            args.SetObserved();
        };

        if (InstallerCommands.TryRun(e.Args) is { } exitCode)
        {
            Shutdown(exitCode);
            return;
        }

        // --preview: every card on a PC without the Acer firmware (an environment variable may not survive the UAC prompt).
        if (e.Args.Any(a => a.Equals("--preview", StringComparison.OrdinalIgnoreCase)))
            Environment.SetEnvironmentVariable("ACERTOOLKIT_PREVIEW", "1");

        // Started by an update: the old version is still closing and holds the single-instance mutex.
        Updater.WaitForPrevious(e.Args);

        // The self-test is a UI check that may run next to a normal instance, so it skips the single-instance handshake.
        var selfTest = Array.FindIndex(e.Args, a => a.Equals("--selftest", StringComparison.OrdinalIgnoreCase));

        // A portable copy (no service) hosts the engine itself, which needs administrator rights, as OpenSense's does.
        if (selfTest < 0 && !DeviceCapabilities.PreviewRequested && !ToolkitPipe.IsServiceInstalled && !ToolkitClient.IsElevated
            && RelaunchElevated(e.Args))
        {
            Shutdown();
            return;
        }
        if (selfTest < 0 && !StartSingleInstance())
        {
            Shutdown();
            return;
        }

        Log.Write($"Acer Toolkit {AppServices.Version} starting{(ToolkitClient.IsElevated ? " (as administrator)" : "")}");
        _ = StartAsync(selfTest < 0 && e.Args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase)),
            selfTest < 0 ? null : selfTest + 1 < e.Args.Length ? e.Args[selfTest + 1] : "");
    }

    private async Task StartAsync(bool minimized, string? selfTest)
    {
        try
        {
            await Start(minimized);
            if (selfTest is not null)
                _ = SelfTest.RunAsync(selfTest.Length > 0 ? selfTest : null);
            else
                AppServices.Updates.Start();
            if (selfTest is null && !DeviceCapabilities.PreviewRequested && Environment.ProcessPath is { } exe)
                _ = Task.Run(() => Updater.CleanUp(Path.GetDirectoryName(exe)!));
        }
        catch (Exception ex)
        {
            Log.Write($"Startup failed: {ex}");
            System.Windows.MessageBox.Show($"Acer Toolkit couldn't start:\n\n{ex.Message}\n\nDetails are in {Log.FilePath}.", "Acer Toolkit",
                MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    /// <summary>Starts this copy again as administrator (a UAC prompt). False when the prompt was declined.</summary>
    private static bool RelaunchElevated(string[] args)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!,
                string.Join(' ', args.Select(a => $"\"{a}\"")))
            {
                UseShellExecute = true,
                Verb = "runas",
            })?.Dispose();
            return true;
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            Log.Write("Running as administrator was declined", ex);
            return false;
        }
    }

    /// <summary>Takes the single-instance mutex and listens for the show and quit signals. False when another instance runs.</summary>
    private bool StartSingleInstance()
    {
        _mutex = new Mutex(true, MutexName, out var first);
        if (!first)
        {
            // Another instance is running: bring its window up and leave.
            try
            {
                using var show = EventWaitHandle.OpenExisting(ShowEventName);
                show.Set();
            }
            catch (WaitHandleCannotBeOpenedException)
            {
            }
            _mutex.Dispose();
            _mutex = null;
            return false;
        }
        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        _showWait = ThreadPool.RegisterWaitForSingleObject(_showEvent, (_, _) => Dispatcher.BeginInvoke(() => AppServices.ShowMainWindow()),
            null, Timeout.Infinite, executeOnlyOnce: false);
        try
        {
            _quitEvent = new EventWaitHandle(false, EventResetMode.ManualReset, InstallerCommands.QuitEventName);
            _quitWait = ThreadPool.RegisterWaitForSingleObject(_quitEvent, (_, _) => Dispatcher.BeginInvoke(() =>
            {
                Log.Write("Asked to quit by the installer");
                Quit();
            }), null, Timeout.Infinite, executeOnlyOnce: true);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
        {
            Log.Write("The installer's quit signal is unavailable", ex);
        }
        return true;
    }

    private async Task Start(bool minimized)
    {
        var store = OpenUserSettings();
        AppServices.Store = store;
        ThemeService.Apply(store.Settings.Theme);
        ThemeService.WatchSystem(() => store.Settings.Theme);
        if (Environment.ProcessPath is { } exe)
            Autostart.MoveFromLogonTask(exe, store.Settings.Autostart);

        var client = new ToolkitClient();
        AppServices.Controller = client;
        client.Notified += n => Dispatcher.BeginInvoke(() => AppServices.Osd?.Show(n));

        AppServices.Updates = new UpdateService();
        AppServices.Tray = new TrayIcon();
        AppServices.Osd = new OsdService();
        AppServices.Keys = new NitroSenseKey();
        AppServices.Keys.Pressed += () =>
        {
            if (store.Settings.NitroSenseKeyOpensApp)
                AppServices.ToggleMainWindow();
        };
        AppServices.Keys.Start();

        // The service has normally long started; at boot it may still wait for the firmware. The window waits for it, so
        // its pages show what the laptop can do (it is built again if that changes later).
        await Task.WhenAny(client.StartAsync(), Task.Delay(TimeSpan.FromSeconds(20)));
        client.ConnectionChanged += () => Dispatcher.BeginInvoke(() => AcerToolkit.WPF.Windows.MainWindow.ConnectionChanged());

        // Started to the tray: no window at all until it's opened, which saves its memory.
        if (!(minimized || store.Settings.StartMinimized))
            AppServices.ShowMainWindow();
        else
            ReleaseMemoryAfterStart();
    }

    /// <summary>
    /// The user's own settings. Those of 1.0 also held the machine's, which the service now keeps: the file is set aside
    /// once, before the app saves over it, for the service to take them from (<see cref="ToolkitClient"/>).
    /// </summary>
    private static SettingsStore<AppSettings> OpenUserSettings()
    {
        var file = SettingsPaths.UserFile;
        try
        {
            if (File.Exists(file) && !File.Exists(SettingsPaths.LegacyFile)
                && SettingsStore<AppSettings>.ReadWithRetry(file).Contains("\"Fans\"", StringComparison.Ordinal))
                File.Copy(file, SettingsPaths.LegacyFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Write("The settings 1.0 kept could not be set aside", ex);
        }
        return new SettingsStore<AppSettings>(file);
    }

    /// <summary>Once start-up's work (the firmware probe, the update check) is over, hands back what it used, as closing the window does.</summary>
    private static void ReleaseMemoryAfterStart()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (Current.MainWindow is not { IsVisible: true })
                AppServices.ReleaseMemory();
        };
        timer.Start();
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Write($"UI exception: {e.Exception}");
        e.Handled = true;
    }

    /// <summary>Leaves for good: removes the tray icon. The service goes on with the fans (a portable copy hands them back).</summary>
    public void Quit(int exitCode = 0)
    {
        Log.Write("Exiting");
        AppServices.Keys?.Dispose();
        AppServices.Tray?.Dispose();
        AppServices.Controller?.Dispose();
        _showWait?.Unregister(null);
        _showEvent?.Dispose();
        _quitWait?.Unregister(null);
        _quitEvent?.Dispose();
        try
        {
            _mutex?.ReleaseMutex();
        }
        catch (ApplicationException)
        {
        }
        Shutdown(exitCode);
    }
}

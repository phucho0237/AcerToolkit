using System.Diagnostics;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using AcerToolkit.Lib.Features;
using AcerToolkit.Lib.Hardware;
using AcerToolkit.Lib.Settings;

namespace AcerToolkit.Lib.Platform;

/// <summary>
/// Sets the keyboard lighting before anyone signs in, as OpenSense does: a LocalSystem service that Windows starts
/// automatically at boot (after WMI), which sends the active preset from the user's settings when it starts and whenever
/// Windows resumes. A power-on with Fast Startup is a resume from hibernation, which services hear about straight away,
/// while Acer Toolkit itself only starts at sign-in. The keyboard comes up in the firmware's red without it.
/// It runs as <c>AcerToolkit.Service.exe --service "&lt;settings.json&gt;"</c>, a small exe of its own that is compiled
/// ahead of time (as OpenSense.Service.exe is), so it sets the lighting while Windows is still loading. It is installed
/// with "Start with Windows" (see <see cref="Autostart"/>), and gives its memory back between those moments.
/// </summary>
public sealed class KeyboardService : ServiceBase
{
    public const string Name = "AcerToolkit";
    public const string DisplayName = "Acer Toolkit";
    public const string Description = "Sets the keyboard lighting from Acer Toolkit's settings when Windows starts or wakes, before you sign in.";
    public const string Argument = "--service";

    /// <summary>The service's own exe, next to AcerToolkit.exe.</summary>
    public const string Executable = "AcerToolkit.Service.exe";

    /// <summary><c>AcerToolkit.Service.exe --once "&lt;settings.json&gt;"</c> sends the lighting once, to try it by hand.</summary>
    public const string OnceArgument = "--once";

    /// <summary>The scheduled task 1.0.1 and 1.0.2-beta.1 used instead; it may still run once before the app replaces it.</summary>
    public const string OldTaskArgument = "--boot-lighting";

    /// <summary>How long to wait for the firmware at boot, when WMI may only just have started.</summary>
    private static readonly TimeSpan FirmwareWait = TimeSpan.FromSeconds(60);

    /// <summary>
    /// When the preset is sent again after the first send, whatever the keyboard reads back (as OpenSense sends everything
    /// again after waking). After a power-on from off, the firmware takes the first send, and reads it back, while the keys
    /// still show its own red until a later write (issue #2: the app's, at sign-in, about 11 s later). A restart doesn't
    /// need them, as the keyboard stays powered, but they do no harm.
    /// </summary>
    private static readonly TimeSpan[] Resends = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(9), TimeSpan.FromSeconds(15)];

    private readonly string _settingsPath;
    private readonly AutoResetEvent _wake = new(false);
    private Thread? _worker;
    private volatile bool _stopping;
    private volatile string _reason = "the service started";

    private KeyboardService(string settingsPath)
    {
        _settingsPath = settingsPath;
        ServiceName = Name;
        CanHandlePowerEvent = true;
        CanShutdown = true;
        CanStop = true;
        AutoLog = false;
    }

    /// <summary>The settings path after <paramref name="argument"/>, or null when the argument isn't there.</summary>
    public static string? SettingsPathFrom(string[] args, string argument = Argument)
    {
        var i = Array.FindIndex(args, a => a.Equals(argument, StringComparison.OrdinalIgnoreCase));
        return i < 0 ? null : i + 1 < args.Length ? args[i + 1] : "";
    }

    /// <summary>Runs as the service; only the Service Control Manager can start it this way.</summary>
    /// <returns>The process exit code.</returns>
    public static int Run(string settingsPath)
    {
        UseLogNextTo(settingsPath);
        if (Environment.UserInteractive)
            return 1; // started by hand: ServiceBase would show a "cannot start from the command line" box
        try
        {
            ServiceBase.Run(new KeyboardService(settingsPath));
            return 0;
        }
        catch (Exception ex)
        {
            Log.Write("Keyboard service failed", ex);
            return 1;
        }
    }

    /// <summary>Sends the lighting once, as the service does when it starts.</summary>
    /// <param name="reason">For the log: the old boot task (1.0.1 and 1.0.2-beta.1, until the app replaces it with the
    /// service), or <see cref="OnceArgument"/> by hand.</param>
    public static int RunOnce(string settingsPath, string reason = "the old boot task ran")
    {
        UseLogNextTo(settingsPath);
        try
        {
            SendLighting(settingsPath, reason, () => false);
            return 0;
        }
        catch (Exception ex)
        {
            Log.Write("Keyboard at boot failed", ex);
            return 1;
        }
    }

    protected override void OnStart(string[] args)
    {
        // Back to the Service Control Manager at once: waiting for the firmware here would hold up the boot.
        _worker = new Thread(Work) { IsBackground = true, Name = "Keyboard lighting" };
        _worker.Start();
    }

    protected override bool OnPowerEvent(PowerBroadcastStatus status)
    {
        if (status is PowerBroadcastStatus.ResumeAutomatic or PowerBroadcastStatus.ResumeSuspend)
        {
            _reason = "Windows woke up";
            _wake.Set();
        }
        return true;
    }

    protected override void OnStop() => Finish();

    protected override void OnShutdown() => Finish();

    private void Finish()
    {
        _stopping = true;
        _wake.Set();
        _worker?.Join(TimeSpan.FromSeconds(5));
    }

    private void Work()
    {
        // How long .NET and the exe took to start: at boot, the part a faster exe can save. "sending … after" adds the
        // settings and the wait for the firmware.
        using (var process = Process.GetCurrentProcess())
            Log.Write($"Keyboard service: started, {(DateTime.Now - process.StartTime).TotalSeconds:0.0} s after its process ({Path.GetFileName(Environment.ProcessPath)})");
        while (!_stopping)
        {
            try
            {
                SendLighting(_settingsPath, _reason, () => _stopping);
            }
            catch (Exception ex)
            {
                Log.Write("Keyboard service: sending the lighting failed", ex);
            }
            ReleaseMemory();
            _wake.WaitOne();
        }
    }

    /// <param name="stop">Ends the wait for the firmware and the resends early.</param>
    private static void SendLighting(string settingsPath, string reason, Func<bool> stop)
    {
        var started = Stopwatch.StartNew();
        if (string.IsNullOrWhiteSpace(settingsPath) || !File.Exists(settingsPath))
            return;
        var keyboard = new SettingsStore(settingsPath).Settings.Keyboard;
        if (!keyboard.ApplyOnStartup)
            return;
        var wanted = Wanted(keyboard);

        using var transport = WaitForFirmware(stop);
        if (transport is null)
        {
            if (!stop())
                Log.Write("Keyboard service: the Acer firmware didn't answer");
            return;
        }

        var controller = new KeyboardController(new AcerDevice(transport));
        var preset = keyboard.ActivePreset;
        Log.Write($"Keyboard service: {reason}; sending {(preset >= 1 && preset <= keyboard.Presets.Count ? $"preset {preset}" : "backlight off")} " +
            $"after {started.Elapsed.TotalSeconds:0.0} s");
        controller.Apply(wanted);

        var sent = Stopwatch.StartNew();
        foreach (var at in Resends)
        {
            while (sent.Elapsed < at)
            {
                if (stop())
                    return;
                Thread.Sleep(250);
            }
            Log.Write($"Keyboard service: sending it again, {at.TotalSeconds:0} s after the first");
            controller.Apply(wanted);
        }
    }

    /// <summary>The active preset, or the last one at brightness 0 for "Off", as the app sends it.</summary>
    private static KeyboardLighting Wanted(KeyboardSettings keyboard)
    {
        var presets = keyboard.Presets;
        var preset = keyboard.ActivePreset;
        if (preset >= 1 && preset <= presets.Count)
            return presets[preset - 1];
        var off = presets.Count > 0 ? presets[Math.Clamp(preset, 1, presets.Count) - 1].Clone() : new KeyboardLighting();
        off.Brightness = 0;
        return off;
    }

    /// <summary>
    /// A connection to the firmware once it answers with a keyboard backlight record; null after <see cref="FirmwareWait"/>.
    /// Only that one call, not the app's full probe, so the lighting goes out as early as possible.
    /// </summary>
    private static WmiTransport? WaitForFirmware(Func<bool> stop)
    {
        var deadline = DateTime.UtcNow + FirmwareWait;
        while (!stop())
        {
            // A fresh connection each try: one that found nothing remembers that.
            var transport = new WmiTransport();
            try
            {
                var device = new AcerDevice(transport);
                if (device.IsPresent && device.GetKeyboardBacklight() is not null)
                    return transport;
            }
            catch (AcerWmiException)
            {
            }
            transport.Dispose();
            if (DateTime.UtcNow >= deadline)
                return null;
            Thread.Sleep(500);
        }
        return null;
    }

    /// <summary>The service waits for the next resume holding nothing: the heap is compacted and its pages handed back.</summary>
    private static void ReleaseMemory()
    {
        System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        TrimWorkingSet();
    }

    /// <summary>
    /// Hands the process's resident pages back to Windows (Task Manager's "Memory"); those still in use come back as
    /// they're touched.
    /// </summary>
    public static void TrimWorkingSet()
    {
        using var self = Process.GetCurrentProcess();
        SetProcessWorkingSetSize(self.Handle, -1, -1);
    }

    /// <summary>It runs as SYSTEM but logs next to the user's settings, with the app.</summary>
    private static void UseLogNextTo(string settingsPath)
    {
        if (!string.IsNullOrWhiteSpace(settingsPath))
            Log.UseDirectory(Path.GetDirectoryName(Path.GetFullPath(settingsPath))!);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessWorkingSetSize(IntPtr process, nint minimum, nint maximum);
}

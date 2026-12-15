// The engine follows OpenSense's (https://github.com/archivesteak/opensense), GPL-3.0-or-later.
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Management;
using System.Reflection;
using System.Runtime.InteropServices;
using AcerToolkit.Lib.Automation;
using AcerToolkit.Lib.Features;
using AcerToolkit.Lib.Hardware;
using AcerToolkit.Lib.Hardware.Boot;
using AcerToolkit.Lib.Ipc;
using AcerToolkit.Lib.Monitoring;
using AcerToolkit.Lib.Platform;
using AcerToolkit.Lib.Power;
using AcerToolkit.Lib.Settings;

namespace AcerToolkit.Lib;

/// <summary>
/// The heart of Acer Toolkit, as OpenSense's engine: owns the firmware connection, the sensors, the fans and the keyboard,
/// reacts to the firmware's keys, power changes and automation rules, and applies the machine settings. It runs in the
/// service (LocalSystem, from boot) and serves the app over the pipe; a portable copy hosts it in the app.
/// Every firmware call runs on one thread, the control loop, which also ticks once a second: sensors, power source, fans
/// and GPU clocks.
/// </summary>
public sealed class ToolkitEngine : IToolkitService, IDisposable
{
    /// <summary>The control loop's tick (OpenSense's FanControlService.Interval).</summary>
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

    /// <summary>How long to wait for the firmware when the service starts with Windows: WMI may only just have started.</summary>
    private static readonly TimeSpan FirmwareWait = TimeSpan.FromSeconds(60);

    /// <summary>
    /// After waking, the keyboard is sent again this long after Windows says so, whatever it reports: OpenSense's
    /// KeyboardService and LightingService wait as long, because Acer's agent restores its own lighting on waking.
    /// </summary>
    private static readonly TimeSpan KeyboardResumeDelay = TimeSpan.FromSeconds(6);

    /// <summary>WMI calls that fail in a row before the engine connects to WMI again.</summary>
    internal const int ReconnectAfterFailures = 3;

    /// <summary>The least time between two reconnects, so a firmware that stays broken isn't hammered.</summary>
    internal static readonly TimeSpan ReconnectInterval = TimeSpan.FromSeconds(30);

    /// <summary>Settings are written this long after the last change (OpenSense's SaveDelay).</summary>
    private static readonly TimeSpan SaveDelay = TimeSpan.FromMilliseconds(400);

    private static readonly string EngineVersion =
        typeof(ToolkitEngine).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";

    private readonly SettingsStore<MachineSettings> _store;
    private readonly WmiFirmwareEvents _events = new();
    private readonly ProcessWatcher _processes = new();
    private readonly ConcurrentQueue<Action> _work = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly List<DateTime> _reapplyAt = [];
    private readonly Timer _saveTimer;
    private readonly object _powerSourceGate = new();
    private Thread? _loop;
    private volatile bool _stopping;
    /// <summary>Set first when the engine stops: the loop stops ticking (no sensor reads, no fan changes) but still runs queued work.</summary>
    private volatile bool _shuttingDown;
    private int _disposed;
    /// <summary>A settings change not yet written; the save timer and <see cref="Dispose"/> write it.</summary>
    private volatile bool _unsaved;
    private WmiTransport? _transport;
    private AcerDevice? _device;
    private SensorService? _sensors;
    private FanController? _fans;
    private KeyboardController? _keyboard;
    private Telemetry? _latest;
    private DateTime _lastSample = DateTime.MinValue;
    private DateTime _lastReconnect = DateTime.MinValue;
    private bool? _lastOnAc;
    private int _powerModeCheck;
    private volatile ClockOffsets? _appliedClocks;
    /// <summary>The offsets the driver last refused; not sent again until the wanted offsets or the settings change.</summary>
    private ClockOffsets? _refusedClocks;

    public ToolkitEngine(SettingsStore<MachineSettings> store)
    {
        _store = store;
        _saveTimer = new Timer(_ => SaveSettings());
    }

    public EngineState State { get; private set; } = EngineState.Starting;
    public string? Error { get; private set; }
    public MachineInfo? Machine { get; private set; }
    public DeviceCapabilities Capabilities { get; private set; } = DeviceCapabilities.None;

    /// <summary>The power mode last set or read.</summary>
    public OperatingMode? PowerMode { get; private set; }

    private MachineSettings Settings => _store.Settings;
    private bool Ready => State == EngineState.Ready;
    private AcerDevice Device => _device ?? throw new InvalidOperationException("The engine hasn't started");

    public event EventHandler<Telemetry>? TelemetryUpdated;
    public event EventHandler<AppNotification>? NoticeRaised;
    public event EventHandler<MachineSettings>? SettingsChanged;
    public event EventHandler<EngineSnapshot>? StateChanged;
    public event EventHandler<SessionAction>? SessionActionRequested;

    // --- start ------------------------------------------------------------------------------

    /// <summary>
    /// OpenSense's Engine.Start: the firmware is found and probed, its state read (and adopted on the very first start),
    /// then the control loop, the keyboard, the firmware's events and the rules start. Blocks; the host calls it off its
    /// own start-up path and serves the pipe meanwhile.
    /// </summary>
    public void Start()
    {
        _loop = new Thread(Loop) { IsBackground = true, Name = "AcerToolkit control loop", Priority = ThreadPriority.AboveNormal };
        _loop.Start();
        var started = Stopwatch.StartNew();
        try
        {
            Machine = MachineInfo.Read();
            Log.Write($"Machine: {Machine.Manufacturer} {Machine.Model}, BIOS {Machine.BiosVersion}, {Machine.Cpu}, {Machine.Gpu}");
            _transport = WaitForFirmware();
            _device = new AcerDevice(_transport);
            Capabilities = DeviceCapabilities.Probe(_device);
            Log.Write("Capabilities:\n" + Capabilities.Diagnostics);
            _sensors = new SensorService(Capabilities.FirmwarePresent ? _device : null, Capabilities,
                () => Settings.UsePawnIO, () => Settings.UseNvidiaSensors);
            _fans = new FanController(_device, () => Settings.Fans);
            _fans.FailsafeTripped += () => Notify(NotificationKind.Warning, "Fans back on Auto", "No CPU temperature to steer them by");
            _keyboard = new KeyboardController(_device);

            if (!Capabilities.FirmwarePresent)
            {
                Error = Capabilities.AccessDenied ? "The Acer firmware only answers administrators." : "This PC has no Acer gaming firmware (AcerGamingFunction).";
                State = Capabilities.AccessDenied ? EngineState.Failed : EngineState.Unsupported;
                Log.Write($"Engine: {State}. {Error}");
                RaiseStateChanged();
                return;
            }

            Invoke(StartControl).Wait();
            Log.Write(_events.Start() ? "Listening to firmware events" : "Firmware events unavailable");
            _events.Raised += OnFirmwareEvent;
            _processes.Changed += OnProcessChanged;
            AutomationChanged();
            State = EngineState.Ready;
            Log.Write($"Engine: ready after {started.Elapsed.TotalSeconds:0.0} s");
            RaiseStateChanged();
            Wake();

            Forget(Task.Run(async () =>
            {
                await RunAutomationAsync(AutomationTrigger.Startup);
                // Until now the adapter checks wait (_lastOnAc is null), so the rules for the power source run once, here.
                bool? onAc;
                lock (_powerSourceGate)
                    _lastOnAc = onAc = PowerSource.IsOnAc();
                if (onAc is not null)
                    await RunAutomationAsync(onAc.Value ? AutomationTrigger.AcConnected : AutomationTrigger.AcDisconnected);
            }), "running the start-up rules");
        }
        catch (Exception ex)
        {
            State = EngineState.Failed;
            Error = ex.Message;
            Log.Write("Engine: start failed", ex);
            RaiseStateChanged();
        }
    }

    /// <summary>
    /// A connection to the firmware once it answers. Only while Windows is starting (the service starts with it, maybe
    /// before WMI is ready) is it waited for, up to <see cref="FirmwareWait"/>; OpenSense checks once.
    /// </summary>
    private WmiTransport WaitForFirmware()
    {
        var deadline = Environment.TickCount64 < (long)TimeSpan.FromMinutes(3).TotalMilliseconds
            ? DateTime.UtcNow + FirmwareWait
            : DateTime.UtcNow;
        var waited = Stopwatch.StartNew();
        while (true)
        {
            // A fresh connection each try: one that found nothing remembers that.
            var transport = new WmiTransport();
            Exception? failure = null;
            try
            {
                var device = new AcerDevice(transport);
                if (device.IsPresent && (device.GetKeyboardBacklight() is not null || device.GetOperatingMode() is not null))
                {
                    if (waited.Elapsed > TimeSpan.FromSeconds(1))
                        Log.Write($"Engine: the firmware answered after {waited.Elapsed.TotalSeconds:0.0} s");
                    return transport;
                }
            }
            // The transport wraps WMI's errors; the others are caught too, in case one slips past it while WMI starts.
            catch (Exception ex) when (ex is AcerWmiException or ManagementException or COMException or UnauthorizedAccessException)
            {
                failure = ex;
            }
            if (_stopping || DateTime.UtcNow >= deadline)
            {
                if (failure is not null)
                    Log.Write($"Engine: the firmware didn't answer after {waited.Elapsed.TotalSeconds:0.0} s", failure);
                return transport;
            }
            transport.Dispose();
            Thread.Sleep(500);
        }
    }

    /// <summary>On the control loop, once: read the firmware's state, adopt it on a first start, and send the settings.</summary>
    private void StartControl()
    {
        PowerMode = Capabilities.OperatingModes.Count > 0 ? Device.GetOperatingMode() : null;
        if (_store.IsFirstRun)
        {
            // OpenSense's AdoptFirmwareState: nothing was chosen yet, so what the laptop does now is what was chosen.
            Settings.PowerMode = PowerMode;
            Settings.SettingsVersion = MachineSettings.CurrentVersion;
            if (Capabilities.RgbKeyboard && _keyboard!.Read() is { } current)
            {
                Settings.Keyboard.Presets[0] = current;
                Settings.Keyboard.ActivePreset = 1;
            }
            _store.Save();
            Log.Write("Engine: first start; the firmware's power mode and lighting are kept as the settings");
        }
        else
        {
            if (Settings.PowerMode is { } wanted && Capabilities.OperatingModes.Contains(wanted) && wanted != PowerMode)
                ApplyPowerMode(wanted, notify: false);
            SendKeyboard("the service started");
        }
        _fans!.Reapply();
    }

    // --- the control loop (OpenSense's FanControlService) -----------------------------------

    private void Loop()
    {
        while (!_stopping)
        {
            while (_work.TryDequeue(out var work))
                work();
            var now = DateTime.Now;
            if (!_shuttingDown && State != EngineState.Starting && now - _lastSample >= Interval * 0.8)
            {
                _lastSample = now;
                try
                {
                    Tick(now);
                }
                catch (Exception ex)
                {
                    Log.Write("Control loop: a tick failed", ex);
                }
            }
            _wake.WaitOne(Interval);
        }
    }

    private void Tick(DateTime now)
    {
        if (ShouldReconnect(Ready, _shuttingDown, _transport!.ConsecutiveFailures, now, _lastReconnect))
        {
            _lastReconnect = now;
            Reconnect();
        }
        if (Ready && TakeReapply(now))
            ReapplyAll();

        var snapshot = _sensors!.Sample();
        if (Ready)
        {
            // First, so a failing fan or GPU call can't stop the adapter check (issue #1).
            CheckPowerSource();
            if (Capabilities.FanControl)
                _fans!.Tick(snapshot, PowerMode, now);
            SyncGpuClocks(snapshot);
        }

        _latest = new Telemetry
        {
            Sensors = snapshot,
            PowerMode = PowerMode,
            AntiThrottle = _fans!.AntiThrottleActive,
            CpuBoost = _fans.CurrentBoost(FanId.Cpu),
            GpuBoost = _fans.CurrentBoost(FanId.Gpu),
            QuietLock = _fans.QuietLock,
            Failsafe = _fans.Failsafe,
            OnAc = _lastOnAc,
            AppliedGpuClocks = _appliedClocks,
            GpuClocksUnsupported = _sensors.GpuClocksUnsupported,
        };
        TelemetryUpdated?.Invoke(this, _latest);
    }

    private bool TakeReapply(DateTime now)
    {
        lock (_reapplyAt)
            return _reapplyAt.RemoveAll(at => at <= now) > 0;
    }

    /// <summary>Sends the full state again after each delay (after waking, when Acer's agent may overwrite it).</summary>
    private void ReapplyAfter(params TimeSpan[] delays)
    {
        var now = DateTime.Now;
        lock (_reapplyAt)
            _reapplyAt.AddRange(delays.Select(d => now + d));
        Wake();
    }

    /// <summary>The power mode and the fans, sent again whatever the firmware says.</summary>
    private void ReapplyAll()
    {
        if (Capabilities.OperatingModes.Count > 0 && Settings.PowerMode is { } wanted && Capabilities.OperatingModes.Contains(wanted))
        {
            var actual = Device.GetOperatingMode();
            if (actual != wanted)
            {
                Log.Write($"Power mode: {actual?.ToString() ?? "unknown"} after waking or a plug-in; setting {wanted} again");
                ApplyPowerMode(wanted, notify: false);
            }
        }
        _fans!.Reapply();
    }

    /// <summary>
    /// On the control loop, when WMI calls keep failing (WMI restarted, a cached instance went stale): the transport drops
    /// its instances and its connection, and the power mode, fans and keyboard are sent again, since what the firmware got
    /// meanwhile is unknown.
    /// </summary>
    private void Reconnect()
    {
        Log.Write($"Engine: {_transport!.ConsecutiveFailures} firmware calls failed in a row; connecting to WMI again");
        _transport.Reset();
        try
        {
            if (!Device.IsPresent) // a WMI query whatever this laptop has, so the count below says something
                Log.Write("Engine: the firmware's WMI class is missing after connecting again");
            // Each step checks again: the engine may start stopping meanwhile (see ShouldReconnect).
            if (!_shuttingDown)
                ReapplyAll();
            if (!_shuttingDown)
                SendKeyboard("the firmware connection was made again");
        }
        catch (AcerWmiException ex)
        {
            Log.Write("Engine: sending the settings again failed", ex);
        }
        Log.Write(_transport.ConsecutiveFailures == 0
            ? "Engine: the firmware answers again"
            : $"Engine: the firmware still fails; trying again in {ReconnectInterval.TotalSeconds:0} s if it goes on");
    }

    /// <summary>
    /// Whether the control loop connects to WMI again now: the engine is ready, <see cref="ReconnectAfterFailures"/> calls
    /// failed in a row, and the last attempt was <see cref="ReconnectInterval"/> ago. Never once the engine has started
    /// stopping: at power-off WMI goes away and calls fail, and sending the settings again then would only hold up
    /// handing the fans back, which <see cref="Dispose"/> queues behind the tick running now.
    /// </summary>
    internal static bool ShouldReconnect(bool ready, bool shuttingDown, int failures, DateTime now, DateTime lastReconnect) =>
        ready && !shuttingDown && failures >= ReconnectAfterFailures && now - lastReconnect >= ReconnectInterval;

    private void Wake() => _wake.Set();

    /// <summary>Runs <paramref name="work"/> on the control loop (at once when already on it).</summary>
    private Task<T> Invoke<T>(Func<T> work)
    {
        if (Thread.CurrentThread == _loop || _loop is null)
        {
            try
            {
                return Task.FromResult(work());
            }
            catch (Exception ex)
            {
                return Task.FromException<T>(ex);
            }
        }
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _work.Enqueue(() =>
        {
            try
            {
                done.SetResult(work());
            }
            catch (Exception ex)
            {
                done.SetException(ex);
            }
        });
        Wake();
        return done.Task;
    }

    private Task Invoke(Action work) => Invoke(() =>
    {
        work();
        return true;
    });

    /// <summary>A firmware read on the control loop: null (default) when the engine isn't ready or the firmware fails.</summary>
    private async Task<T?> Read<T>(Func<AcerDevice, T?> read)
    {
        if (!Ready)
            return default;
        try
        {
            return await Invoke(() => read(Device)).ConfigureAwait(false);
        }
        catch (AcerWmiException ex)
        {
            Log.Write("Firmware read failed", ex);
            return default;
        }
    }

    /// <summary>A firmware change on the control loop: nothing when the engine isn't ready; a failure is logged.</summary>
    private async Task Run(Action work)
    {
        if (!Ready)
            return;
        try
        {
            await Invoke(work).ConfigureAwait(false);
        }
        catch (AcerWmiException ex)
        {
            Log.Write("Firmware call failed", ex);
        }
    }

    private async Task<bool> Change(Func<AcerDevice, bool> change)
    {
        if (!Ready)
            return false;
        try
        {
            return await Invoke(() => change(Device)).ConfigureAwait(false);
        }
        catch (AcerWmiException ex)
        {
            Log.Write("Firmware call failed", ex);
            return false;
        }
    }

    /// <summary>
    /// Lets <paramref name="task"/> run on its own. Nothing awaits it, so a failure would go unseen: it is logged as
    /// "Engine: <paramref name="what"/> failed".
    /// </summary>
    private static void Forget(Task task, string what) =>
        task.ContinueWith(
            t => Log.Write($"Engine: {what} failed", t.Exception!.InnerExceptions.Count == 1 ? t.Exception.InnerException! : t.Exception),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    private void Notify(NotificationKind kind, string title, string? message = null) =>
        NoticeRaised?.Invoke(this, new AppNotification(kind, title, message));

    // --- snapshot and settings ---------------------------------------------------------------

    private EngineSnapshot Snapshot(bool history) => new()
    {
        EngineVersion = EngineVersion,
        State = State,
        Error = Error,
        Machine = Machine,
        Capabilities = Capabilities,
        PowerMode = PowerMode,
        Settings = Settings.Clone(),
        Latest = _latest,
        History = history && _sensors is not null ? _sensors.History : [],
        PawnIOInstalled = PawnIOModule.IsInstalled,
    };

    private void RaiseStateChanged() => StateChanged?.Invoke(this, Snapshot(history: false));

    /// <summary>A setting changed: saved shortly, and every client hears of it.</summary>
    private void SettingsUpdated()
    {
        _unsaved = true;
        _saveTimer.Change(SaveDelay, Timeout.InfiniteTimeSpan);
        SettingsChanged?.Invoke(this, Settings.Clone());
    }

    private void UpdateSettings(Action<MachineSettings> change)
    {
        change(Settings);
        SettingsUpdated();
    }

    public Task<EngineSnapshot> GetSnapshotAsync() => Task.FromResult(Snapshot(history: true));

    public Task SetSettingsAsync(MachineSettings settings) => Invoke(() =>
    {
        ArgumentNullException.ThrowIfNull(settings);
        var old = Settings;
        Accept(settings, old);
        _store.Replace(settings);
        SettingsReplaced(old);
        SettingsUpdated();
    });

    /// <summary>
    /// Settings from an app, made safe to run: values in range (see <see cref="MachineSettings.Normalize"/>), and what only
    /// the engine knows kept as it is: the driver's clock limits, which bound the offsets sent to the GPU, and the
    /// bookkeeping.
    /// </summary>
    private static void Accept(MachineSettings settings, MachineSettings old)
    {
        settings.Normalize();
        settings.GpuOverclock.Limits = old.GpuOverclock.Limits;
        settings.SettingsVersion = MachineSettings.CurrentVersion;
        settings.Imported = old.Imported;
    }

    /// <summary>What a new set of settings changes: the fans, the rules' watcher, the GPU clocks.</summary>
    private void SettingsReplaced(MachineSettings old)
    {
        static string Json<T>(T value) => System.Text.Json.JsonSerializer.Serialize(value, SettingsJson.Options);
        var settings = Settings;
        if (Json(old.Fans) != Json(settings.Fans))
        {
            _fans?.Reapply();
            Wake();
        }
        if (old.AutomationEnabled != settings.AutomationEnabled || Json(old.Automation) != Json(settings.Automation))
            AutomationChanged();
        if (Json(old.GpuOverclock) != Json(settings.GpuOverclock))
            _refusedClocks = null;
    }

    public Task<bool> ImportSettingsAsync(MachineSettings settings) => Invoke(() =>
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (Settings.Imported)
            return false;
        MachineSettings.Migrate(settings);
        var old = Settings;
        Accept(settings, old);
        settings.Imported = true;
        _store.Replace(settings);
        Log.Write("Engine: the settings 1.0 kept in the user's folder were brought over");
        SettingsReplaced(old);
        if (Ready)
        {
            if (settings.PowerMode is { } mode && Capabilities.OperatingModes.Contains(mode) && mode != PowerMode)
                ApplyPowerMode(mode, notify: false);
            SendKeyboard("the settings were brought over");
            _fans!.Reapply();
        }
        SettingsUpdated();
        RaiseStateChanged();
        return true;
    });

    public Task ResetSettingsAsync() => Invoke(() =>
    {
        var old = Settings;
        _store.Replace(new MachineSettings { SettingsVersion = MachineSettings.CurrentVersion, Imported = true });
        SettingsReplaced(old);
        _fans?.Reapply();
        SettingsUpdated();
    });

    // --- power mode -------------------------------------------------------------------------

    public static string Name(OperatingMode mode) => mode switch
    {
        OperatingMode.Quiet => "Quiet",
        OperatingMode.Balanced => "Balanced",
        OperatingMode.Performance => "Performance",
        OperatingMode.Turbo => "Turbo",
        _ => mode.ToString(),
    };

    public async Task<OperatingMode?> ReadPowerModeAsync()
    {
        if (Capabilities.OperatingModes.Count == 0)
            return PowerMode;
        var mode = await Read(d => d.GetOperatingMode()).ConfigureAwait(false);
        return mode ?? PowerMode;
    }

    public async Task SetPowerModeAsync(OperatingMode mode)
    {
        if (!Capabilities.OperatingModes.Contains(mode))
        {
            Log.Write($"Power mode {mode} isn't one this laptop has; ignored");
            return;
        }
        await Run(() =>
        {
            ApplyPowerMode(mode, notify: true);
            UpdateSettings(s => s.PowerMode = mode);
        }).ConfigureAwait(false);
        RaiseStateChanged();
    }

    private void ApplyPowerMode(OperatingMode mode, bool notify)
    {
        if (!Device.SetOperatingMode(mode))
        {
            Log.Write($"Power mode {mode} refused by the firmware");
            if (notify)
                Notify(NotificationKind.Warning, "Power mode", $"The firmware refused {Name(mode)}");
            return;
        }
        PowerMode = mode;
        Log.Write($"Power mode: {mode}");
        // The firmware puts the fans back to Auto when the mode changes, and on a plug-in it may switch the mode itself a
        // moment later (issue #2): the fans go out again at the next tick, and both are checked shortly.
        _fans?.Reapply();
        Wake();
        Forget(CheckPowerModeLaterAsync(mode, Interlocked.Increment(ref _powerModeCheck)), "checking the power mode again");

        if (Settings.SyncWindowsPowerMode)
        {
            PowerPlans.SetWindowsPowerMode(mode switch
            {
                OperatingMode.Quiet => WindowsPowerMode.BestPowerEfficiency,
                OperatingMode.Balanced => WindowsPowerMode.Balanced,
                _ => WindowsPowerMode.BestPerformance,
            });
        }
        if (Settings.PowerPlanForMode.TryGetValue(mode, out var plan) && plan != Guid.Empty)
            PowerPlans.Activate(plan);

        if (notify)
            Notify(NotificationKind.PowerMode, Name(mode), "Power mode");
    }

    /// <summary>Two seconds after a mode change (unless another came since): the mode is still the one set, and the fans too.</summary>
    private async Task CheckPowerModeLaterAsync(OperatingMode mode, int check)
    {
        await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        if (check != Volatile.Read(ref _powerModeCheck))
            return;
        var changed = false;
        await Run(() =>
        {
            if (check != Volatile.Read(ref _powerModeCheck))
                return;
            if (Device.GetOperatingMode() is { } actual && actual != mode)
            {
                Log.Write($"Power mode: the firmware switched to {actual} after {mode}; setting {mode} again");
                if (!Device.SetOperatingMode(mode))
                {
                    Log.Write($"Power mode {mode} refused by the firmware");
                    PowerMode = actual;
                }
                changed = true;
            }
            _fans?.Reapply();
        }).ConfigureAwait(false);
        if (changed)
            RaiseStateChanged();
    }

    /// <summary>The Mode key: the next mode of the cycle.</summary>
    public Task CyclePowerModeAsync()
    {
        var cycle = Settings.ModeKeyCycle.Where(Capabilities.OperatingModes.Contains).ToList();
        if (cycle.Count == 0)
            cycle = [.. Capabilities.OperatingModes];
        if (cycle.Count == 0)
            return Task.CompletedTask;
        var index = PowerMode is { } current ? cycle.IndexOf(current) : -1;
        return SetPowerModeAsync(cycle[(index + 1) % cycle.Count]);
    }

    // --- fans -------------------------------------------------------------------------------

    public async Task SetFanModeAsync(FanMode mode, bool notify)
    {
        if (!Enum.IsDefined(mode))
            return;
        await Invoke(() =>
        {
            UpdateSettings(s => s.Fans.Mode = mode);
            _fans?.Reapply();
            Wake();
        }).ConfigureAwait(false);
        if (notify)
            Notify(NotificationKind.Fans, $"Fans: {mode}");
        RaiseStateChanged();
    }

    public Task<bool?> GetCoolBoostAsync() => Read(d => d.GetCoolBoost());

    public Task SetCoolBoostAsync(bool on) => Run(() =>
    {
        if (Device.SetCoolBoost(on))
            Log.Write($"CoolBoost: {on}");
    });

    // --- keyboard ---------------------------------------------------------------------------

    public async Task ApplyKeyboardPresetAsync(int preset, bool notify)
    {
        await Run(() => ApplyKeyboardPreset(preset)).ConfigureAwait(false);
        if (notify)
            Notify(NotificationKind.Keyboard, Settings.Keyboard.ActivePreset == 0 ? "Keyboard backlight off" : $"Keyboard preset {Settings.Keyboard.ActivePreset}");
    }

    private void ApplyKeyboardPreset(int preset)
    {
        var presets = Settings.Keyboard.Presets;
        if (preset <= 0 || preset > presets.Count)
            preset = 0;
        _keyboard!.Apply(Wanted(Settings.Keyboard, preset));
        UpdateSettings(s => s.Keyboard.ActivePreset = preset);
    }

    /// <summary>The preset, or the active one at brightness 0 for "Off" (0).</summary>
    private static KeyboardLighting Wanted(KeyboardSettings keyboard, int preset)
    {
        var presets = keyboard.Presets;
        if (preset >= 1 && preset <= presets.Count)
            return presets[preset - 1];
        var off = presets.Count > 0 ? presets[Math.Clamp(keyboard.ActivePreset, 1, presets.Count) - 1].Clone() : new KeyboardLighting();
        off.Brightness = 0;
        return off;
    }

    /// <summary>
    /// What OpenSense's engine does for the keyboard when it starts, and after waking: the keyboard settings it keeps
    /// (backlight auto-off, Windows key) are sent again as they are, the lighting is read, and the preset is sent once.
    /// </summary>
    private void SendKeyboard(string reason)
    {
        if (!Capabilities.RgbKeyboard || !Settings.Keyboard.ApplyOnStartup)
            return;
        try
        {
            var preset = Settings.Keyboard.ActivePreset;
            Log.Write($"Keyboard: {reason}; sending the keyboard settings and {(preset >= 1 && preset <= Settings.Keyboard.Presets.Count ? $"preset {preset}" : "backlight off")}");
            if (Capabilities.BacklightAutoOff && Device.GetBacklightTimeout() is { } timeout
                && !Device.SetBacklightTimeout(timeout.Brightness, timeout.TimeoutSeconds > 0 ? KeyboardProtocol.AutoOffSeconds : 0))
                Log.Write("Keyboard: the backlight auto-off was refused");
            if (Capabilities.WindowsKeyLock && Device.GetGamingProfile() is { } profile && KeyboardProtocol.WindowsKeyValue(profile) is { } windowsKey
                && !Device.SetWindowsKeyEnabled(windowsKey))
                Log.Write("Keyboard: the Windows key setting was refused");
            _keyboard!.Read();
            _keyboard.Apply(Wanted(Settings.Keyboard, preset));
        }
        catch (AcerWmiException ex)
        {
            Log.Write("Keyboard: sending the settings failed", ex);
        }
    }

    public Task<bool> PreviewLightingAsync(KeyboardLighting lighting)
    {
        ArgumentNullException.ThrowIfNull(lighting);
        lighting.Normalize();
        return Change(_ => _keyboard!.Apply(lighting));
    }

    public Task<KeyboardLighting?> ReadLightingAsync() => Read(_ => _keyboard!.Read());

    public async Task<KeyboardProfile> GetProfileAsync() =>
        await Read(d => d.GetGamingProfile() is { } p
            ? new KeyboardProfile(KeyboardProtocol.WindowsKeyValue(p), KeyboardProtocol.LcdOverdriveSupported(p) ? KeyboardProtocol.LcdOverdriveValue(p) : null)
            : null).ConfigureAwait(false) ?? new KeyboardProfile(null, null);

    public async Task SetWindowsKeyEnabledAsync(bool enabled)
    {
        if (await Change(d => d.SetWindowsKeyEnabled(enabled)).ConfigureAwait(false))
            Notify(NotificationKind.Keyboard, enabled ? "Windows key unlocked" : "Windows key locked");
    }

    public async Task SetLcdOverdriveAsync(bool on)
    {
        if (await Change(d => d.SetLcdOverdrive(on)).ConfigureAwait(false))
            Notify(NotificationKind.Display, on ? "Overdrive on" : "Overdrive off");
    }

    public Task<bool?> GetBacklightAutoOffAsync() => Read(d => d.GetBacklightTimeout() is { } t ? t.TimeoutSeconds > 0 : (bool?)null);

    public Task SetBacklightAutoOffAsync(bool on) => Run(() =>
    {
        var brightness = Device.GetBacklightTimeout()?.Brightness ?? 100;
        Device.SetBacklightTimeout(brightness, on ? KeyboardProtocol.AutoOffSeconds : 0);
    });

    // --- battery ----------------------------------------------------------------------------

    public Task<BatteryHealthStatus?> GetBatteryHealthAsync() => Read(d => d.GetBatteryHealth());

    public async Task<bool> SetChargeLimitAsync(bool on)
    {
        var ok = await Change(d => d.SetBatteryFunction(BatteryFunction.HealthMode, on)).ConfigureAwait(false);
        if (ok)
            Notify(NotificationKind.Battery, on ? "Charge limit on" : "Charge limit off", on ? "Charging stops at 80%" : "Charging to 100%");
        return ok;
    }

    public Task<bool> SetCalibrationAsync(bool on) => Change(d => d.SetBatteryFunction(BatteryFunction.Calibration, on));

    public Task<UsbChargingState?> GetUsbChargingAsync() => Read(d => d.GetUsbCharging());

    public Task<bool> SetUsbChargingAsync(bool on, int floor) => Change(d => d.SetUsbCharging(on, floor));

    // --- system -----------------------------------------------------------------------------

    public Task<bool?> GetBootAnimationAsync() => Read(d => d.GetBootAnimation());

    public Task<bool> SetBootAnimationAsync(bool on) => Change(d => d.SetBootAnimation(on));

    public Task<GpuMode?> GetGpuModeAsync() => Read(d => d.GetGpuMode());

    public Task<bool> SetGpuModeAsync(GpuMode mode) =>
        Enum.IsDefined(mode) && Capabilities.GpuSwitch ? Change(d => d.SetGpuMode(mode)) : Task.FromResult(false);

    // --- GPU overclock (OpenSense's clock offsets for each mode) -------------------------------

    /// <summary>The offsets for the power mode in force, or none while the overclock is off.</summary>
    private ClockOffsets WantedGpuClocks =>
        Settings.GpuOverclock.Enabled && Settings.GpuOverclock.Modes.TryGetValue(PowerMode ?? OperatingMode.Balanced, out var o) && o is not null
            ? o
            : ClockOffsets.None;

    /// <summary>
    /// Every tick: once the GPU is awake, the offsets for the mode in force go into the driver. With the overclock off,
    /// nothing is touched unless Acer Toolkit set offsets before, which are then put back to 0.
    /// </summary>
    private void SyncGpuClocks(SensorSnapshot snapshot)
    {
        if (snapshot.GpuPoweredOn == false)
            return;
        var wanted = WantedGpuClocks;
        var applied = _appliedClocks;
        if (!Settings.GpuOverclock.Enabled && applied is null or { IsNone: true })
            return;
        if (Settings.GpuOverclock.Limits is { } limits)
            wanted = limits.Clamp(wanted); // before comparing: _appliedClocks holds clamped values
        if (applied == wanted || wanted == _refusedClocks)
            return;
        var ok = _sensors!.SetGpuClocks(wanted);
        if (ok is null)
            return; // asleep, or no offsets in this driver
        if (ok == true)
        {
            _appliedClocks = wanted;
            _refusedClocks = null;
            Log.Write($"GPU clock offsets: core {wanted.CoreMhz:+0;-0;0} MHz, memory {wanted.MemoryMhz:+0;-0;0} MHz");
        }
        else
        {
            _refusedClocks = wanted;
            Log.Write("GPU clock offsets refused by the driver");
            Notify(NotificationKind.Warning, "GPU overclock", "The NVIDIA driver refused the clock offsets.");
        }
    }

    /// <summary>Reads the driver's offsets and limits, waking the GPU if needed, and remembers the limits.</summary>
    public async Task<GpuClockReading?> ReadGpuClocksAsync()
    {
        if (_sensors is null)
            return null;
        var reading = await Task.Run(() => _sensors.ReadGpuClocks(wake: true)).ConfigureAwait(false);
        if (reading is not null)
            await Invoke(() => UpdateSettings(s => s.GpuOverclock.Limits = reading.Limits)).ConfigureAwait(false);
        return reading;
    }

    public Task<IReadOnlyList<GpuProcess>> GetGpuProcessesAsync() =>
        _sensors is null ? Task.FromResult<IReadOnlyList<GpuProcess>>([]) : Task.Run(_sensors.GpuProcesses);

    private void ResetGpuClocks()
    {
        if (_appliedClocks is { IsNone: false })
        {
            _sensors?.SetGpuClocks(ClockOffsets.None, wake: true);
            Log.Write("GPU clock offsets put back to 0");
        }
    }

    // --- boot logo (OpenSense's "Change logo") ------------------------------------------------

    private readonly SemaphoreSlim _bootLogoGate = new(1, 1);
    private IBootLogoStore? _bootLogo;
    private bool _bootLogoOpened;

    /// <summary>The firmware shows a picture from \EFI\OEM at power-on (SMBIOS record or BIOS setup switch).</summary>
    private bool BootLogoSupported => Capabilities.CustomBootLogoRecord || Capabilities.CustomBootLogoSwitch;

    /// <summary>The EFI system partition's \EFI\OEM folder, found on first use; null when there is none.</summary>
    private IBootLogoStore? BootLogoStore()
    {
        if (!_bootLogoOpened)
        {
            _bootLogoOpened = true;
            _bootLogo = BootLogoFolder.OpenSystemPartition(Log.Write);
        }
        return _bootLogo;
    }

    public async Task<BootLogoState> GetBootLogoAsync()
    {
        if (!BootLogoSupported)
            return BootLogoState.None;
        await _bootLogoGate.WaitAsync().ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                var screen = InternalScreen.ReadNativeResolution();
                if (BootLogoStore() is not { } store)
                    return new BootLogoState(false, null, null, screen);
                try
                {
                    return store.Read() is { } current
                        ? new BootLogoState(true, current.Format, current.Data, screen)
                        : new BootLogoState(false, null, null, screen);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Log.Write("Could not read the boot logo", ex);
                    return new BootLogoState(false, null, null, screen);
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            _bootLogoGate.Release();
        }
    }

    /// <summary>
    /// Puts <paramref name="image"/> (a GIF or baseline JPEG that passes <see cref="BootLogoRules"/>) in \EFI\OEM, and turns
    /// the BIOS setup's switch for it on, so the next power-on shows it.
    /// </summary>
    public async Task<BootLogoResult> SetBootLogoAsync(byte[] image)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (!BootLogoSupported || !Ready)
            return BootLogoResult.Unsupported;
        if (image.Length > BootLogoRules.MaxBytes)
            return BootLogoResult.FileTooLarge;
        BootLogoResult result;
        await _bootLogoGate.WaitAsync().ConfigureAwait(false);
        try
        {
            result = await Task.Run(() =>
            {
                if (BootLogoStore() is not { } store)
                    return BootLogoResult.Unsupported;
                var screen = InternalScreen.ReadNativeResolution();
                var problem = BootLogoRules.Check(image, screen, out var parsed);
                if (problem != BootLogoProblem.None)
                    return problem switch
                    {
                        BootLogoProblem.FileTooLarge => BootLogoResult.FileTooLarge,
                        BootLogoProblem.TooManyPixels => BootLogoResult.TooManyPixels,
                        BootLogoProblem.ColorDepth => BootLogoResult.ColorDepth,
                        BootLogoProblem.NotBaseline => BootLogoResult.NotBaseline,
                        _ => BootLogoResult.NotGifOrJpeg,
                    };
                return screen is null ? BootLogoResult.ScreenUnknown : store.Write(parsed!, image);
            }).ConfigureAwait(false);
        }
        finally
        {
            _bootLogoGate.Release();
        }
        Log.Write($"Boot logo of {image.Length} bytes: {result}");
        if (result == BootLogoResult.Done && Capabilities.CustomBootLogoSwitch)
        {
            // The BIOS setup's switch: on by default, but the picture stays hidden while it is off.
            var shown = await Change(d => d.GetCustomBootLogo() != false || d.SetCustomBootLogo(true)).ConfigureAwait(false);
            Log.Write($"The firmware shows the custom boot logo: {shown}");
        }
        return result;
    }

    /// <summary>Removes the custom picture, so Acer's logo shows again.</summary>
    public async Task<bool> RestoreBootLogoAsync()
    {
        if (!BootLogoSupported || !Ready)
            return false;
        await _bootLogoGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var ok = await Task.Run(() => BootLogoStore()?.Restore() ?? false).ConfigureAwait(false);
            Log.Write($"Boot logo restored to Acer's: {ok}");
            return ok;
        }
        finally
        {
            _bootLogoGate.Release();
        }
    }

    // --- Windows' power events (from the service's OnPowerEvent, or SystemEvents in a portable copy) ----

    /// <summary>The machine is about to sleep.</summary>
    public void NotifySuspend() => Log.Write("Going to sleep");

    /// <summary>
    /// The machine woke up (OpenSense's NotifyResume): Acer's agent may restore its own settings, so the power mode and
    /// fans are sent again 4 and 12 s later, the keyboard 6 s later, then the "Wake from sleep" rules run.
    /// </summary>
    public void NotifyResume()
    {
        Log.Write("Resumed from sleep");
        if (!Ready)
            return;
        _appliedClocks = null; // apply again once the GPU is up
        ReapplyAfter(TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(12));
        Forget(Task.Run(async () =>
        {
            await Task.Delay(KeyboardResumeDelay).ConfigureAwait(false);
            await Run(() => SendKeyboard($"Windows woke up {KeyboardResumeDelay.TotalSeconds:0} s ago")).ConfigureAwait(false);
            await RunAutomationAsync(AutomationTrigger.Resume).ConfigureAwait(false);
            RaiseStateChanged();
        }), "sending the keyboard and running the rules after waking");
    }

    /// <summary>The adapter came or went (or Windows says something about power changed): checked at the next tick.</summary>
    public void NotifyPowerSourceChanged() => Wake();

    // --- the firmware's events, the adapter, processes ----------------------------------------

    private void OnFirmwareEvent(FirmwareEvent e)
    {
        Log.Write($"Firmware event: {e}");
        if (e.ModeKeyPressed && Settings.ModeKeyCyclesPowerMode && Capabilities.OperatingModes.Count > 0)
            Forget(CyclePowerModeAsync(), "the Mode key");
    }

    /// <summary>
    /// Runs the "Plugged in" or "On battery" rules when the adapter comes or goes, and sends the power mode and fans again
    /// shortly after: the firmware may put the fans back to Auto around a plug-in (issue #2). Checked every tick, because
    /// Windows' event can come before the plug state changes and then not come again (issue #1).
    /// </summary>
    private void CheckPowerSource()
    {
        bool ac;
        lock (_powerSourceGate)
        {
            if (_lastOnAc is null || PowerSource.IsOnAc() is not { } now || now == _lastOnAc)
                return; // start-up hasn't run the power source's rules yet, or nothing changed
            _lastOnAc = ac = now;
        }
        Log.Write(ac ? "Adapter plugged in" : "On battery");
        ReapplyAfter(TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(8));
        Forget(RunAutomationAsync(ac ? AutomationTrigger.AcConnected : AutomationTrigger.AcDisconnected),
            ac ? "running the Plugged in rules" : "running the On battery rules");
    }

    /// <summary>The automation rules changed: (re)start the process watcher if a rule needs it.</summary>
    private void AutomationChanged()
    {
        _processes.Dispose();
        if (Ready || State == EngineState.Starting)
        {
            if (Settings.AutomationEnabled && Settings.Automation.Any(r => r.Enabled && r.Trigger is AutomationTrigger.AppStarted or AutomationTrigger.AppClosed))
                _processes.Start();
        }
    }

    private void OnProcessChanged(string name, bool started)
    {
        var trigger = started ? AutomationTrigger.AppStarted : AutomationTrigger.AppClosed;
        var rules = Settings.Automation.Where(r => r.Enabled && r.Trigger == trigger
            && r.Processes.Any(p => string.Equals(Normalize(p), Normalize(name), StringComparison.OrdinalIgnoreCase))).ToList();
        if (rules.Count > 0)
            Forget(RunRulesAsync(rules), $"running the rules for {name}");

        static string Normalize(string process) => Path.GetFileNameWithoutExtension(process.Trim().Trim('"'));
    }

    private Task RunAutomationAsync(AutomationTrigger trigger)
    {
        if (!Settings.AutomationEnabled)
            return Task.CompletedTask;
        var rules = Settings.Automation.Where(r => r.Enabled && r.Trigger == trigger).ToList();
        return rules.Count == 0 ? Task.CompletedTask : RunRulesAsync(rules);
    }

    private async Task RunRulesAsync(IReadOnlyList<AutomationRule> rules)
    {
        if (!Settings.AutomationEnabled)
            return;
        foreach (var rule in rules)
            await ApplyRuleAsync(rule).ConfigureAwait(false);
        RaiseStateChanged();
    }

    /// <summary>An app's "Run now": the rule it sends is checked first, as settings are.</summary>
    public Task RunRuleAsync(AutomationRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        rule.Normalize();
        return ApplyRuleAsync(rule);
    }

    private async Task ApplyRuleAsync(AutomationRule rule)
    {
        Log.Write($"Automation: {rule.Name} ({rule.Trigger})");
        if (rule.PowerMode is { } mode && Capabilities.OperatingModes.Contains(mode))
            await SetPowerModeAsync(mode).ConfigureAwait(false);
        if (rule.FanMode is { } fan && Capabilities.FanControl)
            await SetFanModeAsync(fan, notify: false).ConfigureAwait(false);
        if (rule.CoolBoost is { } cool && Capabilities.CoolBoost)
            await SetCoolBoostAsync(cool).ConfigureAwait(false);
        if (rule.KeyboardPreset is { } preset && Capabilities.RgbKeyboard)
            await ApplyKeyboardPresetAsync(preset, notify: false).ConfigureAwait(false);
        if (rule.LcdOverdrive is { } od && Capabilities.LcdOverdrive)
            await SetLcdOverdriveAsync(od).ConfigureAwait(false);
        if (rule.ChargeLimit is { } limit && Capabilities.BatteryChargeLimit)
            await SetChargeLimitAsync(limit).ConfigureAwait(false);
        if (rule.RefreshRate is { } hz)
            SessionActionRequested?.Invoke(this, new SessionAction(hz)); // the screen belongs to the signed-in session
        if (rule.PowerPlan is { } plan && plan != Guid.Empty)
            PowerPlans.Activate(plan);
    }

    /// <summary>A rule's refresh rate in Hz: <see cref="AutomationRule.HighestRefreshRate"/> and <see cref="AutomationRule.LowestRefreshRate"/> pick from what the screen offers.</summary>
    public static int? ResolveRefreshRate(int wanted) =>
        wanted > 0 ? wanted : ResolveRefreshRate(wanted, Display.RefreshRates());

    /// <inheritdoc cref="ResolveRefreshRate(int)"/>
    /// <param name="rates">The rates the screen offers, from <see cref="Display.RefreshRates"/>.</param>
    public static int? ResolveRefreshRate(int wanted, IReadOnlyList<int> rates) => wanted switch
    {
        > 0 => wanted,
        AutomationRule.HighestRefreshRate when rates.Count > 0 => rates.Max(),
        AutomationRule.LowestRefreshRate when rates.Count > 0 => rates.Min(),
        _ => null, // no rates known, or a value no version writes
    };

    // --- stop -------------------------------------------------------------------------------

    /// <summary>
    /// OpenSense's Shutdown, most important first: at power-off Windows ends the service soon after telling it, so the
    /// fans are handed back before anything else, then the GPU clocks reset and the settings written. Each firmware step
    /// runs on the control loop (the WMI thread) with its own time limit, so one slow step can't hold up the next.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        var stopwatch = Stopwatch.StartNew();
        _shuttingDown = true; // no more ticks: a tick could set the fans again after they're released

        if (Ready)
        {
            if (Capabilities.FanControl)
                OnLoopForStop("handing the fans back", () => _fans?.Release(), TimeSpan.FromSeconds(4));
            OnLoopForStop("putting the GPU clock offsets back", ResetGpuClocks, TimeSpan.FromSeconds(3));
        }
        SaveSettings();

        _events.Dispose();
        _processes.Dispose();
        _stopping = true;
        Wake();
        _loop?.Join(TimeSpan.FromSeconds(3));
        _saveTimer.Dispose();
        if (_unsaved)
            SaveSettings(); // changed by work the loop ran after the save above
        _sensors?.Dispose();
        _transport?.Dispose();
        Log.Write($"Engine: stopped after {stopwatch.ElapsedMilliseconds} ms");
    }

    /// <summary>Runs one step of <see cref="Dispose"/> on the control loop; a timeout or failure is logged and the stop goes on.</summary>
    private void OnLoopForStop(string what, Action work, TimeSpan limit)
    {
        try
        {
            if (!Invoke(work).Wait(limit))
                Log.Write($"Engine: {what} took over {limit.TotalSeconds:0} s; going on");
        }
        catch (AggregateException ex)
        {
            Log.Write($"Engine: {what} failed", ex.InnerException ?? ex);
        }
    }

    private void SaveSettings()
    {
        _unsaved = false;
        try
        {
            _store.Save();
        }
        catch (Exception ex)
        {
            // From the save timer, on a pool thread, an exception would end the service; in Dispose it would stop the stop.
            Log.Write("Settings could not be saved", ex);
        }
    }
}

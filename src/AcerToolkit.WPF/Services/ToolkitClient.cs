// Follows OpenSense's DeviceSession (https://github.com/archivesteak/opensense), GPL-3.0-or-later.
using System.IO;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text.Json;
using AcerToolkit.Lib;
using AcerToolkit.Lib.Hardware;
using AcerToolkit.Lib.Hardware.Boot;
using AcerToolkit.Lib.Ipc;
using AcerToolkit.Lib.Monitoring;
using AcerToolkit.Lib.Platform;
using AcerToolkit.Lib.Settings;
using Microsoft.Win32;
using StreamJsonRpc;

namespace AcerToolkit.WPF.Services;

public enum ClientStatus
{
    Connecting,

    /// <summary>Talking to the service over the pipe.</summary>
    Connected,

    /// <summary>A portable copy, elevated, hosting the engine itself.</summary>
    InProcess,

    /// <summary>No service on this PC, and not elevated to host the engine.</summary>
    NotInstalled,

    /// <summary>The service is installed but not running.</summary>
    ServiceStopped,

    /// <summary>The service runs another version of the pipe.</summary>
    VersionMismatch,
}

/// <summary>
/// The app's side of the engine, as OpenSense's DeviceSession: it connects to the service over the pipe (or, in a portable
/// copy, hosts the engine itself), keeps the last snapshot, telemetry and settings, reconnects when the service restarts,
/// and offers the pages what the in-app controller of 1.0 did. Events are raised on worker threads.
/// </summary>
public sealed class ToolkitClient : IDisposable
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(2);

    /// <summary>A settings echo within this long of our own change is ours (OpenSense's LocalChangeSettle).</summary>
    private static readonly TimeSpan LocalChangeSettle = TimeSpan.FromSeconds(2);

    private static readonly MachineInfo NoMachine = new("", "", "", "", "", "", "");

    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly TaskCompletionSource _firstState = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly LinkedList<SensorSnapshot> _history = new();
    private readonly object _historyGate = new();
    private IToolkitService? _service;
    private ToolkitConnection? _connection;
    private ToolkitEngine? _engine;
    private EngineSnapshot _snapshot = new();
    private Telemetry _telemetry = new();
    private DateTime _lastLocalChange = DateTime.MinValue;
    private Timer? _reconcile;
    private bool _importTried;

    public ToolkitClient()
    {
        Sensors = new SensorsView(this);
        Fans = new FansView(this);
    }

    public ClientStatus Status { get; private set; } = ClientStatus.Connecting;
    public EngineState State => _snapshot.State;
    public string? Error => _snapshot.Error;
    public bool Ready => _service is not null && _snapshot.State == EngineState.Ready;
    public MachineInfo Machine => _snapshot.Machine ?? NoMachine;
    public DeviceCapabilities Capabilities => _snapshot.Capabilities;
    public OperatingMode? PowerMode { get; private set; }

    /// <summary>The machine settings, as the service last said; pages change them and call <see cref="SaveSettingsAsync"/>.</summary>
    public MachineSettings Settings { get; private set; } = new();

    public SensorsView Sensors { get; }
    public FansView Fans { get; }
    public ClockOffsets? AppliedGpuClocks => _telemetry.AppliedGpuClocks;
    public bool BootLogoSupported => Capabilities.CustomBootLogoRecord || Capabilities.CustomBootLogoSwitch;

    /// <summary>Something worth an OSD.</summary>
    public event Action<AppNotification>? Notified;

    /// <summary>A setting or the state changed from outside the page showing it (a key, a rule, another app).</summary>
    public event Action? StateChanged;

    /// <summary>The connection came or went, or what the engine can do changed: the window shows it again.</summary>
    public event Action? ConnectionChanged;

    // --- connecting -------------------------------------------------------------------------

    /// <summary>
    /// Connects to the service, or hosts the engine in a portable copy. Completes once the engine has said what it can do,
    /// or it is clear it won't soon (the service isn't there or isn't running).
    /// </summary>
    public Task StartAsync()
    {
        if (ToolkitPipe.IsServiceInstalled)
        {
            _ = Task.Run(ConnectLoopAsync);
        }
        else if (IsElevated)
        {
            StartInProcess();
        }
        else
        {
            SetStatus(ClientStatus.NotInstalled);
            _firstState.TrySetResult();
        }
        return _firstState.Task;
    }

    public static bool IsElevated
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    /// <summary>The portable copy: the engine runs here, with Windows' power events from SystemEvents.</summary>
    private void StartInProcess()
    {
        Log.Write("No service installed: running the engine in the app (portable copy)");
        var file = SettingsPaths.MachineFile;
        try
        {
            SettingsPaths.SecureMachineDirectory();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Elevated, this copy mustn't write where other accounts can change things: keep the settings in this account's folder.
            file = Path.Combine(SettingsPaths.UserDirectory, "machine-settings.json");
            Log.Write($"The service's settings folder can't be made safe; using {file}", ex);
        }
        var store = new SettingsStore<MachineSettings>(file, MachineSettings.LoadFixes,
            s => s.SettingsVersion = MachineSettings.CurrentVersion);
        var engine = new ToolkitEngine(store);
        _engine = engine;
        Attach(engine);
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SetStatus(ClientStatus.InProcess);
        _ = Task.Run(async () =>
        {
            engine.Start();
            await RefreshSnapshotAsync().ConfigureAwait(false);
        });
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        switch (e.Mode)
        {
            case PowerModes.Suspend:
                _engine?.NotifySuspend();
                break;
            case PowerModes.Resume:
                _engine?.NotifyResume();
                break;
            case PowerModes.StatusChange:
                _engine?.NotifyPowerSourceChanged();
                break;
        }
    }

    private async Task ConnectLoopAsync()
    {
        var since = DateTime.UtcNow;
        while (!_stop.IsCancellationRequested)
        {
            ToolkitConnection? connection = null;
            try
            {
                connection = await ToolkitPipe.ConnectAsync(ConnectTimeout, _stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                Log.Write("Pipe: connecting failed", ex);
            }

            if (connection is null)
            {
                // Not there: wait while the service starts (or Windows starts it), otherwise say it isn't running.
                var status = ServiceStatus();
                if (status is not (ServiceControllerStatus.StartPending or ServiceControllerStatus.Running) || DateTime.UtcNow - since > TimeSpan.FromSeconds(30))
                {
                    SetStatus(status is null ? ClientStatus.NotInstalled : ClientStatus.ServiceStopped);
                    _firstState.TrySetResult();
                }
                await Delay(RetryDelay).ConfigureAwait(false);
                continue;
            }

            try
            {
                _connection = connection;
                Attach(connection.Service);
                var snapshot = await connection.Service.GetSnapshotAsync().ConfigureAwait(false);
                if (snapshot.ProtocolVersion != ToolkitPipe.ProtocolVersion)
                {
                    Log.Write($"Pipe: the service speaks version {snapshot.ProtocolVersion}, the app {ToolkitPipe.ProtocolVersion}");
                    Detach(connection.Service);
                    _connection = null;
                    connection.Dispose();
                    SetStatus(ClientStatus.VersionMismatch);
                    _firstState.TrySetResult();
                    await Delay(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                    continue;
                }
                Log.Write($"Pipe: connected to the service {snapshot.EngineVersion} ({snapshot.State})");
                _service = connection.Service;
                ApplySnapshot(snapshot, history: true);
                SetStatus(ClientStatus.Connected);
                _ = ImportLegacySettingsAsync();
                _ = WaitWhileStartingAsync();
                await connection.Completion.ConfigureAwait(false);
            }
            catch (Exception ex) when (IsCallFailure(ex))
            {
            }
            catch (Exception ex)
            {
                Log.Write("Pipe: the connection failed", ex);
            }

            Detach(connection.Service);
            _service = null;
            _connection = null;
            connection.Dispose();
            if (_stop.IsCancellationRequested)
                return;
            Log.Write("Pipe: disconnected from the service");
            since = DateTime.UtcNow;
            SetStatus(ClientStatus.Connecting);
            await Delay(RetryDelay).ConfigureAwait(false);
        }
    }

    /// <summary>At boot the engine may still be waiting for the firmware: ask again until it has started.</summary>
    private async Task WaitWhileStartingAsync()
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(90);
        while (_snapshot.State == EngineState.Starting && _service is not null && DateTime.UtcNow < deadline)
        {
            await Delay(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
            await RefreshSnapshotAsync().ConfigureAwait(false);
        }
        _firstState.TrySetResult();
    }

    private async Task Delay(TimeSpan delay)
    {
        try
        {
            await Task.Delay(delay, _stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static ServiceControllerStatus? ServiceStatus()
    {
        try
        {
            using var service = new ServiceController(ToolkitService.Name);
            return service.Status;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    private void Attach(IToolkitService service)
    {
        service.TelemetryUpdated += OnTelemetry;
        service.NoticeRaised += OnNotice;
        service.SettingsChanged += OnSettingsChanged;
        service.StateChanged += OnEngineStateChanged;
        service.SessionActionRequested += OnSessionAction;
        if (service is ToolkitEngine)
            _service = service;
    }

    private void Detach(IToolkitService service)
    {
        service.TelemetryUpdated -= OnTelemetry;
        service.NoticeRaised -= OnNotice;
        service.SettingsChanged -= OnSettingsChanged;
        service.StateChanged -= OnEngineStateChanged;
        service.SessionActionRequested -= OnSessionAction;
    }

    private void SetStatus(ClientStatus status)
    {
        if (Status == status)
            return;
        Status = status;
        ConnectionChanged?.Invoke();
    }

    private async Task RefreshSnapshotAsync()
    {
        if (_service is not { } service)
            return;
        try
        {
            ApplySnapshot(await service.GetSnapshotAsync().ConfigureAwait(false), history: true);
        }
        catch (Exception ex) when (IsCallFailure(ex))
        {
        }
    }

    private void ApplySnapshot(EngineSnapshot snapshot, bool history)
    {
        var old = _snapshot;
        _snapshot = snapshot;
        PowerMode = snapshot.PowerMode;
        Settings = snapshot.Settings;
        if (snapshot.Latest is { } latest)
            _telemetry = latest;
        if (history)
        {
            lock (_historyGate)
            {
                _history.Clear();
                foreach (var s in snapshot.History)
                    _history.AddLast(s);
            }
        }
        if (snapshot.State != EngineState.Starting)
            _firstState.TrySetResult();
        if (old.State != snapshot.State || old.Capabilities != snapshot.Capabilities && !SameJson(old.Capabilities, snapshot.Capabilities))
            ConnectionChanged?.Invoke();
        StateChanged?.Invoke();
    }

    private static bool SameJson<T>(T a, T b) =>
        JsonSerializer.Serialize(a, SettingsJson.Options) == JsonSerializer.Serialize(b, SettingsJson.Options);

    /// <summary>
    /// 1.0 kept the machine settings in the user's own folder: the first app to connect brings them over, once. The app
    /// set them aside (<see cref="SettingsPaths.LegacyFile"/>) before saving its own over them.
    /// </summary>
    private async Task ImportLegacySettingsAsync()
    {
        if (_importTried || _snapshot.Settings.Imported || _service is not { } service)
            return;
        _importTried = true;
        var file = File.Exists(SettingsPaths.LegacyFile) ? SettingsPaths.LegacyFile : null;
        if (file is null)
            return;
        try
        {
            var legacy = JsonSerializer.Deserialize<MachineSettings>(SettingsStore<MachineSettings>.ReadWithRetry(file), SettingsJson.Options);
            if (legacy is not null && await service.ImportSettingsAsync(legacy).ConfigureAwait(false))
                Log.Write("The settings 1.0 kept were handed to the service");
            await RefreshSnapshotAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException || IsCallFailure(ex))
        {
            Log.Write("The settings 1.0 kept could not be handed to the service", ex);
        }
    }

    /// <summary>The call failed because the connection went: the caller carries on with a default.</summary>
    private static bool IsCallFailure(Exception ex) =>
        ex is ConnectionLostException or ObjectDisposedException or IOException or RemoteInvocationException or OperationCanceledException;

    // --- the engine's events ----------------------------------------------------------------

    private void OnTelemetry(object? sender, Telemetry telemetry)
    {
        _telemetry = telemetry;
        PowerMode = telemetry.PowerMode;
        lock (_historyGate)
        {
            _history.AddLast(telemetry.Sensors);
            while (_history.Count > SensorService.HistoryLength)
                _history.RemoveFirst();
        }
        Sensors.Raise(telemetry.Sensors);
    }

    private void OnNotice(object? sender, AppNotification notice) => Notified?.Invoke(notice);

    private void OnEngineStateChanged(object? sender, EngineSnapshot snapshot)
    {
        if (DateTime.UtcNow - _lastLocalChange < LocalChangeSettle)
            snapshot = snapshot with { Settings = Settings }; // our own change may not be in it yet
        ApplySnapshot(snapshot, history: false);
    }

    private void OnSettingsChanged(object? sender, MachineSettings settings)
    {
        if (DateTime.UtcNow - _lastLocalChange < LocalChangeSettle)
        {
            // Probably our own change coming back: check once things settle.
            _reconcile ??= new Timer(_ => _ = ReconcileAsync());
            _reconcile.Change(LocalChangeSettle, Timeout.InfiniteTimeSpan);
            return;
        }
        if (SameJson(settings, Settings))
            return;
        Settings = settings;
        StateChanged?.Invoke();
    }

    private async Task ReconcileAsync()
    {
        if (_service is not { } service || DateTime.UtcNow - _lastLocalChange < LocalChangeSettle)
            return;
        try
        {
            var snapshot = await service.GetSnapshotAsync().ConfigureAwait(false);
            if (!SameJson(snapshot.Settings, Settings))
            {
                Settings = snapshot.Settings;
                StateChanged?.Invoke();
            }
        }
        catch (Exception ex) when (IsCallFailure(ex))
        {
        }
    }

    private void OnSessionAction(object? sender, SessionAction action)
    {
        if (ToolkitEngine.ResolveRefreshRate(action.RefreshRate) is { } hz)
            _ = SetRefreshRateAsync(hz);
    }

    // --- calls ------------------------------------------------------------------------------

    private async Task<T?> Call<T>(Func<IToolkitService, Task<T>> call)
    {
        if (_service is not { } service)
            return default;
        try
        {
            return await call(service).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsCallFailure(ex))
        {
            Log.Write("Call to the service failed", ex);
            return default;
        }
    }

    private async Task Call(Func<IToolkitService, Task> call)
    {
        if (_service is not { } service)
            return;
        try
        {
            await call(service).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsCallFailure(ex))
        {
            Log.Write("Call to the service failed", ex);
        }
    }

    /// <summary>Sends the settings as the pages left them (optimistically: they are already in force here).</summary>
    public async Task SaveSettingsAsync()
    {
        _lastLocalChange = DateTime.UtcNow;
        var settings = Settings.Clone();
        await _sendGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await Call(s => s.SetSettingsAsync(settings)).ConfigureAwait(false);
        }
        finally
        {
            _sendGate.Release();
        }
    }

    /// <summary>Changes the settings and sends them.</summary>
    public Task UpdateSettings(Action<MachineSettings> change)
    {
        change(Settings);
        return SaveSettingsAsync();
    }

    /// <summary>The fan settings changed: the service applies them as it stores them.</summary>
    public Task ApplyFansAsync() => SaveSettingsAsync();

    /// <summary>The automation rules changed.</summary>
    public Task AutomationChanged() => SaveSettingsAsync();

    /// <summary>The overclock settings changed: applied at the next tick, even after a refusal.</summary>
    public Task GpuOverclockChanged() => SaveSettingsAsync();

    public async Task ResetSettingsAsync()
    {
        await Call(s => s.ResetSettingsAsync()).ConfigureAwait(false);
        await RefreshSnapshotAsync().ConfigureAwait(false);
    }

    public async Task<OperatingMode?> ReadPowerModeAsync() => await Call(s => s.ReadPowerModeAsync()).ConfigureAwait(false) ?? PowerMode;

    public async Task SetPowerModeAsync(OperatingMode mode)
    {
        PowerMode = mode;
        Settings.PowerMode = mode;
        await Call(s => s.SetPowerModeAsync(mode)).ConfigureAwait(false);
    }

    public Task SetFanModeAsync(FanMode mode, bool notify = false)
    {
        Settings.Fans.Mode = mode;
        return Call(s => s.SetFanModeAsync(mode, notify));
    }

    public Task<bool?> GetCoolBoostAsync() => Call(s => s.GetCoolBoostAsync());

    public Task SetCoolBoostAsync(bool on) => Call(s => s.SetCoolBoostAsync(on));

    public Task ApplyKeyboardPresetAsync(int preset, bool notify = true)
    {
        Settings.Keyboard.ActivePreset = preset >= 1 && preset <= Settings.Keyboard.Presets.Count ? preset : 0;
        return Call(s => s.ApplyKeyboardPresetAsync(preset, notify));
    }

    public async Task<bool> PreviewLightingAsync(KeyboardLighting lighting) =>
        await Call(s => s.PreviewLightingAsync(lighting)).ConfigureAwait(false);

    public Task<KeyboardLighting?> ReadLightingAsync() => Call(s => s.ReadLightingAsync());

    public async Task<(bool? WinKeyEnabled, bool? Overdrive)> GetProfileAsync() =>
        await Call(s => s.GetProfileAsync()).ConfigureAwait(false) is { } p ? (p.WinKeyEnabled, p.Overdrive) : (null, null);

    public Task SetWindowsKeyEnabledAsync(bool enabled) => Call(s => s.SetWindowsKeyEnabledAsync(enabled));

    public Task SetLcdOverdriveAsync(bool on) => Call(s => s.SetLcdOverdriveAsync(on));

    public Task<bool?> GetBacklightAutoOffAsync() => Call(s => s.GetBacklightAutoOffAsync());

    public Task SetBacklightAutoOffAsync(bool on) => Call(s => s.SetBacklightAutoOffAsync(on));

    public Task<BatteryHealthStatus?> GetBatteryHealthAsync() => Call(s => s.GetBatteryHealthAsync());

    public async Task<bool> SetChargeLimitAsync(bool on) => await Call(s => s.SetChargeLimitAsync(on)).ConfigureAwait(false);

    public async Task<bool> SetCalibrationAsync(bool on) => await Call(s => s.SetCalibrationAsync(on)).ConfigureAwait(false);

    public Task<UsbChargingState?> GetUsbChargingAsync() => Call(s => s.GetUsbChargingAsync());

    public async Task<bool> SetUsbChargingAsync(bool on, int floor) => await Call(s => s.SetUsbChargingAsync(on, floor)).ConfigureAwait(false);

    public Task<bool?> GetBootAnimationAsync() => Call(s => s.GetBootAnimationAsync());

    public async Task<bool> SetBootAnimationAsync(bool on) => await Call(s => s.SetBootAnimationAsync(on)).ConfigureAwait(false);

    public async Task<BootLogoState> GetBootLogoAsync() => await Call(s => s.GetBootLogoAsync()).ConfigureAwait(false) ?? BootLogoState.None;

    public async Task<BootLogoResult> SetBootLogoAsync(byte[] image) =>
        _service is null ? BootLogoResult.Unsupported : await Call(s => s.SetBootLogoAsync(image)).ConfigureAwait(false);

    public async Task<bool> RestoreBootLogoAsync() => await Call(s => s.RestoreBootLogoAsync()).ConfigureAwait(false);

    public Task<GpuMode?> GetGpuModeAsync() => Call(s => s.GetGpuModeAsync());

    public async Task<bool> SetGpuModeAsync(GpuMode mode) => await Call(s => s.SetGpuModeAsync(mode)).ConfigureAwait(false);

    public async Task<GpuClockReading?> ReadGpuClocksAsync()
    {
        var reading = await Call(s => s.ReadGpuClocksAsync()).ConfigureAwait(false);
        if (reading is not null)
            Settings.GpuOverclock.Limits = reading.Limits;
        return reading;
    }

    public async Task<IReadOnlyList<GpuProcess>> GetGpuProcessesAsync() =>
        await Call(s => s.GetGpuProcessesAsync()).ConfigureAwait(false) ?? [];

    public Task RunRuleAsync(AutomationRule rule) => Call(s => s.RunRuleAsync(rule));

    /// <summary>The screen belongs to the signed-in session: the app changes it itself.</summary>
    public Task<bool> SetRefreshRateAsync(int hz) => Task.Run(() =>
    {
        var ok = Display.SetRefreshRate(hz);
        if (ok)
            Notified?.Invoke(new AppNotification(NotificationKind.Display, $"{hz} Hz", "Refresh rate"));
        return ok;
    });

    /// <summary>Starts the stopped service, through a copy of the app asked to run as administrator (a UAC prompt).</summary>
    public static bool StartServiceElevated()
    {
        try
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!, InstallerCommands.StartService)
            {
                UseShellExecute = true,
                Verb = "runas",
            });
            process?.WaitForExit(30000);
            return process?.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            Log.Write("Starting the service was cancelled", ex);
            return false;
        }
    }

    /// <summary>Drops the pipe (the service goes on), or stops the engine of a portable copy (which hands the fans back).</summary>
    public void Dispose()
    {
        _stop.Cancel();
        _reconcile?.Dispose();
        _connection?.Dispose();
        if (_engine is { } engine)
        {
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            engine.Dispose();
        }
    }

    // --- what the pages read ----------------------------------------------------------------

    public sealed class SensorsView(ToolkitClient client)
    {
        /// <summary>Every tick (once a second), on a worker thread.</summary>
        public event Action<SensorSnapshot>? Updated;

        public SensorSnapshot Latest => client._telemetry.Sensors;

        public IReadOnlyList<SensorSnapshot> History
        {
            get
            {
                lock (client._historyGate)
                    return [.. client._history];
            }
        }

        public bool PawnIOInstalled => SensorService.IsPawnIOInstalled;

        public bool GpuClocksUnsupported => client._telemetry.GpuClocksUnsupported;

        internal void Raise(SensorSnapshot snapshot) => Updated?.Invoke(snapshot);
    }

    public sealed class FansView(ToolkitClient client)
    {
        public bool AntiThrottleActive => client._telemetry.AntiThrottle;

        /// <summary>Quiet is keeping the fans on Auto, as NitroSense does.</summary>
        public bool QuietLock => client._telemetry.QuietLock;

        public bool Failsafe => client._telemetry.Failsafe;

        public int? CurrentBoost(FanId fan) => client._telemetry[fan];

        /// <summary>Why the fans aren't doing what the fan mode says, or "".</summary>
        public string Warning => Failsafe ? "No CPU temperature: the fans are back on Auto for safety."
            : AntiThrottleActive ? "Anti-throttle is running the fans at full speed."
            : QuietLock ? "Quiet mode keeps the fans on Auto."
            : "";
    }
}

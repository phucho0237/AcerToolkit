using AcerToolkit.Lib.Automation;
using AcerToolkit.Lib.Features;
using AcerToolkit.Lib.Hardware;
using AcerToolkit.Lib.Hardware.Boot;
using AcerToolkit.Lib.Monitoring;
using AcerToolkit.Lib.Platform;
using AcerToolkit.Lib.Power;
using AcerToolkit.Lib.Settings;
using Microsoft.Win32;

namespace AcerToolkit.Lib;

public enum NotificationKind
{
    PowerMode,
    Fans,
    Keyboard,
    Battery,
    Display,
    Info,
    Warning,
}

/// <summary>Something worth a short on-screen notice (the OSD).</summary>
public sealed record AppNotification(NotificationKind Kind, string Title, string? Message = null);

/// <summary>
/// The heart of Acer Toolkit: owns the firmware connection, the sensors, the fan and keyboard controllers, reacts to the
/// firmware's keys, power changes and automation rules, and applies the user's settings. Every firmware call goes
/// through here, off the UI thread.
/// </summary>
public sealed class AcerController : IDisposable
{
    private readonly WmiTransport _transport = new();
    private readonly WmiFirmwareEvents _events = new();
    private readonly ProcessWatcher _processes = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool? _lastOnAc;
    private int _fanChecks;
    private bool _started;
    private bool _adoptedLighting;

    public AcerController(SettingsStore store)
    {
        Store = store;
        Machine = MachineInfo.Read();
        Device = new AcerDevice(_transport);
        Capabilities = DeviceCapabilities.Probe(Device);
        Log.Write($"Machine: {Machine.Manufacturer} {Machine.Model}, BIOS {Machine.BiosVersion}, {Machine.Cpu}, {Machine.Gpu}");
        Log.Write("Capabilities:\n" + Capabilities.Diagnostics);
        Sensors = new SensorService(Capabilities.FirmwarePresent ? Device : null, Capabilities,
            () => Settings.UsePawnIO, () => Settings.UseNvidiaSensors);
        Fans = new FanController(Device, () => Settings.Fans);
        Keyboard = new KeyboardController(Device);
    }

    public SettingsStore Store { get; }
    public AppSettings Settings => Store.Settings;
    public MachineInfo Machine { get; }
    public AcerDevice Device { get; }
    public DeviceCapabilities Capabilities { get; }
    public SensorService Sensors { get; }
    public FanController Fans { get; }
    public KeyboardController Keyboard { get; }

    public bool Ready => Capabilities.FirmwarePresent;

    /// <summary>The power mode last set or read.</summary>
    public OperatingMode? PowerMode { get; private set; }

    /// <summary>Raised (on a worker thread) for anything worth an OSD.</summary>
    public event Action<AppNotification>? Notified;

    /// <summary>Raised (on a worker thread) when a setting changed from outside the page showing it (a key, a rule).</summary>
    public event Action? StateChanged;

    /// <summary>Raised (on a worker thread) when the power source changed.</summary>
    public event Action<bool>? PowerSourceChanged;

    public void Start()
    {
        if (_started)
            return;
        _started = true;

        Sensors.Updated += snapshot =>
        {
            // First, so a failing fan or GPU call can't stop the adapter check (issue #1).
            if (Ready)
                CheckPowerSource();
            if (Ready && Capabilities.FanControl)
            {
                Fans.OnSensors(snapshot);
                if (++_fanChecks % 5 == 0)
                    Fans.Verify(snapshot); // every 5 s
            }
            if (Ready)
                SyncGpuClocks(snapshot);
        };
        Sensors.Start();

        if (!Ready)
            return;

        _events.Raised += OnFirmwareEvent;
        Log.Write(_events.Start() ? "Listening to firmware events" : "Firmware events unavailable");

        SystemEvents.PowerModeChanged += OnPowerModeChanged;

        _processes.Changed += OnProcessChanged;
        AutomationChanged();

        _ = Task.Run(async () =>
        {
            await ApplyStartupStateAsync();
            await RunAutomationAsync(AutomationTrigger.Startup);
            // Until now the adapter checks wait (_lastOnAc is null), so the rules for the power source run once, here.
            bool? onAc;
            lock (_powerSourceGate)
                _lastOnAc = onAc = PowerSource.IsOnAc();
            if (onAc is not null)
                await RunAutomationAsync(onAc.Value ? AutomationTrigger.AcConnected : AutomationTrigger.AcDisconnected);
        });
    }

    /// <summary>The automation rules changed: (re)start the process watcher if a rule needs it.</summary>
    public void AutomationChanged()
    {
        _processes.Dispose();
        if (Settings.AutomationEnabled && Settings.Automation.Any(r => r.Enabled && r.Trigger is AutomationTrigger.AppStarted or AutomationTrigger.AppClosed))
            _processes.Start();
    }

    private async Task ApplyStartupStateAsync()
    {
        await RunAsync(() =>
        {
            PowerMode = Capabilities.OperatingModes.Count > 0 ? Device.GetOperatingMode() : null;
            if (Settings.PowerMode is { } wanted && Capabilities.OperatingModes.Contains(wanted) && wanted != PowerMode)
                ApplyPowerMode(wanted, notify: false);
            if (Capabilities.FanControl)
                Fans.Apply(Sensors.Latest);
            if (Capabilities.RgbKeyboard && Store.IsFirstRun && !_adoptedLighting)
            {
                // First start: keep what the keyboard shows (set by NitroSense or the firmware) as preset 1.
                _adoptedLighting = true;
                if (Keyboard.Read() is { } current)
                {
                    Settings.Keyboard.Presets[0] = current;
                    Settings.Keyboard.ActivePreset = 1;
                    Store.Save();
                }
            }
            else if (Capabilities.RgbKeyboard && Settings.Keyboard.ApplyOnStartup)
            {
                ApplyKeyboardPreset(Settings.Keyboard.ActivePreset, notify: false);
            }
        });
        StateChanged?.Invoke();
    }

    // --- serialised execution ---------------------------------------------------------------

    /// <summary>Runs a firmware action on a worker thread, one at a time.</summary>
    public async Task RunAsync(Action action)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await Task.Run(action).ConfigureAwait(false);
        }
        catch (AcerWmiAccessDeniedException ex)
        {
            Log.Write("Access denied", ex);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<T> RunAsync<T>(Func<T> read)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            return await Task.Run(read).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private void Notify(NotificationKind kind, string title, string? message = null) =>
        Notified?.Invoke(new AppNotification(kind, title, message));

    // --- power mode -------------------------------------------------------------------------

    public static string Name(OperatingMode mode) => mode switch
    {
        OperatingMode.Quiet => "Quiet",
        OperatingMode.Balanced => "Balanced",
        OperatingMode.Performance => "Performance",
        OperatingMode.Turbo => "Turbo",
        _ => mode.ToString(),
    };

    public Task SetPowerModeAsync(OperatingMode mode) => RunAsync(() =>
    {
        ApplyPowerMode(mode, notify: true);
        Store.Update(s => s.PowerMode = mode);
    });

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
        // moment later (issue #2): set the fans again now, and check both shortly.
        if (Capabilities.FanControl)
            Fans.Apply(Sensors.Latest);
        _ = CheckPowerModeLaterAsync(mode, Interlocked.Increment(ref _powerModeCheck));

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

    private int _powerModeCheck;

    /// <summary>Two seconds after a mode change (unless another came since): the mode is still the one set, and the fans too.</summary>
    private async Task CheckPowerModeLaterAsync(OperatingMode mode, int check)
    {
        await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        if (check != Volatile.Read(ref _powerModeCheck))
            return;
        var changed = false;
        await RunAsync(() =>
        {
            if (check != Volatile.Read(ref _powerModeCheck))
                return;
            try
            {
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
                if (Capabilities.FanControl)
                    Fans.Apply(Sensors.Latest);
            }
            catch (AcerWmiException ex)
            {
                Log.Write("Power mode check failed", ex);
            }
        }).ConfigureAwait(false);
        if (changed)
            StateChanged?.Invoke();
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
        var next = cycle[(index + 1) % cycle.Count];
        return SetPowerModeAsync(next).ContinueWith(_ => StateChanged?.Invoke(), TaskScheduler.Default);
    }

    // --- fans -------------------------------------------------------------------------------

    public Task SetFanModeAsync(FanMode mode, bool notify = false) => RunAsync(() =>
    {
        Store.Update(s => s.Fans.Mode = mode);
        Fans.Apply(Sensors.Latest);
        if (notify)
            Notify(NotificationKind.Fans, $"Fans: {mode}");
    });

    public Task ApplyFansAsync() => RunAsync(() => Fans.Apply(Sensors.Latest));

    public Task<bool?> GetCoolBoostAsync() => RunAsync(Device.GetCoolBoost);

    public Task SetCoolBoostAsync(bool on) => RunAsync(() =>
    {
        if (Device.SetCoolBoost(on))
            Log.Write($"CoolBoost: {on}");
    });

    // --- keyboard ---------------------------------------------------------------------------

    public Task ApplyKeyboardPresetAsync(int preset, bool notify = true) => RunAsync(() => ApplyKeyboardPreset(preset, notify));

    private void ApplyKeyboardPreset(int preset, bool notify)
    {
        var presets = Settings.Keyboard.Presets;
        if (preset <= 0 || preset > presets.Count)
        {
            var current = presets.Count > 0 ? presets[Math.Clamp(Settings.Keyboard.ActivePreset, 1, presets.Count) - 1] : new KeyboardLighting();
            Keyboard.TurnOff(current);
            preset = 0;
        }
        else
        {
            Keyboard.Apply(presets[preset - 1]);
        }
        Store.Update(s => s.Keyboard.ActivePreset = preset);
        if (notify)
            Notify(NotificationKind.Keyboard, preset == 0 ? "Keyboard backlight off" : $"Keyboard preset {preset}");
    }

    /// <summary>Sends the active preset again if the keyboard no longer shows it.</summary>
    private Task CheckKeyboardAfterResumeAsync() => RunAsync(() =>
    {
        var presets = Settings.Keyboard.Presets;
        var preset = Settings.Keyboard.ActivePreset;
        if (!Capabilities.RgbKeyboard || !Settings.Keyboard.ApplyOnStartup || preset < 1 || preset > presets.Count)
            return;
        try
        {
            var wanted = presets[preset - 1];
            if (Keyboard.Read() is { } shown && KeyboardController.SameLighting(shown, wanted))
                return;
            Log.Write($"Keyboard: not showing preset {preset} after waking; sending it again");
            Keyboard.Apply(wanted);
        }
        catch (AcerWmiException ex)
        {
            Log.Write("Keyboard check after waking failed", ex);
        }
    });

    public Task ApplyLightingAsync(KeyboardLighting lighting) => RunAsync(() => Keyboard.Apply(lighting));

    public Task<KeyboardLighting?> ReadLightingAsync() => RunAsync(Keyboard.Read);

    // --- keyboard and display toggles ------------------------------------------------------

    public Task<(bool? WinKeyEnabled, bool? Overdrive)> GetProfileAsync() => RunAsync(() =>
    {
        var profile = Device.GetGamingProfile();
        return profile is { } p
            ? (KeyboardProtocol.WindowsKeyValue(p), KeyboardProtocol.LcdOverdriveSupported(p) ? KeyboardProtocol.LcdOverdriveValue(p) : (bool?)null)
            : ((bool?)null, (bool?)null);
    });

    public Task SetWindowsKeyEnabledAsync(bool enabled) => RunAsync(() =>
    {
        if (Device.SetWindowsKeyEnabled(enabled))
            Notify(NotificationKind.Keyboard, enabled ? "Windows key unlocked" : "Windows key locked");
    });

    public Task SetLcdOverdriveAsync(bool on) => RunAsync(() =>
    {
        if (Device.SetLcdOverdrive(on))
            Notify(NotificationKind.Display, on ? "Overdrive on" : "Overdrive off");
    });

    public Task<bool?> GetBacklightAutoOffAsync() => RunAsync(() =>
        Device.GetBacklightTimeout() is { } t ? t.TimeoutSeconds > 0 : (bool?)null);

    public Task SetBacklightAutoOffAsync(bool on) => RunAsync(() =>
    {
        var brightness = Device.GetBacklightTimeout()?.Brightness ?? 100;
        Device.SetBacklightTimeout(brightness, on ? KeyboardProtocol.AutoOffSeconds : 0);
    });

    // --- battery ----------------------------------------------------------------------------

    public Task<BatteryHealthStatus?> GetBatteryHealthAsync() => RunAsync(Device.GetBatteryHealth);

    public Task<bool> SetChargeLimitAsync(bool on) => RunAsync(() =>
    {
        var ok = Device.SetBatteryFunction(BatteryFunction.HealthMode, on);
        if (ok)
            Notify(NotificationKind.Battery, on ? "Charge limit on" : "Charge limit off", on ? "Charging stops at 80%" : "Charging to 100%");
        return ok;
    });

    public Task<bool> SetCalibrationAsync(bool on) => RunAsync(() => Device.SetBatteryFunction(BatteryFunction.Calibration, on));

    public Task<UsbChargingState?> GetUsbChargingAsync() => RunAsync(Device.GetUsbCharging);

    public Task<bool> SetUsbChargingAsync(bool on, int floor) => RunAsync(() => Device.SetUsbCharging(on, floor));

    // --- system -----------------------------------------------------------------------------

    public Task<bool?> GetBootAnimationAsync() => RunAsync(Device.GetBootAnimation);

    public Task<bool> SetBootAnimationAsync(bool on) => RunAsync(() => Device.SetBootAnimation(on));

    // --- GPU overclock (OpenSense's clock offsets for each mode) -------------------------------

    private volatile ClockOffsets? _appliedClocks;
    /// <summary>The offsets the driver last refused; not sent again until the wanted offsets or the settings change.</summary>
    private ClockOffsets? _refusedClocks;

    /// <summary>The offsets for the power mode in force, or none while the overclock is off.</summary>
    public ClockOffsets WantedGpuClocks =>
        Settings.GpuOverclock.Enabled && Settings.GpuOverclock.Modes.TryGetValue(PowerMode ?? OperatingMode.Balanced, out var o) && o is not null
            ? o
            : ClockOffsets.None;

    /// <summary>What Acer Toolkit last put into the driver; null when nothing yet (the driver's own, or Afterburner's).</summary>
    public ClockOffsets? AppliedGpuClocks => _appliedClocks;

    /// <summary>
    /// Every sensor tick: once the GPU is awake, the offsets for the mode in force go into the driver. With the overclock
    /// off, nothing is touched unless Acer Toolkit set offsets before, which are then put back to 0.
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
        var ok = Sensors.SetGpuClocks(wanted);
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
        var reading = await Task.Run(() => Sensors.ReadGpuClocks(wake: true)).ConfigureAwait(false);
        if (reading is not null)
            Store.Update(s => s.GpuOverclock.Limits = reading.Limits);
        return reading;
    }

    /// <summary>The overclock settings changed: apply them at the next tick, even after a refusal.</summary>
    public void GpuOverclockChanged() => _refusedClocks = null;

    private void ResetGpuClocks()
    {
        if (_appliedClocks is { IsNone: false })
        {
            Sensors.SetGpuClocks(ClockOffsets.None, wake: true);
            Log.Write("GPU clock offsets put back to 0");
        }
    }

    // --- boot logo (OpenSense's "Change logo") ------------------------------------------------

    private readonly SemaphoreSlim _bootLogoGate = new(1, 1);
    private IBootLogoStore? _bootLogo;
    private bool _bootLogoOpened;

    /// <summary>The firmware shows a picture from \EFI\OEM at power-on (SMBIOS record or BIOS setup switch).</summary>
    public bool BootLogoSupported => Capabilities.CustomBootLogoRecord || Capabilities.CustomBootLogoSwitch;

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
        if (!BootLogoSupported || !Ready)
            return BootLogoResult.Unsupported;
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
            var shown = await RunAsync(() => Device.GetCustomBootLogo() != false || Device.SetCustomBootLogo(true)).ConfigureAwait(false);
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

    public Task<GpuMode?> GetGpuModeAsync() => RunAsync(Device.GetGpuMode);

    public Task<bool> SetGpuModeAsync(GpuMode mode) => RunAsync(() => Device.SetGpuMode(mode));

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

    public Task<bool> SetRefreshRateAsync(int hz) => Task.Run(() =>
    {
        var ok = Display.SetRefreshRate(hz);
        if (ok)
            Notify(NotificationKind.Display, $"{hz} Hz", "Refresh rate");
        return ok;
    });

    // --- events -----------------------------------------------------------------------------

    private void OnFirmwareEvent(FirmwareEvent e)
    {
        Log.Write($"Firmware event: {e}");
        if (e.ModeKeyPressed && Settings.ModeKeyCyclesPowerMode && Capabilities.OperatingModes.Count > 0)
            _ = CyclePowerModeAsync();
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        switch (e.Mode)
        {
            case PowerModes.Resume:
                Log.Write("Resumed from sleep");
                _appliedClocks = null; // apply again once the GPU is up
                _ = Task.Run(async () =>
                {
                    await Task.Delay(TimeSpan.FromSeconds(3));
                    await ApplyStartupStateAsync();
                    await RunAutomationAsync(AutomationTrigger.Resume);
                    // The keyboard may put back its own lighting a few seconds after waking (issue #2).
                    await Task.Delay(TimeSpan.FromSeconds(7));
                    await CheckKeyboardAfterResumeAsync();
                });
                break;
            case PowerModes.StatusChange:
                CheckPowerSource();
                break;
        }
    }

    private readonly object _powerSourceGate = new();

    /// <summary>
    /// Runs the "Plugged in" or "On battery" rules when the adapter comes or goes. Called on Windows' power event and on
    /// every sensor tick, because the event can come before the plug state changes and then not come again (issue #1).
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
        PowerSourceChanged?.Invoke(ac);
        _ = RunAutomationAsync(ac ? AutomationTrigger.AcConnected : AutomationTrigger.AcDisconnected);
    }

    private void OnProcessChanged(string name, bool started)
    {
        var trigger = started ? AutomationTrigger.AppStarted : AutomationTrigger.AppClosed;
        var rules = Settings.Automation.Where(r => r.Enabled && r.Trigger == trigger
            && r.Processes.Any(p => string.Equals(Normalize(p), Normalize(name), StringComparison.OrdinalIgnoreCase))).ToList();
        if (rules.Count > 0)
            _ = RunRulesAsync(rules);

        static string Normalize(string process) =>
            Path.GetFileNameWithoutExtension(process.Trim().Trim('"'));
    }

    public Task RunAutomationAsync(AutomationTrigger trigger)
    {
        if (!Settings.AutomationEnabled)
            return Task.CompletedTask;
        var rules = Settings.Automation.Where(r => r.Enabled && r.Trigger == trigger).ToList();
        return rules.Count == 0 ? Task.CompletedTask : RunRulesAsync(rules);
    }

    public async Task RunRulesAsync(IReadOnlyList<AutomationRule> rules)
    {
        if (!Settings.AutomationEnabled)
            return;
        foreach (var rule in rules)
            await RunRuleAsync(rule);
        StateChanged?.Invoke();
    }

    public async Task RunRuleAsync(AutomationRule rule)
    {
        Log.Write($"Automation: {rule.Name} ({rule.Trigger})");
        if (rule.PowerMode is { } mode && Capabilities.OperatingModes.Contains(mode))
            await SetPowerModeAsync(mode);
        if (rule.FanMode is { } fan && Capabilities.FanControl)
            await SetFanModeAsync(fan);
        if (rule.CoolBoost is { } cool && Capabilities.CoolBoost)
            await SetCoolBoostAsync(cool);
        if (rule.KeyboardPreset is { } preset && Capabilities.RgbKeyboard)
            await ApplyKeyboardPresetAsync(preset, notify: false);
        if (rule.LcdOverdrive is { } od && Capabilities.LcdOverdrive)
            await SetLcdOverdriveAsync(od);
        if (rule.ChargeLimit is { } limit && Capabilities.BatteryChargeLimit)
            await SetChargeLimitAsync(limit);
        if (rule.RefreshRate is { } wanted && ResolveRefreshRate(wanted) is { } hz)
            await SetRefreshRateAsync(hz);
        if (rule.PowerPlan is { } plan && plan != Guid.Empty)
            PowerPlans.Activate(plan);
    }

    public void Dispose()
    {
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _events.Dispose();
        _processes.Dispose();
        ResetGpuClocks();
        Sensors.Dispose();
        if (Ready && Capabilities.FanControl)
        {
            try
            {
                Fans.Release();
            }
            catch (AcerWmiException)
            {
            }
        }
        _transport.Dispose();
    }
}

using AcerToolkit.Lib.Hardware;
using AcerToolkit.Lib.Hardware.Boot;
using AcerToolkit.Lib.Ipc;
using AcerToolkit.Lib.Monitoring;
using AcerToolkit.Lib.Platform;
using AcerToolkit.Lib.Settings;

namespace AcerToolkit.Tests.Contract;

/// <summary>
/// An engine that answers every call of <see cref="IToolkitService"/> with fixed values, every member filled in, and
/// raises each event on request. What goes over the pipe depends only on these types and on how the service serves them
/// (<see cref="ToolkitPipe.CreateRpc"/>), so serving this fake records the C# service's JSON exactly, with nothing read
/// from or sent to this PC's hardware. <see cref="Nulls"/> gives the other answers: null, empty, false.
/// </summary>
internal sealed class FakeToolkitService : IToolkitService
{
    /// <summary>A fixed local time: the service writes <see cref="DateTime.Now"/>, with this PC's offset.</summary>
    public static readonly DateTime Time = new DateTime(2026, 12, 15, 10, 33, 40, DateTimeKind.Local).AddTicks(4_776_119);

    public bool Nulls { get; set; }

    /// <summary>The snapshot and the events with every member that can be null set (<see cref="PopulatedSnapshot"/>).</summary>
    public bool Populated { get; set; }

    public event EventHandler<Telemetry>? TelemetryUpdated;
    public event EventHandler<AppNotification>? NoticeRaised;
    public event EventHandler<MachineSettings>? SettingsChanged;
    public event EventHandler<EngineSnapshot>? StateChanged;
    public event EventHandler<SessionAction>? SessionActionRequested;

    public static SensorSnapshot Sensors(int second) => new()
    {
        Time = Time.AddSeconds(second),
        CpuTemperature = 71.5,
        CpuTemperatureSource = CpuTemperatureSource.PawnIO,
        CpuThermalLimit = 100,
        CpuFanRpm = 3480,
        CpuUtilization = 23.456789012345,
        CpuClockMhz = 4123,
        CpuMaxClockMhz = 4500,
        SystemTemperature = 48,
        GpuTemperature = 0,
        GpuFanRpm = 3120,
        GpuPoweredOn = true,
        Gpu = new NvidiaGpuReading("NVIDIA GeForce GTX 1650", 63, 1560, 2100, 4001, 6001, 87, 41.25, 50, 1234, 4096),
    };

    /// <summary>The sensors as they read on a laptop without the NVIDIA driver, the GPU asleep.</summary>
    public static SensorSnapshot BareSensors(int second) => new()
    {
        Time = Time.AddSeconds(second),
        CpuTemperature = 55,
        CpuTemperatureSource = CpuTemperatureSource.Firmware,
    };

    public static Telemetry Telemetry() => new()
    {
        Sensors = Sensors(0),
        PowerMode = OperatingMode.Performance,
        AntiThrottle = true,
        CpuBoost = 40,
        GpuBoost = 25,
        QuietLock = false,
        Failsafe = false,
        OnAc = true,
        AppliedGpuClocks = new ClockOffsets(105, 500),
        GpuClocksUnsupported = false,
    };

    public static Telemetry BareTelemetry() => new() { Sensors = BareSensors(0) };

    /// <summary>Settings with every part filled in: power plans, clock offsets, every kind of rule.</summary>
    public static MachineSettings Settings()
    {
        var settings = new MachineSettings
        {
            PowerMode = OperatingMode.Performance,
            SyncWindowsPowerMode = false,
            PowerPlanForMode = new()
            {
                [OperatingMode.Performance] = Guid.Parse("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c"),
                [OperatingMode.Quiet] = Guid.Parse("a1841308-3541-4fab-bc81-f71556f20b4a"),
            },
            ModeKeyCyclesPowerMode = false,
            ModeKeyCycle = [OperatingMode.Balanced, OperatingMode.Turbo],
            UsePawnIO = true,
            UseNvidiaSensors = false,
            AutomationEnabled = false,
            SettingsVersion = MachineSettings.CurrentVersion,
            Imported = true,
        };
        settings.Fans.Mode = FanMode.Curve;
        settings.Fans.CpuBoost = 45;
        settings.Fans.GpuCurve = [new(35, 5), new(95, 100)];
        settings.Fans.AntiThrottle = false;
        settings.Keyboard.ActivePreset = 3;
        settings.Keyboard.ApplyOnStartup = false;
        settings.Keyboard.Presets[1].Direction = KeyboardDirection.Left;
        settings.GpuOverclock.Enabled = true;
        settings.GpuOverclock.Modes[OperatingMode.Turbo] = new ClockOffsets(150, 800);
        settings.GpuOverclock.Modes[OperatingMode.Balanced] = new ClockOffsets(0, -100);
        settings.GpuOverclock.Limits = new GpuClockLimits(-1000, 1000, -1000, 1500);
        settings.Automation =
        [
            .. settings.Automation,
            new()
            {
                Name = "Game", Trigger = AutomationTrigger.AppStarted, Processes = ["game.exe", "launcher.exe"],
                FanMode = FanMode.Max, KeyboardPreset = 0, RefreshRate = 144, LcdOverdrive = true, CoolBoost = true,
                ChargeLimit = false, PowerPlan = Guid.Parse("381b4222-f694-41f0-9685-ff5bb260df2e"),
            },
        ];
        FixIds(settings);
        return settings;
    }

    /// <summary>New settings as the service starts them (rule ids fixed, so the JSON is the same each run).</summary>
    public static MachineSettings DefaultSettings()
    {
        var settings = new MachineSettings();
        FixIds(settings);
        return settings;
    }

    private static void FixIds(MachineSettings settings)
    {
        for (var i = 0; i < settings.Automation.Count; i++)
            settings.Automation[i].Id = new Guid(0x0a11ce00 + i, 0x1234, 0x5678, [0x9a, 0xbc, 0xde, 0xf0, 0x12, 0x34, 0x56, (byte)i]);
    }

    public static KeyboardLighting Lighting() => new()
    {
        Effect = KeyboardEffect.Static,
        Speed = 5,
        Brightness = 75,
        Direction = KeyboardDirection.Left,
        Color = "#00B4FF",
        ZoneColors = ["#00B4FF", "#6A5BFF", "#C13BFF", "#FF2DA8"],
    };

    public static AutomationRule Rule() => Settings().Automation[^1];

    public static MachineInfo Machine() => new("Acer", "Nitro AN515-57", "V1.22", "11th Gen Intel(R) Core(TM) i5-11400H @ 2.70GHz",
        "Intel(R) UHD Graphics + NVIDIA GeForce GTX 1650", "Microsoft Windows NT 10.0.26100.0", "NHQ7PEU00A1230ABCD7600");

    public static DeviceCapabilities Capabilities() => new()
    {
        FirmwarePresent = true,
        Sensors = [SensorId.CpuTemperature, SensorId.CpuFanSpeed, SensorId.SystemTemperature, SensorId.GpuFanSpeed, SensorId.GpuTemperature],
        FanControl = true,
        CoolBoost = true,
        OperatingModes = [OperatingMode.Quiet, OperatingMode.Balanced, OperatingMode.Performance],
        GpuSwitch = false,
        RgbKeyboard = true,
        BacklightAutoOff = true,
        WindowsKeyLock = true,
        LcdOverdrive = false,
        BatteryChargeLimit = true,
        BatteryCalibration = true,
        UsbCharging = true,
        BatteryBoostFlag = false,
        BootAnimation = true,
        CustomBootLogoSwitch = true,
        CustomBootLogoRecord = false,
        GamingInterfaceVersion = 2.83,
        Diagnostics = "GetGamingSysInfo(0x00) = 0x227000000\n=> sensors: CpuTemperature, CpuFanSpeed\n",
    };

    public static EngineSnapshot Snapshot(bool history) => new()
    {
        EngineVersion = "1.2.0+8c57bd0e5a0b9d6c0d8a6f0c2d4b1e3f5a7c9e1b",
        State = EngineState.Ready,
        Error = null,
        Machine = Machine(),
        Capabilities = Capabilities(),
        PowerMode = OperatingMode.Performance,
        Settings = Settings(),
        Latest = Telemetry(),
        History = history ? [Sensors(-2), BareSensors(-1), Sensors(0)] : [],
        PawnIOInstalled = true,
    };

    /// <summary>As at boot, before the firmware answers: what an app connecting at sign-in may get first.</summary>
    public static EngineSnapshot StartingSnapshot() => new()
    {
        State = EngineState.Starting,
        Settings = DefaultSettings(),
    };

    /// <summary>A PC without the Acer firmware.</summary>
    public static EngineSnapshot UnsupportedSnapshot() => new()
    {
        EngineVersion = "1.2.0",
        State = EngineState.Unsupported,
        Error = "This PC has no Acer gaming firmware (AcerGamingFunction).",
        Machine = new MachineInfo("Dell Inc.", "XPS 15 9530", "1.4.0", "13th Gen Intel(R) Core(TM) i7-13700H", "", "Microsoft Windows NT 10.0.26100.0", ""),
        Capabilities = new DeviceCapabilities { Diagnostics = "AcerGamingFunction is not present: this is not an Acer gaming laptop, or its WMI driver is missing." },
        Settings = DefaultSettings(),
        Latest = BareTelemetry(),
        History = [BareSensors(0)],
    };

    // --- every member that can be null, set ------------------------------------------------------

    /// <summary>A rule with every action set.</summary>
    public static AutomationRule PopulatedRule(int index = 0, AutomationTrigger trigger = AutomationTrigger.AppStarted) => new()
    {
        Id = new Guid(0x0b0b0b00 + index, 0x1234, 0x5678, [0x9a, 0xbc, 0xde, 0xf0, 0x12, 0x34, 0x56, (byte)index]),
        Enabled = index % 2 == 0,
        Name = $"Everything ({trigger})",
        Trigger = trigger,
        Processes = ["game.exe", "launcher.exe"],
        PowerMode = OperatingMode.Turbo,
        FanMode = FanMode.Custom,
        KeyboardPreset = 2,
        RefreshRate = 165,
        LcdOverdrive = false,
        CoolBoost = true,
        ChargeLimit = true,
        PowerPlan = Guid.Parse("381b4222-f694-41f0-9685-ff5bb260df2e"),
    };

    /// <summary><see cref="Settings"/>, with a rule for each trigger, each with every action set.</summary>
    public static MachineSettings PopulatedSettings()
    {
        var settings = Settings();
        settings.Automation = [.. Enum.GetValues<AutomationTrigger>().Select((trigger, i) => PopulatedRule(i, trigger))];
        return settings;
    }

    public static Telemetry PopulatedTelemetry() => Telemetry() with { QuietLock = true, Failsafe = true, GpuClocksUnsupported = true };

    /// <summary>A snapshot with every member that can be null set, an error included.</summary>
    public static EngineSnapshot PopulatedSnapshot() => Snapshot(history: true) with
    {
        Error = "The firmware stopped answering; reconnecting.",
        Settings = PopulatedSettings(),
        Latest = PopulatedTelemetry(),
        History = [Sensors(-1), Sensors(0)],
    };

    /// <summary>A GIF of 1 × 1 pixel.</summary>
    public static readonly byte[] Gif = Convert.FromBase64String("R0lGODlhAQABAIAAAP///wAAACH5BAEAAAAALAAAAAABAAEAAAICRAEAOw==");

    /// <summary>What each call got, in order, for the tests to check.</summary>
    public List<(string Method, object?[] Arguments)> Calls { get; } = [];

    private Task Got(string method, params object?[] arguments)
    {
        Calls.Add((method, arguments));
        return Task.CompletedTask;
    }

    private Task<T> Answer<T>(string method, T value, T none, params object?[] arguments)
    {
        Calls.Add((method, arguments));
        return Task.FromResult(Nulls ? none : value);
    }

    public Task<EngineSnapshot> GetSnapshotAsync() =>
        Answer(nameof(GetSnapshotAsync), Populated ? PopulatedSnapshot() : Snapshot(history: true), StartingSnapshot());

    public Task SetSettingsAsync(MachineSettings settings) => Got(nameof(SetSettingsAsync), settings);

    public Task<bool> ImportSettingsAsync(MachineSettings settings) => Answer(nameof(ImportSettingsAsync), true, false, settings);

    public Task ResetSettingsAsync() => Got(nameof(ResetSettingsAsync));

    public Task<OperatingMode?> ReadPowerModeAsync() => Answer<OperatingMode?>(nameof(ReadPowerModeAsync), OperatingMode.Turbo, null);

    public Task SetPowerModeAsync(OperatingMode mode) => Got(nameof(SetPowerModeAsync), mode);

    public Task CyclePowerModeAsync() => Got(nameof(CyclePowerModeAsync));

    public Task SetFanModeAsync(FanMode mode, bool notify) => Got(nameof(SetFanModeAsync), mode, notify);

    public Task<bool?> GetCoolBoostAsync() => Answer<bool?>(nameof(GetCoolBoostAsync), true, null);

    public Task SetCoolBoostAsync(bool on) => Got(nameof(SetCoolBoostAsync), on);

    public Task ApplyKeyboardPresetAsync(int preset, bool notify) => Got(nameof(ApplyKeyboardPresetAsync), preset, notify);

    public Task<bool> PreviewLightingAsync(KeyboardLighting lighting) => Answer(nameof(PreviewLightingAsync), true, false, lighting);

    public Task<KeyboardLighting?> ReadLightingAsync() => Answer<KeyboardLighting?>(nameof(ReadLightingAsync), Lighting(), null);

    public Task<KeyboardProfile> GetProfileAsync() =>
        Answer(nameof(GetProfileAsync), new KeyboardProfile(true, false), new KeyboardProfile(null, null));

    public Task SetWindowsKeyEnabledAsync(bool enabled) => Got(nameof(SetWindowsKeyEnabledAsync), enabled);

    public Task SetLcdOverdriveAsync(bool on) => Got(nameof(SetLcdOverdriveAsync), on);

    public Task<bool?> GetBacklightAutoOffAsync() => Answer<bool?>(nameof(GetBacklightAutoOffAsync), false, null);

    public Task SetBacklightAutoOffAsync(bool on) => Got(nameof(SetBacklightAutoOffAsync), on);

    public Task<BatteryHealthStatus?> GetBatteryHealthAsync() =>
        Answer<BatteryHealthStatus?>(nameof(GetBatteryHealthAsync), new BatteryHealthStatus(true, true, true, false), null);

    public Task<bool> SetChargeLimitAsync(bool on) => Answer(nameof(SetChargeLimitAsync), true, false, on);

    public Task<bool> SetCalibrationAsync(bool on) => Answer(nameof(SetCalibrationAsync), true, false, on);

    public Task<UsbChargingState?> GetUsbChargingAsync() =>
        Answer<UsbChargingState?>(nameof(GetUsbChargingAsync), new UsbChargingState(true, 20), null);

    public Task<bool> SetUsbChargingAsync(bool on, int floor) => Answer(nameof(SetUsbChargingAsync), true, false, on, floor);

    public Task<bool?> GetBootAnimationAsync() => Answer<bool?>(nameof(GetBootAnimationAsync), true, null);

    public Task<bool> SetBootAnimationAsync(bool on) => Answer(nameof(SetBootAnimationAsync), true, false, on);

    public Task<BootLogoState> GetBootLogoAsync() => Answer(nameof(GetBootLogoAsync),
        new BootLogoState(true, BootLogoFormat.Gif, Gif, new PixelSize(1920, 1080)), BootLogoState.None);

    public Task<BootLogoResult> SetBootLogoAsync(byte[] image) =>
        Answer(nameof(SetBootLogoAsync), BootLogoResult.Done, BootLogoResult.ScreenUnknown, image);

    public Task<bool> RestoreBootLogoAsync() => Answer(nameof(RestoreBootLogoAsync), true, false);

    public Task<GpuMode?> GetGpuModeAsync() => Answer<GpuMode?>(nameof(GetGpuModeAsync), GpuMode.Hybrid, null);

    public Task<bool> SetGpuModeAsync(GpuMode mode) => Answer(nameof(SetGpuModeAsync), true, false, mode);

    public Task<GpuClockReading?> ReadGpuClocksAsync() => Answer<GpuClockReading?>(nameof(ReadGpuClocksAsync),
        new GpuClockReading(new ClockOffsets(105, -250), new GpuClockLimits(-1000, 1000, -1000, 1500)), null);

    public Task<IReadOnlyList<GpuProcess>> GetGpuProcessesAsync() => Answer<IReadOnlyList<GpuProcess>>(nameof(GetGpuProcessesAsync),
        [new GpuProcess(4242, "game.exe", 1536), new GpuProcess(17, "dwm.exe", null)], []);

    public Task RunRuleAsync(AutomationRule rule) => Got(nameof(RunRuleAsync), rule);

    // --- events -----------------------------------------------------------------------------

    public void RaiseTelemetryUpdated() =>
        TelemetryUpdated?.Invoke(this, Nulls ? BareTelemetry() : Populated ? PopulatedTelemetry() : Telemetry());

    public void RaiseNoticeRaised() => NoticeRaised?.Invoke(this, Nulls
        ? new AppNotification(NotificationKind.Fans, "Fans: Max")
        : new AppNotification(NotificationKind.Warning, "Fans back on Auto", "No CPU temperature to steer them by"));

    public void RaiseSettingsChanged() =>
        SettingsChanged?.Invoke(this, Nulls ? DefaultSettings() : Populated ? PopulatedSettings() : Settings());

    public void RaiseStateChanged() =>
        StateChanged?.Invoke(this, Nulls ? UnsupportedSnapshot() : Populated ? PopulatedSnapshot() : Snapshot(history: false));

    public void RaiseSessionActionRequested() =>
        SessionActionRequested?.Invoke(this, new SessionAction(Nulls ? AutomationRule.LowestRefreshRate : 144));
}

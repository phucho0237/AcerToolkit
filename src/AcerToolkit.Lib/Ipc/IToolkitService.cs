// The service and pipe follow OpenSense (https://github.com/archivesteak/opensense), GPL-3.0-or-later.
using System.Text.Json.Serialization;
using AcerToolkit.Lib.Hardware;
using AcerToolkit.Lib.Hardware.Boot;
using AcerToolkit.Lib.Monitoring;
using AcerToolkit.Lib.Platform;
using AcerToolkit.Lib.Settings;
using StreamJsonRpc;

namespace AcerToolkit.Lib.Ipc;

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

public enum EngineState
{
    /// <summary>Waiting for the firmware and probing it (at boot, WMI may take a while).</summary>
    Starting,

    Ready,

    /// <summary>No Acer gaming firmware (AcerGamingFunction) on this PC.</summary>
    Unsupported,

    Failed,
}

/// <summary>A rule's action only the signed-in user's session can carry out (the service runs in session 0).</summary>
/// <param name="RefreshRate">In Hz, or <see cref="AutomationRule.HighestRefreshRate"/> / <see cref="AutomationRule.LowestRefreshRate"/>.</param>
public sealed record SessionAction(int RefreshRate);

/// <summary>The Windows key lock and LCD overdrive, from the gaming profile; null where the firmware doesn't say.</summary>
public sealed record KeyboardProfile(bool? WinKeyEnabled, bool? Overdrive);

/// <summary>Each control-loop tick: the sensors and what the engine does with the fans.</summary>
public sealed record Telemetry
{
    public SensorSnapshot Sensors { get; init; } = new();
    public OperatingMode? PowerMode { get; init; }

    /// <summary>Anti-throttle is holding the fans at full speed.</summary>
    public bool AntiThrottle { get; init; }

    /// <summary>The boost each fan was last given on Custom (Custom and Curve); null on Auto or Max.</summary>
    public int? CpuBoost { get; init; }
    public int? GpuBoost { get; init; }

    /// <summary>Quiet keeps the fans on Auto, as NitroSense does (OpenSense's fan lock).</summary>
    public bool QuietLock { get; init; }

    /// <summary>The fans were handed back to Auto: boosting without a CPU temperature is flying blind.</summary>
    public bool Failsafe { get; init; }

    public bool? OnAc { get; init; }
    public ClockOffsets? AppliedGpuClocks { get; init; }
    public bool GpuClocksUnsupported { get; init; }

    [JsonIgnore]
    public int? this[FanId fan] => fan == FanId.Cpu ? CpuBoost : GpuBoost;
}

/// <summary>Everything a client needs when it connects.</summary>
public sealed record EngineSnapshot
{
    public int ProtocolVersion { get; init; } = ToolkitPipe.ProtocolVersion;
    public string EngineVersion { get; init; } = "";
    public EngineState State { get; init; }
    public string? Error { get; init; }
    public MachineInfo? Machine { get; init; }
    public DeviceCapabilities Capabilities { get; init; } = DeviceCapabilities.None;
    public OperatingMode? PowerMode { get; init; }
    public MachineSettings Settings { get; init; } = new();
    public Telemetry? Latest { get; init; }

    /// <summary>The last five minutes of sensor readings, one a second (the Fans page's chart).</summary>
    public IReadOnlyList<SensorSnapshot> History { get; init; } = [];

    public bool PawnIOInstalled { get; init; }
}

/// <summary>
/// What the engine offers its clients: OpenSense's IOpenSenseService for Acer Toolkit. The app reaches it over the service's
/// named pipe (<see cref="ToolkitPipe"/>); a portable copy hosts the engine itself.
/// </summary>
[JsonRpcContract]
public partial interface IToolkitService
{
    /// <summary>After every control-loop tick (once a second).</summary>
    event EventHandler<Telemetry>? TelemetryUpdated;

    /// <summary>Something worth an OSD.</summary>
    event EventHandler<AppNotification>? NoticeRaised;

    /// <summary>The machine settings changed (from any client, a key, or a rule), so every client can stay in step.</summary>
    event EventHandler<MachineSettings>? SettingsChanged;

    /// <summary>The engine's state changed: started, the power mode changed, a rule ran.</summary>
    event EventHandler<EngineSnapshot>? StateChanged;

    /// <summary>A rule wants something only the user's session can do.</summary>
    event EventHandler<SessionAction>? SessionActionRequested;

    Task<EngineSnapshot> GetSnapshotAsync();

    /// <summary>Stores new machine settings and applies what changed (fans, rules, GPU clocks).</summary>
    Task SetSettingsAsync(MachineSettings settings);

    /// <summary>Brings over the settings 1.0 kept in a user's folder, once, and applies them.</summary>
    Task<bool> ImportSettingsAsync(MachineSettings settings);

    Task ResetSettingsAsync();

    // Power mode
    Task<OperatingMode?> ReadPowerModeAsync();
    Task SetPowerModeAsync(OperatingMode mode);
    Task CyclePowerModeAsync();

    // Fans
    Task SetFanModeAsync(FanMode mode, bool notify);
    Task<bool?> GetCoolBoostAsync();
    Task SetCoolBoostAsync(bool on);

    // Keyboard
    Task ApplyKeyboardPresetAsync(int preset, bool notify);

    /// <summary>Shows <paramref name="lighting"/> without saving it (the Keyboard page while a preset is edited).</summary>
    Task<bool> PreviewLightingAsync(KeyboardLighting lighting);

    Task<KeyboardLighting?> ReadLightingAsync();
    Task<KeyboardProfile> GetProfileAsync();
    Task SetWindowsKeyEnabledAsync(bool enabled);
    Task SetLcdOverdriveAsync(bool on);
    Task<bool?> GetBacklightAutoOffAsync();
    Task SetBacklightAutoOffAsync(bool on);

    // Battery
    Task<BatteryHealthStatus?> GetBatteryHealthAsync();
    Task<bool> SetChargeLimitAsync(bool on);
    Task<bool> SetCalibrationAsync(bool on);
    Task<UsbChargingState?> GetUsbChargingAsync();
    Task<bool> SetUsbChargingAsync(bool on, int floor);

    // System
    Task<bool?> GetBootAnimationAsync();
    Task<bool> SetBootAnimationAsync(bool on);
    Task<BootLogoState> GetBootLogoAsync();

    /// <summary>The picture's bytes: the service never opens a path a client names.</summary>
    Task<BootLogoResult> SetBootLogoAsync(byte[] image);

    Task<bool> RestoreBootLogoAsync();
    Task<GpuMode?> GetGpuModeAsync();
    Task<bool> SetGpuModeAsync(GpuMode mode);

    // GPU
    Task<GpuClockReading?> ReadGpuClocksAsync();
    Task<IReadOnlyList<GpuProcess>> GetGpuProcessesAsync();

    // Automation
    Task RunRuleAsync(AutomationRule rule);
}

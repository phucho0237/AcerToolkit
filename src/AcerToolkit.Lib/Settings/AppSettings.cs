using AcerToolkit.Lib.Monitoring;
using System.Text.Json;
using System.Text.Json.Serialization;
using AcerToolkit.Lib.Hardware;

namespace AcerToolkit.Lib.Settings;

public enum AppTheme
{
    System,
    Light,
    Dark,
}

public enum TemperatureUnit
{
    Celsius,
    Fahrenheit,
}

/// <summary>How the fans are driven.</summary>
public enum FanMode
{
    /// <summary>The embedded controller's own curve.</summary>
    Auto,

    /// <summary>Full speed.</summary>
    Max,

    /// <summary>A fixed boost over Auto for each fan.</summary>
    Custom,

    /// <summary>A boost that follows a temperature curve drawn by the user (driven by Acer Toolkit while it runs).</summary>
    Curve,
}

/// <summary>A point of a fan curve: at <see cref="Temperature"/> °C the fan gets <see cref="Boost"/> % over Auto.</summary>
public sealed record CurvePoint(int Temperature, int Boost);

public sealed class FanSettings
{
    public FanMode Mode { get; set; } = FanMode.Auto;
    public int CpuBoost { get; set; } = 30;
    public int GpuBoost { get; set; } = 30;
    public List<CurvePoint> CpuCurve { get; set; } = DefaultCurve();
    public List<CurvePoint> GpuCurve { get; set; } = DefaultCurve();

    /// <summary>Full speed as the CPU nears its throttling point (whatever the mode but Max).</summary>
    public bool AntiThrottle { get; set; } = true;

    public int AntiThrottleCpuTemperature { get; set; } = 92;
    public int AntiThrottleGpuTemperature { get; set; } = 85;

    public static List<CurvePoint> DefaultCurve() =>
    [
        new(40, 0), new(50, 0), new(60, 10), new(70, 30), new(80, 60), new(90, 100),
    ];
}

/// <summary>A keyboard lighting setup.</summary>
public sealed class KeyboardLighting
{
    public KeyboardEffect Effect { get; set; } = KeyboardEffect.Static;
    public int Speed { get; set; } = 4;
    public int Brightness { get; set; } = 100;
    public KeyboardDirection Direction { get; set; } = KeyboardDirection.Right;
    public string Color { get; set; } = "#FF2D55";
    public string[] ZoneColors { get; set; } = ["#FF2D55", "#FF2D55", "#FF2D55", "#FF2D55"];

    public KeyboardLighting Clone() => new()
    {
        Effect = Effect, Speed = Speed, Brightness = Brightness, Direction = Direction, Color = Color,
        ZoneColors = [.. ZoneColors],
    };
}

public sealed class KeyboardSettings
{
    /// <summary>Lighting is applied from these settings at start and after sleep.</summary>
    public bool ApplyOnStartup { get; set; } = true;

    /// <summary>0 = Off, 1..4 = the presets.</summary>
    public int ActivePreset { get; set; } = 1;

    public List<KeyboardLighting> Presets { get; set; } =
    [
        new() { Color = "#FF2D55", ZoneColors = ["#FF2D55", "#FF2D55", "#FF2D55", "#FF2D55"] },
        new() { Color = "#00B4FF", ZoneColors = ["#00B4FF", "#6A5BFF", "#C13BFF", "#FF2DA8"] },
        new() { Effect = KeyboardEffect.Wave, Speed = 4 },
        new() { Effect = KeyboardEffect.Breathing, Speed = 3, Color = "#00FF88" },
    ];
}

public enum AutomationTrigger
{
    AcConnected,
    AcDisconnected,
    AppStarted,
    AppClosed,
    Startup,
    Resume,
}

/// <summary>When <see cref="Trigger"/> happens, apply every action that is set.</summary>
public sealed class AutomationRule
{
    /// <summary><see cref="RefreshRate"/> values that pick the screen's own highest or lowest rate.</summary>
    public const int HighestRefreshRate = 0, LowestRefreshRate = -1;

    public Guid Id { get; set; } = Guid.NewGuid();
    public bool Enabled { get; set; } = true;
    public string Name { get; set; } = "";
    public AutomationTrigger Trigger { get; set; }

    /// <summary>For <see cref="AutomationTrigger.AppStarted"/> / <see cref="AutomationTrigger.AppClosed"/>: process names, e.g. "game.exe".</summary>
    public List<string> Processes { get; set; } = [];

    public OperatingMode? PowerMode { get; set; }
    public FanMode? FanMode { get; set; }
    public int? KeyboardPreset { get; set; }
    /// <summary>In Hz, or <see cref="HighestRefreshRate"/> / <see cref="LowestRefreshRate"/> for whatever the screen offers.</summary>
    public int? RefreshRate { get; set; }
    public bool? LcdOverdrive { get; set; }
    public bool? CoolBoost { get; set; }
    public bool? ChargeLimit { get; set; }
    public Guid? PowerPlan { get; set; }
}

/// <summary>
/// Overclocking the NVIDIA GPU: clock offsets for each power mode, as in OpenSense and Acer's software. Off leaves the
/// clocks to the driver, and to tools such as MSI Afterburner.
/// </summary>
public sealed class GpuOverclockSettings
{
    public bool Enabled { get; set; }

    public Dictionary<OperatingMode, ClockOffsets> Modes { get; set; } = [];

    /// <summary>The driver's limits, last time it was asked.</summary>
    public GpuClockLimits? Limits { get; set; }
}

public sealed class AppSettings
{
    public GpuOverclockSettings GpuOverclock { get; set; } = new();

    // Appearance and behaviour
    public AppTheme Theme { get; set; } = AppTheme.System;
    public TemperatureUnit TemperatureUnit { get; set; } = TemperatureUnit.Celsius;
    public bool MinimizeToTrayOnClose { get; set; } = true;
    public bool StartMinimized { get; set; }
    public bool Autostart { get; set; }
    public bool ShowOsd { get; set; } = true;
    public bool CompactDashboard { get; set; }

    // Updates
    /// <summary>Automatic updates: asks GitHub at each start (and once a day) and offers a newer release.</summary>
    public bool CheckForUpdates { get; set; } = true;
    public bool IncludeBetaUpdates { get; set; }

    /// <summary>"Skip this version": no prompt for this one; a newer one is offered again.</summary>
    public string? SkippedUpdate { get; set; }

    // Keys
    public bool ModeKeyCyclesPowerMode { get; set; } = true;
    public bool NitroSenseKeyOpensApp { get; set; } = true;
    public List<OperatingMode> ModeKeyCycle { get; set; } = [OperatingMode.Quiet, OperatingMode.Balanced, OperatingMode.Performance];

    // Sensors
    /// <summary>Off by default: PawnIO is a kernel driver the user installs and turns on themselves.</summary>
    public bool UsePawnIO { get; set; }
    public bool UseNvidiaSensors { get; set; } = true;

    // Power
    public OperatingMode? PowerMode { get; set; }
    public bool SyncWindowsPowerMode { get; set; } = true;
    public Dictionary<OperatingMode, Guid> PowerPlanForMode { get; set; } = [];

    // Fans and lighting
    public FanSettings Fans { get; set; } = new();
    public KeyboardSettings Keyboard { get; set; } = new();

    // Automation
    /// <summary>Which one-time fixes to saved settings have run (see <see cref="SettingsStore"/>).</summary>
    public int SettingsVersion { get; set; }

    public bool AutomationEnabled { get; set; } = true;
    public List<AutomationRule> Automation { get; set; } =
    [
        new() { Name = "Plugged in", Trigger = AutomationTrigger.AcConnected, Enabled = false, PowerMode = OperatingMode.Balanced, RefreshRate = AutomationRule.HighestRefreshRate },
        new() { Name = "On battery", Trigger = AutomationTrigger.AcDisconnected, Enabled = false, PowerMode = OperatingMode.Quiet, RefreshRate = AutomationRule.LowestRefreshRate },
    ];
}

/// <summary>Loads and saves <see cref="AppSettings"/> as JSON in %LocalAppData%\AcerToolkit\settings.json.</summary>
public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly object _gate = new();

    public string FilePath { get; }

    public AppSettings Settings { get; private set; }

    /// <summary>No settings file existed at start: nothing has been chosen yet.</summary>
    public bool IsFirstRun { get; }

    public event Action? Saved;

    public SettingsStore(string? path = null)
    {
        FilePath = path ?? Path.Combine(Log.Directory, "settings.json");
        IsFirstRun = !File.Exists(FilePath);
        Settings = Load(out var loaded);
        if (!loaded)
            Settings.SettingsVersion = CurrentVersion; // defaults are already current; nothing to write until something changes
        else if (Migrate(Settings))
            Save();
    }

    public const int CurrentVersion = 2;

    /// <summary>
    /// One-time fixes to settings saved by older versions. 2: the shipped "Plugged in" rule didn't undo the "On battery"
    /// rule's 60 Hz, so the screen stayed at 60 Hz on AC (issue #1); it now goes back to the highest rate.
    /// </summary>
    private static bool Migrate(AppSettings settings)
    {
        if (settings.SettingsVersion >= CurrentVersion)
            return false;
        if (settings.SettingsVersion < 2)
        {
            var lowers = settings.Automation.Where(r => r.Trigger == AutomationTrigger.AcDisconnected && r.RefreshRate is not null).ToList();
            foreach (var rule in settings.Automation.Where(r => r.Trigger == AutomationTrigger.AcConnected && r.Name == "Plugged in" && r.RefreshRate is null))
            {
                // An enabled "Plugged in" rule changes only if an enabled rule lowers the rate; a disabled one takes the new default.
                if (lowers.Any(r => r.Enabled) || !rule.Enabled && lowers.Count > 0)
                    rule.RefreshRate = AutomationRule.HighestRefreshRate;
            }
        }
        settings.SettingsVersion = CurrentVersion;
        return true;
    }

    /// <summary>Reads settings.json. <paramref name="loaded"/> is false when there is none or it can't be read: then the file must not be overwritten.</summary>
    private AppSettings Load(out bool loaded)
    {
        loaded = false;
        try
        {
            if (File.Exists(FilePath) && JsonSerializer.Deserialize<AppSettings>(ReadWithRetry(FilePath), Options) is { } settings)
            {
                loaded = true;
                return settings;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            Log.Write("Settings could not be read; starting from defaults", ex);
            try
            {
                File.Copy(FilePath, FilePath + ".broken", overwrite: true);
            }
            catch (IOException)
            {
            }
        }
        return new();
    }

    /// <summary>Another program (antivirus, backup) may hold the file for a moment at sign-in: try a few times before giving up.</summary>
    private static string ReadWithRetry(string path)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return File.ReadAllText(path);
            }
            catch (IOException) when (attempt < 5 && File.Exists(path))
            {
                Thread.Sleep(200);
            }
        }
    }

    public void Save()
    {
        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                var temp = FilePath + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(Settings, Options));
                File.Move(temp, FilePath, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Write("Settings could not be saved", ex);
                return;
            }
        }
        Saved?.Invoke();
    }

    /// <summary>Changes the settings and saves them.</summary>
    public void Update(Action<AppSettings> change)
    {
        lock (_gate)
            change(Settings);
        Save();
    }

    public void Reset()
    {
        lock (_gate)
            Settings = new();
        Save();
    }
}

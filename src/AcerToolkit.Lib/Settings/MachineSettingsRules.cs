using AcerToolkit.Lib.Hardware;

namespace AcerToolkit.Lib.Settings;

public sealed partial class MachineSettings
{
    /// <summary>The most automatic actions kept, and the most apps one action watches.</summary>
    public const int MaxRules = 100, MaxProcesses = 50;

    /// <summary>
    /// Puts every value back in the range the app offers: settings come from a file and from any app on the pipe, and the
    /// service runs them as SYSTEM every second. Missing parts get their defaults; numbers are clamped (as the pages' sliders
    /// are); values no version writes (an unknown mode, a broken rule) are dropped.
    /// </summary>
    public void Normalize()
    {
        var defaults = new MachineSettings();

        if (PowerMode is { } mode && !Enum.IsDefined(mode))
            PowerMode = null;
        PowerPlanForMode = (PowerPlanForMode ?? []).Where(p => Enum.IsDefined(p.Key)).ToDictionary(p => p.Key, p => p.Value);

        Fans ??= new FanSettings();
        Fans.Normalize();
        Keyboard ??= new KeyboardSettings();
        Keyboard.Normalize();

        GpuOverclock ??= new GpuOverclockSettings();
        GpuOverclock.Modes = (GpuOverclock.Modes ?? [])
            .Where(m => Enum.IsDefined(m.Key) && m.Value is not null)
            .ToDictionary(m => m.Key, m => m.Value);

        ModeKeyCycle = (ModeKeyCycle ?? defaults.ModeKeyCycle).Where(Enum.IsDefined).Distinct().ToList();

        Automation = (Automation ?? [])
            .Where(r => r is not null && Enum.IsDefined(r.Trigger))
            .Take(MaxRules)
            .ToList();
        foreach (var rule in Automation)
            rule.Normalize();
    }
}

public sealed partial class FanSettings
{
    /// <summary>The fan curve editor's range and number of points.</summary>
    public const int MinTemperature = 30, MaxTemperature = 100, MinPoints = 2, MaxPoints = 12;

    public void Normalize()
    {
        if (!Enum.IsDefined(Mode))
            Mode = FanMode.Auto;
        CpuBoost = Math.Clamp(CpuBoost, 0, 100);
        GpuBoost = Math.Clamp(GpuBoost, 0, 100);
        CpuCurve = Curve(CpuCurve);
        GpuCurve = Curve(GpuCurve);
        // The Fans page's sliders.
        AntiThrottleCpuTemperature = Math.Clamp(AntiThrottleCpuTemperature, 70, 98);
        AntiThrottleGpuTemperature = Math.Clamp(AntiThrottleGpuTemperature, 65, 92);
    }

    private static List<CurvePoint> Curve(List<CurvePoint>? curve)
    {
        var points = (curve ?? [])
            .Where(p => p is not null)
            .Select(p => new CurvePoint(Math.Clamp(p.Temperature, MinTemperature, MaxTemperature), Math.Clamp(p.Boost, 0, 100)))
            .OrderBy(p => p.Temperature)
            .Take(MaxPoints)
            .ToList();
        return points.Count >= MinPoints ? points : DefaultCurve();
    }
}

public sealed partial class KeyboardLighting
{
    public void Normalize()
    {
        if (!Enum.IsDefined(Effect))
            Effect = KeyboardEffect.Static;
        Speed = Math.Clamp(Speed, 1, 9);
        Brightness = Math.Clamp(Brightness, 0, 100);
        if (!Enum.IsDefined(Direction))
            Direction = KeyboardDirection.Right;
        Color = IsColor(Color) ? Color : RgbColor.White.ToHex();
        var zones = ZoneColors ?? [];
        ZoneColors = [.. Enumerable.Range(0, 4).Select(i => i < zones.Length && IsColor(zones[i]) ? zones[i] : Color)];
    }

    private static bool IsColor(string? hex) =>
        hex is { Length: 7 } && hex[0] == '#' && hex.AsSpan(1).IndexOfAnyExcept("0123456789abcdefABCDEF") < 0;
}

public sealed partial class KeyboardSettings
{
    public const int PresetCount = 4;

    public void Normalize()
    {
        var defaults = new KeyboardSettings().Presets;
        var presets = (Presets ?? []).Take(PresetCount).ToList();
        for (var i = 0; i < PresetCount; i++)
        {
            if (i >= presets.Count)
                presets.Add(defaults[i]);
            else if (presets[i] is null)
                presets[i] = defaults[i];
            presets[i].Normalize();
        }
        Presets = presets;
        ActivePreset = Math.Clamp(ActivePreset, 0, PresetCount);
    }
}

public sealed partial class AutomationRule
{
    /// <summary>Longer than any name the Actions page lets you type, and than any path.</summary>
    private const int MaxText = 260;

    public void Normalize()
    {
        Name = Shorten(Name ?? "");
        Processes = (Processes ?? [])
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(Shorten)
            .Take(MachineSettings.MaxProcesses)
            .ToList();
        if (PowerMode is { } mode && !Enum.IsDefined(mode))
            PowerMode = null;
        if (FanMode is { } fan && !Enum.IsDefined(fan))
            FanMode = null;
        if (KeyboardPreset is { } preset && preset is < 0 or > KeyboardSettings.PresetCount)
            KeyboardPreset = null;
        if (RefreshRate is { } hz && hz is < LowestRefreshRate or > 1000)
            RefreshRate = null;
    }

    private static string Shorten(string text) => text.Length > MaxText ? text[..MaxText] : text;
}

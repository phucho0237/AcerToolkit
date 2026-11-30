// Adapted from OpenSense (https://github.com/archivesteak/opensense), GPL-3.0-or-later.
using static AcerToolkit.Lib.Hardware.AcerProtocol;

namespace AcerToolkit.Lib.Hardware;

/// <summary>
/// Typed access to the Acer gaming firmware of the Nitro 5 AN515-57. Reads return <c>null</c> and writes return
/// <c>false</c> when the firmware rejects a call, so unsupported features degrade instead of throwing. Access-denied is
/// the one error that propagates, because it means the whole app needs elevation.
/// </summary>
public sealed class AcerDevice(IWmiTransport transport)
{
    /// <summary>Firmware settle time Acer's service waits after lighting writes.</summary>
    private static readonly TimeSpan LightingSettle = TimeSpan.FromMilliseconds(30);

    public IWmiTransport Transport { get; } = transport;

    public bool IsPresent => Transport.IsClassAvailable(GamingClass);

    // --- sensors ---------------------------------------------------------------------------

    public int? ReadSensor(SensorId id) =>
        Get(GamingClass, "GetGamingSysInfo", SensorReadInput(id)) is { } output ? SensorValue(output) : null;

    // --- fans ------------------------------------------------------------------------------

    public bool SetFanBehavior(params (FanChannel Fan, FanBehavior Behavior)[] settings) =>
        settings.Length > 0 && Set(GamingClass, "SetGamingFanBehavior", FanBehaviorInput(settings));

    public bool SetFanSpeed(FanChannel fan, int percent) =>
        Set(GamingClass, "SetGamingFanSpeed", FanSpeedInput(fan, percent));

    public FanBehavior? GetFanBehavior(FanChannel fan) =>
        Get(GamingClass, "GetGamingFanBehavior", FanBehaviorQuery(fan)) is { } output ? FanBehaviorValue(output, fan) : null;

    public int? GetFanBoost(FanChannel fan) =>
        Get(GamingClass, "GetGamingFanSpeed", FanBoostQuery(fan)) is { } output && FanBoostValue(output) is <= 100 and var b ? b : null;

    // --- CoolBoost -------------------------------------------------------------------------

    public bool? GetCoolBoost() =>
        Get(ActionClass, "GetFunction", CoolBoostGetInput) is { } output ? CoolBoostValue(output) : null;

    public bool SetCoolBoost(bool on) => Set(ActionClass, "SetFunction", CoolBoostSetInput(on));

    // --- battery and USB charging ----------------------------------------------------------

    public BatteryHealthStatus? GetBatteryHealth() =>
        Call(BatteryClass, "GetBatteryHealthControlStatus", BatteryProtocol.StatusArguments()) is { } outputs
            ? BatteryProtocol.DecodeStatus(outputs)
            : null;

    public bool SetBatteryFunction(BatteryFunction function, bool on) =>
        Call(BatteryClass, "SetBatteryHealthControl", BatteryProtocol.SetArguments(function, on)) is { } outputs
        && BatteryProtocol.SetSucceeded(outputs);

    public bool? GetBatteryBoost() =>
        Get(GamingClass, "GetGamingSysInfo", BatteryStatusQuery) is { } output ? BatteryBoostValue(output) : null;

    public UsbChargingState? GetUsbCharging() =>
        Get(ActionClass, "GetFunction", UsbChargingQuery) is { } output ? UsbChargingValue(output) : null;

    public bool SetUsbCharging(bool on, int floor) =>
        UsbChargingFloors.Contains(floor) && Set(ActionClass, "SetFunction", UsbChargingInput(on, floor));

    // --- operating mode / GPU mode ---------------------------------------------------------

    public OperatingMode? GetOperatingMode() =>
        GetMisc(MiscSetting.OperatingMode) is { } v && Enum.IsDefined((OperatingMode)v) ? (OperatingMode)v : null;

    /// <summary>
    /// The AN515-57 (V1.17) moves the Intel DTT profile index from where it is (Quiet one down, Performance one up, Turbo
    /// two up) and only Balanced sets it, so every mode goes out from Balanced; a failed reset leaves the target unsent.
    /// </summary>
    public bool SetOperatingMode(OperatingMode mode)
    {
        if (mode != OperatingMode.Balanced && !SetMisc(MiscSetting.OperatingMode, (byte)OperatingMode.Balanced))
            return false;
        return SetMisc(MiscSetting.OperatingMode, (byte)mode);
    }

    public IReadOnlyList<OperatingMode>? GetSupportedOperatingModes() =>
        Get(GamingClass, "GetGamingMiscSetting", MiscGetInput(MiscSetting.SupportedOperatingModes)) is { } output
            ? DecodeOperatingModeMask(output)
            : null;

    public GpuMode? GetGpuMode() =>
        GetMisc(MiscSetting.GpuMode) is { } v && Enum.IsDefined((GpuMode)v) ? (GpuMode)v : null;

    /// <summary>Takes effect after a reboot.</summary>
    public bool SetGpuMode(GpuMode mode) =>
        Raw(GamingClass, "SetGamingMiscSetting", MiscSetInput(MiscSetting.GpuMode, (byte)mode)) is { } output && Status(output) is 0 or 8;

    public bool? GetBootAnimation() => GetMisc(MiscSetting.BootAnimation) switch
    {
        0 => false,
        1 => true,
        _ => null,
    };

    public bool SetBootAnimation(bool on) => SetMisc(MiscSetting.BootAnimation, on ? (byte)1 : (byte)0);

    public bool? GetCustomBootLogo() => GetMisc(MiscSetting.CustomBootLogo) switch
    {
        0 => false,
        1 => true,
        _ => null,
    };

    public bool SetCustomBootLogo(bool on) => SetMisc(MiscSetting.CustomBootLogo, on ? (byte)1 : (byte)0);

    public byte? GetMisc(MiscSetting setting) =>
        Get(GamingClass, "GetGamingMiscSetting", MiscGetInput(setting)) is { } output ? MiscValue(output) : null;

    public bool SetMisc(MiscSetting setting, byte value) =>
        Set(GamingClass, "SetGamingMiscSetting", MiscSetInput(setting, value));

    // --- keyboard lighting -----------------------------------------------------------------

    /// <param name="payload">The 16-byte record (<see cref="KeyboardProtocol.BacklightPayload"/>).</param>
    public bool SetKeyboardBacklight(byte[] payload)
    {
        var ok = SetArray(GamingClass, "SetGamingKBBacklight", payload);
        Thread.Sleep(LightingSettle);
        return ok;
    }

    /// <summary>The current backlight record, or null. The AN515-57's method takes no input.</summary>
    public byte[]? GetKeyboardBacklight()
    {
        try
        {
            var result = Transport.InvokeArray(GamingClass, "GetGamingKBBacklight", null);
            return IsOk(result.Status) && result.Data is { Length: >= 8 } data ? data : null;
        }
        catch (AcerWmiAccessDeniedException)
        {
            throw;
        }
        catch (AcerWmiException)
        {
            return null;
        }
    }

    public bool SetZoneColor(int zone, RgbColor color)
    {
        var ok = Set(GamingClass, "SetGamingRgbKb", KeyboardProtocol.ZoneColorInput(zone, color));
        Thread.Sleep(LightingSettle);
        return ok;
    }

    /// <summary>Switches the keyboard's zones on or off (<c>SetGamingLED</c>), as OpenSense does before a static colour.</summary>
    public bool SetZonesEnabled(IReadOnlyList<bool> zonesOn)
    {
        var ok = Set(GamingClass, "SetGamingLED", KeyboardProtocol.ZoneEnableInput(zonesOn));
        Thread.Sleep(LightingSettle);
        return ok;
    }

    public RgbColor? GetZoneColor(int zone) =>
        Get(GamingClass, "GetGamingRgbKb", KeyboardProtocol.ZoneColorQuery(zone)) is { } output ? KeyboardProtocol.ZoneColorValue(output) : null;

    // --- keyboard / display settings ------------------------------------------------------

    /// <summary>(brightness %, auto-off seconds) or null.</summary>
    public (int Brightness, int TimeoutSeconds)? GetBacklightTimeout() =>
        Get(ActionClass, "GetFunction", KeyboardProtocol.BacklightTimeoutQuery(KeyboardProtocol.BacklightHotkey)) is { } output
            ? (KeyboardProtocol.BacklightBrightnessValue(output), KeyboardProtocol.BacklightTimeoutValue(output))
            : null;

    public bool SetBacklightTimeout(int brightness, int timeoutSeconds) =>
        Set(ActionClass, "SetFunction", KeyboardProtocol.BacklightTimeoutInput(KeyboardProtocol.BacklightHotkey, brightness, timeoutSeconds));

    public ulong? GetGamingProfile() => Get(GamingClass, "GetGamingProfile", KeyboardProtocol.ProfileQuery);

    public bool SetWindowsKeyEnabled(bool enabled) => Set(GamingClass, "SetGamingProfile", KeyboardProtocol.WindowsKeyInput(enabled));

    public bool SetLcdOverdrive(bool on) => Set(GamingClass, "SetGamingProfile", KeyboardProtocol.LcdOverdriveInput(on));

    // --- raw access ------------------------------------------------------------------------

    /// <summary>Raw output of a call, or <c>null</c> if the call threw. Status is not checked.</summary>
    public ulong? Raw(string className, string method, ulong input)
    {
        try
        {
            return Transport.Invoke(className, method, input);
        }
        catch (AcerWmiAccessDeniedException)
        {
            throw;
        }
        catch (AcerWmiException)
        {
            return null;
        }
    }

    /// <summary>Outputs of a call with named parameters, or <c>null</c> if the call threw.</summary>
    public WmiOutputs? Call(string className, string method, params WmiArgument[] inputs)
    {
        try
        {
            return Transport.InvokeNamed(className, method, inputs);
        }
        catch (AcerWmiAccessDeniedException)
        {
            throw;
        }
        catch (AcerWmiException)
        {
            return null;
        }
    }

    private ulong? Get(string className, string method, ulong input) =>
        Raw(className, method, input) is { } output && IsOk(output) ? output : null;

    private bool Set(string className, string method, ulong input) =>
        Raw(className, method, input) is { } output && IsOk(output);

    private bool SetArray(string className, string method, byte[] input)
    {
        try
        {
            return IsOk(Transport.InvokeArray(className, method, input).Status);
        }
        catch (AcerWmiAccessDeniedException)
        {
            throw;
        }
        catch (AcerWmiException)
        {
            return false;
        }
    }
}

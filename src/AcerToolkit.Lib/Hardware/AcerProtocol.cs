// Adapted from OpenSense (https://github.com/archivesteak/opensense), GPL-3.0-or-later.
namespace AcerToolkit.Lib.Hardware;

/// <summary>Bit-level encoding of the Acer gaming WMI interface (as measured on the Nitro 5 AN515-57). Pure functions.</summary>
public static class AcerProtocol
{
    public const string GamingClass = "AcerGamingFunction";
    public const string ActionClass = "APGeAction";

    /// <summary>Battery charge limit and calibration; its methods take named parameters (see <see cref="BatteryProtocol"/>).</summary>
    public const string BatteryClass = "BatteryControl";

    /// <summary>The firmware's event class (see <see cref="FirmwareEvent"/>).</summary>
    public const string EventClass = "APGeEvent";

    /// <summary>Bits 0-7 of every output are a status code; 0 is success.</summary>
    public static byte Status(ulong output) => (byte)(output & 0xFF);

    public static bool IsOk(ulong output) => Status(output) == 0;

    // --- sensors ---------------------------------------------------------------------------

    public const uint SupportedSensorsQuery = 0x00;

    public static uint SensorReadInput(SensorId id) => 0x01u | ((uint)id << 8);

    public static int SensorValue(ulong output) => (int)((output >> 8) & 0xFFFF);

    // --- fans ------------------------------------------------------------------------------

    /// <summary>Each fan's behaviour sits at bits <c>16 + 2 × group bit</c> (CPU 16–17, GPU 22–23).</summary>
    public static ulong FanBehaviorInput(IEnumerable<(FanChannel Fan, FanBehavior Behavior)> settings)
    {
        ulong mask = 0, modes = 0;
        foreach (var (fan, behavior) in settings)
        {
            mask |= 1UL << fan.GroupBit;
            modes |= (ulong)behavior << (16 + 2 * fan.GroupBit);
        }
        return mask | modes;
    }

    /// <summary>
    /// <c>SetGamingFanSpeed</c> for a fan on Custom. The percentage is a boost over Auto: the firmware keeps its own curve
    /// and moves the fan that far towards full speed (0 % = Auto, 100 % = Max; on the AN515-57 Custom 40 % turned Auto's
    /// 3890 rpm into 4690 of 5880).
    /// </summary>
    public static ulong FanSpeedInput(FanChannel fan, int percent) =>
        fan.SpeedId | ((ulong)Math.Clamp(percent, 0, 100) << 8);

    /// <summary>The EC's resolution on the AN515-57: 0–9 % boosts nothing, 95 % acts as 90 %.</summary>
    public const int FanSpeedStep = 10;

    public static int NearestFanSpeed(int percent) =>
        (int)Math.Round(Math.Clamp(percent, 0, 100) / (double)FanSpeedStep, MidpointRounding.AwayFromZero) * FanSpeedStep;

    public static uint FanBehaviorQuery(FanChannel fan) => 1u << fan.GroupBit;

    public static FanBehavior? FanBehaviorValue(ulong output, FanChannel fan) =>
        ((output >> (8 + 2 * fan.GroupBit)) & 0x3) is var v and >= 1 and <= 3 ? (FanBehavior)v : null;

    public static uint FanBoostQuery(FanChannel fan) => fan.SpeedId;

    public static int FanBoostValue(ulong output) => (int)((output >> 8) & 0xFF);

    // --- CoolBoost (APGeAction function 7) -------------------------------------------------

    public const uint CoolBoostGetInput = 0x0207;

    public static ulong CoolBoostSetInput(bool on) => 0x07UL | ((on ? 1UL : 0UL) << 16);

    public static bool CoolBoostValue(ulong output) => ((output >> 8) & 0xFF) == 1;

    // --- power-off USB charging (APGeAction function 4) ------------------------------------

    public const uint UsbChargingQuery = 0x04;

    /// <summary>Battery levels at which charging over USB stops while the laptop is off.</summary>
    public static IReadOnlyList<int> UsbChargingFloors { get; } = [10, 20, 30];

    public const int DefaultUsbChargingFloor = 30;

    private const byte UsbChargingOn = 0x0F, UsbChargingOff = 0x1F;

    public static ulong UsbChargingInput(bool on, int floor) =>
        UsbChargingQuery | ((ulong)(on ? UsbChargingOn : UsbChargingOff) << 8) | ((ulong)floor << 16);

    /// <summary>Only state 0x0F is on. The AN515-57 answers 0x6400 until it is first set: state 0x64, no floor.</summary>
    public static UsbChargingState UsbChargingValue(ulong output) => new(
        ((output >> 8) & 0xFF) == UsbChargingOn,
        (int)((output >> 16) & 0xFF) is var floor && UsbChargingFloors.Contains(floor) ? floor : null);

    // --- battery status (GetGamingSysInfo 0x02) ---------------------------------------------

    public const uint BatteryStatusQuery = 0x02;

    /// <summary>The battery-boost flag, byte 5: 1 while the battery can add to the adapter's power.</summary>
    public static bool BatteryBoostValue(ulong output) => ((output >> 40) & 0xFF) == 1;

    // --- misc settings ---------------------------------------------------------------------

    public static uint MiscGetInput(MiscSetting setting) => (uint)setting;

    public static ulong MiscSetInput(MiscSetting setting, byte value) => (ulong)setting | ((ulong)value << 8);

    public static byte MiscValue(ulong output) => (byte)((output >> 8) & 0xFF);

    /// <summary>Operating modes whose bit is set in a supported-modes mask (bit n = mode value n).</summary>
    public static IReadOnlyList<OperatingMode> DecodeOperatingModeMask(ulong output)
    {
        var mask = (output >> 8) & 0xFFFF;
        return Enum.GetValues<OperatingMode>().Where(m => (mask & (1UL << (int)m)) != 0).ToList();
    }
}

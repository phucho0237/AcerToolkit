using System.Runtime.InteropServices;

namespace AcerToolkit.Lib.Power;

/// <summary>Whether the adapter is plugged in and the battery's charge, from <c>GetSystemPowerStatus</c>.</summary>
public static partial class PowerSource
{
    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSystemPowerStatus(out SystemPowerStatus status);

    /// <summary>True on AC, false on battery, null when Windows doesn't know.</summary>
    public static bool? IsOnAc() =>
        GetSystemPowerStatus(out var s) ? s.ACLineStatus switch { 0 => false, 1 => true, _ => null } : null;

    public static int? BatteryPercent() =>
        GetSystemPowerStatus(out var s) && s.BatteryLifePercent <= 100 ? s.BatteryLifePercent : null;

    /// <summary>Seconds of battery left, as Windows estimates it; null on AC or when unknown.</summary>
    public static int? BatteryLifeSeconds() =>
        GetSystemPowerStatus(out var s) && s.BatteryLifeTime >= 0 ? s.BatteryLifeTime : null;

    public static bool BatterySaverOn() => GetSystemPowerStatus(out var s) && s.SystemStatusFlag == 1;
}

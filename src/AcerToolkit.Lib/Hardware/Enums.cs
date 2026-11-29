// Adapted from OpenSense (https://github.com/archivesteak/opensense), GPL-3.0-or-later.
namespace AcerToolkit.Lib.Hardware;

/// <summary>Sensor ids understood by <c>GetGamingSysInfo</c>. The AN515-57 lists CPU/system/GPU temperature and the CPU/GPU fans.</summary>
public enum SensorId : byte
{
    CpuTemperature = 1,
    CpuFanSpeed = 2,
    SystemTemperature = 3,
    GpuFanSpeed = 6,
    GpuTemperature = 10,
}

/// <summary>Per-fan behaviour as encoded by <c>SetGamingFanBehavior</c>.</summary>
public enum FanBehavior : byte
{
    Auto = 1,
    Max = 2,
    Custom = 3,
}

/// <summary>
/// Firmware operating modes (misc 0x0B). Values are the firmware encoding. On the AN515-57 the firmware hands them to
/// Intel Dynamic Tuning's CPU profiles and NVIDIA Dynamic Boost.
/// </summary>
public enum OperatingMode : byte
{
    Quiet = 0,
    Balanced = 1,
    Performance = 4,
    Turbo = 5,
}

/// <summary>GPU (MUX) mode. Values are the firmware encoding.</summary>
public enum GpuMode : byte
{
    Hybrid = 1,
    Discrete = 2,
}

/// <summary>Power-off USB charging as the firmware has it: on or off, and the battery level it stops at (null: none set).</summary>
public readonly record struct UsbChargingState(bool On, int? Floor);

/// <summary>Setting ids for <c>Get/SetGamingMiscSetting</c>.</summary>
public enum MiscSetting : byte
{
    GpuMode = 0x02,

    /// <summary>The firmware's animation and sound at power-on: 1 on, 0 off.</summary>
    BootAnimation = 0x06,

    /// <summary>The BIOS setup's switch for a custom boot logo: 1 shows the picture in \EFI\OEM, 0 hides it.</summary>
    CustomBootLogo = 0x08,

    GpuModeSupport = 0x09,
    SupportedOperatingModes = 0x0A,
    OperatingMode = 0x0B,
}

/// <summary>The fans of the AN515-57.</summary>
public enum FanId
{
    Cpu,
    Gpu,
}

// Adapted from OpenSense (https://github.com/archivesteak/opensense), GPL-3.0-or-later.
namespace AcerToolkit.Lib.Hardware;

/// <summary>A fan as the firmware addresses it: its RPM sensor, its bit in the behaviour mask and its speed id.</summary>
public sealed record FanChannel(FanId Id, string Name, SensorId RpmSensor, SensorId TemperatureSensor, int GroupBit, byte SpeedId)
{
    public static readonly FanChannel Cpu = new(FanId.Cpu, "CPU", SensorId.CpuFanSpeed, SensorId.CpuTemperature, GroupBit: 0, SpeedId: 1);
    public static readonly FanChannel Gpu = new(FanId.Gpu, "GPU", SensorId.GpuFanSpeed, SensorId.GpuTemperature, GroupBit: 3, SpeedId: 4);

    public static IReadOnlyList<FanChannel> All { get; } = [Cpu, Gpu];

    public static FanChannel Get(FanId id) => id == FanId.Cpu ? Cpu : Gpu;

    /// <summary>Highest speed the AN515-57's fans reach on Max (used to scale the RPM bars).</summary>
    public const int MaxRpm = 6000;
}

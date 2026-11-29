using System.Runtime.InteropServices;
using System.Text.Json.Serialization;

namespace AcerToolkit.Lib.Monitoring;

/// <summary>
/// Offsets added to the NVIDIA GPU's clocks, in MHz, as its driver takes them. The core offset moves the whole speed
/// curve (in 15 MHz steps); the memory offset is in double-data-rate MHz, as MSI Afterburner shows it (+100 raises the
/// memory clock by 50 MHz). From OpenSense.
/// </summary>
public sealed record ClockOffsets(int CoreMhz = 0, int MemoryMhz = 0)
{
    public static ClockOffsets None { get; } = new();

    [JsonIgnore]
    public bool IsNone => CoreMhz == 0 && MemoryMhz == 0;
}

/// <summary>The offsets the driver accepts, in MHz.</summary>
public sealed record GpuClockLimits(int CoreMin, int CoreMax, int MemoryMin, int MemoryMax)
{
    public ClockOffsets Clamp(ClockOffsets offsets) => new(
        Math.Clamp(offsets.CoreMhz, CoreMin, CoreMax),
        Math.Clamp(offsets.MemoryMhz, MemoryMin, MemoryMax));
}

/// <summary>The offsets in force and the driver's limits.</summary>
public sealed record GpuClockReading(ClockOffsets Offsets, GpuClockLimits Limits);

/// <summary>
/// The NVIDIA GPU's clock offsets through NVML: <c>nvmlDeviceGet/SetClockOffsets</c> for P0, the performance state games
/// run in (drivers from 555 on), else the older <c>nvmlDevice{Get,Set}{Gpc,Mem}ClkVfOffset</c>. The driver keeps them until
/// it restarts. Setting needs administrator rights. Asking the driver wakes a sleeping (Optimus) GPU, so callers only use
/// this while the GPU is already on. Ported from OpenSense.
/// </summary>
internal sealed unsafe class NvmlGpuClocks
{
    private const int Success = 0, NotSupported = 3;
    private const int GraphicsClock = 0, MemoryClock = 2; // nvmlClockType_t
    private const int PState0 = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct ClockOffset // nvmlClockOffset_v1_t
    {
        public uint Version;
        public int Type;
        public int PState;
        public int Offset;
        public int Min;
        public int Max;
    }

    private readonly Nvml _nvml;
    private readonly delegate* unmanaged<nint, ClockOffset*, int> _getOffsets;
    private readonly delegate* unmanaged<nint, ClockOffset*, int> _setOffsets;
    private readonly delegate* unmanaged<nint, int*, int> _getCore;
    private readonly delegate* unmanaged<nint, int*, int> _getMemory;
    private readonly delegate* unmanaged<nint, int*, int*, int> _coreRange;
    private readonly delegate* unmanaged<nint, int*, int*, int> _memoryRange;
    private readonly delegate* unmanaged<nint, int, int> _setCore;
    private readonly delegate* unmanaged<nint, int, int> _setMemory;
    private bool _legacy;

    private NvmlGpuClocks(Nvml nvml)
    {
        _nvml = nvml;
        _getOffsets = (delegate* unmanaged<nint, ClockOffset*, int>)nvml.Export("nvmlDeviceGetClockOffsets");
        _setOffsets = (delegate* unmanaged<nint, ClockOffset*, int>)nvml.Export("nvmlDeviceSetClockOffsets");
        _getCore = (delegate* unmanaged<nint, int*, int>)nvml.Export("nvmlDeviceGetGpcClkVfOffset");
        _getMemory = (delegate* unmanaged<nint, int*, int>)nvml.Export("nvmlDeviceGetMemClkVfOffset");
        _coreRange = (delegate* unmanaged<nint, int*, int*, int>)nvml.Export("nvmlDeviceGetGpcClkMinMaxVfOffset");
        _memoryRange = (delegate* unmanaged<nint, int*, int*, int>)nvml.Export("nvmlDeviceGetMemClkMinMaxVfOffset");
        _setCore = (delegate* unmanaged<nint, int, int>)nvml.Export("nvmlDeviceSetGpcClkVfOffset");
        _setMemory = (delegate* unmanaged<nint, int, int>)nvml.Export("nvmlDeviceSetMemClkVfOffset");
    }

    /// <summary>Null when the driver has neither set of calls.</summary>
    public static NvmlGpuClocks? TryOpen(Nvml nvml)
    {
        var clocks = new NvmlGpuClocks(nvml);
        return clocks._getOffsets != null || (clocks._getCore != null && clocks._coreRange != null) ? clocks : null;
    }

    /// <summary>The driver said this GPU takes no clock offsets.</summary>
    public bool Unsupported { get; private set; }

    public GpuClockReading? Read()
    {
        if (!_nvml.TryGetDevice(out var device))
            return null;
        GpuClockReading? reading = null;
        var result = _getOffsets != null ? ReadCurrent(device, out reading) : NotSupported;
        if (result == NotSupported)
            result = ReadLegacy(device, out reading);
        Unsupported = result == NotSupported;
        return result == Success ? reading : null;
    }

    public bool Write(ClockOffsets offsets) => WriteOne(GraphicsClock, offsets.CoreMhz) & WriteOne(MemoryClock, offsets.MemoryMhz);

    private bool WriteOne(int type, int offsetMhz)
    {
        if (!_nvml.TryGetDevice(out var device))
            return false;
        if (!_legacy && _setOffsets != null)
        {
            var info = Offset(type, offsetMhz);
            return _setOffsets(device, &info) == Success;
        }
        var set = type == GraphicsClock ? _setCore : _setMemory;
        return set != null && set(device, offsetMhz) == Success;
    }

    private int ReadCurrent(nint device, out GpuClockReading? reading)
    {
        reading = null;
        var core = Offset(GraphicsClock);
        var result = _getOffsets(device, &core);
        if (result != Success)
            return result;
        var memory = Offset(MemoryClock);
        if (_getOffsets(device, &memory) != Success)
            memory = default; // a GPU whose memory takes no offset
        _legacy = false;
        reading = new GpuClockReading(new ClockOffsets(core.Offset, memory.Offset), Limits(core.Min, core.Max, memory.Min, memory.Max));
        return result;
    }

    private int ReadLegacy(nint device, out GpuClockReading? reading)
    {
        reading = null;
        if (_getCore == null || _coreRange == null)
            return NotSupported;
        int core = 0, coreMin = 0, coreMax = 0;
        var result = _getCore(device, &core);
        if (result == Success)
            result = _coreRange(device, &coreMin, &coreMax);
        if (result != Success)
            return result;
        int memory = 0, memoryMin = 0, memoryMax = 0;
        if (_getMemory == null || _memoryRange == null || _getMemory(device, &memory) != Success
            || _memoryRange(device, &memoryMin, &memoryMax) != Success)
            memory = memoryMin = memoryMax = 0;
        _legacy = true;
        reading = new GpuClockReading(new ClockOffsets(core, memory), Limits(coreMin, coreMax, memoryMin, memoryMax));
        return result;
    }

    private static ClockOffset Offset(int type, int offset = 0) =>
        new() { Version = (uint)sizeof(ClockOffset) | (1u << 24), Type = type, PState = PState0, Offset = offset };

    /// <summary>A range the driver reports upside down counts as none.</summary>
    private static GpuClockLimits Limits(int coreMin, int coreMax, int memoryMin, int memoryMax) =>
        new(coreMin <= coreMax ? coreMin : 0, coreMin <= coreMax ? coreMax : 0,
            memoryMin <= memoryMax ? memoryMin : 0, memoryMin <= memoryMax ? memoryMax : 0);
}

using System.Runtime.InteropServices;

namespace AcerToolkit.Lib.Monitoring;

/// <summary>A snapshot of the discrete GPU from NVIDIA's driver.</summary>
public sealed record NvidiaGpuReading(
    string? Name,
    int? Temperature,
    int? CoreClockMhz,
    int? MaxCoreClockMhz,
    int? MemoryClockMhz,
    int? MaxMemoryClockMhz,
    int? Utilization,
    double? PowerWatts,
    double? PowerLimitWatts,
    long? MemoryUsedMb,
    long? MemoryTotalMb);

/// <summary>A process running on the discrete GPU.</summary>
public sealed record GpuProcess(int Pid, string Name, long? MemoryMb);

/// <summary>
/// NVIDIA's management library (nvml.dll, behind nvidia-smi). Initialising it, or asking the GPU anything, powers up a
/// sleeping Optimus GPU, so <see cref="SensorService"/> only asks while Windows reports the GPU in D0.
/// </summary>
internal sealed unsafe class Nvml : IDisposable
{
    private const int Success = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct Utilization
    {
        public uint Gpu;
        public uint Memory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Memory
    {
        public ulong Total;
        public ulong Free;
        public ulong Used;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo
    {
        public uint Pid;
        public ulong UsedGpuMemory;
        public uint GpuInstanceId;
        public uint ComputeInstanceId;
    }

    private readonly nint _library;
    private readonly delegate* unmanaged<int> _init;
    private readonly delegate* unmanaged<int> _shutdown;
    private readonly delegate* unmanaged<uint, nint*, int> _deviceByIndex;
    private readonly delegate* unmanaged<nint, int, uint*, int> _temperature;
    private readonly delegate* unmanaged<nint, int, uint*, int> _clock;
    private readonly delegate* unmanaged<nint, int, uint*, int> _maxClock;
    private readonly delegate* unmanaged<nint, Utilization*, int> _utilization;
    private readonly delegate* unmanaged<nint, uint*, int> _power;
    private readonly delegate* unmanaged<nint, uint*, int> _powerLimit;
    private readonly delegate* unmanaged<nint, Memory*, int> _memory;
    private readonly delegate* unmanaged<nint, byte*, uint, int> _name;
    private readonly delegate* unmanaged<nint, uint*, ProcessInfo*, int> _graphicsProcesses;
    private readonly delegate* unmanaged<nint, uint*, ProcessInfo*, int> _computeProcesses;
    private bool _initialized;
    private nint _device;
    private string? _deviceName;

    private Nvml(nint library)
    {
        _library = library;
        _init = (delegate* unmanaged<int>)NativeLibrary.GetExport(library, "nvmlInit_v2");
        _shutdown = (delegate* unmanaged<int>)NativeLibrary.GetExport(library, "nvmlShutdown");
        _deviceByIndex = (delegate* unmanaged<uint, nint*, int>)NativeLibrary.GetExport(library, "nvmlDeviceGetHandleByIndex_v2");
        _temperature = (delegate* unmanaged<nint, int, uint*, int>)Export("nvmlDeviceGetTemperature");
        _clock = (delegate* unmanaged<nint, int, uint*, int>)Export("nvmlDeviceGetClockInfo");
        _maxClock = (delegate* unmanaged<nint, int, uint*, int>)Export("nvmlDeviceGetMaxClockInfo");
        _utilization = (delegate* unmanaged<nint, Utilization*, int>)Export("nvmlDeviceGetUtilizationRates");
        _power = (delegate* unmanaged<nint, uint*, int>)Export("nvmlDeviceGetPowerUsage");
        _powerLimit = (delegate* unmanaged<nint, uint*, int>)Export("nvmlDeviceGetEnforcedPowerLimit");
        _memory = (delegate* unmanaged<nint, Memory*, int>)Export("nvmlDeviceGetMemoryInfo");
        _name = (delegate* unmanaged<nint, byte*, uint, int>)Export("nvmlDeviceGetName");
        _graphicsProcesses = (delegate* unmanaged<nint, uint*, ProcessInfo*, int>)Export("nvmlDeviceGetGraphicsRunningProcesses_v3");
        _computeProcesses = (delegate* unmanaged<nint, uint*, ProcessInfo*, int>)Export("nvmlDeviceGetComputeRunningProcesses_v3");
    }

    public static Nvml? TryOpen()
    {
        if (!NativeLibrary.TryLoad(Path.Combine(Environment.SystemDirectory, "nvml.dll"), out var library) &&
            !NativeLibrary.TryLoad(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NVIDIA Corporation", "NVSMI", "nvml.dll"), out library))
            return null;
        try
        {
            return new Nvml(library);
        }
        catch (EntryPointNotFoundException)
        {
            NativeLibrary.Free(library);
            return null;
        }
    }

    internal nint Export(string name) => NativeLibrary.TryGetExport(_library, name, out var address) ? address : 0;

    internal bool TryGetDevice(out nint device)
    {
        device = 0;
        if (!_initialized)
        {
            if (_init() != Success)
                return false;
            _initialized = true;
        }
        if (_device == 0)
        {
            nint d;
            if (_deviceByIndex(0, &d) == Success)
                _device = d;
        }
        device = _device;
        return device != 0;
    }

    public NvidiaGpuReading? Read()
    {
        if (!TryGetDevice(out var device))
            return null;

        int? Clock(delegate* unmanaged<nint, int, uint*, int> fn, int type)
        {
            if (fn == null)
                return null;
            uint v;
            return fn(device, type, &v) == Success ? (int)v : null;
        }

        int? temperature = null;
        if (_temperature != null)
        {
            uint t;
            if (_temperature(device, 0, &t) == Success)
                temperature = (int)t;
            else
            {
                _device = 0; // e.g. after a driver reset; look it up again next time
                return null;
            }
        }

        int? utilization = null;
        if (_utilization != null)
        {
            Utilization u;
            if (_utilization(device, &u) == Success)
                utilization = (int)u.Gpu;
        }

        double? power = null, powerLimit = null;
        if (_power != null)
        {
            uint mw;
            if (_power(device, &mw) == Success)
                power = mw / 1000.0;
        }
        if (_powerLimit != null)
        {
            uint mw;
            if (_powerLimit(device, &mw) == Success)
                powerLimit = mw / 1000.0;
        }

        long? used = null, total = null;
        if (_memory != null)
        {
            Memory m;
            if (_memory(device, &m) == Success)
            {
                used = (long)(m.Used / (1024 * 1024));
                total = (long)(m.Total / (1024 * 1024));
            }
        }

        if (_deviceName is null && _name != null)
        {
            var buffer = stackalloc byte[96];
            if (_name(device, buffer, 96) == Success)
                _deviceName = Marshal.PtrToStringAnsi((nint)buffer);
        }

        return new NvidiaGpuReading(_deviceName, temperature,
            Clock(_clock, 0), Clock(_maxClock, 0), Clock(_clock, 2), Clock(_maxClock, 2),
            utilization, power, powerLimit, used, total);
    }

    public IReadOnlyList<GpuProcess> RunningProcesses()
    {
        if (!TryGetDevice(out var device))
            return [];
        var found = new Dictionary<int, long?>();
        var infos = stackalloc ProcessInfo[64];
        foreach (var fn in new[] { (nint)_graphicsProcesses, (nint)_computeProcesses })
        {
            if (fn == 0)
                continue;
            uint count = 64;
            if (((delegate* unmanaged<nint, uint*, ProcessInfo*, int>)fn)(device, &count, infos) != Success)
                continue;
            for (var i = 0; i < count && i < 64; i++)
            {
                var memory = infos[i].UsedGpuMemory == ulong.MaxValue ? (long?)null : (long)(infos[i].UsedGpuMemory / (1024 * 1024));
                found[(int)infos[i].Pid] = memory;
            }
        }
        return [.. found.Select(p => new GpuProcess(p.Key, ProcessName(p.Key), p.Value)).OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)];
    }

    private static string ProcessName(int pid)
    {
        try
        {
            using var process = global::System.Diagnostics.Process.GetProcessById(pid);
            return process.ProcessName;
        }
        catch (Exception)
        {
            return $"PID {pid}";
        }
    }

    public void Dispose()
    {
        if (_initialized)
            _shutdown();
        _initialized = false;
        NativeLibrary.Free(_library);
    }
}

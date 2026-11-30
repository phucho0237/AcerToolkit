using AcerToolkit.Lib.Hardware;

namespace AcerToolkit.Lib.Monitoring;

public enum CpuTemperatureSource
{
    None,

    /// <summary>The embedded controller's copy (whole degrees, a little behind the chip).</summary>
    Firmware,

    /// <summary>The CPU's own package sensor, read through PawnIO.</summary>
    PawnIO,
}

/// <summary>One reading of every sensor.</summary>
public sealed record SensorSnapshot
{
    public DateTime Time { get; init; } = DateTime.Now;
    public double? CpuTemperature { get; init; }
    public CpuTemperatureSource CpuTemperatureSource { get; init; }
    public int? CpuThermalLimit { get; init; }
    public int? CpuFanRpm { get; init; }
    public double? CpuUtilization { get; init; }
    public int? CpuClockMhz { get; init; }
    public int CpuMaxClockMhz { get; init; } = 4600;
    public double? SystemTemperature { get; init; }
    public double? GpuTemperature { get; init; }
    public int? GpuFanRpm { get; init; }
    public bool? GpuPoweredOn { get; init; }
    public NvidiaGpuReading? Gpu { get; init; }

    /// <summary>The GPU temperature to show and to steer by: the driver's while the GPU is on, else the EC's (0 while it sleeps).</summary>
    public double? EffectiveGpuTemperature => Gpu?.Temperature ?? (GpuTemperature is > 0 ? GpuTemperature : null);

    public double? Temperature(SensorId id) => id switch
    {
        SensorId.CpuTemperature => CpuTemperature,
        SensorId.GpuTemperature => EffectiveGpuTemperature,
        SensorId.SystemTemperature => SystemTemperature,
        _ => null,
    };

    public int? FanRpm(FanId fan) => fan == FanId.Cpu ? CpuFanRpm : GpuFanRpm;
}

/// <summary>Reads the sensors once a second on its own thread and keeps the last five minutes.</summary>
public sealed class SensorService : IDisposable
{
    public const int HistoryLength = 300;

    private const string CpuUtility = @"\Processor Information(_Total)\% Processor Utility";
    private const string CpuPerformance = @"\Processor Information(_Total)\% Processor Performance";
    private const string CpuFrequency = @"\Processor Information(_Total)\Processor Frequency";

    private readonly AcerDevice? _device;
    private readonly DeviceCapabilities _caps;
    private readonly Func<bool> _usePawnIO;
    private readonly Func<bool> _useNvidia;
    private readonly object _historyGate = new();
    private readonly LinkedList<SensorSnapshot> _history = new();
    private readonly CancellationTokenSource _stop = new();
    private Thread? _thread;
    private IntelPackageSensor? _intel;
    private bool _intelTried;
    private (double Pl1, double Pl2)? _powerLimits;
    private bool _powerLimitsMissing;
    private Nvml? _nvml;
    private bool _nvmlTried;
    private PdhQuery? _pdh;
    private int _maxClock = 4600;

    public SensorService(AcerDevice? device, DeviceCapabilities caps, Func<bool> usePawnIO, Func<bool> useNvidia)
    {
        _device = device;
        _caps = caps;
        _usePawnIO = usePawnIO;
        _useNvidia = useNvidia;
    }

    /// <summary>Raised on the sensor thread after every reading.</summary>
    public event Action<SensorSnapshot>? Updated;

    public SensorSnapshot Latest { get; private set; } = new();

    public bool PawnIOInstalled => PawnIOModule.IsInstalled;

    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(1);

    public IReadOnlyList<SensorSnapshot> History
    {
        get
        {
            lock (_historyGate)
                return [.. _history];
        }
    }

    public void Start()
    {
        if (_thread is not null)
            return;
        _thread = new Thread(Run) { IsBackground = true, Name = "AcerToolkit sensors", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    /// <summary>The processes keeping the discrete GPU awake (empty while it sleeps: asking would wake it).</summary>
    public IReadOnlyList<GpuProcess> GpuProcesses()
    {
        if (GpuPowerState.IsPoweredOn() == false)
            return [];
        lock (_historyGate)
        {
            EnsureNvml();
            return _nvml?.RunningProcesses() ?? [];
        }
    }

    private void Run()
    {
        _pdh = new PdhQuery(CpuUtility, CpuPerformance, CpuFrequency);
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                var snapshot = ReadOnce();
                Latest = snapshot;
                lock (_historyGate)
                {
                    _history.AddLast(snapshot);
                    while (_history.Count > HistoryLength)
                        _history.RemoveFirst();
                }
                Updated?.Invoke(snapshot);
            }
            catch (Exception ex)
            {
                Log.Write($"Sensor read failed: {ex.Message}");
            }
            _stop.Token.WaitHandle.WaitOne(Interval);
        }
    }

    private SensorSnapshot ReadOnce()
    {
        int? Sensor(SensorId id) => _device is not null && _caps.HasSensor(id) ? _device.ReadSensor(id) : null;

        double? cpuTemp = null;
        var source = CpuTemperatureSource.None;
        int? limit = null;
        if (_usePawnIO())
        {
            if (!_intelTried)
            {
                _intelTried = true;
                _intel = IntelPackageSensor.TryOpen();
                Log.Write(_intel is null ? "CPU sensor: PawnIO not available, using the firmware's temperature" : $"CPU sensor: PawnIO, TjMax {_intel.TjMax} °C");
            }
            if (_intel?.Read() is { } t)
            {
                cpuTemp = t;
                source = CpuTemperatureSource.PawnIO;
                limit = _intel.Limit;
            }
            if (_intel is not null)
            {
                var power = _intel.ReadPowerLimits();
                if (power is not null && power != _powerLimits)
                    Log.Write($"CPU power limits: PL1 {power.Value.Pl1:0.#} W, PL2 {power.Value.Pl2:0.#} W");
                else if (power is null && !_powerLimitsMissing)
                    Log.Write($"CPU power limits: not available, {_intel.PowerLimitsError}");
                _powerLimitsMissing = power is null;
                _powerLimits = power ?? _powerLimits;
            }
        }
        if (cpuTemp is null && Sensor(SensorId.CpuTemperature) is { } ec and > 0)
        {
            cpuTemp = ec;
            source = CpuTemperatureSource.Firmware;
        }

        _pdh?.Collect();
        var utilization = _pdh?.Value(CpuUtility) is { } u ? Math.Clamp(u, 0, 100) : (double?)null;
        int? clock = null;
        if (_pdh?.Value(CpuPerformance) is { } perf && _pdh.Value(CpuFrequency) is { } freq and > 0)
        {
            clock = (int)Math.Round(freq * perf / 100.0);
            _maxClock = Math.Max(_maxClock, clock.Value);
        }

        var gpuOn = GpuPowerState.IsPoweredOn();
        NvidiaGpuReading? gpu = null;
        if (_useNvidia() && gpuOn != false)
        {
            lock (_historyGate)
            {
                EnsureNvml();
                gpu = _nvml?.Read();
            }
        }

        return new SensorSnapshot
        {
            CpuTemperature = cpuTemp,
            CpuTemperatureSource = source,
            CpuThermalLimit = limit,
            CpuFanRpm = Sensor(SensorId.CpuFanSpeed),
            CpuUtilization = utilization,
            CpuClockMhz = clock,
            CpuMaxClockMhz = _maxClock,
            SystemTemperature = Sensor(SensorId.SystemTemperature) is { } s and > 0 ? s : null,
            GpuTemperature = Sensor(SensorId.GpuTemperature),
            GpuFanRpm = Sensor(SensorId.GpuFanSpeed),
            GpuPoweredOn = gpuOn,
            Gpu = gpu,
        };
    }

    private NvmlGpuClocks? _clocks;
    private bool _clocksTried;

    /// <summary>The NVIDIA GPU's clock offsets and limits; null while the GPU sleeps (unless <paramref name="wake"/>) or without NVML.</summary>
    public GpuClockReading? ReadGpuClocks(bool wake = false)
    {
        if (!wake && GpuPowerState.IsPoweredOn() == false)
            return null;
        lock (_historyGate)
            return Clocks()?.Read();
    }

    /// <summary>Sets the offsets. Null when the GPU is asleep (unless <paramref name="wake"/>) or the driver has no offsets; else whether it took them.</summary>
    public bool? SetGpuClocks(ClockOffsets offsets, bool wake = false)
    {
        if (!wake && GpuPowerState.IsPoweredOn() == false)
            return null;
        lock (_historyGate)
            return Clocks() is { } clocks ? clocks.Write(offsets) : null;
    }

    /// <summary>The driver said this GPU takes no clock offsets.</summary>
    public bool GpuClocksUnsupported => _clocksTried && (_clocks is null || _clocks.Unsupported);

    private NvmlGpuClocks? Clocks()
    {
        EnsureNvml();
        if (!_clocksTried && _nvml is not null)
        {
            _clocksTried = true;
            _clocks = NvmlGpuClocks.TryOpen(_nvml);
            Log.Write(_clocks is null ? "GPU clocks: this NVIDIA driver has no clock offsets" : "GPU clocks: available");
        }
        return _clocks;
    }

    private void EnsureNvml()
    {
        if (_nvmlTried)
            return;
        _nvmlTried = true;
        _nvml = Nvml.TryOpen();
        Log.Write(_nvml is null ? "GPU sensor: NVML not found" : "GPU sensor: NVML loaded");
    }

    public void Dispose()
    {
        _stop.Cancel();
        _thread?.Join(TimeSpan.FromSeconds(3));
        _intel?.Dispose();
        _nvml?.Dispose();
        _pdh?.Dispose();
    }
}

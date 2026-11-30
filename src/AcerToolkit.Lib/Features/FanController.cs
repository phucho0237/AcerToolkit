using AcerToolkit.Lib.Hardware;
using AcerToolkit.Lib.Monitoring;
using AcerToolkit.Lib.Settings;

namespace AcerToolkit.Lib.Features;

/// <summary>
/// Drives the fans: the firmware's Auto and Max, a fixed boost over Auto (Custom), or a boost that follows a curve
/// (Curve, recomputed on every sensor reading). Anti-throttle takes the fans to full speed as the CPU or GPU nears its
/// throttling point, whatever the mode, and hands them back once they cool down.
/// </summary>
public sealed class FanController
{
    /// <summary>Degrees under the trigger the chip must fall to before anti-throttle lets go.</summary>
    private const int AntiThrottleHysteresis = 6;

    /// <summary>Degrees a curve's boost must see the temperature fall before stepping down (avoids hunting).</summary>
    private const int CurveHysteresis = 3;

    private readonly AcerDevice _device;
    private readonly Func<FanSettings> _settings;
    private readonly object _gate = new();
    private readonly Dictionary<FanId, int> _sentBoost = [];
    private readonly Dictionary<FanId, double> _curveTemperature = [];
    private FanBehavior? _sentBehavior;
    private bool _antiThrottle;
    /// <summary>Resets in a row that <see cref="Verify"/> undid; it gives up after 3 until the fans are next applied.</summary>
    private int _verifyResets;

    public FanController(AcerDevice device, Func<FanSettings> settings)
    {
        _device = device;
        _settings = settings;
    }

    /// <summary>Anti-throttle is holding the fans at full speed now.</summary>
    public bool AntiThrottleActive => _antiThrottle;

    /// <summary>The boost each fan was last given (Custom and Curve).</summary>
    public int? CurrentBoost(FanId fan)
    {
        lock (_gate)
            return _sentBoost.TryGetValue(fan, out var b) ? b : null;
    }

    public event Action? StateChanged;

    /// <summary>Applies the mode from scratch (after a change, at start, after sleep).</summary>
    public void Apply(SensorSnapshot? snapshot = null)
    {
        lock (_gate)
        {
            _verifyResets = 0;
            _sentBehavior = null;
            _sentBoost.Clear();
            _curveTemperature.Clear();
            Update(snapshot ?? new SensorSnapshot(), force: true);
        }
        StateChanged?.Invoke();
    }

    /// <summary>Called on every sensor reading.</summary>
    public void OnSensors(SensorSnapshot snapshot)
    {
        bool changed;
        lock (_gate)
            changed = Update(snapshot, force: false);
        if (changed)
            StateChanged?.Invoke();
    }

    /// <summary>
    /// Reads back what the firmware does with the fans and sets them again if it changed them on its own: it puts them
    /// back to Auto on a power mode change, and around a plug-in or unplug (issue #2).
    /// </summary>
    public void Verify(SensorSnapshot snapshot)
    {
        bool reset;
        lock (_gate)
        {
            if (_sentBehavior is not { } sent || _verifyResets >= 3)
                return;
            var cpu = _device.GetFanBehavior(FanChannel.Cpu);
            var gpu = _device.GetFanBehavior(FanChannel.Gpu);
            reset = cpu is { } c && c != sent || gpu is { } g && g != sent;
            if (!reset)
            {
                _verifyResets = 0;
                return;
            }
            if (++_verifyResets == 3)
                Log.Write("Fans: the firmware keeps changing them; no more checks until the fan mode is set again");
            Log.Write($"Fans: the firmware switched them to {cpu?.ToString() ?? "?"}/{gpu?.ToString() ?? "?"}; setting {sent} again");
            _sentBehavior = null;
            _sentBoost.Clear();
            Update(snapshot, force: true);
        }
        StateChanged?.Invoke();
    }

    private bool Update(SensorSnapshot snapshot, bool force)
    {
        var settings = _settings();
        var wasAntiThrottle = _antiThrottle;

        if (settings.AntiThrottle && settings.Mode != FanMode.Max)
        {
            var cpu = snapshot.CpuTemperature;
            var gpu = snapshot.EffectiveGpuTemperature;
            if (!_antiThrottle)
                _antiThrottle = cpu >= settings.AntiThrottleCpuTemperature || gpu >= settings.AntiThrottleGpuTemperature;
            else
                _antiThrottle = !(cpu is null || cpu < settings.AntiThrottleCpuTemperature - AntiThrottleHysteresis)
                    || !(gpu is null || gpu < settings.AntiThrottleGpuTemperature - AntiThrottleHysteresis);
        }
        else
        {
            _antiThrottle = false;
        }
        if (_antiThrottle != wasAntiThrottle)
            Log.Write(_antiThrottle ? "Anti-throttle: fans to full speed" : "Anti-throttle: released");

        if (_antiThrottle)
            return SetBehavior(FanBehavior.Max, force) || _antiThrottle != wasAntiThrottle;

        var changed = _antiThrottle != wasAntiThrottle;
        switch (settings.Mode)
        {
            case FanMode.Auto:
                changed |= SetBehavior(FanBehavior.Auto, force || changed);
                break;
            case FanMode.Max:
                changed |= SetBehavior(FanBehavior.Max, force || changed);
                break;
            case FanMode.Custom:
                changed |= SetBehavior(FanBehavior.Custom, force || changed);
                changed |= SetBoost(FanChannel.Cpu, settings.CpuBoost, force || changed);
                changed |= SetBoost(FanChannel.Gpu, settings.GpuBoost, force || changed);
                break;
            case FanMode.Curve:
                changed |= SetBehavior(FanBehavior.Custom, force || changed);
                changed |= SetBoost(FanChannel.Cpu, CurveBoost(FanId.Cpu, settings.CpuCurve, snapshot.CpuTemperature), force || changed);
                changed |= SetBoost(FanChannel.Gpu, CurveBoost(FanId.Gpu, settings.GpuCurve,
                    snapshot.EffectiveGpuTemperature ?? snapshot.CpuTemperature), force || changed);
                break;
        }
        return changed;
    }

    private bool SetBehavior(FanBehavior behavior, bool force)
    {
        if (!force && _sentBehavior == behavior)
            return false;
        if (_device.SetFanBehavior((FanChannel.Cpu, behavior), (FanChannel.Gpu, behavior)))
        {
            _sentBehavior = behavior;
            if (behavior != FanBehavior.Custom)
                _sentBoost.Clear();
            Log.Write($"Fans: {behavior}");
            return true;
        }
        Log.Write($"Fans: {behavior} refused by the firmware");
        return false;
    }

    private bool SetBoost(FanChannel fan, int percent, bool force)
    {
        var boost = AcerProtocol.NearestFanSpeed(percent);
        if (!force && _sentBoost.TryGetValue(fan.Id, out var sent) && sent == boost)
            return false;
        if (_device.SetFanSpeed(fan, boost))
        {
            _sentBoost[fan.Id] = boost;
            return true;
        }
        return false;
    }

    /// <summary>The curve's boost at the temperature, with hysteresis: the temperature used only falls once it has fallen a few degrees.</summary>
    private int CurveBoost(FanId fan, IReadOnlyList<CurvePoint> curve, double? temperature)
    {
        if (temperature is not { } t)
            return _sentBoost.TryGetValue(fan, out var last) ? last : 30;
        if (_curveTemperature.TryGetValue(fan, out var held) && t < held && t > held - CurveHysteresis)
            t = held;
        _curveTemperature[fan] = t;
        return Interpolate(curve, t);
    }

    public static int Interpolate(IReadOnlyList<CurvePoint> curve, double temperature)
    {
        if (curve.Count == 0)
            return 0;
        var points = curve.OrderBy(p => p.Temperature).ToList();
        if (temperature <= points[0].Temperature)
            return points[0].Boost;
        if (temperature >= points[^1].Temperature)
            return points[^1].Boost;
        for (var i = 1; i < points.Count; i++)
        {
            var a = points[i - 1];
            var b = points[i];
            if (temperature <= b.Temperature)
            {
                var f = (temperature - a.Temperature) / Math.Max(1, b.Temperature - a.Temperature);
                return (int)Math.Round(a.Boost + f * (b.Boost - a.Boost));
            }
        }
        return points[^1].Boost;
    }

    /// <summary>Hands the fans back to the firmware (on exit, so nothing stays boosted without Acer Toolkit running).</summary>
    public void Release()
    {
        lock (_gate)
        {
            // Always Auto: a fixed Custom speed or Max would stay without anything watching the temperature, and a curve
            // needs Acer Toolkit. The fan mode comes back at the next start.
            if (_sentBehavior is not FanBehavior.Auto || _antiThrottle)
                _device.SetFanBehavior((FanChannel.Cpu, FanBehavior.Auto), (FanChannel.Gpu, FanBehavior.Auto));
            _antiThrottle = false;
            _sentBehavior = null;
        }
    }
}

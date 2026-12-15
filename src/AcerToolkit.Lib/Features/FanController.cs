// The control logic follows OpenSense's FanControlService (https://github.com/archivesteak/opensense), GPL-3.0-or-later.
using AcerToolkit.Lib.Hardware;
using AcerToolkit.Lib.Monitoring;
using AcerToolkit.Lib.Settings;

namespace AcerToolkit.Lib.Features;

/// <summary>
/// Drives the fans from the engine's control loop, one tick a second, as OpenSense's FanControlService: the firmware's
/// Auto and Max, a fixed boost over Auto (Custom), or a boost that follows a curve (Curve, stepped every 3 s on the
/// temperature averaged over those seconds). What was sent is remembered and only changes go out, except that Custom is
/// sent again every 30 s and everything is sent again on <see cref="Reapply"/> (after waking, a mode change, a plug-in).
/// Anti-throttle takes the fans to full speed as the CPU or GPU nears its throttling point; Quiet keeps them on Auto, as
/// NitroSense does; and without a CPU temperature for 3 ticks, boosting fans go back to Auto (the failsafe).
/// </summary>
public sealed class FanController
{
    /// <summary>Degrees under the trigger the chip must fall to before anti-throttle lets go.</summary>
    private const int AntiThrottleHysteresis = 6;

    /// <summary>How often a curve's speed is worked out again (OpenSense's CurveInterval).</summary>
    private static readonly TimeSpan CurveInterval = TimeSpan.FromSeconds(3);

    /// <summary>Custom is sent again this often: the firmware drops it on its own at times (OpenSense's ReassertInterval).</summary>
    private static readonly TimeSpan ReassertInterval = TimeSpan.FromSeconds(30);

    /// <summary>Ticks in a row without a CPU temperature before boosting fans are handed back.</summary>
    private const int FailsafeAfterMisses = 3;

    /// <summary>
    /// A refused fan behaviour is sent again every tick; the refusal is logged at once, then at most this often while it
    /// goes on, so a firmware that keeps refusing doesn't fill the log.
    /// </summary>
    public static readonly TimeSpan RefusalLogInterval = TimeSpan.FromMinutes(1);

    private static readonly FanChannel[] Channels = [FanChannel.Cpu, FanChannel.Gpu];

    private readonly AcerDevice _device;
    private readonly Func<FanSettings> _settings;
    private readonly object _gate = new();
    private readonly Dictionary<FanId, CurveFollower> _followers = new() { [FanId.Cpu] = new(), [FanId.Gpu] = new() };
    private readonly Dictionary<FanId, (double Sum, int Count)> _curveTemps = [];
    private readonly Dictionary<FanId, int> _appliedPercent = [];
    private Dictionary<FanId, FanBehavior>? _appliedBehavior;
    private FanMode? _curveMode;
    private DateTime _lastCurveStep = DateTime.MinValue;
    private DateTime _lastAssert = DateTime.MinValue;
    private bool _reapply = true;
    private bool _antiThrottle;
    private int _cpuMisses;
    private bool _touched;
    private int _refusals;
    private DateTime _lastRefusalLog = DateTime.MinValue;

    public FanController(AcerDevice device, Func<FanSettings> settings)
    {
        _device = device;
        _settings = settings;
    }

    /// <summary>Anti-throttle is holding the fans at full speed now.</summary>
    public bool AntiThrottleActive => _antiThrottle;

    /// <summary>Quiet is keeping the fans on Auto.</summary>
    public bool QuietLock { get; private set; }

    /// <summary>The fans were handed back to Auto for want of a CPU temperature.</summary>
    public bool Failsafe { get; private set; }

    /// <summary>Raised (on the control loop) when the failsafe hands the fans back.</summary>
    public event Action? FailsafeTripped;

    /// <summary>The boost each fan was last given on Custom (Custom and Curve); null on Auto or Max.</summary>
    public int? CurrentBoost(FanId fan)
    {
        lock (_gate)
            return _appliedPercent.TryGetValue(fan, out var b) ? b : null;
    }

    /// <summary>Sends everything again at the next tick (a setting changed, the machine woke, the mode changed).</summary>
    public void Reapply()
    {
        lock (_gate)
            _reapply = true;
    }

    /// <summary>One control-loop tick, after the sensors were read.</summary>
    /// <param name="mode">The power mode in force: Quiet keeps the fans on Auto.</param>
    /// <returns>True when something was sent.</returns>
    public bool Tick(SensorSnapshot snapshot, OperatingMode? mode, DateTime now)
    {
        lock (_gate)
        {
            AddCurveTemperature(FanId.Cpu, snapshot.CpuTemperature);
            AddCurveTemperature(FanId.Gpu, snapshot.EffectiveGpuTemperature);

            var settings = _settings();
            var reapply = _reapply;
            _reapply = false;
            var effective = settings.Mode;

            // Quiet (NitroSense) keeps the fans on Auto.
            QuietLock = mode == OperatingMode.Quiet && effective != FanMode.Auto;
            if (QuietLock)
                effective = FanMode.Auto;

            UpdateAntiThrottle(settings, snapshot, mode == OperatingMode.Quiet || effective == FanMode.Max);
            var boosting = effective is FanMode.Custom or FanMode.Curve || _antiThrottle;

            // Failsafe: boosting without a CPU temperature is flying blind.
            if (boosting && snapshot.CpuTemperature is null)
            {
                if (++_cpuMisses >= FailsafeAfterMisses && !Failsafe)
                {
                    Failsafe = true;
                    Log.Write("Fans: no CPU temperature; handing them back to Auto");
                    FailsafeTripped?.Invoke();
                }
            }
            else
            {
                _cpuMisses = 0;
                Failsafe = false;
            }
            if (Failsafe)
            {
                effective = FanMode.Auto;
                _antiThrottle = false;
            }

            // Curves step every CurveInterval, and at once when the mode changes.
            if (effective != _curveMode)
            {
                foreach (var follower in _followers.Values)
                    follower.Reset();
            }
            var curveStep = now - _lastCurveStep >= CurveInterval * 0.9 || effective != _curveMode || reapply;
            var targets = Channels.ToDictionary(f => f.Id, f => Target(f, effective, settings, snapshot, curveStep));
            if (curveStep)
            {
                _curveTemps.Clear();
                _lastCurveStep = now;
                _curveMode = effective;
            }

            var assert = reapply || (now - _lastAssert >= ReassertInterval && targets.Values.Any(t => t.Behavior == FanBehavior.Custom));
            var behaviorDue = _appliedBehavior is null || assert
                || targets.Any(t => _appliedBehavior.GetValueOrDefault(t.Key) != t.Value.Behavior);
            var sent = false;
            if (behaviorDue)
            {
                if (_device.SetFanBehavior(Channels.Select(f => (f, targets[f.Id].Behavior)).ToArray()))
                {
                    if (_refusals > 0)
                    {
                        if (_refusals > 1)
                            Log.Write($"Fans: the firmware took the fan behaviour after refusing it {_refusals} times");
                        _refusals = 0;
                        _lastRefusalLog = DateTime.MinValue;
                    }
                    var changed = _appliedBehavior is null || targets.Any(t => _appliedBehavior.GetValueOrDefault(t.Key) != t.Value.Behavior);
                    _appliedBehavior = targets.ToDictionary(t => t.Key, t => t.Value.Behavior);
                    _appliedPercent.Clear();
                    _touched = true;
                    sent = true;
                    if (changed)
                        Log.Write($"Fans: CPU {Describe(targets[FanId.Cpu])}, GPU {Describe(targets[FanId.Gpu])}");
                }
                else
                {
                    _refusals++;
                    if (now - _lastRefusalLog >= RefusalLogInterval)
                    {
                        _lastRefusalLog = now;
                        Log.Write(_refusals == 1
                            ? "Fans: the firmware refused the fan behaviour"
                            : $"Fans: the firmware refused the fan behaviour ({_refusals} times in a row)");
                    }
                }
            }
            sent |= ApplySpeeds(targets, assert || behaviorDue);
            if (assert)
                _lastAssert = now;
            return sent;
        }

        static string Describe((FanBehavior Behavior, int? Percent) t) => t.Percent is { } p ? $"{t.Behavior} {p} %" : t.Behavior.ToString();
    }

    private void AddCurveTemperature(FanId fan, double? temperature)
    {
        if (temperature is not { } t)
            return;
        _curveTemps[fan] = _curveTemps.TryGetValue(fan, out var sum) ? (sum.Sum + t, sum.Count + 1) : (t, 1);
    }

    private void UpdateAntiThrottle(FanSettings settings, SensorSnapshot snapshot, bool off)
    {
        var was = _antiThrottle;
        if (settings.AntiThrottle && !off)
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
        if (_antiThrottle != was)
            Log.Write(_antiThrottle ? "Anti-throttle: fans to full speed" : "Anti-throttle: released");
    }

    /// <summary>Sends each fan on Custom its speed, when it changed or <paramref name="force"/>.</summary>
    private bool ApplySpeeds(Dictionary<FanId, (FanBehavior Behavior, int? Percent)> targets, bool force)
    {
        var sent = false;
        foreach (var fan in Channels)
        {
            var (behavior, percent) = targets[fan.Id];
            if (behavior != FanBehavior.Custom || percent is not { } pct)
            {
                _appliedPercent.Remove(fan.Id);
                continue;
            }
            if (!force && _appliedPercent.TryGetValue(fan.Id, out var last) && last == pct)
                continue;
            if (_device.SetFanSpeed(fan, pct))
            {
                _appliedPercent[fan.Id] = pct;
                sent = true;
            }
        }
        return sent;
    }

    private (FanBehavior Behavior, int? Percent) Target(FanChannel fan, FanMode mode, FanSettings settings, SensorSnapshot snapshot, bool curveStep)
    {
        if (mode == FanMode.Max || _antiThrottle)
            return (FanBehavior.Max, null);
        int percent;
        switch (mode)
        {
            case FanMode.Custom:
                _followers[fan.Id].Reset();
                percent = fan.Id == FanId.Cpu ? settings.CpuBoost : settings.GpuBoost;
                break;
            case FanMode.Curve:
                percent = FollowCurve(fan, fan.Id == FanId.Cpu ? settings.CpuCurve : settings.GpuCurve, snapshot, curveStep);
                break;
            default:
                return (FanBehavior.Auto, null);
        }

        // The firmware only boosts in tens: send the nearest one it does, not one it would round down.
        percent = AcerProtocol.NearestFanSpeed(Math.Clamp(percent, 0, 100));

        // A boost of 0 % is exactly Auto: leave the fan on the firmware's own behaviour then.
        return percent > 0 ? (FanBehavior.Custom, percent) : (FanBehavior.Auto, null);
    }

    private int FollowCurve(FanChannel fan, IReadOnlyList<CurvePoint> curve, SensorSnapshot snapshot, bool curveStep)
    {
        var follower = _followers[fan.Id];
        if (!curveStep && follower.Current is { } held)
            return held;
        var temperature = _curveTemps.TryGetValue(fan.Id, out var sum) && sum.Count > 0
            ? sum.Sum / sum.Count
            : fan.Id == FanId.Cpu ? snapshot.CpuTemperature : snapshot.EffectiveGpuTemperature;
        if (temperature is { } t)
            return follower.Update(t, curve);
        if (fan.Id == FanId.Gpu && snapshot.GpuPoweredOn == false)
        {
            // A sleeping GPU is cold: nothing to add.
            follower.Reset();
            return 0;
        }
        return follower.Current ?? 100;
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

    /// <summary>
    /// Hands the fans back to the firmware when the engine stops (OpenSense's RestoreOnExit), so nothing stays boosted
    /// without anything watching the temperature. The fan mode comes back at the next start.
    /// </summary>
    public void Release()
    {
        lock (_gate)
        {
            if (_touched && (_appliedBehavior is null || _appliedBehavior.Values.Any(b => b != FanBehavior.Auto)))
            {
                _device.SetFanBehavior((FanChannel.Cpu, FanBehavior.Auto), (FanChannel.Gpu, FanBehavior.Auto));
                Log.Write("Fans: handed back to Auto");
            }
            _antiThrottle = false;
            _appliedBehavior = null;
            _appliedPercent.Clear();
        }
    }
}

/// <summary>
/// Turns a fan's curve-step temperatures into a steady boost (OpenSense's CurveFollower). It follows the higher of the last
/// two readings, so the fans speed up at once but only slow down when the next reading confirms the drop. Changes under
/// 2 % are not sent.
/// </summary>
public sealed class CurveFollower
{
    private const int MinChangePercent = 2;

    private double? _previous;

    public int? Current { get; private set; }

    public void Reset()
    {
        _previous = null;
        Current = null;
    }

    public int Update(double temperature, IReadOnlyList<CurvePoint> curve)
    {
        var effective = _previous is { } previous ? Math.Max(previous, temperature) : temperature;
        _previous = temperature;

        var target = Math.Clamp(FanController.Interpolate(curve, effective), 0, 100);
        if (Current is { } current && Math.Abs(target - current) < MinChangePercent && target is not (0 or 100))
            target = current;

        Current = target;
        return target;
    }
}

using AcerToolkit.Lib.Features;
using AcerToolkit.Lib.Hardware;
using AcerToolkit.Lib.Monitoring;
using AcerToolkit.Lib.Settings;

namespace AcerToolkit.Tests;

public sealed class FanControllerTests
{
    private static readonly DateTime T0 = new(2026, 12, 15, 12, 0, 0);

    private readonly FakeTransport _firmware = new();
    private readonly FanSettings _settings = new() { AntiThrottle = false };
    private readonly FanController _fans;

    public FanControllerTests()
    {
        TestLog.Use();
        _fans = new FanController(new AcerDevice(_firmware), () => _settings);
    }

    private List<ulong> Behaviours => [.. _firmware.Inputs("SetGamingFanBehavior")];

    private List<ulong> Speeds => [.. _firmware.Inputs("SetGamingFanSpeed")];

    private static SensorSnapshot Temps(double? cpu, double? gpu = 50) => new() { CpuTemperature = cpu, GpuTemperature = gpu };

    private static ulong Behaviour(FanBehavior cpu, FanBehavior gpu) =>
        AcerProtocol.FanBehaviorInput([(FanChannel.Cpu, cpu), (FanChannel.Gpu, gpu)]);

    private bool Tick(double seconds, SensorSnapshot? temps = null, OperatingMode? mode = OperatingMode.Balanced) =>
        _fans.Tick(temps ?? Temps(60), mode, T0.AddSeconds(seconds));

    [Fact]
    public void Auto_is_sent_once()
    {
        Assert.True(Tick(0));
        Assert.False(Tick(1));
        Assert.Equal([Behaviour(FanBehavior.Auto, FanBehavior.Auto)], Behaviours);
        Assert.Empty(Speeds);
    }

    [Fact]
    public void Custom_sends_the_nearest_step_and_sends_it_again_every_30_seconds()
    {
        _settings.Mode = FanMode.Custom;
        _settings.CpuBoost = 43;
        _settings.GpuBoost = 0; // 0 % is Auto

        Tick(0);
        Assert.Equal([Behaviour(FanBehavior.Custom, FanBehavior.Auto)], Behaviours);
        Assert.Equal([AcerProtocol.FanSpeedInput(FanChannel.Cpu, 40)], Speeds);
        Assert.Equal(40, _fans.CurrentBoost(FanId.Cpu));
        Assert.Null(_fans.CurrentBoost(FanId.Gpu));

        _firmware.Calls.Clear();
        Tick(1);
        Tick(29);
        Assert.Empty(_firmware.Calls);

        Tick(31);
        Assert.Equal([Behaviour(FanBehavior.Custom, FanBehavior.Auto)], Behaviours);
        Assert.Equal([AcerProtocol.FanSpeedInput(FanChannel.Cpu, 40)], Speeds);
    }

    [Fact]
    public void A_boost_that_rounds_to_0_is_auto()
    {
        _settings.Mode = FanMode.Custom;
        _settings.CpuBoost = 4;
        _settings.GpuBoost = 4;

        Tick(0);
        Assert.Equal([Behaviour(FanBehavior.Auto, FanBehavior.Auto)], Behaviours);
        Assert.Empty(Speeds);
    }

    [Fact]
    public void Curve_follows_the_temperature()
    {
        _settings.Mode = FanMode.Curve; // the default curve: 60 °C 10 %, 70 °C 30 %, 80 °C 60 %

        Tick(0, Temps(70, 80));
        Assert.Equal([Behaviour(FanBehavior.Custom, FanBehavior.Custom)], Behaviours);
        Assert.Equal([AcerProtocol.FanSpeedInput(FanChannel.Cpu, 30), AcerProtocol.FanSpeedInput(FanChannel.Gpu, 60)], Speeds);
    }

    [Fact]
    public void Quiet_keeps_the_fans_on_auto()
    {
        _settings.Mode = FanMode.Custom;

        Tick(0, mode: OperatingMode.Quiet);
        Assert.True(_fans.QuietLock);
        Assert.Equal([Behaviour(FanBehavior.Auto, FanBehavior.Auto)], Behaviours);
        Assert.Empty(Speeds);
    }

    [Fact]
    public void Failsafe_hands_boosted_fans_back_after_3_ticks_without_a_cpu_temperature()
    {
        _settings.Mode = FanMode.Custom;
        var tripped = 0;
        _fans.FailsafeTripped += () => tripped++;

        Tick(0);
        Tick(1, Temps(null));
        Tick(2, Temps(null));
        Assert.False(_fans.Failsafe);
        Tick(3, Temps(null));
        Tick(4, Temps(null));
        Assert.True(_fans.Failsafe);
        Assert.Equal(1, tripped);
        Assert.Equal(Behaviour(FanBehavior.Auto, FanBehavior.Auto), Behaviours[^1]);

        Tick(5, Temps(60));
        Assert.False(_fans.Failsafe);
        Assert.Equal(Behaviour(FanBehavior.Custom, FanBehavior.Custom), Behaviours[^1]);
    }

    [Fact]
    public void Anti_throttle_goes_to_max_near_the_limit_and_lets_go_6_degrees_under_it()
    {
        _settings.AntiThrottle = true; // CPU at 92 °C

        Tick(0, Temps(92));
        Assert.True(_fans.AntiThrottleActive);
        Assert.Equal(Behaviour(FanBehavior.Max, FanBehavior.Max), Behaviours[^1]);

        Tick(1, Temps(87));
        Assert.True(_fans.AntiThrottleActive);

        Tick(2, Temps(85));
        Assert.False(_fans.AntiThrottleActive);
        Assert.Equal(Behaviour(FanBehavior.Auto, FanBehavior.Auto), Behaviours[^1]);
    }

    [Fact]
    public void Reapply_sends_everything_again_at_the_next_tick()
    {
        _settings.Mode = FanMode.Custom;
        Tick(0);
        _firmware.Calls.Clear();

        _fans.Reapply();
        Tick(1);
        Assert.Single(Behaviours);
        Assert.Equal(2, Speeds.Count);
    }

    [Fact]
    public void Release_hands_boosted_fans_back_to_auto()
    {
        _settings.Mode = FanMode.Custom;
        Tick(0);
        _firmware.Calls.Clear();

        _fans.Release();
        Assert.Equal([Behaviour(FanBehavior.Auto, FanBehavior.Auto)], Behaviours);
    }

    [Fact]
    public void Release_leaves_fans_it_never_set_alone()
    {
        _fans.Release();
        Assert.Empty(_firmware.Calls);
    }

    [Fact]
    public void A_refused_behaviour_is_sent_every_tick_but_logged_once_a_minute()
    {
        _settings.Mode = FanMode.Custom;
        _firmware.Refused.Add("SetGamingFanBehavior");

        for (var s = 0; s <= 120; s++)
            Tick(s);
        Assert.Equal(121, Behaviours.Count);
        var refused = TestLog.Lines("the firmware refused the fan behaviour");
        Assert.Equal(3, refused.Length); // at 0, 60 and 120 s
        Assert.EndsWith("(121 times in a row)", refused[^1]);

        _firmware.Refused.Clear();
        Tick(121);
        Assert.Single(TestLog.Lines("the firmware took the fan behaviour after refusing it 121 times"));
    }
}

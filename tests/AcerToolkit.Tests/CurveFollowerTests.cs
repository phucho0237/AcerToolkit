using AcerToolkit.Lib.Features;
using AcerToolkit.Lib.Settings;

namespace AcerToolkit.Tests;

public sealed class CurveFollowerTests
{
    private static readonly List<CurvePoint> Default = FanSettings.DefaultCurve(); // 40 0, 50 0, 60 10, 70 30, 80 60, 90 100

    private static readonly List<CurvePoint> Linear = [new(0, 0), new(100, 100)];

    [Theory]
    [InlineData(20, 0)] // under the first point
    [InlineData(95, 100)] // over the last
    [InlineData(60, 10)]
    [InlineData(65, 20)]
    [InlineData(75, 45)]
    public void Interpolate_follows_the_points(double temperature, int boost) =>
        Assert.Equal(boost, FanController.Interpolate(Default, temperature));

    [Fact]
    public void Interpolate_sorts_the_points_and_takes_an_empty_curve_as_0()
    {
        Assert.Equal(20, FanController.Interpolate([new(70, 30), new(60, 10)], 65));
        Assert.Equal(0, FanController.Interpolate([], 65));
    }

    [Fact]
    public void Speeds_up_at_once_and_slows_down_when_the_next_reading_agrees()
    {
        var follower = new CurveFollower();
        Assert.Equal(30, follower.Update(70, Default));
        Assert.Equal(60, follower.Update(80, Default));
        Assert.Equal(60, follower.Update(70, Default)); // the higher of 80 and 70
        Assert.Equal(30, follower.Update(70, Default));
        Assert.Equal(30, follower.Current);
    }

    [Fact]
    public void Changes_under_2_percent_are_not_sent()
    {
        var follower = new CurveFollower();
        Assert.Equal(50, follower.Update(50, Linear));
        Assert.Equal(50, follower.Update(51, Linear));
        Assert.Equal(52, follower.Update(52, Linear));
    }

    [Fact]
    public void Off_and_full_speed_are_always_sent()
    {
        var follower = new CurveFollower();
        follower.Update(99, Linear);
        Assert.Equal(100, follower.Update(100, Linear));

        follower.Reset();
        follower.Update(1, Linear);
        follower.Update(0, Linear); // still the higher of 1 and 0
        Assert.Equal(0, follower.Update(0, Linear));
    }

    [Fact]
    public void Reset_forgets_the_last_reading()
    {
        var follower = new CurveFollower();
        follower.Update(80, Default);
        follower.Reset();
        Assert.Null(follower.Current);
        Assert.Equal(30, follower.Update(70, Default));
    }
}

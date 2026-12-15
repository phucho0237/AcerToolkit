using AcerToolkit.Lib;

namespace AcerToolkit.Tests;

/// <summary>When the control loop connects to WMI again after calls keep failing.</summary>
public sealed class ReconnectTests
{
    private static readonly DateTime Now = new(2026, 12, 15, 12, 0, 0);
    private static readonly DateTime LongAgo = DateTime.MinValue;
    private static readonly int Enough = ToolkitEngine.ReconnectAfterFailures;

    [Fact]
    public void Reconnects_after_enough_failures_in_a_row() =>
        Assert.True(ToolkitEngine.ShouldReconnect(ready: true, shuttingDown: false, Enough, Now, LongAgo));

    [Fact]
    public void Never_once_the_engine_is_stopping()
    {
        // At power-off WMI goes away and every call fails: still no reconnect.
        Assert.False(ToolkitEngine.ShouldReconnect(ready: true, shuttingDown: true, Enough, Now, LongAgo));
        Assert.False(ToolkitEngine.ShouldReconnect(ready: true, shuttingDown: true, int.MaxValue, Now, LongAgo));
    }

    [Fact]
    public void Not_before_enough_failures() =>
        Assert.False(ToolkitEngine.ShouldReconnect(ready: true, shuttingDown: false, Enough - 1, Now, LongAgo));

    [Fact]
    public void Not_while_the_engine_isnt_ready() =>
        Assert.False(ToolkitEngine.ShouldReconnect(ready: false, shuttingDown: false, Enough, Now, LongAgo));

    [Fact]
    public void At_most_once_per_interval()
    {
        var last = Now - ToolkitEngine.ReconnectInterval;
        Assert.True(ToolkitEngine.ShouldReconnect(ready: true, shuttingDown: false, Enough, Now, last));
        Assert.False(ToolkitEngine.ShouldReconnect(ready: true, shuttingDown: false, Enough, Now, last + TimeSpan.FromSeconds(1)));
    }
}

using SimpleHPSDR.Dsp.Wdsp;
using Xunit;

namespace SimpleHPSDR.Dsp.Tests;

/// <summary>PureSignal held off at the start of a two-tone test, and always let go.</summary>
public class PsTestHoldTests
{
    [Fact]
    public void ReleasesTheAskedTimeAfterKeyDown()
    {
        var h = new PsTestHold();
        h.Start(2500, 1000);
        Assert.False(h.ShouldRelease(false, 1500));
        Assert.False(h.ShouldRelease(true, 2000));
        Assert.False(h.ShouldRelease(true, 4499));
        Assert.True(h.ShouldRelease(true, 4500));
        Assert.False(h.Active);
        Assert.False(h.ShouldRelease(true, 9000));   // once only
    }

    [Fact]
    public void UnkeyingEarlyReleasesIt()
    {
        var h = new PsTestHold();
        h.Start(2500, 0);
        Assert.False(h.ShouldRelease(true, 100));
        Assert.True(h.ShouldRelease(false, 600));
    }

    [Fact]
    public void NeverKeyedReleasesIt()
    {
        var h = new PsTestHold();
        h.Start(2500, 0);
        Assert.False(h.ShouldRelease(false, PsTestHold.KeyWithinMs - 1));
        Assert.True(h.ShouldRelease(false, PsTestHold.KeyWithinMs));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void NoHoldAskedIsNoHold(int ms)
    {
        var h = new PsTestHold();
        h.Start(ms, 0);
        Assert.False(h.Active);
        Assert.False(h.ShouldRelease(true, 10_000));
    }

    [Fact]
    public void CancelledOrTooLongStillEnds()
    {
        var h = new PsTestHold();
        h.Start(int.MaxValue, 0);
        Assert.False(h.ShouldRelease(true, 0));
        Assert.True(h.ShouldRelease(true, PsTestHold.MaxHoldMs));
        h.Start(2500, 0);
        h.Cancel();
        Assert.False(h.ShouldRelease(true, 10_000));
    }
}

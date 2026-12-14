using SimpleHPSDR.Dsp.Wdsp;
using Xunit;

namespace SimpleHPSDR.Dsp.Tests;

/// <summary>The NB1/NB2 timing an operator sends is in milliseconds and may be
/// anything; WDSP takes seconds and its setters trust the caller to stay inside
/// buffers sized for 2 ms.</summary>
public class NbTimingTests
{
    [Fact]
    public void NothingSetIsTheThetisRunningValues()
    {
        var t = WdspDspEngine.NbTiming.From(null, null, null, null, null);
        Assert.Equal(WdspDspEngine.NbTiming.Default, t);
        Assert.Equal(5e-5, t.Slew);
        Assert.Equal(5e-5, t.Lead);
        Assert.Equal(5e-5, t.Hang);
        Assert.Equal(0.05, t.BackTau);
        Assert.Equal(0, t.Mode);
    }

    [Fact]
    public void MillisecondsBecomeSeconds()
    {
        var t = WdspDspEngine.NbTiming.From(0.2, 0.5, 1.0, 100, 4);
        Assert.Equal(0.0002, t.Slew, 12);
        Assert.Equal(0.0005, t.Lead, 12);
        Assert.Equal(0.001, t.Hang, 12);
        Assert.Equal(0.1, t.BackTau, 12);
        Assert.Equal(4, t.Mode);
    }

    [Fact]
    public void TimesStayInsideWdspBuffers()
    {
        var t = WdspDspEngine.NbTiming.From(50, 1e9, 2.5, 1e6, 2);
        Assert.Equal(0.002, t.Slew, 12);
        Assert.Equal(0.002, t.Lead, 12);
        Assert.Equal(0.002, t.Hang, 12);
        Assert.Equal(0.5, t.BackTau, 12);
        // 2 ms at WDSP's largest rate must fit its 3,073-entry slew table.
        Assert.True((int)(t.Slew * 1_536_000) <= 3072);
    }

    [Fact]
    public void TooSmallIsRaisedAndNeverNegativeOrZeroBackTau()
    {
        var t = WdspDspEngine.NbTiming.From(0, -3, -0.001, 0, 0);
        Assert.Equal(1e-5, t.Slew, 12);
        Assert.Equal(0, t.Lead);
        Assert.Equal(0, t.Hang);
        Assert.Equal(0.001, t.BackTau, 12);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void NotANumberFallsBackToTheDefault(double bad)
    {
        Assert.Equal(WdspDspEngine.NbTiming.Default,
            WdspDspEngine.NbTiming.From(bad, bad, bad, bad, null));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(5)]
    [InlineData(99)]
    public void AnUnknownGapModeIsZero(int mode)
    {
        Assert.Equal(0, WdspDspEngine.NbTiming.From(null, null, null, null, mode).Mode);
    }
}

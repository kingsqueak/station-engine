using SimpleHPSDR.Dsp.Wdsp;
using Xunit;

namespace SimpleHPSDR.Dsp.Tests;

/// <summary>The CW audio peak filter's settings as they go to WDSP: centred on
/// the CW pitch, running in CW only, and kept inside sensible limits.</summary>
public class ApfSettingsTests
{
    [Fact]
    public void NothingSetIsOffAtThePitch()
    {
        var s = WdspDspEngine.ApfSettings.From(null, null, null, null, pitchHz: 600, cwMode: true);
        Assert.False(s.Run);
        Assert.Equal(600, s.CentreHz);
        Assert.Equal(100, s.WidthHz);
        Assert.Equal(2.0, s.Gain, 2);   // +6 dB
    }

    [Fact]
    public void TheCentreIsThePitchPlusTheTune()
    {
        Assert.Equal(450, WdspDspEngine.ApfSettings.From(true, 0, 50, 0, 450, true).CentreHz);
        Assert.Equal(880, WdspDspEngine.ApfSettings.From(true, 80, 50, 0, 800, true).CentreHz);
        Assert.Equal(520, WdspDspEngine.ApfSettings.From(true, -80, 50, 0, 600, true).CentreHz);
    }

    [Fact]
    public void RunsInCwOnly()
    {
        Assert.True(WdspDspEngine.ApfSettings.From(true, 0, 50, 0, 600, cwMode: true).Run);
        Assert.False(WdspDspEngine.ApfSettings.From(true, 0, 50, 0, 600, cwMode: false).Run);
        Assert.False(WdspDspEngine.ApfSettings.From(false, 0, 50, 0, 600, cwMode: true).Run);
    }

    [Fact]
    public void GainIsDecibelsAtTheCentre()
    {
        Assert.Equal(1.0, WdspDspEngine.ApfSettings.From(true, 0, 50, 0, 600, true).Gain, 6);
        Assert.Equal(4.0, WdspDspEngine.ApfSettings.From(true, 0, 50, 12.0412, 600, true).Gain, 3);
    }

    [Fact]
    public void ValuesAreClamped()
    {
        var s = WdspDspEngine.ApfSettings.From(true, 1e6, 1e6, 1e6, 600, true);
        Assert.Equal(850, s.CentreHz);
        Assert.Equal(WdspDspEngine.ApfSettings.MaxWidthHz, s.WidthHz);
        Assert.Equal(Math.Pow(10, 18 / 20.0), s.Gain, 6);

        s = WdspDspEngine.ApfSettings.From(true, -1e6, 0, -40, 250, true);
        Assert.Equal(WdspDspEngine.ApfSettings.MinCentreHz, s.CentreHz);   // 250 - 250 is below WDSP's floor
        Assert.Equal(WdspDspEngine.ApfSettings.MinWidthHz, s.WidthHz);
        Assert.Equal(1.0, s.Gain, 6);

        s = WdspDspEngine.ApfSettings.From(true, double.NaN, double.NaN, double.PositiveInfinity, 600, true);
        Assert.Equal(600, s.CentreHz);
        Assert.Equal(100, s.WidthHz);
        Assert.Equal(2.0, s.Gain, 2);
    }
}

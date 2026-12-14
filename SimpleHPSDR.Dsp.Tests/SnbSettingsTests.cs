using SimpleHPSDR.Dsp.Wdsp;
using Xunit;

namespace SimpleHPSDR.Dsp.Tests;

/// <summary>The SNB detector settings an operator sends may be anything;
/// WDSP's setters take them as they come.</summary>
public class SnbSettingsTests
{
    [Fact]
    public void NothingSetIsWdspsCreateValues()
    {
        var s = WdspDspEngine.SnbSettings.From(null, null, null, null, null);
        Assert.Equal(WdspDspEngine.SnbSettings.Default, s);
        Assert.Equal(8.0, s.K1);
        Assert.Equal(20.0, s.K2);
        Assert.Equal(2, s.Pre);
        Assert.Equal(2, s.Post);
        Assert.Equal(10, s.Bridge);
    }

    [Fact]
    public void ValuesPassThrough()
    {
        var s = WdspDspEngine.SnbSettings.From(6.5, 12, 4, 6, 0);
        Assert.Equal(new WdspDspEngine.SnbSettings(6.5, 12, 4, 6, 0), s);
    }

    [Fact]
    public void ValuesAreClamped()
    {
        var s = WdspDspEngine.SnbSettings.From(0, 1e9, -3, 1000, 1000);
        Assert.Equal(1, s.K1);
        Assert.Equal(200, s.K2);
        Assert.Equal(0, s.Pre);
        Assert.Equal(24, s.Post);
        Assert.Equal(48, s.Bridge);
        Assert.Equal(8.0, WdspDspEngine.SnbSettings.From(double.NaN, null, null, null, null).K1);
    }
}

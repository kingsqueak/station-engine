// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using SimpleHPSDR.IqSources.Rtl;

namespace SimpleHPSDR.IqSources.Tests;

public class HalfBandDecimatorTests
{
    private static double[] Tone(double cyclesPerSample, int n, double amp = 0.5)
    {
        var iq = new double[2 * n];
        for (int k = 0; k < n; k++)
        {
            iq[2 * k] = amp * Math.Cos(2 * Math.PI * cyclesPerSample * k);
            iq[2 * k + 1] = amp * Math.Sin(2 * Math.PI * cyclesPerSample * k);
        }
        return iq;
    }

    private static double[] Run(IqDecimator d, double[] input, int chunk)
    {
        var all = new List<double>();
        for (int at = 0; at < input.Length; at += 2 * chunk)
            all.AddRange(d.Process(input.AsSpan(at, Math.Min(2 * chunk, input.Length - at))).ToArray());
        return [.. all];
    }

    private static double LevelDb(double[] iq, double cyclesPerSample, int skip = 100)
    {
        int n = iq.Length / 2;
        double re = 0, im = 0;
        for (int k = skip; k < n; k++)
        {
            double c = Math.Cos(2 * Math.PI * cyclesPerSample * k), s = Math.Sin(2 * Math.PI * cyclesPerSample * k);
            re += iq[2 * k] * c + iq[2 * k + 1] * s;
            im += iq[2 * k + 1] * c - iq[2 * k] * s;
        }
        return 20 * Math.Log10(Math.Sqrt(re * re + im * im) / (n - skip));
    }

    // A tone at a fraction of the output rate, put in at the input rate, measured at the output.
    private static double Gain(int factor, double fractionOfOutput)
    {
        double inCycles = fractionOfOutput / factor;
        var out_ = Run(new IqDecimator(factor), Tone(inCycles, 8192 * factor), 1000);
        // What reaches the output is at the same frequency, folded into the output's band.
        double outCycles = fractionOfOutput - Math.Round(fractionOfOutput);
        return LevelDb(out_, outCycles) - 20 * Math.Log10(0.5);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(8)]
    public void ThePassbandIsFlat(int factor)
    {
        foreach (double f in new[] { 0.0, 0.1, -0.2, 0.3, -0.4, 0.42 })
            Assert.InRange(Gain(factor, f), -0.1, 0.1);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(8)]
    public void WhatWouldFoldBackIsSeventyDbDown(int factor)
    {
        // At the input rate, outside the output's band: 0.58 to 0.9 of the output rate on either side.
        foreach (double f in new[] { 0.58, -0.6, 0.75, -0.9 })
            Assert.True(Gain(factor, f) < -68, $"{f}: {Gain(factor, f):F1} dB");
    }

    [Fact]
    public void BlockSizesDoNotChangeTheOutput()
    {
        var input = Tone(0.013, 20_000);
        var whole = Run(new IqDecimator(8), input, 20_000);
        var bits = Run(new IqDecimator(8), input, 37);
        Assert.Equal(whole.Length, bits.Length);
        for (int k = 0; k < whole.Length; k++) Assert.Equal(whole[k], bits[k], 12);
        // Each halving holds back its filter's 62 samples before the first output; none is lost after that.
        Assert.InRange(whole.Length / 2, 20_000 / 8 - 60, 20_000 / 8);
    }

    [Fact]
    public void AFactorOfOnePassesTheSamplesThrough()
    {
        var input = Tone(0.1, 10);
        Assert.Equal(input, new IqDecimator(1).Process(input).ToArray());
    }
}

public class RtlRulesTests
{
    [Theory]
    [InlineData(7_100_000, false, false, true)]
    [InlineData(21_074_000, false, false, true)]
    [InlineData(24_000_000, false, false, false)]       // the tuner's floor: the tuner
    [InlineData(24_200_000, false, true, true)]          // coming down from direct: held until 24.5 MHz
    [InlineData(24_500_000, false, true, false)]
    [InlineData(28_074_000, false, false, false)]
    [InlineData(7_100_000, true, false, false)]          // a V4 upconverts: never direct sampling
    [InlineData(1_800_000, true, true, false)]
    public void DirectSamplingBelowTheTunersFloorOnlyWithoutAnUpconverter(double hz, bool upconverts, bool directNow, bool want) =>
        Assert.Equal(want, RtlSourceBase.WantsDirect(hz, upconverts, directNow));

    [Theory]
    [InlineData("10.0.0.5", "10.0.0.5:1234")]
    [InlineData(" Pi.Local:1235 ", "pi.local:1235")]
    [InlineData("rtl_tcp://10.0.0.5:1234/", "10.0.0.5:1234")]
    [InlineData("[::1]:1240", "[::1]:1240")]
    [InlineData("[::1]", "[::1]:1234")]
    [InlineData("::1", null)]
    [InlineData("host:port", null)]
    [InlineData("host:70000", null)]
    [InlineData("", null)]
    [InlineData("two words", null)]
    public void AnRtlTcpAddressIsHostAndPort(string typed, string? want) =>
        Assert.Equal(want, RtlTcpSource.NormalizeAddress(typed));

    [Theory]
    [InlineData("RTLSDRBlog", "Blog V4", true, "RTL-SDR Blog V4")]
    [InlineData("RTLSDRBlog", "Blog V4L", true, "RTL-SDR Blog V4 Lite")]
    [InlineData("RTLSDRBlog", "Blog V3", false, "RTL-SDR Blog V3")]
    // librtlsdr compares the strings exactly: anything else gets no upconverter from it.
    [InlineData("RTLSDRBlog", "Blog V4 Pro", false, "RTL-SDR Blog V4 Pro")]
    [InlineData("rtlsdrblog", "blog v4", false, "RTL-SDR blog v4")]
    [InlineData("Realtek", "RTL2838UHIDIR", false, "Generic RTL2832U OEM")]
    // A maker that keeps Realtek's USB ids is named by its own strings.
    [InlineData("Nooelec", "NESDR SMArt v5", false, "Nooelec NESDR SMArt v5")]
    public void ABlogV4IsToldByItsUsbStrings(string manufacturer, string product, bool v4, string model)
    {
        Assert.Equal(v4, RtlSdrSource.IsBlogV4(manufacturer, product));
        Assert.Equal(model, RtlSdrSource.ModelName(manufacturer, product, "Generic RTL2832U OEM"));
    }

    [Fact]
    public void ADongleWithNoSerialIsKnownByItsPlace()
    {
        Assert.Equal("00000001", RtlSdrSource.SerialFor(" 00000001 ", 3));
        Assert.Equal("rtl-index-3", RtlSdrSource.SerialFor("", 3));
    }

    // Runs where librtlsdr is installed (Homebrew's here): the binding loads and asks it. With no dongle
    // plugged in the list is empty and a start says so; with one, it is listed by its serial.
    [Fact]
    public void TheLibraryIsAskedWhenItIsThere()
    {
        if (!RtlSdrSource.LibraryLooksInstalled()) return;
        var radios = RtlSdrSource.ListRadios();
        Assert.All(radios, r => Assert.Equal(RtlSdrSource.FamilyName, r.Family));
        if (radios.Count > 0) return;
        using var src = new RtlSdrSource(NullLogger<RtlSdrSource>.Instance) { Serial = "00000001", OnlyThisRadio = true };
        var ex = Assert.Throws<InvalidOperationException>(() => src.Start(192_000, 7_100_000));
        Assert.Contains("no RTL-SDR is plugged in", ex.Message);
    }

    [Fact]
    public void AGreetingIsRtl0ThenTheTunerAndItsGains()
    {
        byte[] g = [(byte)'R', (byte)'T', (byte)'L', (byte)'0', 0, 0, 0, 5, 0, 0, 0, 29];
        Assert.Equal((RtlTuner.R820T, 29), RtlTcpSource.ParseGreeting(g));
        g[3] = (byte)'1';
        Assert.Null(RtlTcpSource.ParseGreeting(g));
    }

    [Fact]
    public void ACommandIsItsCodeThenTheArgumentBigEndian()
    {
        Assert.Equal(new byte[] { 0x01, 0x00, 0x6C, 0x5E, 0x30 }, RtlTcpSource.Frame(RtlTcpSource.Cmd.Freq, 7_102_000));
        Assert.Equal(new byte[] { 0x05, 0xFF, 0xFF, 0xFF, 0xFD }, RtlTcpSource.Frame(RtlTcpSource.Cmd.Ppm, unchecked((uint)-3)));
    }
}

/// <summary>The rtl_tcp source against the fake server, at real pace.</summary>
public sealed class RtlTcpSourceTests : IDisposable
{
    private readonly List<IDisposable> _cleanup = [];

    public void Dispose()
    {
        for (int k = _cleanup.Count - 1; k >= 0; k--) _cleanup[k].Dispose();
    }

    private FakeRtlTcpServer Server(RtlTuner tuner = RtlTuner.R820T)
    {
        var s = new FakeRtlTcpServer(tuner);
        _cleanup.Add(s);
        return s;
    }

    private RtlTcpSource Source(FakeRtlTcpServer server)
    {
        var src = new RtlTcpSource(NullLogger<RtlTcpSource>.Instance) { Serial = server.Address, OnlyThisRadio = true };
        _cleanup.Add(src);
        return src;
    }

    private static bool WaitFor(Func<bool> condition, int ms = 3000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            if (condition()) return true;
            Thread.Sleep(20);
        }
        return condition();
    }

    [Fact]
    public void ItSetsTheDongleUpThenStreams()
    {
        var server = Server();
        var src = Source(server);
        long samples = 0;
        src.Samples += (ReadOnlySpan<double> iq, in IqBlockInfo info) =>
        {
            Assert.Equal(192_000, info.SampleRateHz);
            Interlocked.Add(ref samples, iq.Length / 2);
        };
        src.Start(192_000, 14_100_000);
        Assert.Equal("RTL-SDR (R820T) over rtl_tcp", src.Radio!.Model);
        Assert.Equal(server.Address, src.Radio.Serial);
        Assert.True(WaitFor(() => server.Frequency == 14_100_000 && server.SampleRate == RtlSourceBase.HardwareRateHz));
        Assert.Equal(2, server.DirectSampling);                     // 14.1 MHz on an R820T: the Q branch
        // The dongle runs at 1536k; a second of it is a second at 192k after three halvings (the first 400 ms are thrown away).
        Thread.Sleep(1500);
        long got = Interlocked.Read(ref samples);
        Assert.InRange(got, 192_000 * 0.8, 192_000 * 1.3);
        Assert.True(src.IsRunning);
    }

    [Fact]
    public void ACarrierLandsWhereItShouldInTheSpan()
    {
        var server = Server();
        server.CarriersHz = [7_150_000];
        server.NoiseDbfs = -70;
        var src = Source(server);
        var kept = new List<double>();
        src.Samples += (ReadOnlySpan<double> iq, in IqBlockInfo _) => { lock (kept) if (kept.Count < 2 * 96_000) kept.AddRange(iq.ToArray()); };
        src.Start(192_000, 7_100_000);
        Assert.True(WaitFor(() => { lock (kept) return kept.Count >= 2 * 96_000; }));
        double[] iq;
        lock (kept) iq = [.. kept];
        // +50 kHz at 192k: about -30 dBFS there, nothing much at -50 kHz.
        double at = Level(iq, 50_000.0 / 192_000), mirror = Level(iq, -50_000.0 / 192_000);
        Assert.InRange(at, -33, -27);
        Assert.True(mirror < at - 30, $"mirror {mirror:F1} against {at:F1}");
    }

    private static double Level(double[] iq, double cycles)
    {
        int n = iq.Length / 2;
        double re = 0, im = 0;
        for (int k = 0; k < n; k++)
        {
            double c = Math.Cos(2 * Math.PI * cycles * k), s = Math.Sin(2 * Math.PI * cycles * k);
            re += iq[2 * k] * c + iq[2 * k + 1] * s;
            im += iq[2 * k + 1] * c - iq[2 * k] * s;
        }
        return 20 * Math.Log10(Math.Sqrt(re * re + im * im) / n);
    }

    [Fact]
    public void PairsSplitAcrossReadsAreJoined()
    {
        var server = Server();
        server.OddChunks = true;
        server.CarriersHz = [7_150_000];
        server.NoiseDbfs = -70;
        var src = Source(server);
        var kept = new List<double>();
        src.Samples += (ReadOnlySpan<double> iq, in IqBlockInfo _) => { lock (kept) if (kept.Count < 2 * 48_000) kept.AddRange(iq.ToArray()); };
        src.Start(192_000, 7_100_000);
        Assert.True(WaitFor(() => { lock (kept) return kept.Count >= 2 * 48_000; }));
        double[] iq;
        lock (kept) iq = [.. kept];
        // A pair taken apart wrongly would swap I and Q from there on: the carrier would show at -50 kHz.
        Assert.True(Level(iq, 50_000.0 / 192_000) > Level(iq, -50_000.0 / 192_000) + 30);
    }

    [Fact]
    public void TuningAcrossTheTunersFloorSwitchesDirectSampling()
    {
        var server = Server();
        var src = Source(server);
        src.Start(768_000, 7_100_000);
        Assert.True(WaitFor(() => server.DirectSampling == 2));
        Assert.Equal(RtlHfPath.DirectSampling, src.HfPath);
        Assert.Equal(0, src.MaxGainStep);
        Assert.Equal(0, src.GainDb);

        src.Tune(28_074_000);
        Assert.True(WaitFor(() => server.DirectSampling == 0 && server.Frequency == 28_074_000));
        Assert.Equal(RtlHfPath.Tuner, src.HfPath);
        Assert.Equal(28, src.MaxGainStep);
        // Back on the tuner, its gain is set again: re-initialised, it would be at its defaults.
        var after = server.Commands.SkipWhile(c => c.Code != 0x09).ToList();
        Assert.Contains(after, c => c.Code == 0x04);

        src.Tune(24_200_000);                // within the hysteresis: still the tuner
        Assert.True(WaitFor(() => server.Frequency == 24_200_000));
        Assert.Equal(0, server.DirectSampling);
        src.Tune(23_900_000);
        Assert.True(WaitFor(() => server.DirectSampling == 2 && server.Frequency == 23_900_000));
        // Direct sampling first, then the frequency (librtlsdr takes the frequency as the DDC's then).
        var last = server.Commands.TakeLast(6).ToList();
        Assert.True(last.FindLastIndex(c => c.Code == 0x09) < last.FindLastIndex(c => c.Code == 0x01));
    }

    [Fact]
    public void AnR828DIsTakenForABlogV4AndNeverDirectSamples()
    {
        var server = Server(RtlTuner.R828D);
        var src = Source(server);
        src.Start(384_000, 7_100_000);
        Assert.True(WaitFor(() => server.Frequency == 7_100_000));
        Assert.Equal(0, server.DirectSampling);
        Assert.True(src.Upconverts);
        Assert.Equal(RtlHfPath.Upconverter, src.HfPath);
        Assert.True(src.GainDb > 0);
    }

    [Fact]
    public void ManualGainStepsAreTheTunersGainsMostFirst()
    {
        var server = Server();
        var src = Source(server);
        src.AutoGain = false;
        src.GainStep = 3;
        src.Start(192_000, 50_000_000);
        Assert.True(WaitFor(() => server.GainTenths == 439));
        Assert.Equal(1, server.GainMode);
        Assert.Equal(43.9, src.GainDb, 1);
        Assert.Equal(new[] { 49.6, 48.0, 44.5, 43.9 }, src.GainStepsDb.Take(4));
        src.GainStep = 0;
        Assert.True(WaitFor(() => server.GainTenths == 496));
        Assert.Equal(49.6, src.GainDb, 1);
    }

    [Fact]
    public void AnOverloadTurnsTheGainDownAndIsCounted()
    {
        var server = Server();
        var src = Source(server);
        src.AutoGain = true;
        src.GainStep = 0;
        src.Start(192_000, 50_000_000);
        Assert.True(WaitFor(() => server.GainTenths == 496));
        server.Clip = true;
        Assert.True(WaitFor(() => server.GainTenths <= 434, 4000), $"gain {server.GainTenths}");
        Assert.True(src.OverloadCount > 0);
        Assert.True(src.ActiveGainStep > 0);
        Assert.Equal(0, src.GainStep);                // the operator's setting is not changed
    }

    [Fact]
    public void AfterAnOverloadTheGainIsNotPutStraightBack()
    {
        var server = Server();
        var src = Source(server);
        src.AutoGain = true;
        src.GainStep = 0;
        src.Start(192_000, 50_000_000);
        Assert.True(WaitFor(() => server.GainTenths == 496));
        server.Clip = true;
        Assert.True(WaitFor(() => server.GainTenths <= 434, 4000), $"gain {server.GainTenths}");
        server.Clip = false;
        Thread.Sleep(1500);                          // what was queued while clipping has been acted on
        int cut = server.GainTenths;
        // The band is quiet again (-45 dBFS, far under the set point): the trim alone would turn it up
        // within its three seconds. The overload holds it for ClipHold.
        Thread.Sleep(5000);
        Assert.True(server.GainTenths <= cut, $"gain {server.GainTenths} after a cut to {cut}");
        // The operator's own step forgets the overload.
        src.GainStep = 1;
        src.GainStep = 0;
        Assert.True(WaitFor(() => server.GainTenths > cut, 6000), $"gain {server.GainTenths}");
    }

    [Fact]
    public void DirectSamplingNeverUsesTheRtlAgcAndHasItsOwnMeterTrim()
    {
        var server = Server();
        var src = Source(server);
        src.AutoGain = true;
        src.Start(384_000, 3_900_000);
        Assert.True(WaitFor(() => server.DirectSampling == 2 && server.Frequency == 3_900_000));
        Assert.Equal(RtlSourceBase.DirectMeterTrimDb, src.MeterTrimDb);
        src.AutoGain = false;
        src.AutoGain = true;
        Thread.Sleep(300);
        // 0x08 is rtl_tcp's "set AGC mode": only ever sent as off.
        Assert.DoesNotContain(server.Commands, c => c.Code == 0x08 && c.Arg != 0);
        src.Tune(50_000_000);
        Assert.True(WaitFor(() => server.DirectSampling == 0));
        Assert.Equal(RtlSourceBase.TunerMeterTrimDb, src.MeterTrimDb);
    }

    [Fact]
    public void HeldGainStandsStillThroughAnOver()
    {
        var server = Server();
        var src = Source(server);
        src.AutoGain = true;
        src.Start(192_000, 50_000_000);
        Assert.True(WaitFor(() => server.GainTenths == 496));
        src.HoldGain = true;
        server.Clip = true;
        Thread.Sleep(1200);
        Assert.Equal(496, server.GainTenths);
        Assert.Equal(0, src.OverloadCount);
        server.Clip = false;
        src.HoldGain = false;
        Thread.Sleep(500);
        Assert.Equal(496, server.GainTenths);
    }

    [Fact]
    public void ABusyServerIsReportedNotWaitedForEver()
    {
        var server = Server();
        server.Silent = true;
        var src = Source(server);
        var sw = Stopwatch.StartNew();
        var ex = Assert.Throws<InvalidOperationException>(() => src.Start(192_000, 7_100_000));
        Assert.Contains("did not greet", ex.Message);
        Assert.InRange(sw.ElapsedMilliseconds, 2000, 6000);
        Assert.False(src.IsRunning);
    }

    [Fact]
    public void NothingListeningIsSaidPlainly()
    {
        var server = Server();
        string address = server.Address;
        server.Dispose();
        var src = new RtlTcpSource(NullLogger<RtlTcpSource>.Instance) { Serial = address, OnlyThisRadio = true };
        _cleanup.Add(src);
        var ex = Assert.Throws<InvalidOperationException>(() => src.Start(192_000, 7_100_000));
        Assert.Contains("refused", ex.Message);
    }

    [Fact]
    public void ALostConnectionIsMadeAgain()
    {
        var server = Server();
        var src = Source(server);
        string? failed = null;
        src.Failed += why => failed = why;
        long samples = 0;
        src.Samples += (ReadOnlySpan<double> iq, in IqBlockInfo _) => Interlocked.Add(ref samples, iq.Length / 2);
        src.Start(192_000, 7_100_000);
        Assert.True(WaitFor(() => Interlocked.Read(ref samples) > 10_000));
        server.DropClient();
        Assert.True(WaitFor(() => server.Connections == 2, 5000));
        long before = Interlocked.Read(ref samples);
        Assert.True(WaitFor(() => Interlocked.Read(ref samples) > before + 50_000, 3000));
        Assert.Null(failed);
        Assert.True(src.IsRunning);
        // Set up again as it was.
        Assert.True(WaitFor(() => server.Frequency == 7_100_000 && server.DirectSampling == 2));
    }

    [Fact]
    public void AStallIsTakenForALostDongle()
    {
        var server = Server();
        var src = Source(server);
        src.Start(192_000, 7_100_000);
        Assert.True(WaitFor(() => server.BytesSent > 100_000));
        server.Stall = true;
        Thread.Sleep(3500);
        server.Stall = false;
        Assert.True(WaitFor(() => server.Connections == 2, 4000));
    }

    [Fact]
    public async Task AServerGoneForGoodEndsInFailed()
    {
        var server = Server();
        var src = Source(server);
        var failed = new TaskCompletionSource<string>();
        src.Failed += why => failed.TrySetResult(why);
        src.Start(192_000, 7_100_000);
        Assert.True(WaitFor(() => server.BytesSent > 10_000));
        server.Dispose();
        var first = await Task.WhenAny(failed.Task, Task.Delay(12_000));
        Assert.True(first == failed.Task, "Failed was not raised");
        Assert.False(src.IsRunning);
        src.Stop();
    }

    [Fact]
    public void StopEndsTheStreamAndFreesTheServer()
    {
        var server = Server();
        var src = Source(server);
        long samples = 0;
        src.Samples += (ReadOnlySpan<double> iq, in IqBlockInfo _) => Interlocked.Add(ref samples, iq.Length / 2);
        src.Start(192_000, 7_100_000);
        Assert.True(WaitFor(() => Interlocked.Read(ref samples) > 10_000));
        src.Stop();
        long at = Interlocked.Read(ref samples);
        Thread.Sleep(300);
        Assert.Equal(at, Interlocked.Read(ref samples));
        // The server takes the next client.
        var again = Source(server);
        again.Start(192_000, 7_100_000);
        Assert.True(again.IsRunning);
    }

    [Fact]
    public void APpmOfZeroIsSentTooAndTheBiasTIsSwitchedOffOnStop()
    {
        // The server keeps its dongle open between clients: the last client's ppm and bias T stay unless sent.
        var server = Server();
        var src = Source(server);
        src.BiasT = true;
        src.Start(192_000, 145_500_000);
        Assert.True(WaitFor(() => server.Commands.Any(c => c.Code == 0x0e)));
        Assert.Contains(new FakeRtlTcpServer.Command(0x05, 0), server.Commands);
        Assert.Contains(new FakeRtlTcpServer.Command(0x0e, 1), server.Commands);
        server.ClearCommands();
        src.Stop();
        Assert.True(WaitFor(() => server.Commands.Contains(new FakeRtlTcpServer.Command(0x0e, 0))));
    }
}

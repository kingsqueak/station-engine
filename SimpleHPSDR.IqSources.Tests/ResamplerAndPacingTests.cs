// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using System.Diagnostics;
using SimpleHPSDR.IqSources.SdrPlay;

namespace SimpleHPSDR.IqSources.Tests;

/// <summary>Low IF's rates resampled to the engine's ladder.</summary>
public class LowIfPlanTests
{
    [Theory]
    [InlineData(1_536_000, 2_000_000, 1)]
    [InlineData(768_000, 1_000_000, 2)]
    [InlineData(384_000, 500_000, 4)]
    [InlineData(192_000, 250_000, 8)]
    public void TheEngineRatesComeFromTheRateAboveResampled(int outHz, int deviceHz, int decimation)
    {
        var plan = SdrPlaySource.LowIfPlanFor(outHz);
        Assert.NotNull(plan);
        Assert.Equal((deviceHz, decimation, true), plan!.Value);
        Assert.Equal(outHz, (long)deviceHz * SdrPlaySource.LowIfUp / SdrPlaySource.LowIfDown);
    }

    [Theory]
    [InlineData(2_000_000, 1)]
    [InlineData(500_000, 4)]
    public void LowIfsOwnRatesComeStraightThrough(int hz, int decimation) =>
        Assert.Equal((hz, decimation, false), SdrPlaySource.LowIfPlanFor(hz)!.Value);

    [Theory]
    [InlineData(300_000)]
    [InlineData(1_000_001)]
    [InlineData(3_072_000)]
    public void OtherRatesAreRefused(int hz) => Assert.Null(SdrPlaySource.LowIfPlanFor(hz));

    [Fact]
    public void LowIfIsTheDefault() => Assert.True(new SdrPlaySource().LowIf);
}

public class RationalResamplerTests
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

    private static double[] Run(RationalResampler r, double[] input, int chunk)
    {
        var all = new List<double>();
        var buf = new double[2 * r.MaxOutput(chunk)];
        for (int at = 0; at < input.Length; at += 2 * chunk)
        {
            int len = Math.Min(2 * chunk, input.Length - at);
            int made = r.Process(input.AsSpan(at, len), buf);
            all.AddRange(buf.AsSpan(0, 2 * made).ToArray());
        }
        return [.. all];
    }

    // The level of a tone at a known frequency, away from the filter's start-up.
    private static double LevelDb(double[] iq, double cyclesPerSample)
    {
        int n = iq.Length / 2, skip = 200;
        double re = 0, im = 0;
        for (int k = skip; k < n; k++)
        {
            double c = Math.Cos(2 * Math.PI * cyclesPerSample * k), s = Math.Sin(2 * Math.PI * cyclesPerSample * k);
            re += iq[2 * k] * c + iq[2 * k + 1] * s;
            im += iq[2 * k + 1] * c - iq[2 * k] * s;
        }
        return 20 * Math.Log10(Math.Sqrt(re * re + im * im) / (n - skip));
    }

    private static double PowerDb(double[] iq)
    {
        int n = iq.Length / 2, skip = 200;
        double sum = 0;
        for (int k = skip; k < n; k++) sum += iq[2 * k] * iq[2 * k] + iq[2 * k + 1] * iq[2 * k + 1];
        return 10 * Math.Log10(sum / (n - skip));
    }

    [Fact]
    public void TheRatioIsExactOverALongRun()
    {
        var r = new RationalResampler(96, 125);
        var input = Tone(0.01, 125 * 400);
        var output = Run(r, input, 504);
        // Short only by the filter's lead-in: its length in input samples, once.
        Assert.InRange(output.Length / 2, 96 * 400 - RationalResampler.TapsPerPhase, 96 * 400);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(0.05)]      // 100 kHz at 2 MS/s
    [InlineData(-0.2)]      // -400 kHz
    [InlineData(0.33)]      // 660 kHz: 0.43 of the output rate, the edge of the flat part
    public void ATonePassesAtItsOwnFrequencyAndLevel(double cyclesPerInputSample)
    {
        var r = new RationalResampler(96, 125);
        var output = Run(r, Tone(cyclesPerInputSample, 60_000), 504);
        double outFreq = cyclesPerInputSample * 125 / 96;
        Assert.InRange(LevelDb(output, outFreq), -6.02 - 0.1, -6.02 + 0.1);     // 0.5 in, 0.5 out
    }

    [Theory]
    [InlineData(0.44)]      // 880 kHz at 2 MS/s: 0.573 of the output rate, would fold to 656 kHz
    [InlineData(-0.47)]
    [InlineData(0.5)]
    public void WhatWouldFoldBackIsEightyDbDown(double cyclesPerInputSample)
    {
        var r = new RationalResampler(96, 125);
        var output = Run(r, Tone(cyclesPerInputSample, 60_000), 504);
        Assert.True(PowerDb(output) < -6.02 - 78, $"{PowerDb(output):0.0} dB");
    }

    [Fact]
    public void TheBlockSizeDoesNotChangeTheSamples()
    {
        var input = Tone(0.07, 20_000);
        var whole = Run(new RationalResampler(96, 125), input, 20_000);
        foreach (int chunk in new[] { 1, 7, 63, 504, 4096 })
        {
            var parts = Run(new RationalResampler(96, 125), input, chunk);
            Assert.Equal(whole.Length, parts.Length);
            for (int k = 0; k < whole.Length; k++) Assert.Equal(whole[k], parts[k], 12);
        }
    }

    [Fact]
    public void TheRatioIsReduced()
    {
        var r = new RationalResampler(192, 250);
        Assert.Equal(96, r.Up);
        Assert.Equal(125, r.Down);
    }

    [Fact]
    public void ItKeepsUpWithTheWidestRate()
    {
        // 2 MS/s in for a second's worth, in the radio's block size. Generous: a loaded CI machine still passes.
        var r = new RationalResampler(96, 125);
        var block = Tone(0.03, 504);
        var buf = new double[2 * r.MaxOutput(504)];
        r.Process(block, buf);
        var sw = Stopwatch.StartNew();
        for (int k = 0; k < 2_000_000 / 504; k++) r.Process(block, buf);
        Assert.True(sw.ElapsedMilliseconds < 700, $"{sw.ElapsedMilliseconds} ms for one second of samples");
    }
}

public class PacedIqBufferTests
{
    [Fact]
    public void ABurstyFeedComesOutEvenAndComplete()
    {
        const int rate = 192_000;
        long got = 0;
        long lastTick = 0, worstGap = 0;
        double expected = 0;
        bool inOrder = true;
        using var buf = new PacedIqBuffer(rate, block =>
        {
            var iq = block.Span;
            long now = Stopwatch.GetTimestamp();
            if (lastTick != 0) worstGap = Math.Max(worstGap, now - lastTick);
            lastTick = now;
            for (int k = 0; k < iq.Length; k += 2)
            {
                if (iq[k] != expected) inOrder = false;
                expected = iq[k] + 1;
            }
            got += iq.Length / 2;
        });
        buf.Start();

        // 2.4 s of samples, with a 120 ms hold every 600 ms and the backlog sent at once after it.
        var block = new double[2 * 960];        // 5 ms
        double counter = 0;
        long sent = 0;
        var sw = Stopwatch.StartNew();
        long nextHold = 600;
        while (sw.ElapsedMilliseconds < 2400)
        {
            if (sw.ElapsedMilliseconds >= nextHold)
            {
                Thread.Sleep(120);
                nextHold += 600;
            }
            long due = sw.ElapsedMilliseconds * rate / 1000;
            while (due - sent >= 960)
            {
                for (int k = 0; k < 960; k++) { block[2 * k] = counter; block[2 * k + 1] = -counter; counter++; }
                buf.Write(block);
                sent += 960;
            }
            Thread.Sleep(1);
        }
        Thread.Sleep(400);      // let it drain to below a block... it stops when the fill runs out
        buf.Stop();

        Assert.True(inOrder, "samples out of order or missing");
        Assert.Equal(0, buf.OverflowSamples);
        // Everything but what is still held (less than the target and a block) came out.
        Assert.InRange(got, sent - rate * 0.2, sent);
        // No hold-up like the feed's own 120 ms: the worst gap between blocks is a scheduler's, not a burst's.
        Assert.True(worstGap * 1000.0 / Stopwatch.Frequency < 60, $"worst gap {worstGap * 1000.0 / Stopwatch.Frequency:0} ms");
    }

    [Fact]
    public void NothingComesOutBeforeTheTargetIsHeld()
    {
        long got = 0;
        using var buf = new PacedIqBuffer(192_000, iq => Interlocked.Add(ref got, iq.Length / 2), targetMs: 150);
        buf.Start();
        buf.Write(new double[2 * 9_600]);       // 50 ms
        Thread.Sleep(80);
        Assert.Equal(0, Interlocked.Read(ref got));
        buf.Write(new double[2 * 28_800]);      // 200 ms held now
        Thread.Sleep(80);
        Assert.True(Interlocked.Read(ref got) > 0);
    }

    [Fact]
    public void AReaderThatStopsLosesTheOldestNotTheNewest()
    {
        using var buf = new PacedIqBuffer(192_000, _ => { });
        // Never started: nothing reads. Two seconds of samples go in.
        var block = new double[2 * 1920];
        for (int k = 0; k < 200; k++) buf.Write(block);
        Assert.True(buf.OverflowSamples > 0);
        Assert.InRange(buf.FillMs, 100, 700);
    }

    [Fact]
    public void BlocksAreAboutAMillisecondAndAThird()
    {
        Assert.Equal(2048, new PacedIqBuffer(1_536_000, _ => { }).BlockSamples);
        Assert.Equal(256, new PacedIqBuffer(192_000, _ => { }).BlockSamples);
    }
}

public class ToneIqSourceTests
{
    [Fact]
    public void ItRunsAtItsRateAndAnnouncesARetune()
    {
        using var src = new ToneIqSource();
        long n = 0;
        int retunes = 0;
        src.Samples += (ReadOnlySpan<double> iq, in IqBlockInfo info) =>
        {
            Interlocked.Add(ref n, iq.Length / 2);
            if (info.Retuned) Interlocked.Increment(ref retunes);
        };
        src.Start(192_000, 14_200_000);
        Thread.Sleep(500);
        src.Tune(14_250_000);
        Thread.Sleep(500);
        src.Stop();
        Assert.InRange(Interlocked.Read(ref n), 192_000 * 0.8, 192_000 * 1.1);
        Assert.Equal(2, retunes);       // the start and the move
        Assert.Equal(14_250_000, src.CenterHz);
    }

    [Fact]
    public void ARateItDoesNotHaveIsRefused()
    {
        using var src = new ToneIqSource();
        Assert.Throws<InvalidOperationException>(() => src.Start(48_000, 7e6));
    }
}

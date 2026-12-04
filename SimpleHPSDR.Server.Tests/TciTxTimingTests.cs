// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using SimpleHPSDR.Protocol2;
using SimpleHPSDR.Server.Tci;
using Xunit.Abstractions;

namespace SimpleHPSDR.Server.Tests;

/// <summary>
/// TCI transmit timing: TX_CHRONO pacing and the Protocol 2 startup lead.
/// A TCI client answers each chrono with one 2048-sample block (42.667 ms at
/// 48 kHz); the radio's TX FIFO is kept at only ~6.5 ms, so the playout has
/// to tolerate the chrono-to-audio lateness some other way.
/// </summary>
public class TciTxTimingTests(ITestOutputHelper output)
{
    private static readonly long Freq = Stopwatch.Frequency;
    private static readonly long Spacing = TciServer.TciTxChronoSpacingSwTicks;
    private static long Ms(double ms) => (long)Math.Round(ms * Freq / 1000.0);

    [Fact]
    public void ChronoSpacing_IsOneBlockOfRealTime()
    {
        Assert.Equal(2048.0 / 48000.0, Spacing / (double)Freq, 6);
    }

    [Fact]
    public void TryAdvance_PacesAtSpacing_AndKeepsFractionalCredit()
    {
        long last = -Spacing; // seeded one spacing in the past, as the server does
        int sent = 0;
        // Service every 1 ms for 10 s: exactly one chrono per spacing.
        for (long t = 0; t <= Ms(10_000); t += Ms(1))
        {
            while (TciServer.TryAdvanceTxChrono(t, transportBacklogSamples: 0, ref last)) sent++;
        }
        Assert.Equal((int)(Ms(10_000) / Spacing) + 1, sent);
    }

    [Fact]
    public void TryAdvance_BacklogGate_HoldsAndOwesAtMostOne()
    {
        long last = 0;
        long now = 10 * Spacing; // ten chronos overdue
        Assert.False(TciServer.TryAdvanceTxChrono(now, TciServer.TciTxBlockSamples, ref last));
        Assert.Equal(now - Spacing, last);
        Assert.True(TciServer.TryAdvanceTxChrono(now, 0, ref last));
        Assert.False(TciServer.TryAdvanceTxChrono(now, 0, ref last));
    }

    [Fact]
    public void TryAdvance_UnknownTransportBacklog_StillPaces()
    {
        long last = -Spacing;
        Assert.True(TciServer.TryAdvanceTxChrono(0, -1, ref last));
        Assert.False(TciServer.TryAdvanceTxChrono(Spacing - 1, -1, ref last));
        Assert.True(TciServer.TryAdvanceTxChrono(Spacing, -1, ref last));
    }

    [Fact]
    public void ChronoWait_WakesAtTheDueTime()
    {
        Assert.Equal(0, TciServer.TciTxChronoWaitMs(Spacing, 0, lastChronoTicks: 0));
        Assert.Equal(43, TciServer.TciTxChronoWaitMs(0, 0, lastChronoTicks: 0)); // 42.667 rounded up
        Assert.Equal(1, TciServer.TciTxChronoWaitMs(Spacing - Ms(0.2), 0, lastChronoTicks: 0));
        // Gate closed: re-check every millisecond.
        Assert.Equal(1, TciServer.TciTxChronoWaitMs(0, TciServer.TciTxBlockSamples, 0));
    }

    [Fact]
    public void StartupBuffer_TimingExactStream_HoldsTheLeadThenReleases()
    {
        var buf = new TxIqStartupBuffer();
        int lead = TxIqStartupBuffer.TimingExactLeadMs;
        Assert.Equal(lead, buf.WaitMilliseconds(1, now: 0, Freq, bypass: false, lead));
        Assert.Equal(1, buf.WaitMilliseconds(1, Ms(lead - 0.5), Freq, false, lead));
        Assert.Equal(0, buf.WaitMilliseconds(1, Ms(lead), Freq, false, lead));
        // Released for the rest of the epoch, even if the queue empties.
        Assert.Equal(0, buf.WaitMilliseconds(1, Ms(lead + 1), Freq, false, lead));
        // The next transmission (epoch) takes the lead again.
        Assert.Equal(lead, buf.WaitMilliseconds(2, Ms(5000), Freq, false, lead));
    }

    [Fact]
    public void StartupBuffer_Bypass_ReleasesAtOnce()
    {
        var buf = new TxIqStartupBuffer();
        Assert.Equal(0, buf.WaitMilliseconds(1, 0, Freq, bypass: true, TxIqStartupBuffer.TimingExactLeadMs));
    }

    // --- Playout simulation -------------------------------------------------
    //
    // Models one transmission: the chrono scheduler (the real TryAdvanceTxChrono
    // and TciTxChronoWaitMs), the client's reply, and the radio's playout of
    // the blocks. A dropout is the radio running out of samples between
    // blocks. Timer wake-ups and client replies get random lateness.

    private enum Scheduler { Timer20Ms, DuePump }

    /// <summary>What Protocol2Client does when a timing-exact stream ran dry
    /// for want of input: nothing, hold a full lead (engine 0595827), or hold
    /// as long as it ran dry, up to the lead (TxIqStartupBuffer.RearmLeadMs).</summary>
    private enum Rearm { None, FullLead, Shortfall }

    /// <summary>HoldMsMax: the longest the radio went without audio in one
    /// event, the shortfall plus any re-arm hold after it.</summary>
    private readonly record struct SimResult(int Underruns, double DeficitMsMax, double LateMsMax, int Chronos,
        double LastUnderrunMs, double HoldMsMax = 0);

    private static SimResult Simulate(Scheduler scheduler, int leadMs, double wakeJitterMs,
        double replyMinMs, double replyMaxMs, int seed, double seconds = 30,
        double skipAtMs = -1, int skipChronos = 0, Rearm rearm = Rearm.None,
        double lateReplyAtMs = -1, double lateReplyByMs = 0)
    {
        const double dt = 0.05;               // ms
        const double blockMs = 2048 / 48.0;   // 42.667 ms of audio per chrono
        const double fifoMs = 1250 / 192.0;   // P2 radio FIFO target, ~6.5 ms
        var rng = new Random(seed);

        long last = 0;
        double nextService;
        if (scheduler == Scheduler.Timer20Ms)
        {
            last = -Spacing;
            nextService = 20 + rng.NextDouble() * wakeJitterMs; // first timer fire
        }
        else
        {
            last = -Spacing;
            nextService = rng.NextDouble() * wakeJitterMs;
        }
        int timerTick = 1;

        var arrivals = new List<double>();
        double buffered = 0;         // ms of audio queued + in the radio FIFO
        double? playStart = null;
        bool empty = false;
        double deficit = 0, deficitMax = 0, lateMax = 0, lastUnderrun = -1, holdMax = 0;
        int underruns = 0, chronos = 0, toSkip = 0;
        bool skipArmed = skipAtMs >= 0;
        bool lateArmed = lateReplyAtMs >= 0;

        for (double now = 0; now < seconds * 1000; now += dt)
        {
            for (int i = arrivals.Count - 1; i >= 0; i--)
            {
                if (arrivals[i] > now) continue;
                arrivals.RemoveAt(i);
                buffered += blockMs;
                playStart ??= now + leadMs;
                if (empty)
                {
                    deficitMax = Math.Max(deficitMax, deficit);
                    empty = false;
                    // Protocol2Client: ran dry for want of input -> take the lead again.
                    double hold = rearm switch
                    {
                        Rearm.FullLead => leadMs,
                        Rearm.Shortfall => TxIqStartupBuffer.RearmLeadMs(deficit),
                        _ => 0,
                    };
                    playStart = now + hold;
                    holdMax = Math.Max(holdMax, deficit + hold);
                }
            }

            if (playStart is { } ps && now >= ps)
            {
                if (buffered > 0)
                {
                    buffered -= dt;
                    if (buffered <= 0)
                    {
                        buffered = 0;
                        underruns++;
                        lastUnderrun = now;
                        empty = true;
                        deficit = 0;
                    }
                }
                else if (empty) deficit += dt;
            }

            if (now < nextService) continue;

            long nowTicks = Ms(now);
            double queuedMs = playStart is { } p && now >= p ? Math.Max(0, buffered - fifoMs) : buffered;
            int backlog = (int)(queuedMs * 48);
            int sent = 0;
            while (sent < TciServer.TciTxBurstCount)
            {
                long due = last + Spacing;
                if (!TciServer.TryAdvanceTxChrono(nowTicks, backlog, ref last)) break;
                lateMax = Math.Max(lateMax, (nowTicks - due) * 1000.0 / Freq);
                if (skipArmed && now >= skipAtMs) { skipArmed = false; toSkip = skipChronos; }
                if (toSkip > 0) toSkip--; // the client ignores this one
                else
                {
                    double reply = replyMinMs + rng.NextDouble() * (replyMaxMs - replyMinMs);
                    if (lateArmed && now >= lateReplyAtMs) { lateArmed = false; reply += lateReplyByMs; }
                    arrivals.Add(now + reply);
                }
                sent++;
                chronos++;
            }

            if (scheduler == Scheduler.Timer20Ms)
            {
                nextService = 20.0 * ++timerTick + rng.NextDouble() * wakeJitterMs;
            }
            else
            {
                int waitMs = sent >= TciServer.TciTxBurstCount
                    ? TciServer.TciTxBurstWindowMs
                    : TciServer.TciTxChronoWaitMs(nowTicks, backlog, last);
                nextService = now + waitMs + rng.NextDouble() * wakeJitterMs;
            }
        }
        return new(underruns, deficitMax, lateMax, chronos, lastUnderrun, holdMax);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Simulation_Before_20msTimer_SendsChronosLaterThanTheRadioFifoCovers(int seed)
    {
        // The code as logged on 2026-12-02: 20 ms timer, no startup lead.
        // p2.tx.rate showed modeledUnderruns 3-8 in each over's first second
        // (firstModeledUnderrunAgeMs ~5.5): the playout re-anchors on each
        // late block until it sits behind the latest one.
        var r = Simulate(Scheduler.Timer20Ms, leadMs: 0, wakeJitterMs: 2,
            replyMinMs: 0.5, replyMaxMs: 2.5, seed);
        output.WriteLine($"before: underruns={r.Underruns} deficitMsMax={r.DeficitMsMax:F2} lateMsMax={r.LateMsMax:F2} lastUnderrunMs={r.LastUnderrunMs:F0} chronos={r.Chronos}");
        Assert.True(r.LateMsMax > 1250 / 192.0 * 2, "chronos go out far later than the ~6.5 ms radio FIFO covers");
        Assert.InRange(r.Chronos, 703 - 1, 703 + 1);
    }

    [Fact]
    public void Simulation_DuePumpAlone_StillDropsOutWithoutALead()
    {
        var r = Simulate(Scheduler.DuePump, leadMs: 0, wakeJitterMs: 2,
            replyMinMs: 0.5, replyMaxMs: 2.5, seed: 2);
        output.WriteLine($"pump, no lead: underruns={r.Underruns} deficitMsMax={r.DeficitMsMax:F2}");
        Assert.True(r.Underruns > 0);
    }

    [Theory]
    [InlineData(2.0, 0.5, 2.5, 3)]
    [InlineData(5.0, 0.5, 8.0, 4)]   // a slow host and a slow client
    [InlineData(2.0, 0.5, 2.5, 5)]
    public void Simulation_After_DuePumpWithLead_HasNoDropouts(double jitter, double replyMin, double replyMax, int seed)
    {
        var r = Simulate(Scheduler.DuePump, TxIqStartupBuffer.TimingExactLeadMs, jitter, replyMin, replyMax, seed);
        output.WriteLine($"after: underruns={r.Underruns} lateMsMax={r.LateMsMax:F2} chronos={r.Chronos}");
        Assert.Equal(0, r.Underruns);
        // Still exactly real time: 30 s / 42.667 ms.
        Assert.InRange(r.Chronos, 703 - 1, 703 + 1);
    }

    [Fact]
    public void Simulation_AfterAClientStall_RearmingTheLeadLeavesOneGap()
    {
        // The client ignores three chronos (as on the air on 2026-12-02):
        // one long underrun is unavoidable. Without re-arming, playout is then
        // anchored to the late block and the next slightly later ones run dry
        // too; the air showed two ~5 ms holds after each forced one.
        // A missing block leaves a shortfall well past the lead, so holding
        // for the shortfall (capped at the lead) is the full re-arm here.
        int followOnsWithout = 0, followOnsWith = 0, followOnsShortfall = 0;
        for (int seed = 10; seed < 30; seed++)
        {
            var without = Simulate(Scheduler.DuePump, TxIqStartupBuffer.TimingExactLeadMs, 2.0, 0.5, 2.5, seed,
                seconds: 10, skipAtMs: 3000, skipChronos: 3, rearm: Rearm.None);
            var with = Simulate(Scheduler.DuePump, TxIqStartupBuffer.TimingExactLeadMs, 2.0, 0.5, 2.5, seed,
                seconds: 10, skipAtMs: 3000, skipChronos: 3, rearm: Rearm.FullLead);
            var shortfall = Simulate(Scheduler.DuePump, TxIqStartupBuffer.TimingExactLeadMs, 2.0, 0.5, 2.5, seed,
                seconds: 10, skipAtMs: 3000, skipChronos: 3, rearm: Rearm.Shortfall);
            Assert.True(without.Underruns >= 1 && with.Underruns >= 1 && shortfall.Underruns >= 1,
                "the stall itself must run dry");
            followOnsWithout += without.Underruns - 1;
            followOnsWith += with.Underruns - 1;
            followOnsShortfall += shortfall.Underruns - 1;
        }
        output.WriteLine($"follow-on underruns over 20 stalls: without re-arm {followOnsWithout}, full lead {followOnsWith}, shortfall {followOnsShortfall}");
        Assert.True(followOnsWithout > 0);
        Assert.Equal(0, followOnsWith);
        Assert.Equal(0, followOnsShortfall);
    }

    [Fact]
    public void Simulation_OneReplyJustPastTheLead_ShortfallRearmKeepsTheHoldShort()
    {
        // 2026-12-04: one block came a little past the lead (1.5 ms short),
        // and the full-lead re-arm made it a 21.5 ms hold on the air. That
        // block was itself late, so the blocks after it have margin anyway.
        double fullMax = 0, shortfallMax = 0;
        int followOnsFull = 0, followOnsShortfall = 0;
        for (int seed = 40; seed < 60; seed++)
        {
            var full = Simulate(Scheduler.DuePump, TxIqStartupBuffer.TimingExactLeadMs, 2.0, 0.5, 2.5, seed,
                seconds: 10, lateReplyAtMs: 3000, lateReplyByMs: 24, rearm: Rearm.FullLead);
            var shortfall = Simulate(Scheduler.DuePump, TxIqStartupBuffer.TimingExactLeadMs, 2.0, 0.5, 2.5, seed,
                seconds: 10, lateReplyAtMs: 3000, lateReplyByMs: 24, rearm: Rearm.Shortfall);
            Assert.Equal(1, full.Underruns);
            Assert.Equal(1, shortfall.Underruns);
            fullMax = Math.Max(fullMax, full.HoldMsMax);
            shortfallMax = Math.Max(shortfallMax, shortfall.HoldMsMax);
            followOnsFull += full.Underruns - 1;
            followOnsShortfall += shortfall.Underruns - 1;
            Assert.True(full.HoldMsMax > TxIqStartupBuffer.TimingExactLeadMs);
            Assert.InRange(shortfall.HoldMsMax, 0, 2 * full.DeficitMsMax + 0.1);
        }
        output.WriteLine($"one late reply, 20 seeds: longest hold full lead {fullMax:F1} ms, shortfall {shortfallMax:F1} ms");
        Assert.True(shortfallMax < 15, $"shortfall re-arm hold {shortfallMax:F1} ms");
    }

    [Theory]
    [InlineData(-1.0, 0.0)]
    [InlineData(0.0, 0.0)]
    [InlineData(1.5, 1.5)]
    [InlineData(19.9, 19.9)]
    [InlineData(27.8, 20.0)]
    [InlineData(109.0, 20.0)]
    public void RearmLeadMs_IsTheShortfallUpToTheLead(double shortfallMs, double expected)
    {
        Assert.Equal(expected, TxIqStartupBuffer.RearmLeadMs(shortfallMs), 6);
    }

    // --- Real thread -----------------------------------------------------------

    [Fact]
    public void Pump_OnThisMachine_SendsChronosWellInsideTheLead()
    {
        var clock = Stopwatch.StartNew();
        long last = clock.ElapsedTicks - Spacing;
        var gate = new object();
        TciTxChronoPump.Result Service()
        {
            int sent = 0;
            double late = 0;
            while (true)
            {
                long now = clock.ElapsedTicks;
                lock (gate)
                {
                    long due = last + Spacing;
                    if (!TciServer.TryAdvanceTxChrono(now, 0, ref last))
                        return new(TciServer.TciTxChronoWaitMs(now, 0, last), sent, late);
                    if (sent == 0) late = (now - due) * 1000.0 / Freq;
                }
                sent++;
            }
        }

        var pump = new TciTxChronoPump(Service, NullLogger.Instance);
        pump.Start();
        Thread.Sleep(3000);
        pump.Stop();
        double seconds = clock.Elapsed.TotalSeconds;
        output.WriteLine($"real pump: chronos={pump.Chronos} in {seconds:F2} s lateMsMax={pump.LateMsMax:F2}");
        Assert.InRange(pump.Chronos, (int)(seconds * 48000 / 2048) - 2, (int)(seconds * 48000 / 2048) + 2);
        Assert.True(pump.LateMsMax < TxIqStartupBuffer.TimingExactLeadMs / 2.0,
            $"chrono went out {pump.LateMsMax:F2} ms late");
    }
}

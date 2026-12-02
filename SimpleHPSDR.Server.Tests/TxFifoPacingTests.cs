// SPDX-License-Identifier: GPL-2.0-or-later

using SimpleHPSDR.Protocol2;
using Xunit.Abstractions;

namespace SimpleHPSDR.Server.Tests;

/// <summary>
/// The P2 sender's model of the radio TX FIFO while a TCI block is queued.
/// Mirrors the sender loop: drain by elapsed time, wait while the rule says
/// so, send a 240-sample packet.
/// </summary>
public class TxFifoPacingTests(ITestOutputHelper output)
{
    private const double VoiceTarget = 1250;        // Protocol2Client.TxFifoTargetSamples
    private const double TimingExactTarget = 3000;  // Protocol2Client.TxFifoTimingExactTargetSamples
    // An Anan 7000DLE's TX FIFO, measured on the air 2026-12-02: a strict target
    // of 3,500 lost nothing on a refill, 4,500 and 6,000 lost ~4,100 short.
    private const double RadioFifoCapacity = 4096;
    private const double Rate = 192_000;
    private const int PacketSamples = 240;

    /// <summary>Peak modeled FIFO fill over <paramref name="blocks"/> TCI blocks
    /// (8,192 samples = 34.13 packets each, every 42.667 ms). The sender starts
    /// <paramref name="leadMs"/> after the first block, as TxIqStartupBuffer holds it.</summary>
    private static (double PeakFifo, int Underruns) Run(bool strict, int seed, int blocks = 200, double leadMs = 20)
    {
        double Target = strict ? TimingExactTarget : VoiceTarget;
        return RunAt(strict, Target, seed, blocks, leadMs);
    }

    private static (double PeakFifo, int Underruns) RunAt(bool strict, double Target, int seed, int blocks, double leadMs)
    {
        double carry = 0;
        var rng = new Random(seed);
        double now = 0, last = 0, fifo = 0;
        double peak = 0;
        int underruns = 0;
        int queued = 0;
        double nextBlock = 0;
        int delivered = 0;
        bool primed = false;
        while (delivered < blocks || queued > 0)
        {
            if (queued == 0)
            {
                now = Math.Max(now, nextBlock);
            }
            while (delivered < blocks && nextBlock <= now)
            {
                carry += 8192.0 / PacketSamples;
                int packets = (int)carry;
                carry -= packets;
                queued += packets;
                delivered++;
                nextBlock += 2048 / 48.0;
            }
            if (!primed) now = Math.Max(now, leadMs);
            // Sender: drain by elapsed time.
            fifo -= (now - last) / 1000 * Rate;
            if (fifo < 0) { if (primed) underruns++; fifo = 0; }
            last = now;
            int waits = 0;
            while (TxFifoPacing.ShouldWait(fifo, Target, waits, strict))
            {
                now += 1.0 + rng.NextDouble() * 0.25; // Thread.Sleep(1) on macOS
                waits++;
                fifo -= (now - last) / 1000 * Rate;
                if (fifo < 0) fifo = 0;
                last = now;
            }
            fifo += PacketSamples;
            primed = true;
            queued--;
            peak = Math.Max(peak, fifo);
            now += 0.01; // datagram
        }
        return (peak, underruns);
    }

    [Fact]
    public void OneWaitPerPacket_ClimbsFarPastTheTarget()
    {
        var (peak, _) = Run(strict: false, seed: 1);
        output.WriteLine($"one wait per packet: peak fifoModel={peak:F0}");
        // What the 2026-12-02 logs showed: 2,300-4,000 against a 1,250 target,
        // at times past what the radio holds (lost packets on the air).
        Assert.True(peak > RadioFifoCapacity, $"peak {peak:F0}");
    }

    [Fact]
    public void StrictPacing_HoldsTheTarget()
    {
        var (peak, underruns) = Run(strict: true, seed: 1);
        output.WriteLine($"strict: peak fifoModel={peak:F0} underruns={underruns}");
        Assert.True(peak <= TimingExactTarget + PacketSamples, $"peak {peak:F0}");
        Assert.True(peak < RadioFifoCapacity - 500, $"peak {peak:F0} too close to the radio's FIFO");
        Assert.Equal(0, underruns);
    }

    [Fact]
    public void ShouldWait_Rules()
    {
        const double Target = VoiceTarget;
        Assert.False(TxFifoPacing.ShouldWait(Target, Target, 0, strict: true));
        Assert.True(TxFifoPacing.ShouldWait(Target + 1, Target, 0, strict: false));
        Assert.False(TxFifoPacing.ShouldWait(Target + 1, Target, 1, strict: false));
        Assert.True(TxFifoPacing.ShouldWait(Target + 1, Target, 1, strict: true));
        Assert.False(TxFifoPacing.ShouldWait(Target + 1, Target, TxFifoPacing.MaxStrictWaits, strict: true));
    }
}

// SPDX-License-Identifier: GPL-2.0-or-later

using SimpleHPSDR.Protocol2;
using Xunit.Abstractions;

namespace SimpleHPSDR.Server.Tests;

/// <summary>
/// The P2 sender's model of the radio TX FIFO while TCI blocks or voice bursts
/// are queued. Mirrors the sender loop: drain by elapsed time, wait while the
/// rule says so, send a 240-sample packet.
/// </summary>
public class TxFifoPacingTests(ITestOutputHelper output)
{
    private const double Target = 3000;        // Protocol2Client.TxFifoTargetSamples
    private const double OldVoiceTarget = 1250; // pihpsdr's, with one wait per packet
    // An Anan 7000DLE's TX FIFO, measured on the air 2026-12-02: a strict target
    // of 3,500 lost nothing on a refill, 4,500 and 6,000 lost ~4,100 short.
    private const double RadioFifoCapacity = 4096;
    private const double Rate = 192_000;
    private const int PacketSamples = 240;
    private const int VoiceMaxQueuedPackets = 48; // Protocol2Client.TxIqVoiceMaxQueuedPackets

    private sealed record Stream(double BlockSamples, double BlockMs, double JitterMs);

    // TCI: 2,048 frames at 48 kHz per TX_CHRONO = 8,192 samples at 192 kHz.
    private static readonly Stream Tci = new(8192, 2048 / 48.0, 0);
    // Voice: WDSP TXA hands over 2,048-sample blocks at 192 kHz (10.67 ms), and
    // the mic callbacks that drive it arrive a few ms early or late.
    private static readonly Stream Voice = new(2048, 2048 / 192.0, 4);

    private sealed record Result(double PeakFifo, int Underruns, int PeakQueued);

    /// <summary>Runs <paramref name="blocks"/> blocks through the sender. It
    /// starts <paramref name="leadMs"/> after the first block, as
    /// TxIqStartupBuffer holds it. <paramref name="oneWait"/> is the old rule:
    /// at most one wait per packet.</summary>
    private static Result Run(Stream stream, bool oneWait, double target, int seed, int blocks = 400, double leadMs = 20)
    {
        double carry = 0;
        var rng = new Random(seed);
        double now = 0, last = 0, fifo = 0;
        double peak = 0;
        int underruns = 0, queued = 0, peakQueued = 0;
        double nextBlock = 0;
        int delivered = 0;
        bool primed = false;
        double Arrival(int n) => n * stream.BlockMs + (n == 0 ? 0 : (rng.NextDouble() - 0.5) * stream.JitterMs);
        double due = Arrival(0);
        while (delivered < blocks || queued > 0)
        {
            if (queued == 0) now = Math.Max(now, due);
            while (delivered < blocks && due <= now)
            {
                carry += stream.BlockSamples / PacketSamples;
                int packets = (int)carry;
                carry -= packets;
                queued += packets;
                peakQueued = Math.Max(peakQueued, queued);
                delivered++;
                nextBlock = Arrival(delivered);
                due = Math.Max(due, nextBlock); // blocks arrive in order
            }
            if (!primed) now = Math.Max(now, leadMs);
            // Sender: drain by elapsed time.
            fifo -= (now - last) / 1000 * Rate;
            if (fifo < 0) { if (primed) underruns++; fifo = 0; }
            last = now;
            int waits = 0;
            while (oneWait ? fifo > target && waits == 0 : TxFifoPacing.ShouldWait(fifo, target, waits))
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
        return new Result(peak, underruns, peakQueued);
    }

    [Fact]
    public void OneWaitPerPacket_ClimbsFarPastTheTarget_Tci()
    {
        var r = Run(Tci, oneWait: true, OldVoiceTarget, seed: 1);
        output.WriteLine($"TCI, one wait per packet: peak fifoModel={r.PeakFifo:F0}");
        // What the 2026-12-02 logs showed: 2,300-4,000 against a 1,250 target,
        // at times past what the radio holds (lost packets on the air).
        Assert.True(r.PeakFifo > RadioFifoCapacity, $"peak {r.PeakFifo:F0}");
    }

    [Fact]
    public void OneWaitPerPacket_ClimbsPastTheRadio_Voice()
    {
        // The 20 ms startup lead in front of voice is a backlog too: one wait
        // per packet pushes it into the radio on top of the 1,250 target.
        var r = Run(Voice, oneWait: true, OldVoiceTarget, seed: 1);
        output.WriteLine($"voice, one wait per packet: peak fifoModel={r.PeakFifo:F0} peakQueued={r.PeakQueued}");
        Assert.True(r.PeakFifo > RadioFifoCapacity, $"peak {r.PeakFifo:F0}");
    }

    [Theory]
    [InlineData("tci")]
    [InlineData("voice")]
    public void StrictPacing_HoldsTheTarget(string kind)
    {
        Stream stream = kind == "tci" ? Tci : Voice;
        for (int seed = 1; seed <= 5; seed++)
        {
            var r = Run(stream, oneWait: false, Target, seed);
            output.WriteLine($"{kind} strict seed {seed}: peak fifoModel={r.PeakFifo:F0} underruns={r.Underruns} peakQueued={r.PeakQueued}");
            Assert.True(r.PeakFifo <= Target + PacketSamples, $"peak {r.PeakFifo:F0}");
            Assert.True(r.PeakFifo < RadioFifoCapacity - 500, $"peak {r.PeakFifo:F0} too close to the radio's FIFO");
            Assert.Equal(0, r.Underruns);
            // What the radio doesn't take waits host-side; for voice it must stay
            // well under the queue cap (20 ms of margin at least), or the oldest
            // packets would be dropped.
            if (stream == Voice)
                Assert.True(r.PeakQueued <= VoiceMaxQueuedPackets - 16, $"peak queue {r.PeakQueued}");
        }
    }

    [Fact]
    public void ShouldWait_Rules()
    {
        Assert.False(TxFifoPacing.ShouldWait(Target, Target, 0));
        Assert.True(TxFifoPacing.ShouldWait(Target + 1, Target, 0));
        Assert.True(TxFifoPacing.ShouldWait(Target + 1, Target, 1));
        Assert.False(TxFifoPacing.ShouldWait(Target + 1, Target, TxFifoPacing.MaxWaits));
    }
}

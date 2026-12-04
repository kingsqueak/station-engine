// SPDX-License-Identifier: GPL-2.0-or-later

namespace SimpleHPSDR.Protocol2;

// Sender-owned startup reserve. Waiting for one source cadence lets a partial
// first WDSP burst build a lead without increasing the radio FIFO target.
//
// Timing-exact sources (TCI, digital modes) get the same lead. Their audio
// arrives in whole blocks on request (TX_CHRONO, 42.667 ms), and the playout
// is anchored to the first block: without a lead, any later block that
// arrives even slightly later than the first one, relative to the schedule,
// runs the radio FIFO dry, which goes out as a dropout and a carrier
// phase jump. The lead is the tolerance for that lateness (chrono wake-up,
// client reply, WDSP), and it is latency added once at key-up.
internal sealed class TxIqStartupBuffer
{
    internal const int MaximumWaitMs = 20;
    internal const int TimingExactLeadMs = 20;

    /// <summary>
    /// How long the sender holds before resuming a timing-exact stream that
    /// ran the radio dry for want of input: as long as it ran dry, up to the
    /// full lead.
    /// </summary>
    /// <remarks>
    /// The hold rebuilds the lead the late audio used up. When whole blocks
    /// went missing (the client skipped chronos), the block that ends the
    /// shortfall came on time, so playout anchored to it has no margin left
    /// and the next blocks run dry again; that shortfall is long (a missing
    /// 42.667 ms block leaves more than 20 ms), and it gets the full lead.
    /// When one block came just past the lead, it was itself late, so the
    /// blocks after it arrive early against the new playout and already have
    /// margin. A full lead there only lengthened the gap: on 2026-12-04 a
    /// 1.5 ms shortfall went out as a 21.5 ms hold, a lost BPSK125 character.
    /// Holding as long as the shortfall makes that a ~3 ms hold, and a run of
    /// short ones still adds margin each time.
    /// </remarks>
    internal static double RearmLeadMs(double shortfallMs) =>
        Math.Clamp(shortfallMs, 0, TimingExactLeadMs);

    private long _epoch = long.MinValue;
    private long _started;
    private bool _released;

    internal int WaitMilliseconds(long epoch, long now, long frequency, bool bypass,
        int waitMs = MaximumWaitMs)
    {
        if (epoch != _epoch)
        {
            _epoch = epoch;
            _started = now;
            _released = false;
        }
        if (_released) return 0;
        double remainingMs = waitMs - (now - _started) * 1000.0 / frequency;
        if (bypass || remainingMs <= 0)
        {
            _released = true;
            return 0;
        }
        return Math.Max(1, (int)Math.Ceiling(remainingMs));
    }
}

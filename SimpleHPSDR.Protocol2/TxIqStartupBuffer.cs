// SPDX-License-Identifier: GPL-2.0-or-later

namespace SimpleHPSDR.Protocol2;

// Sender-owned startup reserve. Waiting for one source cadence lets a partial
// first WDSP burst build a lead without increasing the radio FIFO target.
//
// Timing-exact sources (TCI, digital modes) get the same lead. Their audio
// arrives in whole blocks on request (TX_CHRONO, 42.667 ms), and the playout
// is anchored to the first block: without a lead, any later block that
// arrives even slightly later than the first one, relative to the schedule,
// runs the ~6.5 ms radio FIFO dry, which goes out as a dropout and a carrier
// phase jump. The lead is the tolerance for that lateness (chrono wake-up,
// client reply, WDSP), and it is latency added once at key-up.
internal sealed class TxIqStartupBuffer
{
    internal const int MaximumWaitMs = 20;
    internal const int TimingExactLeadMs = 20;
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

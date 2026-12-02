// SPDX-License-Identifier: GPL-2.0-or-later

namespace SimpleHPSDR.Protocol2;

/// <summary>
/// When the TX IQ sender waits before its next 240-sample packet, against the
/// modeled fill of the radio's TX FIFO.
/// </summary>
/// <remarks>
/// One packet is 1.25 ms of audio at 192 kHz, but one pacing wait is about
/// 1.0-1.2 ms. A single wait per packet therefore sends up to ~1.2x real time,
/// and while a large block is queued the FIFO climbs well past its target: TCI
/// overs on 2026-12-02 logged fifoModel 2,300-4,000 samples (12-21 ms) against
/// the 1,250 target, while the carrier on the air had dropouts and phase jumps
/// the model did not see. Timing-exact streams (TCI, digital modes) queue whole
/// 42.667 ms blocks, so they wait until the model is back at the target: the
/// radio then holds what pihpsdr's target gives it and the rest of the block,
/// with its startup lead, waits host-side. Voice keeps its one wait per packet.
/// </remarks>
internal static class TxFifoPacing
{
    /// <summary>Bound on waits before one packet (strict pacing); the model
    /// drains with wall-clock time, so this is only a guard.</summary>
    internal const int MaxStrictWaits = 20;

    internal static bool ShouldWait(double fifoSamples, double targetSamples, int waitsDone, bool strict) =>
        fifoSamples > targetSamples && (strict ? waitsDone < MaxStrictWaits : waitsDone == 0);
}

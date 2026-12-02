// SPDX-License-Identifier: GPL-2.0-or-later

namespace SimpleHPSDR.Protocol2;

/// <summary>
/// When the TX IQ sender waits before its next 240-sample packet, against the
/// modeled fill of the radio's TX FIFO.
/// </summary>
/// <remarks>
/// One packet is 1.25 ms of audio at 192 kHz, but one pacing wait is about
/// 1.0-1.2 ms. A single wait per packet (the old rule, from pihpsdr) therefore
/// sends up to ~1.2x real time, and whenever a backlog is queued (a 42.667 ms
/// TCI block, or the 20 ms startup lead in front of voice) the FIFO climbs
/// well past its target: TCI overs on 2026-12-02 logged fifoModel 2,300-4,000
/// samples against a 1,250 target, past the ~4,096 an Anan 7000DLE holds, and
/// the carrier on the air had lost packets and phase jumps. So the sender
/// waits until the model is back at the target, and the rest of the backlog
/// waits host-side.
/// </remarks>
internal static class TxFifoPacing
{
    /// <summary>Bound on waits before one packet; the model drains with
    /// wall-clock time, so this is only a guard.</summary>
    internal const int MaxWaits = 20;

    internal static bool ShouldWait(double fifoSamples, double targetSamples, int waitsDone) =>
        fifoSamples > targetSamples && waitsDone < MaxWaits;
}

// SPDX-License-Identifier: GPL-2.0-or-later

namespace SimpleHPSDR.Server.Tests;

/// <summary>
/// The voice-mode release tail when the audio comes from a TCI client.
/// </summary>
public class TciTxTailTests
{
    // TxService passes the radio's MOX tail delay; 100 ms is the default.
    private static readonly TxAudioIngest.VoiceTailPlan Plan =
        TxAudioIngest.PlanVoiceTail(tailDelayMs: 100, dspLatencyMs: 200, blockSize: 256, radioFifoGuardMs: 30);

    [Fact]
    public void LiveMicKeepsTheSettle()
    {
        Assert.Equal(33, Plan.SettleMs);
        Assert.Equal(Plan.SettleMs, TxAudioIngest.VoiceTailSettleMs(Plan, MicBlockSource.Host));
        Assert.Equal(Plan.SettleMs, TxAudioIngest.VoiceTailSettleMs(Plan, MicBlockSource.RadioMic));
        Assert.Equal(Plan.SettleMs, TxAudioIngest.VoiceTailSettleMs(Plan, MicBlockSource.BrowserMic));
    }

    [Fact]
    public void TciFlushesAtOnce()
    {
        Assert.Equal(0, TxAudioIngest.VoiceTailSettleMs(Plan, MicBlockSource.Tci));
    }

    /// <summary>
    /// What is queued when the client unkeys: the 20 ms startup lead plus what
    /// is left of the last 42.667 ms block. Nothing new arrives after the
    /// unkey, so a settle longer than that runs the transport dry before the
    /// flush starts (on the air: a ~40 ms bare-carrier hold, 2026-12-02).
    /// </summary>
    [Fact]
    public void TciTransportNeverRunsDryBeforeTheFlush()
    {
        // The old settle ran it dry for part of every block period.
        Assert.True(DryPhases(Plan.SettleMs) > 0);
        Assert.Equal(0, DryPhases(TxAudioIngest.VoiceTailSettleMs(Plan, MicBlockSource.Tci)));
    }

    private static int DryPhases(int settleMs)
    {
        const double LeadMs = 20, BlockMs = 2048 / 48.0, FlushStartMs = 1;
        int dry = 0;
        for (double sinceBlock = 0; sinceBlock < BlockMs; sinceBlock += 0.5)
        {
            double queuedMs = LeadMs + BlockMs - sinceBlock;
            if (settleMs + FlushStartMs > queuedMs) dry++;
        }
        return dry;
    }

    [Theory]
    [InlineData(true, false, true)]   // voice mode, mic
    [InlineData(true, true, true)]    // voice mode, TCI
    [InlineData(false, true, true)]   // DIGU, TCI: was a plain hold (held carrier)
    [InlineData(false, false, false)] // DIGU, other sources keep the hold
    public void ReleaseFlushesTxa(bool voiceMode, bool fromTci, bool flushes)
    {
        Assert.Equal(flushes, TxService.UsesTxaReleaseFlush(voiceMode, fromTci));
    }
}

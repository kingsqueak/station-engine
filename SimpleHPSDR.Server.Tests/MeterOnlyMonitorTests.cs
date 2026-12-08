// SPDX-License-Identifier: GPL-2.0-or-later

namespace SimpleHPSDR.Server.Tests;

/// <summary>
/// A meter-only TX monitor (what the app asks for while the SimpleStudio
/// window is showing) runs the mic through the TX chain for its meters and
/// plays nothing. For receive audio it must behave as no monitor at all; an
/// audible monitor keeps replacing receive as before.
/// </summary>
public class MeterOnlyMonitorTests
{
    // DspPipelineService folds "the monitor isn't enabled" into its
    // meter-only flag for the tick: _txMonitorMeterOnly || !TxMonitorEnabled.
    private static bool TickMeterOnly(bool meterOnlyRequested, bool monitorEnabled) =>
        meterOnlyRequested || !monitorEnabled;

    [Fact]
    public void MeterOnlyKeepsThePerReceiverFeedsRunning()
    {
        // Receiving, nothing suppressed: TCI, plugin taps and FreeDV decode.
        Assert.True(DspPipelineService.ShouldStreamLocalRx(
            txMonitorOn: true, txMonitorMeterOnly: true, duplexLocalRxLive: false,
            suppressRxAudioForTx: false, allowLocalRxDuringSuppression: false));
        // And the speakers keep the receive audio.
        Assert.True(DspPipelineService.ShouldPublishNormalRxAudio(
            txMonitorOn: true, txAudioSuppressed: false, txMonitorMeterOnly: true));
    }

    [Fact]
    public void AnAudibleMonitorStillReplacesReceive()
    {
        Assert.False(DspPipelineService.ShouldStreamLocalRx(
            txMonitorOn: true, txMonitorMeterOnly: false, duplexLocalRxLive: false,
            suppressRxAudioForTx: false, allowLocalRxDuringSuppression: false));
        Assert.False(DspPipelineService.ShouldPublishNormalRxAudio(
            txMonitorOn: true, txAudioSuppressed: false, txMonitorMeterOnly: false));
        // Under DUP the feeds follow the live receive audio, as before.
        Assert.True(DspPipelineService.ShouldStreamLocalRx(
            txMonitorOn: true, txMonitorMeterOnly: false, duplexLocalRxLive: true,
            suppressRxAudioForTx: true, allowLocalRxDuringSuppression: true));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void MeterOnlyMatchesNoMonitorForEveryReceiveState(bool suppress, bool allowDuringSuppression)
    {
        bool duplexLive = suppress && allowDuringSuppression;
        bool none = DspPipelineService.ShouldStreamLocalRx(
            false, TickMeterOnly(false, monitorEnabled: false), duplexLive, suppress, allowDuringSuppression);
        bool meterOnly = DspPipelineService.ShouldStreamLocalRx(
            true, TickMeterOnly(true, monitorEnabled: true), duplexLive, suppress, allowDuringSuppression);
        Assert.Equal(none, meterOnly);
    }

    [Fact]
    public void MeterOnlyCountsThePostTxMuteDown()
    {
        // The post-TX mute ends only as its silent blocks are published. An
        // audible monitor owns the output then; a meter-only one must not hold
        // the mute (receive would stay silent while the window is open).
        Assert.True(DspPipelineService.ShouldPublishTxSuppressedAudio(
            txMonitorOn: true, txMonitorMeterOnly: true, suppressPublishedRxAudio: true));
        Assert.False(DspPipelineService.ShouldPublishTxSuppressedAudio(
            txMonitorOn: true, txMonitorMeterOnly: false, suppressPublishedRxAudio: true));
        Assert.True(DspPipelineService.ShouldPublishTxSuppressedAudio(
            txMonitorOn: false, txMonitorMeterOnly: TickMeterOnly(false, monitorEnabled: false),
            suppressPublishedRxAudio: true));
        Assert.False(DspPipelineService.ShouldPublishTxSuppressedAudio(
            txMonitorOn: true, txMonitorMeterOnly: true, suppressPublishedRxAudio: false));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void WithoutMeterOnlyTheRulesAreAsTheyWere(bool monitorOn, bool monitorEnabled)
    {
        // The conditions these helpers replaced, for every case with no
        // meter-only request.
        bool tick = TickMeterOnly(false, monitorEnabled);
        foreach (bool suppress in new[] { false, true })
        foreach (bool allow in new[] { false, true })
        {
            bool duplexLive = suppress && allow;
            bool was = monitorOn && monitorEnabled ? duplexLive : !suppress || allow;
            Assert.Equal(was, DspPipelineService.ShouldStreamLocalRx(monitorOn, tick, duplexLive, suppress, allow));
            bool wasSuppressed = (!monitorOn || !monitorEnabled) && suppress;
            Assert.Equal(wasSuppressed, DspPipelineService.ShouldPublishTxSuppressedAudio(monitorOn, tick, suppress));
        }
    }

    [Theory]
    [InlineData(SimpleHPSDR.Contracts.RxMode.CWU, true)]
    [InlineData(SimpleHPSDR.Contracts.RxMode.CWL, true)]
    [InlineData(SimpleHPSDR.Contracts.RxMode.USB, false)]
    [InlineData(SimpleHPSDR.Contracts.RxMode.LSB, false)]
    [InlineData(SimpleHPSDR.Contracts.RxMode.AM, false)]
    [InlineData(SimpleHPSDR.Contracts.RxMode.DIGU, false)]
    public void OnlyCwHasNothingForTheMonitorToPlay(SimpleHPSDR.Contracts.RxMode mode, bool silent) =>
        Assert.Equal(silent, DspPipelineService.TxMonitorSilentInMode(mode));

    [Fact]
    public void TxMonInCwKeepsTheSidetoneWhileKeyed()
    {
        // Paddle with break-in and TX Mon on: the radio keys itself, MOX comes
        // up and the monitor turns on. The keyed block that carries the host
        // sidetone must still be published; the monitor has nothing to play.
        bool tick = TickMeterOnly(false, monitorEnabled: true)
            || DspPipelineService.TxMonitorSilentInMode(SimpleHPSDR.Contracts.RxMode.CWU);
        Assert.True(DspPipelineService.ShouldPublishTxSuppressedAudio(
            txMonitorOn: true, txMonitorMeterOnly: tick, suppressPublishedRxAudio: true));
        // Under DUP the live receive block (sidetone mixed in) is published too.
        Assert.True(DspPipelineService.ShouldPublishNormalRxAudio(
            txMonitorOn: true, txAudioSuppressed: false, txMonitorMeterOnly: tick));
        // In USB an audible TX Mon still replaces receive, as before.
        bool usbTick = TickMeterOnly(false, monitorEnabled: true)
            || DspPipelineService.TxMonitorSilentInMode(SimpleHPSDR.Contracts.RxMode.USB);
        Assert.False(DspPipelineService.ShouldPublishTxSuppressedAudio(
            txMonitorOn: true, txMonitorMeterOnly: usbTick, suppressPublishedRxAudio: true));
    }
}

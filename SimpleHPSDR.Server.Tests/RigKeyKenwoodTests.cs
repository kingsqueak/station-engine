// SPDX-License-Identifier: GPL-2.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using SimpleHPSDR.Contracts;

namespace SimpleHPSDR.Server.Tests;

internal sealed class RigKeyTestBandPlan : IBandPlanService
{
    public BandRegion CurrentRegion => null!;
    public IReadOnlyList<BandSegment> CurrentPlan => [];
    public BandSegment? GetSegment(long freqHz) => null;
    public bool InBand(long freqHz, RxMode mode) => true;
    public bool TxGuardIgnore => true;
    public event Action? PlanChanged { add { } remove { } }
}

// Keying the rig from the app (step 7), against the fake TS-590SG: MOX and the CAT and TCI servers'
// transmit requests go through TxService.TrySetMox to the link, as TX; or TX1; and RX;. Off until the
// operator switches it on; ended by the link itself at the time-out, when the rig stops answering,
// and whenever the link stops.
public sealed partial class RigLinkKenwoodTests
{
    private TxService _tx = null!;
    private readonly List<(bool Keyed, string? Why)> _keyEvents = [];
    private bool _keyingOn;         // the test switched "key the rig" on: TX commands are expected

    private Task KeyLinked(RigLinkSettingsChange? more = null)
    {
        _keyingOn = true;
        return Linked((more ?? new RigLinkSettingsChange()) with { KeyRig = true });
    }

    private string? LastDrop { get { lock (_keyEvents) return _keyEvents.LastOrDefault(e => !e.Keyed).Why; } }

    [Fact]
    public async Task KeyingIsOffUntilTheOperatorSwitchesItOn()
    {
        if (!FakeKenwood.Supported) return;
        await Linked();
        Assert.False(_rig.Settings.KeyRig);
        Assert.False(_radio.Snapshot().RigKeyAvailable);

        Assert.False(_tx.TrySetMox(true, out string? error));
        Assert.Equal(RigLinkService.KeyingOff, error);
        var (ok, catError) = await _tx.TrySetMoxFromCatAsync(true, CancellationToken.None);
        Assert.False(ok);
        Assert.Equal(RigLinkService.KeyingOff, catError);
        Assert.False(_tx.TrySetMox(true, MoxSource.Tci, out _));
        await Task.Delay(300);
        Assert.False(_radio.Snapshot().RigKeyed);
        Assert.False(_dsp.RigTransmitMute);
        Assert.Empty(Fake.KeyingCommands);
    }

    [Fact]
    public async Task WithNoRigLinkAReceiverStillHasNoTransmitter()
    {
        await ConnectReceiver();
        Assert.False(_tx.TrySetMox(true, out string? error));
        Assert.Equal(RadioService.NoTransmitterDenied, error);
        Assert.True(_tx.TrySetMox(false, out _));       // an unkey is never an error
    }

    [Fact]
    public async Task MoxKeysTheRigAndUnkeysIt()
    {
        if (!FakeKenwood.Supported) return;
        await KeyLinked();
        Assert.True(await Eventually(() => _radio.Snapshot().RigKeyAvailable, 1000));
        Assert.False(_radio.Snapshot().TransmitAvailable);      // the engine's own transmitter: still none

        Assert.True(_tx.TrySetMox(true, out string? error), error);
        // The receiver is silenced as the key goes out, not when the rig reports it.
        Assert.True(_dsp.RigTransmitMute);
        Assert.True(Tone.HoldGain);
        Assert.True(_radio.Snapshot().RigKeyed);
        Assert.True(_tx.IsMoxOnOrRigTransmitting);
        Assert.False(_tx.IsMoxOn);                              // none of the engine's own transmit state moved
        Assert.True(await Eventually(() => Fake.Transmitting, 500));
        Assert.Equal(["TX"], Fake.KeyingCommands);              // the microphone: the rig is in USB
        Assert.True(await Eventually(() => _radio.Snapshot().RigTransmitting, 500));
        Assert.True(_rig.Status().Keyed);

        _radio.SetVfo(14_222_000);                              // tuning the app during the over
        await Task.Delay(700);
        Assert.Equal(14_195_000, Fake.VfoA);
        Assert.True(_radio.Snapshot().RigKeyed);                // and the over is still on

        Assert.True(_tx.TrySetMox(false, out _));
        Assert.True(await Eventually(() => !Fake.Transmitting, 300));
        Assert.False(_radio.Snapshot().RigKeyed);
        Assert.True(await Eventually(() => !_radio.Snapshot().RigTransmitting, 1000));
        Assert.True(await Eventually(() => !_dsp.RigTransmitMute && !Tone.HoldGain, 1500));
        Assert.True(await Eventually(() => Fake.VfoA == 14_222_000));  // the rig follows once it is over
        Assert.Null(LastDrop);
        Assert.Equal(["TX"], Fake.KeyingCommands);
    }

    [Fact]
    public async Task InADataModeTheRigIsKeyedOnItsDataInput()
    {
        if (!FakeKenwood.Supported) return;
        Fake.Preset(14_074_000, '2', data: true);
        await KeyLinked();
        Assert.True(await Eventually(() => _rig.Status().Mode == "DataUsb"));
        var (ok, error) = await _tx.TrySetMoxFromCatAsync(true, CancellationToken.None);    // WSJT-X at the CAT server
        Assert.True(ok, error);
        Assert.True(await Eventually(() => Fake.Transmitting, 500));
        Assert.Equal(["TX1"], Fake.KeyingCommands);
        (ok, _) = await _tx.TrySetMoxFromCatAsync(false, CancellationToken.None);
        Assert.True(ok);
        Assert.True(await Eventually(() => !Fake.Transmitting, 300));
    }

    [Fact]
    public async Task ARigWithNoDataKeyCommandGetsThePlainOne()
    {
        if (!FakeKenwood.Supported) return;
        Fake.Preset(14_074_000, '2', data: true);
        Fake.NoDataKey = true;
        await KeyLinked();
        Assert.True(await Eventually(() => _rig.Status().Mode == "DataUsb"));
        Assert.True(_tx.TrySetMox(true, out _));
        Assert.True(await Eventually(() => Fake.Transmitting, 800));
        Assert.Equal(["TX1", "TX"], Fake.KeyingCommands);
        await Task.Delay(800);
        Assert.True(_radio.Snapshot().RigKeyed);                // the over stands
        Assert.True(_tx.TrySetMox(false, out _));
        Assert.True(await Eventually(() => !Fake.Transmitting, 300));

        Fake.ClearReceived();
        Assert.True(await Eventually(() => !_radio.Snapshot().RigTransmitting, 1000));
        Assert.True(_tx.TrySetMox(true, out _));                // the second time it is not tried again
        Assert.True(await Eventually(() => Fake.Transmitting, 500));
        Assert.Equal(["TX"], Fake.KeyingCommands);
        Assert.True(_tx.TrySetMox(false, out _));
        Assert.True(await Eventually(() => !Fake.Transmitting, 300));
    }

    [Fact]
    public async Task AnUnkeyOnTheHeelsOfARefusedDataKeyDoesNotKeyTheRigAgain()
    {
        if (!FakeKenwood.Supported) return;
        Fake.Preset(14_074_000, '2', data: true);
        await KeyLinked();
        Assert.True(await Eventually(() => _rig.Status().Mode == "DataUsb"));
        for (int i = 0; i < 12; i++)
        {
            Fake.NoDataKey = true;
            // A fresh link each time, so TX1 is tried (and refused) again.
            _rig.Update(new RigLinkSettingsChange { KeyTimeoutSec = 60 + i });
            Assert.True(await Eventually(() => _rig.Status().State == "connected" && _radio.Snapshot().RigKeyAvailable, 8000));
            Fake.ClearReceived();
            Assert.True(_tx.TrySetMox(true, MoxSource.Cat, out string? error), error);
            // Unkey at different moments around the refusal of TX1 and the plain TX that follows it.
            var until = DateTime.UtcNow.AddMilliseconds(300);
            while (!Fake.Received.Contains("TX1") && DateTime.UtcNow < until) await Task.Yield();
            if (i % 3 > 0) await Task.Delay(i);
            Assert.True(_tx.TrySetMox(false, MoxSource.Cat, out _));
            await Task.Delay(400);
            Assert.False(Fake.Transmitting, $"try {i}: left keyed after {string.Join(" ", Fake.Received.Where(c => c is "TX" or "TX1" or "RX"))}");
            Assert.False(_radio.Snapshot().RigKeyed);
        }
    }

    [Fact]
    public async Task MoxOffDoesNotUnkeyAnOverKeyedAtTheRig()
    {
        if (!FakeKenwood.Supported) return;
        await KeyLinked();
        Fake.Key(true);
        Assert.True(await Eventually(() => _radio.Snapshot().RigTransmitting, 1000));
        Assert.True(_tx.TrySetMox(false, out _));
        await Task.Delay(400);
        Assert.True(Fake.Transmitting);
        Assert.DoesNotContain("RX", Fake.Received);
        Fake.Key(false);
        Assert.True(await Eventually(() => !_radio.Snapshot().RigTransmitting, 1000));
    }

    [Fact]
    public async Task TheTimeOutUnkeysTheRig()
    {
        if (!FakeKenwood.Supported) return;
        RigLinkSettings.KeyTimeoutMsForTest = 1500;
        try
        {
            await KeyLinked();
            Assert.True(_tx.TrySetMox(true, out _));
            Assert.True(await Eventually(() => Fake.Transmitting, 500));
            await Task.Delay(700);
            Assert.True(Fake.Transmitting);
            Assert.True(await Eventually(() => !Fake.Transmitting, 2000));
            Assert.True(await Eventually(() => !_radio.Snapshot().RigKeyed, 500));
            Assert.Contains("time-out", LastDrop);
            Assert.True(await Eventually(() => !_dsp.RigTransmitMute, 1500));
        }
        finally { RigLinkSettings.KeyTimeoutMsForTest = null; }
    }

    [Fact]
    public async Task TuneTwoToneAndWhatNeedsTheEnginesAudioStayRefused()
    {
        if (!FakeKenwood.Supported) return;
        await KeyLinked();
        Assert.False(_tx.TrySetTun(true, out string? error));
        Assert.Equal(RadioService.NoTransmitterDenied, error);
        Assert.False(_tx.TrySetTun(true, MoxSource.Tci, out _));
        Assert.False(_tx.TrySetMox(true, MoxSource.Wav, out _));        // the voice keyer and recorder
        Assert.False(_tx.TrySetMox(true, MoxSource.Cwx, out _));        // CW sent by the engine
        Assert.False(_tx.TrySetMox(true, MoxSource.Plugin, out _));
        await Task.Delay(300);
        Assert.Empty(Fake.KeyingCommands);
        Assert.False(_radio.Snapshot().RigKeyed);
    }

    [Fact]
    public async Task OnlyWhoKeyedOrTheOperatorUnkeys()
    {
        if (!FakeKenwood.Supported) return;
        await KeyLinked();
        Assert.True(_tx.TrySetMox(true, MoxSource.Cat, out _));
        Assert.True(await Eventually(() => Fake.Transmitting, 500));
        Assert.False(_tx.TrySetMox(false, MoxSource.Tci, out string? error));
        Assert.Contains("Cat", error);
        Assert.True(Fake.Transmitting);
        _tx.OnLastClientDisconnected();                                 // the app going away is not the logger's over
        await Task.Delay(200);
        Assert.True(Fake.Transmitting);
        Assert.True(_tx.TrySetMox(false, MoxSource.UI, out _));         // the MOX button always may
        Assert.True(await Eventually(() => !Fake.Transmitting, 300));
    }

    [Fact]
    public async Task TheAppGoingAwayUnkeysWhatItsMoxButtonKeyed()
    {
        if (!FakeKenwood.Supported) return;
        await KeyLinked();
        Assert.True(_tx.TrySetMox(true, out _));
        Assert.True(await Eventually(() => Fake.Transmitting, 500));
        _tx.OnLastClientDisconnected();
        Assert.True(await Eventually(() => !Fake.Transmitting, 300));
        Assert.False(_radio.Snapshot().RigKeyed);
    }

    [Fact]
    public async Task DisconnectingTheReceiverUnkeysTheRig()
    {
        if (!FakeKenwood.Supported) return;
        await KeyLinked();
        Assert.True(_tx.TrySetMox(true, out _));
        Assert.True(await Eventually(() => Fake.Transmitting, 500));
        await _dsp.DisconnectIqSourceAsync(CancellationToken.None);
        Assert.True(await Eventually(() => !Fake.Transmitting, 2000));
        Assert.False(_radio.Snapshot().RigKeyed);
        Assert.False(_tx.IsMoxOnOrRigTransmitting);
    }

    [Fact]
    public async Task TheEngineStoppingUnkeysTheRig()
    {
        if (!FakeKenwood.Supported) return;
        await KeyLinked();
        Assert.True(_tx.TrySetMox(true, out _));
        Assert.True(await Eventually(() => Fake.Transmitting, 500));
        await _rig.StopAsync(CancellationToken.None);
        Assert.True(await Eventually(() => !Fake.Transmitting, 500));
        Assert.Equal("RX", Fake.Received.Last(c => c is "RX" or "TX" or "TX1"));
    }

    [Fact]
    public async Task ChangingTheLinksSettingsUnkeysTheRig()
    {
        if (!FakeKenwood.Supported) return;
        await KeyLinked();
        Assert.True(_tx.TrySetMox(true, out _));
        Assert.True(await Eventually(() => Fake.Transmitting, 500));
        _rig.Update(new RigLinkSettingsChange { KeyRig = false });      // switched off in the middle of an over
        Assert.True(await Eventually(() => !Fake.Transmitting, 2000));
        Assert.True(await Eventually(() => !_radio.Snapshot().RigKeyed, 500));
        Assert.True(await Eventually(() => _rig.Status().State == "connected"));
        Assert.False(_tx.TrySetMox(true, out string? error));
        Assert.Equal(RigLinkService.KeyingOff, error);
    }

    [Fact]
    public async Task ARigThatStopsAnsweringIsSentRxBlind()
    {
        if (!FakeKenwood.Supported) return;
        await KeyLinked();
        Assert.True(_tx.TrySetMox(true, out _));
        Assert.True(await Eventually(() => Fake.Transmitting, 500));
        Fake.Silent = true;                     // its answers are lost; it still hears
        Assert.True(await Eventually(() => !Fake.Transmitting, 3000));
        Assert.True(await Eventually(() => !_radio.Snapshot().RigKeyed, 500));
        Assert.Contains("stopped answering", LastDrop);
        Fake.Silent = false;
        Assert.True(await Eventually(() => _rig.Status().State == "connected", 8000));
        await Task.Delay(500);
        Assert.False(Fake.Transmitting);        // and coming back does not key it again
    }

    [Fact]
    public async Task ARigThatGoesBackToReceiveByItselfEndsTheOver()
    {
        if (!FakeKenwood.Supported) return;
        await KeyLinked();
        Assert.True(_tx.TrySetMox(true, out _));
        Assert.True(await Eventually(() => _radio.Snapshot().RigTransmitting && Fake.Transmitting, 500));
        await Task.Delay(600);
        Fake.Key(false);                        // its own time-out timer, or the operator at the rig
        Assert.True(await Eventually(() => !_radio.Snapshot().RigKeyed, 1500));
        Assert.Contains("by itself", LastDrop);
        Assert.Contains("RX", Fake.Received);   // told all the same
    }

    [Fact]
    public async Task ARigThatDoesNotKeyIsLetGoOf()
    {
        if (!FakeKenwood.Supported) return;
        await KeyLinked();
        Fake.DeafKey = true;
        Assert.True(_tx.TrySetMox(true, out _));
        Assert.True(await Eventually(() => !_radio.Snapshot().RigKeyed, 2000));
        Assert.Contains("did not go to transmit", LastDrop);
        Assert.Contains("RX", Fake.Received);
        Assert.True(await Eventually(() => !_dsp.RigTransmitMute, 1500));
    }

    [Fact]
    public async Task AnOverAfterOneTheLinkEndedIsNotEndedByTheOldReason()
    {
        if (!FakeKenwood.Supported) return;
        await KeyLinked();
        Fake.DeafKey = true;
        Assert.True(_tx.TrySetMox(true, out _));
        Assert.True(await Eventually(() => !_radio.Snapshot().RigKeyed, 2000));
        Fake.DeafKey = false;
        Assert.True(await Eventually(() => !_radio.Snapshot().RigTransmitting, 1500));
        for (int i = 0; i < 5; i++)
        {
            Assert.True(_tx.TrySetMox(true, out string? error), error);
            await Task.Delay(700);
            Assert.True(_radio.Snapshot().RigKeyed, $"over {i} was ended");
            Assert.True(Fake.Transmitting);
            Assert.True(_tx.TrySetMox(false, out _));
            Assert.True(await Eventually(() => !Fake.Transmitting && !_radio.Snapshot().RigTransmitting, 1500));
        }
    }

    [Fact]
    public async Task ARigThatRefusesTheCommandIsLetGoOf()
    {
        if (!FakeKenwood.Supported) return;
        await KeyLinked();
        Fake.RefuseKey = true;
        Assert.True(_tx.TrySetMox(true, out _));
        Assert.True(await Eventually(() => !_radio.Snapshot().RigKeyed, 2000));
        Assert.Contains("refused", LastDrop);
        Assert.Contains("RX", Fake.Received);
    }

    [Fact]
    public async Task ARigAlreadyKeyedByHandIsNotKeyedFromHere()
    {
        if (!FakeKenwood.Supported) return;
        await KeyLinked();
        Fake.Key(true);
        Assert.True(await Eventually(() => _radio.Snapshot().RigTransmitting, 1000));
        Assert.False(_tx.TrySetMox(true, out string? error));
        Assert.Contains("already transmitting", error);
        Assert.Empty(Fake.KeyingCommands);
        Fake.Key(false);
        Assert.True(await Eventually(() => !_radio.Snapshot().RigTransmitting, 1000));
    }

    [Fact]
    public async Task ARigThatIsNotAnsweringIsNotKeyed()
    {
        if (!FakeKenwood.Supported) return;
        await KeyLinked();
        Fake.PowerOff();
        Assert.True(await Eventually(() => _rig.Status().State == "poweredOff"));
        Assert.False(_radio.Snapshot().RigKeyAvailable);
        Assert.False(_tx.TrySetMox(true, out string? error));
        Assert.Contains("not answering", error);
        await Task.Delay(300);
        Assert.Empty(Fake.KeyingCommands);
    }

    [Fact]
    public void TheTimeOutIsNeverNone()
    {
        Assert.Equal(RigLinkSettings.DefaultKeyTimeoutSec, RigLinkSettings.Sanitize(new RigLinkSettings { KeyTimeoutSec = 0 }).KeyTimeoutSec);
        Assert.Equal(RigLinkSettings.MaxKeyTimeoutSec, RigLinkSettings.Sanitize(new RigLinkSettings { KeyTimeoutSec = 100_000 }).KeyTimeoutSec);
        Assert.Equal(RigLinkSettings.MinKeyTimeoutSec, RigLinkSettings.Sanitize(new RigLinkSettings { KeyTimeoutSec = 1 }).KeyTimeoutSec);
        Assert.False(new RigLinkSettings().KeyRig);
    }
}

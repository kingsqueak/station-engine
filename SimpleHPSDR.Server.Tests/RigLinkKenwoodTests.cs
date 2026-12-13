// SPDX-License-Identifier: GPL-2.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using Microsoft.Extensions.Logging.Abstractions;
using SimpleHPSDR.Contracts;
using SimpleHPSDR.IqSources;

namespace SimpleHPSDR.Server.Tests;

/// <summary>
/// The rig link end to end: the engine with the tone source as its USB receiver, the real Kenwood
/// serial link, and a fake TS-590SG on the other side of a pseudo-terminal pair. Knob turns, our
/// own sets and their echoes, modes, the rig keyed by hand, a rig that goes quiet or is switched
/// off. Throughout, the link must never send a command that keys the rig.
/// </summary>
[Collection(EngineStores.Collection)]
public sealed partial class RigLinkKenwoodTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "shpsdr-rig-" + Guid.NewGuid().ToString("N"));
    private RadioService _radio = null!;
    private DspPipelineService _dsp = null!;
    private RigLinkService _rig = null!;
    private UsbReceiverSettingsStore _usbSettings = null!;
    private RigLinkSettingsStore _rigSettings = null!;
    private FakeKenwood? _fake;
    private readonly List<ToneIqSource> _made = [];

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        _radio = new RadioService(
            NullLoggerFactory.Instance,
            new DspSettingsStore(NullLogger<DspSettingsStore>.Instance, Path.Combine(_dir, "dsp.db")),
            new PaSettingsStore(NullLogger<PaSettingsStore>.Instance, Path.Combine(_dir, "pa.db")));
        var hub = new StreamingHub(NullLogger<StreamingHub>.Instance);
        _dsp = new DspPipelineService(_radio, hub, [], NullLoggerFactory.Instance);
        _dsp.SetIqSourceFactoryForTest(_ =>
        {
            var tone = new ToneIqSource();
            lock (_made) _made.Add(tone);
            return tone;
        });
        _usbSettings = new UsbReceiverSettingsStore(NullLogger<UsbReceiverSettingsStore>.Instance, Path.Combine(_dir, "usb.db"));
        _rigSettings = new RigLinkSettingsStore(NullLogger<RigLinkSettingsStore>.Instance, Path.Combine(_dir, "rig.db"));
        _rig = new RigLinkService(
            NullLogger<RigLinkService>.Instance, NullLoggerFactory.Instance, _rigSettings, _radio, _dsp, _usbSettings);
        _tx = new TxService(_radio, _dsp, hub, new RigKeyTestBandPlan(), NullLogger<TxService>.Instance);
        _radio.RigKeyedChanged += (keyed, _, why) => { lock (_keyEvents) _keyEvents.Add((keyed, why)); };
        await _dsp.StartAsync(CancellationToken.None);
        await _rig.StartAsync(CancellationToken.None);
        // ExecuteAsync yields first: wait until both have subscribed to the radio's state.
        await Task.Delay(300);
        if (FakeKenwood.Supported) _fake = new FakeKenwood();
    }

    public async Task DisposeAsync()
    {
        try { await _rig.StopAsync(CancellationToken.None); } catch { }
        try { await _dsp.StopAsync(CancellationToken.None); } catch { }
        if (_fake is not null)
        {
            // Whatever a test did, in every test: nothing that keys the rig went down the wire, unless the
            // test switched keying on; then nothing but TX and TX1, and the rig is not left keyed.
            if (!_keyingOn) Assert.Empty(_fake.KeyingCommands);
            Assert.Empty(_fake.ForbiddenKeyingCommands);
            Assert.False(_fake.KeyedByCommand, "the rig was left keyed");
            // Nor was anything set while it transmitted.
            Assert.Empty(_fake.SetsWhileTransmitting);
            _fake.Dispose();
        }
        _rig.Dispose();
        _usbSettings.Dispose();
        _rigSettings.Dispose();
        _radio.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private FakeKenwood Fake => _fake!;
    private ToneIqSource Tone { get { lock (_made) return _made[^1]; } }

    private static async Task<bool> Eventually(Func<bool> what, int ms = 5000)
    {
        var until = DateTime.UtcNow.AddMilliseconds(ms);
        while (DateTime.UtcNow < until)
        {
            if (what()) return true;
            await Task.Delay(20);
        }
        return what();
    }

    private Task<int> ConnectReceiver() =>
        _dsp.ConnectIqSourceAsync(ToneIqSource.FamilyName, ToneIqSource.DefaultSerial, 192_000, CancellationToken.None);

    private void SetUpLink(RigLinkSettingsChange? more = null) =>
        _rig.Update((more ?? new RigLinkSettingsChange()) with { Enabled = true, Port = Fake.PortName });

    // The receiver connected, the link up, and the app on the rig's frequency.
    private async Task Linked(RigLinkSettingsChange? more = null)
    {
        SetUpLink(more);
        await ConnectReceiver();
        Assert.True(await Eventually(() => _rig.Status().State == "connected"), "the link did not come up: " + _rig.Status().Message);
        if (more?.FollowRig != false)
            Assert.True(await Eventually(() => _radio.Snapshot().VfoHz == Fake.VfoA), "the app did not take the rig's frequency");
        Fake.ClearReceived();
    }

    [Fact]
    public async Task TheLinkRunsOnlyBesideAUsbReceiver()
    {
        if (!FakeKenwood.Supported) return;
        Assert.Equal("off", _rig.Status().State);
        SetUpLink();
        await Task.Delay(400);
        Assert.Equal("waiting", _rig.Status().State);
        Assert.Empty(Fake.Received);            // the port is not even opened
        Assert.Null(_radio.Snapshot().RigLink);

        await ConnectReceiver();
        Assert.True(await Eventually(() => _rig.Status().State == "connected"), _rig.Status().Message);
        var status = _rig.Status();
        Assert.Equal("TS-590SG", status.Model);
        Assert.Equal(Fake.VfoA, status.FrequencyHz);
        Assert.Equal("Usb", status.Mode);
        Assert.Equal("connected", _radio.Snapshot().RigLink);
        Assert.Equal(2, Fake.AutoInformation);  // the knob is reported at once

        await _dsp.DisconnectIqSourceAsync(CancellationToken.None);
        Assert.True(await Eventually(() => _rig.Status().State == "waiting"));
        Assert.Null(_radio.Snapshot().RigLink);
        // The rig's own auto-information setting is put back on leaving.
        Assert.True(await Eventually(() => Fake.AutoInformation == 0));
    }

    [Fact]
    public async Task OnConnectingTheAppTakesTheRigsFrequencyAndMode()
    {
        if (!FakeKenwood.Supported) return;
        Fake.Preset(7_074_000, '2', data: true);
        _radio.SetVfo(14_200_000);
        SetUpLink();
        await ConnectReceiver();
        Assert.True(await Eventually(() => _radio.Snapshot() is { VfoHz: 7_074_000, Mode: RxMode.DIGU }),
            $"the app is at {_radio.Snapshot().VfoHz} {_radio.Snapshot().Mode}");
        await Task.Delay(600);
        Assert.Empty(Fake.Sets);                // the rig is asked, never told
        Assert.Equal(7_074_000, Fake.VfoA);
    }

    [Fact]
    public async Task TurningTheRigsKnobMovesTheAppAndNothingGoesBack()
    {
        if (!FakeKenwood.Supported) return;
        await Linked();
        for (long hz = 14_195_100; hz <= 14_197_000; hz += 100)
        {
            Fake.TurnKnob(hz);
            await Task.Delay(15);
        }
        Assert.True(await Eventually(() => _radio.Snapshot().VfoHz == 14_197_000));
        await Task.Delay(1500);                 // past every settle time
        Assert.Equal(14_197_000, _radio.Snapshot().VfoHz);
        Assert.Equal(14_197_000, Fake.VfoA);
        Assert.Empty(Fake.Sets);
    }

    [Fact]
    public async Task WithoutAutoInformationTheKnobIsStillFollowed()
    {
        if (!FakeKenwood.Supported) return;
        Fake.NoAutoInformation = true;
        await Linked();
        Fake.TurnKnob(14_201_000);              // reports nothing: only the poll sees it
        Assert.True(await Eventually(() => _radio.Snapshot().VfoHz == 14_201_000));
        Assert.Empty(Fake.Sets);
    }

    [Fact]
    public async Task TuningTheAppSetsTheRigAndItsEchoIsNotSentBack()
    {
        if (!FakeKenwood.Supported) return;
        await Linked();
        _radio.SetVfo(14_250_000);
        Assert.True(await Eventually(() => Fake.VfoA == 14_250_000));
        await Task.Delay(1500);
        Assert.Equal(14_250_000, _radio.Snapshot().VfoHz);
        Assert.Equal(["FA00014250000"], Fake.Sets);     // once, and the read-back did not come round again

        // A run of tuning steps, as a dragged dial makes them: the rig ends where the app does.
        for (long hz = 14_250_000; hz <= 14_260_000; hz += 250)
        {
            _radio.SetVfo(hz);
            await Task.Delay(5);
        }
        Assert.True(await Eventually(() => Fake.VfoA == 14_260_000));
        await Task.Delay(1500);
        Assert.Equal(14_260_000, _radio.Snapshot().VfoHz);
        Assert.Equal(14_260_000, Fake.VfoA);
    }

    [Fact]
    public async Task ALoggingProgramsTuneReachesTheRigToo()
    {
        if (!FakeKenwood.Supported) return;
        await Linked();
        _radio.SetVfo(14_074_000, fromExternal: true);  // as the engine's CAT and TCI servers set it
        Assert.True(await Eventually(() => Fake.VfoA == 14_074_000));
    }

    [Fact]
    public async Task TheRigsModeKeysSetTheAppsMode()
    {
        if (!FakeKenwood.Supported) return;
        await Linked();
        Fake.PressMode('3');                    // CW; the rig's dial stays where it is
        Assert.True(await Eventually(() => _radio.Snapshot().Mode == RxMode.CWU));
        // The engine shifts its dial by the pitch between a sideband and CW: the rig's dial is put back over it.
        Assert.True(await Eventually(() => _radio.Snapshot().VfoHz == Fake.VfoA));
        Fake.PressMode('1', data: true);
        Assert.True(await Eventually(() => _radio.Snapshot().Mode == RxMode.DIGL));
        Fake.PressMode('5');
        Assert.True(await Eventually(() => _radio.Snapshot().Mode == RxMode.AM));
        await Task.Delay(1500);
        Assert.Equal(RxMode.AM, _radio.Snapshot().Mode);
        Assert.Equal(Fake.VfoA, _radio.Snapshot().VfoHz);
        Assert.Empty(Fake.Sets);
    }

    [Fact]
    public async Task TheAppsModeButtonsSetTheRigsMode()
    {
        if (!FakeKenwood.Supported) return;
        await Linked();
        _radio.SetMode(RxMode.DIGU);
        Assert.True(await Eventually(() => Fake is { Mode: '2', Data: true }));
        _radio.SetMode(RxMode.LSB);
        Assert.True(await Eventually(() => Fake is { Mode: '1', Data: false }));
        _radio.SetMode(RxMode.CWL);
        Assert.True(await Eventually(() => Fake.Mode == '7'));
        // The engine's dial moved with the change to CW, and the rig was sent there after the mode.
        long dial = _radio.Snapshot().VfoHz;
        Assert.True(await Eventually(() => Fake.VfoA == dial));
        _radio.SetMode(RxMode.SAM);
        Assert.True(await Eventually(() => Fake.Mode == '5'));
        await Task.Delay(1500);
        Assert.Equal(RxMode.SAM, _radio.Snapshot().Mode);       // the rig's AM is not sent back as AM
        Assert.Equal(_radio.Snapshot().VfoHz, Fake.VfoA);
    }

    [Fact]
    public async Task WhileTheRigTransmitsTheReceiverIsMutedAndNothingIsSet()
    {
        if (!FakeKenwood.Supported) return;
        await Linked();
        Assert.False(_radio.Snapshot().RigTransmitting);
        Assert.False(_dsp.RigTransmitMute);

        Fake.Key(true);                         // by hand at the rig
        Assert.True(await Eventually(() => _radio.Snapshot().RigTransmitting, 1000));
        Assert.True(_radio.IsRigTransmitting);
        Assert.True(await Eventually(() => _dsp.RigTransmitMute && Tone.HoldGain, 500));
        Assert.True(_radio.Snapshot().TransmitAvailable == false);     // the app still cannot key anything

        _radio.SetVfo(14_222_000);              // the operator tunes the app during the over
        await Task.Delay(600);
        Assert.Equal(14_195_000, Fake.VfoA);    // the rig is not retuned under a transmission
        Assert.Empty(Fake.Sets);

        Fake.Key(false);
        Assert.True(await Eventually(() => !_radio.Snapshot().RigTransmitting, 1000));
        Assert.True(await Eventually(() => !_dsp.RigTransmitMute && !Tone.HoldGain, 1500));
        Assert.True(await Eventually(() => Fake.VfoA == 14_222_000));  // and follows once it is over
    }

    [Fact]
    public async Task ADataModeSetFromTheAppStaysSet()
    {
        if (!FakeKenwood.Supported) return;
        await Linked();
        var seen = new List<RxMode>();
        void Watch(StateDto s) { lock (seen) seen.Add(s.Mode); }
        _radio.StateChanged += Watch;
        try
        {
            // Run a few times: the DATA flag's own poll falls anywhere in a second.
            for (int i = 0; i < 3; i++)
            {
                _radio.SetMode(RxMode.DIGU);
                Assert.True(await Eventually(() => Fake is { Mode: '2', Data: true }));
                await Task.Delay(1300);
                Assert.Equal(RxMode.DIGU, _radio.Snapshot().Mode);
                lock (seen)
                {
                    Assert.DoesNotContain(RxMode.USB, seen);        // not even for a moment
                    seen.Clear();
                }
                _radio.SetMode(RxMode.LSB);
                Assert.True(await Eventually(() => Fake is { Mode: '1', Data: false }));
                await Task.Delay(300);
                lock (seen) seen.Clear();
            }
        }
        finally { _radio.StateChanged -= Watch; }
    }

    [Fact]
    public async Task TheRigsDataKeyIsFoundByAsking()
    {
        if (!FakeKenwood.Supported) return;
        await Linked();
        Fake.PressMode('2', data: true);        // USB already: only the DATA flag changed, and no frame says so
        Assert.True(await Eventually(() => _radio.Snapshot().Mode == RxMode.DIGU, 3000));
        Fake.PressMode('2', data: false);
        Assert.True(await Eventually(() => _radio.Snapshot().Mode == RxMode.USB, 3000));
        Assert.Empty(Fake.Sets);
    }

    [Fact]
    public async Task ARigWithoutDataModesTakesDigitalModesOnItsSidebands()
    {
        if (!FakeKenwood.Supported) return;
        Fake.NoDataModes = true;
        await Linked();
        _radio.SetMode(RxMode.DIGL);
        Assert.True(await Eventually(() => Fake.Mode == '1'));
        await Task.Delay(1500);
        Assert.Equal(RxMode.DIGL, _radio.Snapshot().Mode);      // not pulled back to LSB
        Assert.DoesNotContain(Fake.Sets, c => c.StartsWith("DA"));
    }

    [Fact]
    public async Task TuningInTheFirstMomentOfAnUnreportedOverSetsNothing()
    {
        if (!FakeKenwood.Supported) return;
        await Linked(new RigLinkSettingsChange());
        Fake.NoAutoInformation = true;          // from here on a keying is found only by asking
        for (int i = 0; i < 12; i++)
        {
            await Task.Delay(40 + i * 13);      // anywhere in the IF poll's cycle
            Fake.Key(true, report: false);
            _radio.SetVfo(14_200_000 + i * 1000);
            _radio.SetMode(i % 2 == 0 ? RxMode.LSB : RxMode.USB);
            Assert.True(await Eventually(() => _dsp.RigTransmitMute, 1000));
            await Task.Delay(100);
            Fake.Key(false, report: false);
            Assert.True(await Eventually(() => !_dsp.RigTransmitMute, 1500));
            // The over has ended: now the app's tuning reaches the rig.
            long hz = _radio.Snapshot().VfoHz;
            Assert.True(await Eventually(() => Fake.VfoA == hz), "the tuning made during the over was not sent after it");
        }
        Assert.Empty(Fake.SetsWhileTransmitting);
    }

    [Fact]
    public async Task ALinkThatComesBackInTheMiddleOfAnOverShowsNothingStale()
    {
        if (!FakeKenwood.Supported) return;
        await Linked();
        long before = _radio.Snapshot().VfoHz;
        Fake.Silent = true;
        Assert.True(await Eventually(() => _rig.Status().State == "notAnswering"));
        _radio.SetVfo(7_100_000);               // the app, on its own meanwhile
        Fake.Preset(21_300_000, '2');
        Fake.Key(true, report: false);
        var seen = new List<long>();
        void Watch(StateDto s) { lock (seen) seen.Add(s.VfoHz); }
        _radio.StateChanged += Watch;
        try
        {
            Fake.Silent = false;
            Assert.True(await Eventually(() => _rig.Status() is { State: "connected", Transmitting: true }));
            await Task.Delay(300);
            Assert.Equal(7_100_000, _radio.Snapshot().VfoHz);       // nothing is taken from a transmitting rig
            Fake.Key(false);
            Assert.True(await Eventually(() => _radio.Snapshot().VfoHz == 21_300_000));
            lock (seen) Assert.DoesNotContain(before, seen);        // where the rig was before it went away
        }
        finally { _radio.StateChanged -= Watch; }
    }

    [Fact]
    public async Task AnOverIsNoticedWithoutAutoInformationToo()
    {
        if (!FakeKenwood.Supported) return;
        await Linked();
        Fake.Key(true, report: false);          // no TX frame: only the IF poll shows it
        Assert.True(await Eventually(() => _dsp.RigTransmitMute, 1000));
        Fake.Key(false, report: false);
        Assert.True(await Eventually(() => !_dsp.RigTransmitMute, 1500));
    }

    [Fact]
    public async Task InSplitTheTransmitFrequencyIsNotTakenForTheDial()
    {
        if (!FakeKenwood.Supported) return;
        Fake.Preset(14_195_000, '2', vfoB: 14_225_000, split: true);
        await Linked();
        Fake.Key(true);
        Assert.True(await Eventually(() => _radio.Snapshot().RigTransmitting, 1000));
        await Task.Delay(700);                  // several polls, each answering with VFO B
        Assert.Equal(14_195_000, _radio.Snapshot().VfoHz);
        Fake.Key(false);
        await Task.Delay(700);
        Assert.Equal(14_195_000, _radio.Snapshot().VfoHz);
        Assert.Empty(Fake.Sets);
    }

    [Fact]
    public async Task WithMuteOffTheGainIsStillHeld()
    {
        if (!FakeKenwood.Supported) return;
        await Linked(new RigLinkSettingsChange { MuteOnTransmit = false });
        Fake.Key(true);
        Assert.True(await Eventually(() => Tone.HoldGain, 1000));
        Assert.False(_dsp.RigTransmitMute);
        Assert.True(_radio.Snapshot().RigTransmitting);
    }

    [Fact]
    public async Task ARigThatGoesQuietIsReportedAndPickedUpAgain()
    {
        if (!FakeKenwood.Supported) return;
        await Linked();
        Fake.Silent = true;
        Assert.True(await Eventually(() => _rig.Status().State == "notAnswering"));
        Assert.Equal("notAnswering", _radio.Snapshot().RigLink);
        Assert.Contains("No answer", _rig.Status().Message);

        _radio.SetVfo(14_300_000);              // the app is still a receiver on its own
        await Task.Delay(300);
        Assert.Equal(14_300_000, _radio.Snapshot().VfoHz);

        Fake.TurnKnob(14_180_000);
        Fake.Silent = false;
        Assert.True(await Eventually(() => _rig.Status().State == "connected"));
        // Back: the rig is the transmitter, the app goes to where it is.
        Assert.True(await Eventually(() => _radio.Snapshot().VfoHz == 14_180_000));
        Assert.Equal(14_180_000, Fake.VfoA);
    }

    [Fact]
    public async Task AQuietRigIsNotLeftMarkedAsTransmitting()
    {
        if (!FakeKenwood.Supported) return;
        await Linked();
        Fake.Key(true);
        Assert.True(await Eventually(() => _dsp.RigTransmitMute, 1000));
        Fake.Silent = true;                     // the cable pulled in the middle of an over
        Assert.True(await Eventually(() => _rig.Status().State == "notAnswering"));
        Assert.True(await Eventually(() => !_dsp.RigTransmitMute && !_radio.Snapshot().RigTransmitting, 1500));
    }

    [Fact]
    public async Task AFrequencyTheRigRefusesPullsTheAppBackToTheRig()
    {
        if (!FakeKenwood.Supported) return;
        await Linked();
        Fake.RefuseFrequency = true;
        _radio.SetVfo(14_310_000);
        Assert.True(await Eventually(() => Fake.Sets.Count > 0));
        Assert.True(await Eventually(() => _radio.Snapshot().VfoHz == 14_195_000, 3000));
        await Task.Delay(800);
        Assert.Equal(14_195_000, _radio.Snapshot().VfoHz);
        Assert.InRange(Fake.Sets.Count, 1, 4);  // tried, tried again, then left alone
    }

    [Fact]
    public async Task ARigSwitchedOffIsReportedAndFollowedAgainWhenSwitchedOn()
    {
        if (!FakeKenwood.Supported) return;
        await Linked();
        Fake.PowerOff();
        Assert.True(await Eventually(() => _rig.Status().State == "poweredOff"));
        Assert.Contains("switched off", _rig.Status().Message);
        Fake.Preset(7_150_000, '1');
        Fake.PowerOn();
        Assert.True(await Eventually(() => _rig.Status().State == "connected"));
        Assert.True(await Eventually(() => _radio.Snapshot() is { VfoHz: 7_150_000, Mode: RxMode.LSB }));
        Assert.Equal(2, Fake.AutoInformation);  // set again: it ended with the power
    }

    [Fact]
    public async Task APortThatIsNotThereIsReportedAndTriedAgain()
    {
        if (!FakeKenwood.Supported) return;
        _rig.Update(new RigLinkSettingsChange { Enabled = true, Port = "/dev/does-not-exist-rig" });
        await ConnectReceiver();
        Assert.True(await Eventually(() => _rig.Status().State == "portError"));
        Assert.Equal("portError", _radio.Snapshot().RigLink);
        // The right port chosen in Config: the link restarts on it.
        SetUpLink();
        Assert.True(await Eventually(() => _rig.Status().State == "connected"));
    }

    [Fact]
    public void SettingsAreSavedOnlyWhatWasGivenChanges()
    {
        Assert.False(_rig.IsSetUp);
        _rig.Update(new RigLinkSettingsChange { Enabled = true, Port = " /dev/cu.rig ", Baud = 57600, CwOffsetHz = 700 });
        Assert.True(_rig.IsSetUp);              // set up whether or not it runs: this is what refuses bias T
        var saved = _rigSettings.Get();
        Assert.True(saved.Enabled);
        Assert.Equal("/dev/cu.rig", saved.Port);
        Assert.Equal(57600, saved.Baud);
        Assert.Equal(700, saved.CwOffsetHz);
        Assert.True(saved.Rts);                 // a TS-590 answers only with RTS asserted
        Assert.True(saved.MuteOnTransmit);
        _rig.Update(new RigLinkSettingsChange { Enabled = false });
        Assert.False(_rig.IsSetUp);
        Assert.Equal("/dev/cu.rig", _rigSettings.Get().Port);   // only what was given changed
    }

    [Fact]
    public async Task WithFollowOffTheRigsKnobLeavesTheAppAlone()
    {
        if (!FakeKenwood.Supported) return;
        _radio.SetVfo(7_100_000);
        await Linked(new RigLinkSettingsChange { FollowRig = false });
        Fake.TurnKnob(14_199_000);
        await Task.Delay(600);
        Assert.Equal(7_100_000, _radio.Snapshot().VfoHz);
        _radio.SetVfo(7_120_000);
        Assert.True(await Eventually(() => Fake.VfoA == 7_120_000));
    }
}

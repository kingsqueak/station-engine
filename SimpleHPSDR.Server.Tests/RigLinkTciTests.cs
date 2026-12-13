// SPDX-License-Identifier: GPL-2.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using System.Net;
using System.Net.Sockets;

using Microsoft.Extensions.Logging.Abstractions;
using SimpleHPSDR.Contracts;
using SimpleHPSDR.IqSources;

namespace SimpleHPSDR.Server.Tests;

/// <summary>
/// The TCI rig link end to end: the engine with the tone source as its USB receiver, the real TCI
/// client link, and a fake 590Ctrl (a TCI server in front of a TS-590SG) on a WebSocket. Knob
/// turns, our own sets and their echoes, a stale poll after a set, modes, the rig keyed by hand,
/// a server whose radio stops, a server that goes away. Throughout, the link must never send a
/// command that keys the rig.
/// </summary>
[Collection(EngineStores.Collection)]
public sealed partial class RigLinkTciTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "shpsdr-rigtci-" + Guid.NewGuid().ToString("N"));
    private RadioService _radio = null!;
    private DspPipelineService _dsp = null!;
    private RigLinkService _rig = null!;
    private UsbReceiverSettingsStore _usbSettings = null!;
    private RigLinkSettingsStore _rigSettings = null!;
    private FakeTciServer _fake = null!;
    private readonly List<FakeTciServer> _servers = [];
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
        await Task.Delay(300);      // ExecuteAsync yields first: wait until both have subscribed
        _fake = Serve(new FakeTciServer());
    }

    public async Task DisposeAsync()
    {
        try { await _rig.StopAsync(CancellationToken.None); } catch { }
        try { await _dsp.StopAsync(CancellationToken.None); } catch { }
        foreach (var server in _servers)
        {
            // Whatever a test did, in every test: nothing but frequencies and modes went to the server, unless
            // the test switched keying on; then trx for receiver 0 besides, and the rig is not left keyed.
            if (!_keyingOn) Assert.Empty(server.KeyingCommands);
            Assert.All(server.KeyingCommands, c => Assert.True(TciRigLink.IsKeyCommand(c), c));
            Assert.False(server.KeyedByCommand, "the rig was left keyed");
            // and nothing was set while the rig transmitted.
            Assert.Empty(server.SetsWhileTransmitting);
            server.Dispose();
        }
        _rig.Dispose();
        _usbSettings.Dispose();
        _rigSettings.Dispose();
        _radio.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private FakeTciServer Serve(FakeTciServer server)
    {
        _servers.Add(server);
        return server;
    }

    private FakeTciServer Fake => _fake;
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

    private void SetUpLink(int? port = null, RigLinkSettingsChange? more = null) =>
        _rig.Update((more ?? new RigLinkSettingsChange()) with
        {
            Enabled = true,
            Kind = "tci",
            Host = "127.0.0.1",
            TciPort = port ?? Fake.Port,
        });

    private async Task Linked(RigLinkSettingsChange? more = null)
    {
        SetUpLink(more: more);
        await ConnectReceiver();
        Assert.True(await Eventually(() => _rig.Status().State == "connected"), "the link did not come up: " + _rig.Status().Message);
        if (more?.FollowRig != false)
            Assert.True(await Eventually(() => _radio.Snapshot().VfoHz == Fake.Vfo), "the app did not take the rig's frequency");
        Fake.ClearReceived();
    }

    // A port on this computer with nothing listening on it.
    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    [Fact]
    public async Task OnConnectingTheAppTakesTheRigsStateAndTellsItNothing()
    {
        Fake.Preset(7_074_000, "digu");
        _radio.SetVfo(14_200_000);
        SetUpLink();
        await Task.Delay(400);
        Assert.Equal("waiting", _rig.Status().State);
        Assert.Equal(0, Fake.Connections);      // not before a USB receiver is connected

        await ConnectReceiver();
        Assert.True(await Eventually(() => _rig.Status().State == "connected"), _rig.Status().Message);
        Assert.True(await Eventually(() => _radio.Snapshot() is { VfoHz: 7_074_000, Mode: RxMode.DIGU }),
            $"the app is at {_radio.Snapshot().VfoHz} {_radio.Snapshot().Mode}");
        var status = _rig.Status();
        Assert.Equal("TS-590SG", status.Model);
        Assert.Equal("DataUsb", status.Mode);
        Assert.Equal("connected", _radio.Snapshot().RigLink);
        await Task.Delay(600);
        Assert.Empty(Fake.Sets);                // the rig is listened to, never told
        Assert.Equal(7_074_000, Fake.Vfo);

        await _dsp.DisconnectIqSourceAsync(CancellationToken.None);
        Assert.True(await Eventually(() => _rig.Status().State == "waiting"));
        Assert.True(await Eventually(() => Fake.Connections == 0), "the connection was not closed");
        Assert.Null(_radio.Snapshot().RigLink);
    }

    [Fact]
    public async Task TurningTheRigsKnobMovesTheAppAndNothingGoesBack()
    {
        await Linked();
        for (long hz = 14_195_100; hz <= 14_197_000; hz += 100)
        {
            Fake.TurnKnob(hz);
            await Task.Delay(15);
        }
        Assert.True(await Eventually(() => _radio.Snapshot().VfoHz == 14_197_000));
        await Task.Delay(1500);
        Assert.Equal(14_197_000, _radio.Snapshot().VfoHz);
        Assert.Equal(14_197_000, Fake.Vfo);
        Assert.Empty(Fake.Sets);
    }

    [Fact]
    public async Task TuningTheAppSetsTheRigAndItsEchoIsNotSentBack()
    {
        await Linked();
        _radio.SetVfo(14_250_000);
        Assert.True(await Eventually(() => Fake.Vfo == 14_250_000));
        await Task.Delay(1500);
        Assert.Equal(14_250_000, _radio.Snapshot().VfoHz);
        Assert.Equal(["vfo:0,0,14250000;"], Fake.Sets);     // once: the broadcast echo did not come round again

        // A dragged dial: the rig ends where the app does, without a set for every step.
        for (long hz = 14_250_000; hz <= 14_260_000; hz += 250)
        {
            _radio.SetVfo(hz);
            await Task.Delay(5);
        }
        Assert.True(await Eventually(() => Fake.Vfo == 14_260_000));
        await Task.Delay(1500);
        Assert.Equal(14_260_000, _radio.Snapshot().VfoHz);
        Assert.Equal(14_260_000, Fake.Vfo);
        Assert.True(Fake.Sets.Count < 30, $"{Fake.Sets.Count} sets for a 41-step drag");
    }

    [Fact]
    public async Task AStalePollAfterASetDoesNotPullTheAppBack()
    {
        Fake.StalePoll = true;
        await Linked();
        var seen = new List<long>();
        void Watch(StateDto s) { lock (seen) seen.Add(s.VfoHz); }
        _radio.StateChanged += Watch;
        try
        {
            _radio.SetVfo(14_230_000);
            Assert.True(await Eventually(() => Fake.Vfo == 14_230_000));
            await Task.Delay(1500);
            Assert.Equal(14_230_000, _radio.Snapshot().VfoHz);
            lock (seen) Assert.DoesNotContain(14_195_000L, seen);       // not even for a moment
            Assert.Single(Fake.Sets);
        }
        finally { _radio.StateChanged -= Watch; }
    }

    [Fact]
    public async Task ALoggingProgramsTuneReachesTheRigToo()
    {
        await Linked();
        _radio.SetVfo(14_074_000, fromExternal: true);
        Assert.True(await Eventually(() => Fake.Vfo == 14_074_000));
    }

    [Fact]
    public async Task TheRigsModeKeysSetTheAppsMode()
    {
        await Linked();
        Fake.PressMode("cw");
        Assert.True(await Eventually(() => _radio.Snapshot().Mode == RxMode.CWU));
        Assert.True(await Eventually(() => _radio.Snapshot().VfoHz == Fake.Vfo));
        Fake.PressMode("digl");
        Assert.True(await Eventually(() => _radio.Snapshot().Mode == RxMode.DIGL));
        Fake.PressMode("fskr");
        Assert.True(await Eventually(() => _radio.Snapshot().Mode == RxMode.DIGU));
        Fake.PressMode("am");
        Assert.True(await Eventually(() => _radio.Snapshot().Mode == RxMode.AM));
        await Task.Delay(1500);
        Assert.Equal(RxMode.AM, _radio.Snapshot().Mode);
        Assert.Equal(Fake.Vfo, _radio.Snapshot().VfoHz);
        Assert.Empty(Fake.Sets);
    }

    [Fact]
    public async Task TheAppsModeButtonsSetTheRigsMode()
    {
        await Linked();
        _radio.SetMode(RxMode.DIGU);
        Assert.True(await Eventually(() => Fake.Mode == "digu"));
        _radio.SetMode(RxMode.LSB);
        Assert.True(await Eventually(() => Fake.Mode == "lsb"));
        _radio.SetMode(RxMode.CWL);
        Assert.True(await Eventually(() => Fake.Mode == "cwr"));
        long dial = _radio.Snapshot().VfoHz;
        Assert.True(await Eventually(() => Fake.Vfo == dial));
        _radio.SetMode(RxMode.SAM);
        Assert.True(await Eventually(() => Fake.Mode == "am"));
        _radio.SetMode(RxMode.FM);
        Assert.True(await Eventually(() => Fake.Mode == "nfm"));
        _radio.SetMode(RxMode.SAM);
        Assert.True(await Eventually(() => Fake.Mode == "am"));
        await Task.Delay(1500);
        Assert.Equal(RxMode.SAM, _radio.Snapshot().Mode);       // the rig's AM is not sent back as AM
        Assert.Equal(_radio.Snapshot().VfoHz, Fake.Vfo);
    }

    [Fact]
    public async Task WhileTheRigTransmitsTheReceiverIsMutedAndNothingIsSet()
    {
        await Linked();
        Fake.Key(true);
        Assert.True(await Eventually(() => _radio.Snapshot().RigTransmitting, 1000));
        Assert.True(await Eventually(() => _dsp.RigTransmitMute && Tone.HoldGain, 500));
        Assert.True(_radio.Snapshot().TransmitAvailable == false);

        _radio.SetVfo(14_222_000);              // the operator tunes the app during the over
        await Task.Delay(600);
        Assert.Equal(14_195_000, Fake.Vfo);
        Assert.Empty(Fake.Sets);

        Fake.Key(false);
        Assert.True(await Eventually(() => !_radio.Snapshot().RigTransmitting, 1000));
        Assert.True(await Eventually(() => !_dsp.RigTransmitMute && !Tone.HoldGain, 1500));
        Assert.True(await Eventually(() => Fake.Vfo == 14_222_000));      // and follows once it is over

        Fake.Key(true, tune: true);             // the rig's TUNE is a transmission too
        Assert.True(await Eventually(() => _dsp.RigTransmitMute, 1000));
        Fake.Key(false, tune: true);
        Assert.True(await Eventually(() => !_dsp.RigTransmitMute, 1500));
    }

    [Fact]
    public async Task AServerThatDoesNotAnswerReadsIsStillFollowedBothWays()
    {
        Fake.NoReads = true;
        await Linked();
        _radio.SetVfo(14_240_000);
        Assert.True(await Eventually(() => Fake.Vfo == 14_240_000));
        await Task.Delay(1200);
        Assert.Equal(14_240_000, _radio.Snapshot().VfoHz);
        Fake.TurnKnob(14_180_000);
        Assert.True(await Eventually(() => _radio.Snapshot().VfoHz == 14_180_000));
    }

    [Fact]
    public async Task AServerThatNeverSaysReadyIsUsedAfterAMoment()
    {
        Fake.NoReady = true;
        Fake.Preset(10_136_000, "digu");
        SetUpLink();
        await ConnectReceiver();
        Assert.True(await Eventually(() => _rig.Status().State == "connected"), _rig.Status().Message);
        Assert.True(await Eventually(() => _radio.Snapshot() is { VfoHz: 10_136_000, Mode: RxMode.DIGU }));
    }

    [Fact]
    public async Task ARadioStoppedAtTheServerIsReportedAndFollowedAgain()
    {
        await Linked();
        Fake.StopRadio();
        Assert.True(await Eventually(() => _rig.Status().State == "poweredOff"));
        Assert.Contains("stopped", _rig.Status().Message);
        Fake.Preset(7_150_000, "lsb");          // changed meanwhile, and not broadcast
        Fake.StartRadio();
        Assert.True(await Eventually(() => _rig.Status().State == "connected"), _rig.Status().Message);
        Assert.True(await Eventually(() => _radio.Snapshot() is { VfoHz: 7_150_000, Mode: RxMode.LSB }));
    }

    [Fact]
    public async Task ARadioStoppedAndStartedUnchangedIsAskedWhereItIs()
    {
        await Linked();
        Fake.StopRadio();
        Assert.True(await Eventually(() => _rig.Status().State == "poweredOff"));
        Fake.StartRadio();                      // nothing changed: 590Ctrl repeats no frequency
        Assert.True(await Eventually(() => _rig.Status().State == "connected"), _rig.Status().Message);
        Assert.Equal(14_195_000, _rig.Status().FrequencyHz);
    }

    [Fact]
    public async Task ConnectingDuringAnOverMutesAndFollowsWhenItEnds()
    {
        // 590Ctrl's greeting is sorted by key: trx:0,true arrives before the frequency.
        Fake.Preset(7_040_000, "cw");
        Fake.Key(true);
        _radio.SetVfo(14_200_000);
        SetUpLink();
        await ConnectReceiver();
        Assert.True(await Eventually(() => _rig.Status() is { State: "connected", Transmitting: true }), _rig.Status().State);
        Assert.True(await Eventually(() => _dsp.RigTransmitMute, 1000));
        await Task.Delay(300);
        Assert.Equal(14_200_000, _radio.Snapshot().VfoHz);     // nothing is taken from a transmitting rig
        Fake.Key(false);
        Assert.True(await Eventually(() => _radio.Snapshot() is { VfoHz: 7_040_000, Mode: RxMode.CWU }));
        Assert.True(await Eventually(() => !_dsp.RigTransmitMute, 1500));
        Assert.Empty(Fake.Sets);
    }

    [Fact]
    public async Task WhatAStoppedServerRemembersIsNotTaken()
    {
        await Linked();
        Fake.Key(true);
        Assert.True(await Eventually(() => _dsp.RigTransmitMute, 1000));
        Fake.StopRadio();                       // the rig lost in the middle of an over
        Assert.True(await Eventually(() => _rig.Status().State == "poweredOff"));
        Assert.True(await Eventually(() => !_dsp.RigTransmitMute, 1500));
        Fake.DropClients();                     // and the link reconnects: the greeting has the old trx and vfo
        Assert.True(await Eventually(() => Fake.Connections == 1, 8000));
        await Task.Delay(600);
        Assert.Equal("poweredOff", _rig.Status().State);
        Assert.False(_dsp.RigTransmitMute);
        Assert.False(_radio.Snapshot().RigTransmitting);
        Fake.Preset(3_573_000, "digu");
        Fake.StartRadio();
        Assert.True(await Eventually(() => _radio.Snapshot() is { VfoHz: 3_573_000, Mode: RxMode.DIGU }));
    }

    [Fact]
    public async Task AStaleFrequencyInAStoppedServersGreetingIsNotFollowed()
    {
        await Linked();                         // the app and the rig at 14.195
        Fake.StopRadio();
        Assert.True(await Eventually(() => _rig.Status().State == "poweredOff"));
        Fake.DropClients();                     // reconnects to a greeting with stop; and the old vfo
        Assert.True(await Eventually(() => Fake.Connections == 1, 8000));
        _radio.SetVfo(7_100_000);               // the app, on its own meanwhile
        await Task.Delay(500);
        var seen = new List<long>();
        void Watch(StateDto s) { lock (seen) seen.Add(s.VfoHz); }
        _radio.StateChanged += Watch;
        try
        {
            Fake.Preset(3_573_000, "digu");
            Fake.StartRadio();
            Assert.True(await Eventually(() => _radio.Snapshot().VfoHz == 3_573_000));
            await Task.Delay(500);
            lock (seen) Assert.DoesNotContain(14_195_000L, seen);
        }
        finally { _radio.StateChanged -= Watch; }
    }

    [Fact]
    public async Task AModeTheServerReportsOnlyOnceTheRigAnswersDoesNotBounce()
    {
        Fake.ModeDelayMs = 600;                 // a slow CAT round trip behind meter polls
        await Linked();
        _radio.SetMode(RxMode.DIGU);
        Assert.True(await Eventually(() => Fake.Mode == "digu"));
        var seen = new List<RxMode>();
        void Watch(StateDto s) { lock (seen) seen.Add(s.Mode); }
        _radio.StateChanged += Watch;
        try
        {
            _radio.SetMode(RxMode.LSB);         // passes through DIGL at the server
            Assert.True(await Eventually(() => Fake.Mode == "lsb"));
            await Task.Delay(1500);
            Assert.Equal(RxMode.LSB, _radio.Snapshot().Mode);
            lock (seen)
            {
                Assert.DoesNotContain(RxMode.DIGU, seen);
                Assert.DoesNotContain(RxMode.DIGL, seen);
            }
            Assert.Single(Fake.Sets, c => c == "modulation:0,lsb;");
        }
        finally { _radio.StateChanged -= Watch; }
    }

    [Fact]
    public async Task AGreetingInOneMessageAndACommandSplitAcrossTwoAreRead()
    {
        Fake.Batched = true;
        Fake.Preset(28_074_000, "digu");
        SetUpLink();
        await ConnectReceiver();
        Assert.True(await Eventually(() => _rig.Status().State == "connected"), _rig.Status().Message);
        Assert.True(await Eventually(() => _radio.Snapshot() is { VfoHz: 28_074_000, Mode: RxMode.DIGU }));
        Assert.Equal("TS-590SG", _rig.Status().Model);
    }

    [Fact]
    public void AHostTypedWithItsPortIsSplit()
    {
        var s = RigLinkSettings.Sanitize(new RigLinkSettings { Host = "ws://192.168.1.20:40002/" });
        Assert.Equal("192.168.1.20", s.Host);
        Assert.Equal(40002, s.TciPort);
        Assert.Equal("radio.local", RigLinkSettings.Sanitize(new RigLinkSettings { Host = "radio.local" }).Host);
        Assert.Equal("::1", RigLinkSettings.Sanitize(new RigLinkSettings { Host = "::1" }).Host);
    }

    [Fact]
    public async Task NothingListeningIsReportedAndTriedAgain()
    {
        int port = FreePort();
        SetUpLink(port);
        await ConnectReceiver();
        Assert.True(await Eventually(() => _rig.Status().State == "portError"), _rig.Status().State);
        Assert.Contains("nothing is listening", _rig.Status().Message);
        Assert.Equal("portError", _radio.Snapshot().RigLink);

        var late = Serve(new FakeTciServer(port));      // 590Ctrl started afterwards
        late.Preset(18_100_000, "usb");
        Assert.True(await Eventually(() => _rig.Status().State == "connected", 8000), _rig.Status().Message);
        Assert.True(await Eventually(() => _radio.Snapshot().VfoHz == 18_100_000));
    }

    [Fact]
    public async Task AServerThatGoesAwayIsReportedAndPickedUpAgain()
    {
        await Linked();
        Fake.DropClients();
        Assert.True(await Eventually(() => _rig.Status().State == "portError"), _rig.Status().State);
        Fake.Preset(21_300_000, "usb");
        Assert.True(await Eventually(() => _rig.Status().State == "connected", 8000), _rig.Status().Message);
        Assert.True(await Eventually(() => _radio.Snapshot().VfoHz == 21_300_000));
    }

    [Fact]
    public async Task AServerGoingAwayInTheMiddleOfAnOverDoesNotLeaveTheReceiverMuted()
    {
        await Linked();
        Fake.Key(true);
        Assert.True(await Eventually(() => _dsp.RigTransmitMute, 1000));
        Fake.DropClients();
        Assert.True(await Eventually(() => !_dsp.RigTransmitMute && !_radio.Snapshot().RigTransmitting, 1500));
        Fake.Key(false);
    }

    [Fact]
    public async Task ThisProgramsOwnTciServerIsNotTakenForARig()
    {
        Fake.Device = Tci.TciProtocol.DeviceName;
        SetUpLink();
        await ConnectReceiver();
        Assert.True(await Eventually(() => _rig.Status().State == "portError"), _rig.Status().State);
        Assert.Contains("own TCI server", _rig.Status().Message);
        await Task.Delay(300);
        Assert.Empty(Fake.Sets);
    }

    [Fact]
    public void SettingsForATciLinkAreSaved()
    {
        _rig.Update(new RigLinkSettingsChange { Enabled = true, Kind = "TCI", Host = " 192.168.1.20 " });
        Assert.True(_rig.IsSetUp);              // a host is enough: bias T is refused from here on
        var saved = _rigSettings.Get();
        Assert.Equal("tci", saved.Kind);
        Assert.Equal("192.168.1.20", saved.Host);
        Assert.Equal(40001, saved.TciPort);
        _rig.Update(new RigLinkSettingsChange { TciPort = 50001 });
        Assert.Equal(50001, _rigSettings.Get().TciPort);
        _rig.Update(new RigLinkSettingsChange { Kind = "kenwood" });
        Assert.False(_rig.IsSetUp);             // no serial port chosen yet
        Assert.Equal("192.168.1.20", _rigSettings.Get().Host);  // kept for going back
        Assert.Equal("kenwood", RigLinkSettings.Sanitize(new RigLinkSettings { Kind = "yaesu" }).Kind);
        Assert.Equal(40001, RigLinkSettings.Sanitize(new RigLinkSettings { TciPort = 70000 }).TciPort);
    }

    [Theory]
    [InlineData("vfo:0,0,14074000;", true)]
    [InlineData("vfo:0,0;", true)]
    [InlineData("modulation:0,digu;", true)]
    [InlineData("modulation:0;", true)]
    [InlineData("trx:0,true;", false)]
    [InlineData("trx:0,true,tci;", false)]
    [InlineData("trx:0;", false)]
    [InlineData("tune:0,true;", false)]
    [InlineData("cw_macros:0,CQ CQ;", false)]
    [InlineData("cw_msg:0,CQ;", false)]
    [InlineData("vfo:0,1,14074000;", false)]
    [InlineData("vfo:0,0,0;", false)]
    [InlineData("vfo:0,0,14074000;trx:0,true;", false)]
    [InlineData("modulation:0,usb;trx:0,true;", false)]
    public void OnlyFrequenciesAndModesCanBeSent(string command, bool allowed) =>
        Assert.Equal(allowed, TciRigLink.IsAllowed(command));

    [Fact]
    public void ModesAreSentInTheServersOwnWords()
    {
        // 590Ctrl's list.
        HashSet<string> ctrl = ["lsb", "usb", "digl", "digu", "cw", "cwr", "am", "nfm", "fsk", "fskr"];
        Assert.Equal("cwr", TciRigLink.ModulationName(RigMode.CwR, ctrl));
        Assert.Equal("nfm", TciRigLink.ModulationName(RigMode.Fm, ctrl));
        // ExpertSDR's: no CW-R, FM as "nfm", no FSK.
        HashSet<string> expert = ["am", "sam", "dsb", "lsb", "usb", "cw", "nfm", "wfm", "digl", "digu", "spec", "drm"];
        Assert.Equal("cw", TciRigLink.ModulationName(RigMode.CwR, expert));
        Assert.Null(TciRigLink.ModulationName(RigMode.Fsk, expert));
        // A server that listed nothing.
        Assert.Equal("usb", TciRigLink.ModulationName(RigMode.Usb, null));
        Assert.Equal(RigMode.CwR, TciRigLink.ModeFromName("cwl"));
        Assert.Equal(RigMode.Unknown, TciRigLink.ModeFromName("drm"));
    }
}

// SPDX-License-Identifier: GPL-2.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using System.Net;
using System.Net.Sockets;

using Microsoft.Extensions.Logging.Abstractions;
using SimpleHPSDR.Contracts;
using SimpleHPSDR.IqSources;

namespace SimpleHPSDR.Server.Tests;

/// <summary>
/// The polled rig links (rigctld and flrig, step 8) end to end: the engine with the tone source as
/// its USB receiver, the real link, and a fake rigctld or flrig. The same tests run for both
/// (<see cref="RigLinkRigctldTests"/>, <see cref="RigLinkFlrigTests"/>). Throughout, nothing is
/// set while the rig transmits, no command outside the link's list is sent, and nothing keys the
/// rig unless the test switched keying on; then it is never left keyed.
/// </summary>
public abstract class RigLinkPolledTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "shpsdr-rigpoll-" + Guid.NewGuid().ToString("N"));
    protected RadioService _radio = null!;
    protected DspPipelineService _dsp = null!;
    protected RigLinkService _rig = null!;
    private UsbReceiverSettingsStore _usbSettings = null!;
    private RigLinkSettingsStore _rigSettings = null!;
    protected TxService _tx = null!;
    private readonly List<ToneIqSource> _made = [];
    private readonly List<IFakePolledRig> _fakes = [];
    private readonly List<(bool Keyed, string? Why)> _keyEvents = [];
    private bool _keyingOn;

    protected IFakePolledRig Fake { get; private set; } = null!;

    protected abstract IFakePolledRig MakeFake();
    protected abstract RigLinkSettingsChange LinkTo(int port);
    /// <summary>The fake's record of a key and an unkey ("T 1", "set_ptt 1"…).</summary>
    protected abstract string KeyOn(bool data);
    protected abstract string KeyOff { get; }
    /// <summary>The link's state while the rig is switched off.</summary>
    protected abstract string OffState { get; }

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
        await Task.Delay(300);
        Fake = MakeFake();
        _fakes.Add(Fake);
    }

    public async Task DisposeAsync()
    {
        try { await _rig.StopAsync(CancellationToken.None); } catch { }
        try { await _dsp.StopAsync(CancellationToken.None); } catch { }
        foreach (var fake in _fakes)
        {
            if (!_keyingOn) Assert.Empty(fake.KeyingCommands);
            Assert.False(fake.KeyedByCommand, "the rig was left keyed");
            Assert.Empty(fake.SetsWhileTransmitting);
            Assert.Empty(fake.Strange);
            fake.Dispose();
        }
        _rig.Dispose();
        _usbSettings.Dispose();
        _rigSettings.Dispose();
        _radio.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    protected ToneIqSource Tone { get { lock (_made) return _made[^1]; } }

    protected static async Task<bool> Eventually(Func<bool> what, int ms = 5000)
    {
        var until = DateTime.UtcNow.AddMilliseconds(ms);
        while (DateTime.UtcNow < until)
        {
            if (what()) return true;
            await Task.Delay(20);
        }
        return what();
    }

    protected Task<int> ConnectReceiver() =>
        _dsp.ConnectIqSourceAsync(ToneIqSource.FamilyName, ToneIqSource.DefaultSerial, 192_000, CancellationToken.None);

    protected void SetUpLink(RigLinkSettingsChange? more = null, int? port = null)
    {
        var to = LinkTo(port ?? Fake.Port);
        _rig.Update(to with
        {
            Enabled = true,
            KeyRig = more?.KeyRig,
            FollowRig = more?.FollowRig,
            DriveRig = more?.DriveRig,
        });
    }

    protected async Task Linked(RigLinkSettingsChange? more = null)
    {
        SetUpLink(more);
        await ConnectReceiver();
        Assert.True(await Eventually(() => _rig.Status().State == "connected"), "the link did not come up: " + _rig.Status().Message);
        Assert.True(await Eventually(() => _radio.Snapshot().VfoHz == Fake.Vfo), "the app did not take the rig's frequency");
        Fake.ClearReceived();
    }

    protected Task KeyLinked()
    {
        _keyingOn = true;
        return Linked(new RigLinkSettingsChange { KeyRig = true });
    }

    protected string? LastDrop { get { lock (_keyEvents) return _keyEvents.LastOrDefault(e => !e.Keyed).Why; } }

    protected static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    // ---- following ---------------------------------------------------------------------------

    [Fact]
    public async Task OnConnectingTheAppTakesTheRigsStateAndSetsNothing()
    {
        Fake.Preset(7_074_000, RigMode.DataUsb);
        _radio.SetVfo(14_200_000);
        SetUpLink();
        await ConnectReceiver();
        Assert.True(await Eventually(() => _radio.Snapshot() is { VfoHz: 7_074_000, Mode: RxMode.DIGU }),
            $"{_radio.Snapshot().VfoHz} {_radio.Snapshot().Mode} {_rig.Status().State} {_rig.Status().Message}");
        Assert.Equal("TS-590SG", _rig.Status().Model?.Replace("Kenwood ", ""));
        await Task.Delay(800);
        Assert.Empty(Fake.Sets);
        Assert.Equal("connected", _radio.Snapshot().RigLink);
    }

    [Fact]
    public async Task TurningTheRigsKnobMovesTheAppAndNothingGoesBack()
    {
        await Linked();
        Fake.TurnKnob(14_196_500);
        Assert.True(await Eventually(() => _radio.Snapshot().VfoHz == 14_196_500));
        await Task.Delay(1000);
        Assert.Equal(14_196_500, _radio.Snapshot().VfoHz);
        Assert.Empty(Fake.Sets);
    }

    [Fact]
    public async Task TuningTheAppSetsTheRigOnce()
    {
        await Linked();
        _radio.SetVfo(14_250_000);
        Assert.True(await Eventually(() => Fake.Vfo == 14_250_000));
        await Task.Delay(1200);
        Assert.Equal(14_250_000, _radio.Snapshot().VfoHz);
        Assert.Single(Fake.Sets);

        // A dragged dial: the rig ends where the app does, without a set for every step.
        for (long hz = 14_250_000; hz <= 14_260_000; hz += 250)
        {
            _radio.SetVfo(hz);
            await Task.Delay(5);
        }
        Assert.True(await Eventually(() => Fake.Vfo == 14_260_000));
        await Task.Delay(1200);
        Assert.Equal(14_260_000, _radio.Snapshot().VfoHz);
        Assert.True(Fake.Sets.Count < 20, $"{Fake.Sets.Count} sets for a 41-step drag");
    }

    [Fact]
    public async Task TheRigsModeKeysSetTheAppsMode()
    {
        await Linked();
        Fake.PressMode(RigMode.Cw);
        Assert.True(await Eventually(() => _radio.Snapshot().Mode == RxMode.CWU));
        Fake.PressMode(RigMode.DataLsb);
        Assert.True(await Eventually(() => _radio.Snapshot().Mode == RxMode.DIGL));
        Fake.PressMode(RigMode.FskR);
        Assert.True(await Eventually(() => _radio.Snapshot().Mode == RxMode.DIGU));
        Fake.PressMode(RigMode.Am);
        Assert.True(await Eventually(() => _radio.Snapshot().Mode == RxMode.AM));
        await Task.Delay(1000);
        Assert.Equal(RxMode.AM, _radio.Snapshot().Mode);
        Assert.Empty(Fake.Sets);
    }

    [Fact]
    public async Task TheAppsModeButtonsSetTheRigsMode()
    {
        await Linked();
        _radio.SetMode(RxMode.DIGU);
        Assert.True(await Eventually(() => Fake.Mode == RigMode.DataUsb));
        _radio.SetMode(RxMode.LSB);
        Assert.True(await Eventually(() => Fake.Mode == RigMode.Lsb));
        _radio.SetMode(RxMode.CWL);
        Assert.True(await Eventually(() => Fake.Mode == RigMode.CwR));
        long dial = _radio.Snapshot().VfoHz;
        Assert.True(await Eventually(() => Fake.Vfo == dial));
        _radio.SetMode(RxMode.SAM);
        Assert.True(await Eventually(() => Fake.Mode == RigMode.Am));
        await Task.Delay(1200);
        Assert.Equal(RxMode.SAM, _radio.Snapshot().Mode);       // the rig's AM is not sent back as AM
    }

    [Fact]
    public async Task WhileTheRigTransmitsTheReceiverIsMutedAndNothingIsSet()
    {
        await Linked();
        Fake.Key(true);
        Assert.True(await Eventually(() => _radio.Snapshot().RigTransmitting, 1000));
        Assert.True(await Eventually(() => _dsp.RigTransmitMute && Tone.HoldGain, 500));

        _radio.SetVfo(14_222_000);
        await Task.Delay(600);
        Assert.Equal(14_195_000, Fake.Vfo);
        Assert.Empty(Fake.Sets);

        Fake.Key(false);
        Assert.True(await Eventually(() => !_radio.Snapshot().RigTransmitting, 1000));
        Assert.True(await Eventually(() => !_dsp.RigTransmitMute && !Tone.HoldGain, 1500));
        Assert.True(await Eventually(() => Fake.Vfo == 14_222_000));
    }

    [Fact]
    public async Task ARigSwitchedOffIsReportedAndFollowedAgain()
    {
        await Linked();
        Fake.PowerOff();
        Assert.True(await Eventually(() => _rig.Status().State == OffState), _rig.Status().State);
        Assert.False(string.IsNullOrEmpty(_rig.Status().Message));
        long before = _radio.Snapshot().VfoHz;
        await Task.Delay(500);
        Assert.Equal(before, _radio.Snapshot().VfoHz);      // nothing made up while it was away
        Fake.Preset(10_136_000, RigMode.DataUsb);
        Fake.PowerOn();
        Assert.True(await Eventually(() => _rig.Status().State == "connected", 4000), _rig.Status().Message);
        Assert.True(await Eventually(() => _radio.Snapshot() is { VfoHz: 10_136_000, Mode: RxMode.DIGU }));
    }

    [Fact]
    public async Task NothingListeningIsReportedAndTriedAgain()
    {
        Fake.GoAway();
        SetUpLink();
        await ConnectReceiver();
        Assert.True(await Eventually(() => _rig.Status().State == "portError"), _rig.Status().State);
        Assert.Contains("nothing is listening", _rig.Status().Message);
        Fake.Preset(18_100_000, RigMode.Usb);
        Fake.Listen();
        Assert.True(await Eventually(() => _rig.Status().State == "connected", 8000), _rig.Status().Message);
        Assert.True(await Eventually(() => _radio.Snapshot().VfoHz == 18_100_000));
    }

    [Fact]
    public async Task GoingAwayInTheMiddleOfAnOverDoesNotLeaveTheReceiverMuted()
    {
        await Linked();
        Fake.Key(true);
        Assert.True(await Eventually(() => _dsp.RigTransmitMute, 1000));
        Fake.GoAway();
        Assert.True(await Eventually(() => !_dsp.RigTransmitMute && !_radio.Snapshot().RigTransmitting, 2500));
        Fake.Key(false);
    }

    // ---- keying ------------------------------------------------------------------------------

    [Fact]
    public async Task KeyingIsOffUntilTheOperatorSwitchesItOn()
    {
        await Linked();
        Assert.False(_tx.TrySetMox(true, out string? error));
        Assert.Equal(RigLinkService.KeyingOff, error);
        await Task.Delay(300);
        Assert.Empty(Fake.KeyingCommands);
    }

    [Fact]
    public async Task MoxKeysTheRigAndUnkeysIt()
    {
        await KeyLinked();
        Assert.True(await Eventually(() => _radio.Snapshot().RigKeyAvailable, 1000));
        Assert.True(_tx.TrySetMox(true, out string? error), error);
        Assert.True(_dsp.RigTransmitMute);
        Assert.True(await Eventually(() => Fake.Transmitting, 1000));
        Assert.Equal([KeyOn(false)], Fake.KeyingCommands);
        Assert.True(await Eventually(() => _radio.Snapshot() is { RigTransmitting: true, RigKeyed: true }, 1000));

        _radio.SetVfo(14_222_000);
        await Task.Delay(600);
        Assert.Equal(14_195_000, Fake.Vfo);

        Assert.True(_tx.TrySetMox(false, out _));
        Assert.True(await Eventually(() => !Fake.Transmitting, 1000));
        Assert.Equal([KeyOn(false), KeyOff], Fake.KeyingCommands);
        Assert.True(await Eventually(() => !_dsp.RigTransmitMute, 1500));
        Assert.True(await Eventually(() => Fake.Vfo == 14_222_000));
        Assert.Null(LastDrop);
    }

    [Fact]
    public async Task InADataModeTheRigIsKeyedFromItsDataInput()
    {
        Fake.Preset(14_074_000, RigMode.DataUsb);
        await KeyLinked();
        Assert.True(_tx.TrySetMox(true, MoxSource.Cat, out _));
        Assert.True(await Eventually(() => Fake.Transmitting, 1000));
        Assert.Equal([KeyOn(true)], Fake.KeyingCommands);
        Assert.True(_tx.TrySetMox(false, MoxSource.Cat, out _));
        Assert.True(await Eventually(() => !Fake.Transmitting, 1000));
    }

    [Fact]
    public async Task TheTimeOutUnkeysTheRig()
    {
        RigLinkSettings.KeyTimeoutMsForTest = 1000;
        try
        {
            await KeyLinked();
            Assert.True(_tx.TrySetMox(true, out _));
            Assert.True(await Eventually(() => Fake.Transmitting, 1000));
            Assert.True(await Eventually(() => !Fake.Transmitting, 2500));
            Assert.True(await Eventually(() => !_radio.Snapshot().RigKeyed, 1000));
            Assert.Contains("time-out", LastDrop);
        }
        finally { RigLinkSettings.KeyTimeoutMsForTest = null; }
    }

    [Fact]
    public async Task ARigThatDoesNotKeyIsLetGoOf()
    {
        await KeyLinked();
        Fake.DeafKey = true;
        Assert.True(_tx.TrySetMox(true, out _));
        Assert.True(await Eventually(() => !_radio.Snapshot().RigKeyed, 3500));
        Assert.Contains("did not go to transmit", LastDrop);
        Assert.Equal(KeyOff, Fake.KeyingCommands[^1]);
    }

    [Fact]
    public async Task ARigThatGoesBackToReceiveByItselfEndsTheOver()
    {
        await KeyLinked();
        Assert.True(_tx.TrySetMox(true, out _));
        Assert.True(await Eventually(() => _radio.Snapshot().RigTransmitting && Fake.Transmitting, 1000));
        await Task.Delay(300);
        Fake.Key(false);
        Assert.True(await Eventually(() => !_radio.Snapshot().RigKeyed, 1500));
        Assert.Contains("by itself", LastDrop);
    }

    [Fact]
    public async Task MoxOffLeavesAnOverKeyedAtTheRigAlone()
    {
        await KeyLinked();
        Fake.Key(true);
        Assert.True(await Eventually(() => _radio.Snapshot().RigTransmitting, 1000));
        Assert.True(_tx.TrySetMox(false, out _));
        await Task.Delay(500);
        Assert.True(Fake.Transmitting);
        Assert.Empty(Fake.KeyingCommands);
        Fake.Key(false);
    }

    [Fact]
    public async Task DisconnectingTheReceiverUnkeysTheRig()
    {
        await KeyLinked();
        Assert.True(_tx.TrySetMox(true, out _));
        Assert.True(await Eventually(() => Fake.Transmitting, 1000));
        await _dsp.DisconnectIqSourceAsync(CancellationToken.None);
        Assert.True(await Eventually(() => !Fake.Transmitting, 3000));
        Assert.Equal(KeyOff, Fake.KeyingCommands[^1]);
        Assert.False(_radio.Snapshot().RigKeyed);
    }

    [Fact]
    public async Task GoingAwayInAnOverKeyedHereEndsItAndUnkeysWhenBack()
    {
        await KeyLinked();
        Assert.True(_tx.TrySetMox(true, out _));
        Assert.True(await Eventually(() => Fake.Transmitting, 1000));
        Fake.GoAway();
        Assert.True(await Eventually(() => !_radio.Snapshot().RigKeyed, 2500));
        Assert.True(await Eventually(() => !_dsp.RigTransmitMute, 1500));
        Assert.True(Fake.Transmitting);         // the fake's rig is still keyed: nothing could tell it
        Fake.Listen();
        Assert.True(await Eventually(() => !Fake.Transmitting, 8000), string.Join(" ", Fake.KeyingCommands));
        Assert.Equal(KeyOff, Fake.KeyingCommands[^1]);
        Assert.True(await Eventually(() => _rig.Status().State == "connected", 4000), _rig.Status().Message);
        await Task.Delay(300);
        Assert.Single(Fake.KeyingCommands, c => c == KeyOn(false));     // never keyed again by itself
    }
}

[Collection(EngineStores.Collection)]
public sealed class RigLinkRigctldTests : RigLinkPolledTests
{
    private FakeRigctld Rigctld => (FakeRigctld)Fake;
    protected override IFakePolledRig MakeFake() => new FakeRigctld();
    protected override RigLinkSettingsChange LinkTo(int port) =>
        new() { Kind = "rigctld", Host = "127.0.0.1", RigctldPort = port };
    protected override string KeyOn(bool data) => data ? "T 3" : "T 1";
    protected override string KeyOff => "T 0";
    protected override string OffState => "poweredOff";

    [Fact]
    public async Task ARigctldStartedWithVfoIsGivenTheVfoInEveryCommand()
    {
        Rigctld.VfoMode = true;
        await Linked();
        _radio.SetVfo(14_250_000);
        Assert.True(await Eventually(() => Fake.Vfo == 14_250_000));
        _radio.SetMode(RxMode.DIGU);
        Assert.True(await Eventually(() => Fake.Mode == RigMode.DataUsb));
        Fake.TurnKnob(14_251_000);
        Assert.True(await Eventually(() => _radio.Snapshot().VfoHz == 14_251_000));
        lock (Rigctld.Received) Assert.Contains("+f currVFO", Rigctld.Received);
    }

    [Fact]
    public async Task AnOldRigctldGetsTheModesNormalPassband()
    {
        Rigctld.OldPassband = true;
        await Linked();
        _radio.SetMode(RxMode.DIGU);
        Assert.True(await Eventually(() => Fake.Mode == RigMode.DataUsb));
        lock (Rigctld.Received) Assert.Contains("+M PKTUSB 0", Rigctld.Received);
    }

    [Fact]
    public async Task ARigWithNoDataPttIsKeyedWithPlainPtt()
    {
        Rigctld.NoDataPtt = true;
        Fake.Preset(14_074_000, RigMode.DataUsb);
        await KeyLinked();
        Assert.True(_tx.TrySetMox(true, out _));
        Assert.True(await Eventually(() => Fake.Transmitting, 1000));
        Assert.Equal(["T 1"], Fake.KeyingCommands);
        Assert.True(_tx.TrySetMox(false, out _));
        Assert.True(await Eventually(() => !Fake.Transmitting, 1000));
    }

    [Fact]
    public async Task ARigThatCantReportPttIsStillKeyedAndUnkeyed()
    {
        Rigctld.NoPttRead = true;
        await KeyLinked();
        Assert.True(_tx.TrySetMox(true, out _));
        Assert.True(await Eventually(() => Fake.Transmitting, 1000));
        await Task.Delay(2000);                 // past the confirm time: not taken for "did not go to transmit"
        Assert.True(_radio.Snapshot().RigKeyed);
        Assert.True(_tx.TrySetMox(false, out _));
        Assert.True(await Eventually(() => !Fake.Transmitting, 1000));
        Assert.Null(LastDrop);
    }

    [Fact]
    public async Task ARigThatStopsAnsweringIsReportedAndFollowedAgain()
    {
        await Linked();
        Rigctld.Silent = true;
        Assert.True(await Eventually(() => _rig.Status().State == "notAnswering"), _rig.Status().State);
        Assert.Contains("does not answer", _rig.Status().Message);
        Rigctld.Silent = false;
        Assert.True(await Eventually(() => _rig.Status().State == "connected", 4000));
    }

    [Fact]
    public async Task ARigWithoutPacketModesHasTheAppsDigitalModesOnItsSidebands()
    {
        Rigctld.ModeList = ["LSB", "USB", "CW", "AM", "FM"];
        await Linked();
        _radio.SetMode(RxMode.DIGU);
        Assert.True(await Eventually(() => Fake.Mode == RigMode.Usb));
        await Task.Delay(1200);
        Assert.Equal(RxMode.DIGU, _radio.Snapshot().Mode);      // USB is what DIGU goes with here: no bounce
    }
}

[Collection(EngineStores.Collection)]
public sealed class RigLinkFlrigTests : RigLinkPolledTests
{
    private FakeFlrig Flrig => (FakeFlrig)Fake;
    protected override IFakePolledRig MakeFake() => new FakeFlrig();
    protected override RigLinkSettingsChange LinkTo(int port) =>
        new() { Kind = "flrig", Host = "127.0.0.1", FlrigPort = port };
    protected override string KeyOn(bool data) => "set_ptt 1";
    protected override string KeyOff => "set_ptt 0";
    protected override string OffState => "notAnswering";

    [Fact]
    public async Task TheRigsOwnModeNamesAreSent()
    {
        await Linked();
        _radio.SetMode(RxMode.DIGL);
        Assert.True(await Eventually(() => Fake.Mode == RigMode.DataLsb));
        Assert.Contains("set_mode LSB-D", Fake.Sets);
        _radio.SetMode(RxMode.CWL);
        Assert.True(await Eventually(() => Fake.Mode == RigMode.CwR));
        Assert.Contains("set_mode CW-R", Fake.Sets);
    }

    [Fact]
    public async Task AnElecraftsDataModesAreFollowed()
    {
        Flrig.Xcvr = "K3";
        Flrig.ModeNames = ["LSB", "USB", "CW", "FM", "AM", "DATA", "CW-R", "DATA-R"];
        await Linked();
        _radio.SetMode(RxMode.DIGU);
        Assert.True(await Eventually(() => Fake.Mode == RigMode.DataUsb));
        Assert.Contains("set_mode DATA", Fake.Sets);
        _radio.SetMode(RxMode.DIGL);
        Assert.True(await Eventually(() => Fake.Mode == RigMode.DataLsb));
        Assert.Contains("set_mode DATA-R", Fake.Sets);
    }

    [Fact]
    public async Task FlrigsMadeUpFrequencyWithNoRigIsNeverTaken()
    {
        await Linked();
        var seen = new List<long>();
        void Watch(StateDto s) { lock (seen) seen.Add(s.VfoHz); }
        _radio.StateChanged += Watch;
        try
        {
            Fake.PowerOff();
            Assert.True(await Eventually(() => _rig.Status().State == "notAnswering"));
            Assert.Contains("no rig connected", _rig.Status().Message);
            await Task.Delay(800);
            lock (seen) Assert.DoesNotContain(14_070_000L, seen);
        }
        finally { _radio.StateChanged -= Watch; }
    }
}

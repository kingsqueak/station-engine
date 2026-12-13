// SPDX-License-Identifier: GPL-2.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using System.Diagnostics;

using Microsoft.Extensions.Logging.Abstractions;
using SimpleHPSDR.Contracts;
using SimpleHPSDR.IqSources;

namespace SimpleHPSDR.Server.Tests;

/// <summary>The pieces of the rigctld and flrig links that need no rig: what they may send, mode names,
/// rigctld's command line and model list, the settings.</summary>
public sealed class RigLinkHamlibFlrigUnitTests
{
    [Fact]
    public void RigctldIsSentOnlyItsFewCommands()
    {
        foreach (string ok in new[] { "\\chk_vfo", "\\dump_caps", "\\get_powerstat", "M ?", "t", "f", "m", "F 14074000", "M PKTUSB -1", "M USB 0" })
            Assert.True(HamlibRigLink.IsAllowed(ok, key: false, keyAllowed: false), ok);
        foreach (string no in new[] { "T 1", "T 0", "T 2", "\\set_ptt 1", "F 0", "F -5", "F 14e6", "M USB 2400", "M usb -1", "L RFPOWER 1", "\\send_morse CQ", "w TX;", "W TX; 0", "\\set_powerstat 0", "M PKTUSB -1; T 1" })
            Assert.False(HamlibRigLink.IsAllowed(no, key: false, keyAllowed: true), no);
        // The keying path: unkey always, key only with the operator's leave, and only T 1 or T 3.
        Assert.True(HamlibRigLink.IsAllowed("T 0", key: true, keyAllowed: false));
        Assert.False(HamlibRigLink.IsAllowed("T 1", key: true, keyAllowed: false));
        Assert.True(HamlibRigLink.IsAllowed("T 1", key: true, keyAllowed: true));
        Assert.True(HamlibRigLink.IsAllowed("T 3", key: true, keyAllowed: true));
        Assert.False(HamlibRigLink.IsAllowed("T 2", key: true, keyAllowed: true));
        Assert.False(HamlibRigLink.IsAllowed("F 7074000", key: true, keyAllowed: true));
    }

    [Fact]
    public void FlrigIsCalledOnlyWithItsFewMethods()
    {
        Assert.True(FlrigRigLink.IsAllowed("rig.get_vfo", null, false, false));
        Assert.True(FlrigRigLink.IsAllowed("rig.set_vfo", 7_074_000d, false, false));
        Assert.True(FlrigRigLink.IsAllowed("rig.set_mode", "USB-D", false, false));
        Assert.False(FlrigRigLink.IsAllowed("rig.set_ptt", 1, false, true));      // not from the following path
        Assert.False(FlrigRigLink.IsAllowed("rig.set_ptt", 1, true, false));      // not without the operator's leave
        Assert.True(FlrigRigLink.IsAllowed("rig.set_ptt", 1, true, true));
        Assert.True(FlrigRigLink.IsAllowed("rig.set_ptt", 0, true, false));
        Assert.False(FlrigRigLink.IsAllowed("rig.set_ptt", 2, true, true));
        Assert.False(FlrigRigLink.IsAllowed("rig.tune", null, false, true));
        Assert.False(FlrigRigLink.IsAllowed("rig.cat_string", "TX;", false, true));
        Assert.False(FlrigRigLink.IsAllowed("rig.set_power", 100, false, true));
        Assert.False(FlrigRigLink.IsAllowed("rig.set_vfo", 0d, false, true));
        Assert.False(FlrigRigLink.IsAllowed("rig.set_vfo", 7_074_000.5, false, true));
        Assert.Contains("<double>7074000</double>", FlrigRigLink.Request("rig.set_vfo", 7_074_000d));
        Assert.Contains("<string>A&amp;B</string>", FlrigRigLink.Request("rig.set_mode", "A&B"));
    }

    [Fact]
    public void FlrigsAnswersAreRead()
    {
        var v = FlrigRigLink.ParseResponse("<?xml version=\"1.0\"?><methodResponse><params><param><value>14074000</value></param></params></methodResponse>", "m");
        Assert.Equal("14074000", FlrigRigLink.Text(v));
        v = FlrigRigLink.ParseResponse("<methodResponse><params><param><value><i4>1</i4></value></param></params></methodResponse>", "m");
        Assert.Equal("1", FlrigRigLink.Text(v));
        Assert.Throws<RigRefusedException>(() => FlrigRigLink.ParseResponse(
            "<methodResponse><fault><value><struct><member><name>faultString</name><value>nope</value></member></struct></value></fault></methodResponse>", "m"));
        Assert.Throws<IOException>(() => FlrigRigLink.ParseResponse("<html>", "m"));
    }

    [Theory]
    [InlineData("LSB", RigMode.Lsb)]
    [InlineData("USB", RigMode.Usb)]
    [InlineData("CW", RigMode.Cw)]
    [InlineData("CW-U", RigMode.Cw)]
    [InlineData("CW-USB", RigMode.Cw)]
    [InlineData("CWN", RigMode.Cw)]
    [InlineData("CW-R", RigMode.CwR)]
    [InlineData("CW-L", RigMode.CwR)]
    [InlineData("CW-LSB", RigMode.CwR)]
    [InlineData("CWR-N", RigMode.CwR)]
    [InlineData("CWL", RigMode.CwR)]
    [InlineData("LSB-N", RigMode.Lsb)]
    [InlineData("USB-W", RigMode.Usb)]
    [InlineData("PKT", RigMode.Unknown)]
    [InlineData("LCW", RigMode.CwR)]
    [InlineData("RTTY", RigMode.Fsk)]
    [InlineData("RTTY-L", RigMode.Fsk)]
    [InlineData("FSK", RigMode.Fsk)]
    [InlineData("RTTY-R", RigMode.FskR)]
    [InlineData("RTTY-U", RigMode.FskR)]
    [InlineData("FSK-R", RigMode.FskR)]
    [InlineData("LSB-D", RigMode.DataLsb)]
    [InlineData("USB-D", RigMode.DataUsb)]
    [InlineData("USB-D2", RigMode.DataUsb)]
    [InlineData("D-LSB", RigMode.DataLsb)]
    [InlineData("DATA-U", RigMode.DataUsb)]
    [InlineData("DATA-L", RigMode.DataLsb)]
    [InlineData("DATA-USB", RigMode.DataUsb)]
    [InlineData("DATA2-LSB", RigMode.DataLsb)]
    [InlineData("PKT-U", RigMode.DataUsb)]
    [InlineData("PKT(L)", RigMode.DataLsb)]
    [InlineData("DIGU", RigMode.DataUsb)]
    [InlineData("DIGL", RigMode.DataLsb)]
    [InlineData("DATA", RigMode.DataUsb)]
    [InlineData("DATA-R", RigMode.DataLsb)]
    [InlineData("USER-L", RigMode.DataLsb)]
    [InlineData("FM-D", RigMode.DataFm)]
    [InlineData("DATA-FM", RigMode.DataFm)]
    [InlineData("AM-D", RigMode.DataAm)]
    [InlineData("FM", RigMode.Fm)]
    [InlineData("FM-N", RigMode.Fm)]
    [InlineData("NFM", RigMode.Fm)]
    [InlineData("W-FM", RigMode.Fm)]
    [InlineData("AM", RigMode.Am)]
    [InlineData("AM-N", RigMode.Am)]
    [InlineData("AM(Sync)", RigMode.Am)]
    [InlineData("C4FM", RigMode.Unknown)]
    [InlineData("DV", RigMode.Unknown)]
    [InlineData("DSB", RigMode.Unknown)]
    public void FlrigsModeNamesAreUnderstood(string name, RigMode mode) => Assert.Equal(mode, FlrigModes.Classify(name));

    [Fact]
    public void TheShortestOfARigsNamesIsSent()
    {
        string[] ftdx10 = ["LSB", "USB", "CW-U", "FM", "AM", "RTTY-L", "CW-L", "DATA-L", "RTTY-U", "DATA-FM", "FM-N", "DATA-U", "AM-N", "PSK", "DATA-FMN"];
        Assert.Equal("CW-U", FlrigModes.NameFor(RigMode.Cw, ftdx10));
        Assert.Equal("CW-L", FlrigModes.NameFor(RigMode.CwR, ftdx10));
        Assert.Equal("DATA-U", FlrigModes.NameFor(RigMode.DataUsb, ftdx10));
        Assert.Equal("FM", FlrigModes.NameFor(RigMode.Fm, ftdx10));
        Assert.Equal("RTTY-L", FlrigModes.NameFor(RigMode.Fsk, ftdx10));
        Assert.True(FlrigModes.HasDataModes(ftdx10));
        string[] plain = ["LSB", "USB", "CW", "AM", "FM"];
        Assert.Equal("USB", FlrigModes.NameFor(RigMode.DataUsb, plain));     // no DATA: its plain sideband
        Assert.Equal("CW", FlrigModes.NameFor(RigMode.CwR, plain));
        Assert.Null(FlrigModes.NameFor(RigMode.Fsk, plain));
        Assert.False(FlrigModes.HasDataModes(plain));
    }

    [Fact]
    public void HamlibsModeTokensAreUnderstood()
    {
        Assert.Equal(RigMode.DataUsb, HamlibRigLink.ModeFromToken("PKTUSB"));
        Assert.Equal(RigMode.FskR, HamlibRigLink.ModeFromToken("RTTYR"));
        Assert.Equal(RigMode.Am, HamlibRigLink.ModeFromToken("AMS"));
        Assert.Equal(RigMode.Unknown, HamlibRigLink.ModeFromToken("FAX"));
        Assert.Equal("PKTLSB", HamlibRigLink.TokenFor(RigMode.DataLsb, null));
        var noPkt = new HashSet<string> { "LSB", "USB", "CW", "AM", "FM" };
        Assert.Equal("USB", HamlibRigLink.TokenFor(RigMode.DataUsb, noPkt));
        Assert.Equal("CW", HamlibRigLink.TokenFor(RigMode.CwR, noPkt));
        Assert.Null(HamlibRigLink.TokenFor(RigMode.Fsk, noPkt));
        Assert.False(HamlibRigLink.DataModes(noPkt));
        Assert.True(HamlibRigLink.DataModes(new HashSet<string> { "PKTLSB", "PKTUSB" }));
    }

    [Fact]
    public void RigctldsCommandLineHoldsDtrLowAndListensHereOnly()
    {
        var args = RigctldRunner.Arguments(2037, "/dev/cu.SLAB_USBtoUART", 115200, "", 50123);
        Assert.Equal(["-m", "2037", "-r", "/dev/cu.SLAB_USBtoUART", "-s", "115200", "-C", "dtr_state=OFF", "-T", "127.0.0.1", "-t", "50123"], args);
        args = RigctldRunner.Arguments(3073, "COM4", 19200, "civaddr=0x94", 50123);
        Assert.Contains("civaddr=0x94,dtr_state=OFF", args);        // ours last: nothing the operator gives can undo it
        Assert.DoesNotContain(args, a => a.Contains("rts_state"));          // Hamlib knows each rig's handshake
        args = RigctldRunner.Arguments(1, "", 115200, "", 50123);
        Assert.Equal(["-m", "1", "-T", "127.0.0.1", "-t", "50123"], args);
    }

    [Fact]
    public void RigctldsModelListIsRead()
    {
        const string list = """
             Rig #  Mfg                    Model                   Version         Status      Macro
                 1  Hamlib                 Dummy                   20240709.0      Stable      RIG_MODEL_DUMMY
              2037  Kenwood                TS-590SG                20250515.12     Stable      RIG_MODEL_TS590SG
              3094  Icom                   IC-7300MK2              20250517.14     Beta        RIG_MODEL_IC7300MK2
            """;
        var models = RigctldRunner.ParseList(list);
        Assert.Equal(3, models.Count);
        Assert.Equal(new HamlibModel(2037, "Kenwood", "TS-590SG", "Stable"), models[1]);
        Assert.Equal(new HamlibModel(3094, "Icom", "IC-7300MK2", "Beta"), models[2]);
    }

    [Fact]
    public void SettingsPutATypedPortInTheKindsField()
    {
        var s = RigLinkSettings.Sanitize(new RigLinkSettings { Kind = "rigctld", Host = "192.168.1.5:4533" });
        Assert.Equal(("192.168.1.5", 4533, TciRigLink.DefaultPort), (s.Host, s.RigctldPort, s.TciPort));
        s = RigLinkSettings.Sanitize(new RigLinkSettings { Kind = "flrig", Host = "http://shack-pi:12346/RPC2" });
        Assert.Equal(("shack-pi", 12346), (s.Host, s.FlrigPort));
        Assert.Equal("shack-pi:12346", s.Endpoint);
        s = RigLinkSettings.Sanitize(new RigLinkSettings { Kind = "HAMLIB", HamlibModel = 2037, HamlibConf = "civaddr=0x94; rm -rf /" });
        Assert.Equal("hamlib", s.Kind);
        Assert.Equal("", s.HamlibConf);
        Assert.False((s with { Enabled = true }).IsSetUp);           // no serial port
        Assert.True((s with { Enabled = true, Port = "/dev/cu.x" }).IsSetUp);
        Assert.True((s with { Enabled = true, HamlibModel = 1 }).IsSetUp);    // the dummy needs none
        Assert.False((s with { Enabled = true, HamlibModel = 0, Port = "/dev/cu.x" }).IsSetUp);
        Assert.True(RigLinkSettings.IsValidHamlibConf("civaddr=0x94,serial_handshake=None"));
        Assert.False(RigLinkSettings.IsValidHamlibConf("civaddr=0x94 -m 2"));
        Assert.False(RigLinkSettings.IsValidHamlibConf("a=b;c"));
        // Nothing about the port's lines or PTT: DTR and RTS can key a rig.
        Assert.False(RigLinkSettings.IsValidHamlibConf("dtr_state=ON"));
        Assert.False(RigLinkSettings.IsValidHamlibConf("civaddr=0x94,RTS_state=ON"));
        Assert.False(RigLinkSettings.IsValidHamlibConf("ptt_type=DTR"));
        s = RigLinkSettings.Sanitize(new RigLinkSettings { Kind = "rigctld", Host = "[::1]:4600" });
        Assert.Equal(("::1", 4600), (s.Host, s.RigctldPort));
        s = RigLinkSettings.Sanitize(new RigLinkSettings { Kind = "rigctld", Host = "fe80::1" });
        Assert.Equal(("fe80::1", 4532), (s.Host, s.RigctldPort));
    }
}

/// <summary>
/// The "hamlib" kind against the real rigctld with Hamlib's dummy rig (model 1): the engine starts
/// it, follows it, keys it (the dummy has no transmitter) and stops it with the link. Skipped where
/// Hamlib is not installed.
/// </summary>
[Collection(EngineStores.Collection)]
public sealed class RigLinkRealRigctldTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "shpsdr-rigctld-" + Guid.NewGuid().ToString("N"));
    private RadioService _radio = null!;
    private DspPipelineService _dsp = null!;
    private RigLinkService _rig = null!;
    private UsbReceiverSettingsStore _usbSettings = null!;
    private RigLinkSettingsStore _rigSettings = null!;
    private TxService _tx = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        RigctldRunner.PidFileForTest = Path.Combine(_dir, "rigctld.pid");
        _radio = new RadioService(
            NullLoggerFactory.Instance,
            new DspSettingsStore(NullLogger<DspSettingsStore>.Instance, Path.Combine(_dir, "dsp.db")),
            new PaSettingsStore(NullLogger<PaSettingsStore>.Instance, Path.Combine(_dir, "pa.db")));
        var hub = new StreamingHub(NullLogger<StreamingHub>.Instance);
        _dsp = new DspPipelineService(_radio, hub, [], NullLoggerFactory.Instance);
        _dsp.SetIqSourceFactoryForTest(_ => new ToneIqSource());
        _usbSettings = new UsbReceiverSettingsStore(NullLogger<UsbReceiverSettingsStore>.Instance, Path.Combine(_dir, "usb.db"));
        _rigSettings = new RigLinkSettingsStore(NullLogger<RigLinkSettingsStore>.Instance, Path.Combine(_dir, "rig.db"));
        _rig = new RigLinkService(
            NullLogger<RigLinkService>.Instance, NullLoggerFactory.Instance, _rigSettings, _radio, _dsp, _usbSettings);
        _tx = new TxService(_radio, _dsp, hub, new RigKeyTestBandPlan(), NullLogger<TxService>.Instance);
        await _dsp.StartAsync(CancellationToken.None);
        await _rig.StartAsync(CancellationToken.None);
        await Task.Delay(300);
    }

    public async Task DisposeAsync()
    {
        try { await _rig.StopAsync(CancellationToken.None); } catch { }
        try { await _dsp.StopAsync(CancellationToken.None); } catch { }
        RigctldRunner.PidFileForTest = null;
        _rig.Dispose();
        _usbSettings.Dispose();
        _rigSettings.Dispose();
        _radio.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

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

    private int? RigctldPid()
    {
        try { return int.Parse(File.ReadAllText(RigctldRunner.PidFileForTest!).Trim()); }
        catch { return null; }
    }

    private static bool Running(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch { return false; }
    }

    [Fact]
    public async Task TheEngineRunsRigctldOnlyWhileTheLinkRuns()
    {
        if (RigctldRunner.Find(null) is null) return;      // no Hamlib here

        var info = await RigctldRunner.InfoAsync(null, refresh: true, CancellationToken.None);
        Assert.True(info.Found);
        Assert.Contains(info.Models, m => m.Id == 2037 && m.Model == "TS-590SG");

        _rig.Update(new RigLinkSettingsChange { Enabled = true, Kind = "hamlib", HamlibModel = 1, KeyRig = true });
        await Task.Delay(500);
        Assert.Null(RigctldPid());                          // not before a USB receiver is connected
        Assert.Equal("waiting", _rig.Status().State);

        await _dsp.ConnectIqSourceAsync(ToneIqSource.FamilyName, ToneIqSource.DefaultSerial, 192_000, CancellationToken.None);
        Assert.True(await Eventually(() => _rig.Status().State == "connected", 10_000), _rig.Status().State + " " + _rig.Status().Message);
        int pid = RigctldPid() ?? 0;
        Assert.True(pid > 0 && Running(pid));
        Assert.Equal("Dummy", _rig.Status().Model);
        // The dummy starts on 145 MHz FM, above the tone receiver's range: the app takes its mode.
        Assert.True(await Eventually(() => _radio.Snapshot().Mode == RxMode.FM), $"{_radio.Snapshot().Mode}");

        _radio.SetVfo(14_300_000);
        _radio.SetMode(RxMode.USB);
        Assert.True(await Eventually(() => _rig.Status() is { FrequencyHz: 14_300_000, Mode: "Usb" }), $"{_rig.Status().FrequencyHz} {_rig.Status().Mode}");
        await Task.Delay(1200);
        Assert.Equal((14_300_000, RxMode.USB), (_radio.Snapshot().VfoHz, _radio.Snapshot().Mode));

        Assert.True(_tx.TrySetMox(true, out string? error), error);
        Assert.True(await Eventually(() => _rig.Status().Transmitting, 1500));
        await Task.Delay(500);
        Assert.True(_radio.Snapshot().RigKeyed);             // the dummy says it transmits: not let go of
        Assert.True(_tx.TrySetMox(false, out _));
        Assert.True(await Eventually(() => !_rig.Status().Transmitting, 1500));

        _rig.Update(new RigLinkSettingsChange { Enabled = false });
        Assert.True(await Eventually(() => !Running(pid), 5000), "rigctld outlived the link");
        Assert.Null(RigctldPid());
    }

    [Fact]
    public async Task ABadModelIsReported()
    {
        if (RigctldRunner.Find(null) is null) return;
        _rig.Update(new RigLinkSettingsChange { Enabled = true, Kind = "hamlib", HamlibModel = 2037, Port = "/dev/shpsdr-no-such-port" });
        await _dsp.ConnectIqSourceAsync(ToneIqSource.FamilyName, ToneIqSource.DefaultSerial, 192_000, CancellationToken.None);
        Assert.True(await Eventually(() => _rig.Status().State == "portError", 15_000), _rig.Status().State);
        Assert.Contains("shpsdr-no-such-port", _rig.Status().Message);
        _rig.Update(new RigLinkSettingsChange { Enabled = false });
        await Task.Delay(1500);
        Assert.Null(RigctldPid());
    }
}

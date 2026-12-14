// SPDX-License-Identifier: GPL-2.0-or-later

using Microsoft.Extensions.Logging.Abstractions;
using SimpleHPSDR.Contracts;
using SimpleHPSDR.IqSources;
using SimpleHPSDR.IqSources.Rtl;

namespace SimpleHPSDR.Server.Tests;

/// <summary>
/// An RTL-SDR as the engine's radio, reached over rtl_tcp: the real RtlTcpSource against the fake
/// server, through the same attach path as an RSP. Then discovery of dongles and of the rtl_tcp
/// servers remembered from before, and the store that remembers them.
/// </summary>
[Collection(EngineStores.Collection)]
public sealed class UsbRtlTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "shpsdr-rtl-" + Guid.NewGuid().ToString("N"));
    private RadioService _radio = null!;
    private DspPipelineService _dsp = null!;
    private FakeRtlTcpServer _server = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        _server = new FakeRtlTcpServer();
        _radio = new RadioService(
            NullLoggerFactory.Instance,
            new DspSettingsStore(NullLogger<DspSettingsStore>.Instance, Path.Combine(_dir, "dsp.db")),
            new PaSettingsStore(NullLogger<PaSettingsStore>.Instance, Path.Combine(_dir, "pa.db")));
        var hub = new StreamingHub(NullLogger<StreamingHub>.Instance);
        _dsp = new DspPipelineService(_radio, hub, [], NullLoggerFactory.Instance);
        await _dsp.StartAsync(CancellationToken.None);
        await Task.Delay(300);
    }

    public async Task DisposeAsync()
    {
        try { await _dsp.StopAsync(CancellationToken.None); } catch { }
        _radio.Dispose();
        _server.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static async Task<bool> Eventually(Func<bool> what, int ms = 4000)
    {
        var until = DateTime.UtcNow.AddMilliseconds(ms);
        while (DateTime.UtcNow < until)
        {
            if (what()) return true;
            await Task.Delay(20);
        }
        return what();
    }

    [Fact]
    public async Task AnRtlTcpReceiverIsTheRadioAndFollowsTheVfo()
    {
        long samples = 0;
        _dsp.RxIqAvailable += (rx, rate, iq) => Interlocked.Add(ref samples, iq.Length / 2);
        _radio.SetVfo(7_080_000);
        int rate = await _dsp.ConnectIqSourceAsync(RtlTcpSource.FamilyName, _server.Address, 192_000, CancellationToken.None);
        Assert.Equal(192_000, rate);

        var state = _radio.Snapshot();
        Assert.Equal(ConnectionStatus.Connected, state.Status);
        Assert.Equal("USB", state.ConnectedProtocol);
        Assert.Equal("usb:" + _server.Address, state.Endpoint);
        Assert.False(state.TransmitAvailable);
        Assert.True(await Eventually(() => Interlocked.Read(ref samples) > 96_000), "no samples reached the pipeline");
        Assert.Equal(RtlSourceBase.HardwareRateHz, _server.SampleRate);
        Assert.True(await Eventually(() => _server.Frequency == _radio.Snapshot().RadioLoHz));
        Assert.Equal(2, _server.DirectSampling);

        // Tuning to 10 m: the dongle follows, and leaves direct sampling for the tuner.
        _radio.SetVfo(28_074_000);
        Assert.True(await Eventually(() => _server.Frequency == _radio.Snapshot().RadioLoHz && _server.DirectSampling == 0),
            $"server at {_server.Frequency}, direct {_server.DirectSampling}");

        var status = _dsp.IqSourceStatus();
        Assert.True(status.Connected);
        Assert.Equal(RtlTcpSource.FamilyName, status.Family);
        Assert.Equal("Gain", status.GainName);
        Assert.Equal(29, status.GainStepsDb.Count);
        Assert.Equal(49.6, status.GainStepsDb[0]);
        Assert.Empty(status.Antennas);
        Assert.False(status.HasIfGain);
        Assert.False(status.HasZeroIf);
        Assert.Equal("R820T tuner", status.Note);

        // A gain step from the app reaches the dongle.
        await _dsp.UpdateIqSourceAsync(new UsbReceiverSettings { AutoGain = false, GainStep = 3 }, CancellationToken.None);
        Assert.True(await Eventually(() => _server.GainTenths == 439));
        Assert.Equal(43.9, _dsp.IqSourceStatus().GainDb);

        await _dsp.DisconnectIqSourceAsync(CancellationToken.None);
        Assert.Equal(ConnectionStatus.Disconnected, _radio.Snapshot().Status);
        // The server is free for the next client.
        int rateAgain = await _dsp.ConnectIqSourceAsync(RtlTcpSource.FamilyName, _server.Address, 768_000, CancellationToken.None);
        Assert.Equal(768_000, rateAgain);
        Assert.Equal(2, _server.Connections);
    }

    [Fact]
    public async Task AServerThatIsNotThereIsAConflictNotAHang()
    {
        string address = _server.Address;
        _server.Dispose();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _dsp.ConnectIqSourceAsync(RtlTcpSource.FamilyName, address, 192_000, CancellationToken.None));
        Assert.Contains("rtl_tcp", ex.Message);
        Assert.Equal(ConnectionStatus.Disconnected, _radio.Snapshot().Status);
        Assert.Null(_dsp.ActiveIqSource);
    }

    [Fact]
    public async Task DirectSamplingIsSaidOnTheReceiverPanel()
    {
        _radio.SetVfo(3_600_000);
        await _dsp.ConnectIqSourceAsync(RtlTcpSource.FamilyName, _server.Address, 192_000, CancellationToken.None);
        var status = _dsp.IqSourceStatus();
        Assert.Contains("direct sampling", status.Note);
        Assert.Equal(0, status.MaxGainStep);
        Assert.Equal(0, status.GainDb);
    }

    // ---- discovery --------------------------------------------------------------------------

    private UsbRadioDiscoveryExtension Discovery(
        Func<IReadOnlyList<IqRadioInfo>>? sdrPlay = null, Func<IReadOnlyList<IqRadioInfo>>? rtl = null,
        bool rtlInstalled = true, IReadOnlyList<string>? knownRtlTcp = null) =>
        new(_dsp, NullLogger<UsbRadioDiscoveryExtension>.Instance, enabled: true, testSource: false,
            sdrPlay ?? (() => []), () => sdrPlay is not null,
            rtl ?? (() => []), () => rtlInstalled,
            () => knownRtlTcp ?? []);

    private static Task<RadioDiscoveryExtensionResult> Run(UsbRadioDiscoveryExtension x) =>
        x.ExtendAsync(
            Task.FromResult<IReadOnlyList<SimpleHPSDR.Protocol1.Discovery.DiscoveredRadio>>([]),
            Task.FromResult<IReadOnlyList<SimpleHPSDR.Protocol2.Discovery.DiscoveredRadio>>([]),
            CancellationToken.None);

    [Fact]
    public async Task DonglesAreListedBesideTheRsps()
    {
        var x = Discovery(
            sdrPlay: () => [new IqRadioInfo("SDRplay", "RSPdx", "2001068442")],
            rtl: () => [new IqRadioInfo(RtlSdrSource.FamilyName, "RTL-SDR Blog V4", "00000001")]);
        var radios = (await Run(x)).AdditionalRadios;
        Assert.Equal(2, radios.Count);
        var dongle = radios.Single(r => r.Details!["family"] == RtlSdrSource.FamilyName);
        Assert.Equal("usb:00000001", dongle.IpAddress);
        Assert.Equal("RTL-SDR Blog V4", dongle.BoardId);
        Assert.Equal("USB", dongle.Details!["protocol"]);
        Assert.True(x.Status().RtlSdrInstalled);
    }

    [Fact]
    public async Task WithoutLibrtlsdrNoDongleIsLookedFor()
    {
        bool asked = false;
        var x = Discovery(rtl: () => { asked = true; return []; }, rtlInstalled: false);
        await Run(x);
        Assert.False(asked);
        Assert.False(x.Status().RtlSdrInstalled);
    }

    [Fact]
    public async Task ABrokenLibrtlsdrIsSaidAndTheRestStillListed()
    {
        var x = Discovery(
            sdrPlay: () => [new IqRadioInfo("SDRplay", "RSPdx", "2001068442")],
            rtl: () => throw new InvalidOperationException("librtlsdr could not be loaded: test"));
        var radios = (await Run(x)).AdditionalRadios;
        Assert.Single(radios);
        Assert.Equal("librtlsdr could not be loaded: test", x.Status().RtlError);
        Assert.Null(x.Status().Error);
    }

    [Fact]
    public async Task RtlTcpServersUsedBeforeAreListedAndTheConnectedOneOnce()
    {
        var x = Discovery(knownRtlTcp: [_server.Address, "pi.local:1234"]);
        var radios = (await Run(x)).AdditionalRadios;
        Assert.Equal(2, radios.Count);
        Assert.All(radios, r => Assert.Equal(RtlTcpSource.FamilyName, r.Details!["family"]));
        Assert.Contains(radios, r => r.IpAddress == "usb:pi.local:1234");

        await _dsp.ConnectIqSourceAsync(RtlTcpSource.FamilyName, _server.Address, 192_000, CancellationToken.None);
        radios = (await Run(x)).AdditionalRadios;
        Assert.Equal(2, radios.Count);
        var here = radios.Single(r => r.IpAddress == "usb:" + _server.Address);
        Assert.True(here.Busy);
        Assert.Equal("true", here.Details!["connectedHere"]);
    }

    [Fact]
    public void TheStoreRemembersAServersAddressAsGivenAndForgetsIt()
    {
        using var store = new UsbReceiverSettingsStore(NullLogger<UsbReceiverSettingsStore>.Instance, Path.Combine(_dir, "usb.db"));
        store.Merge("Pi.local:1234", new UsbReceiverSettings { GainStep = 4 }, RtlTcpSource.FamilyName);
        store.Merge("10.0.0.5:1234", new UsbReceiverSettings(), RtlTcpSource.FamilyName);
        store.Merge("2001068442", new UsbReceiverSettings { Antenna = "Antenna C" }, "SDRplay");
        store.Merge("0000000001", new UsbReceiverSettings { GainStep = 1 });
        Assert.Equal(["10.0.0.5:1234", "Pi.local:1234"], store.Known(RtlTcpSource.FamilyName));
        Assert.Equal(4, store.Get("pi.local:1234").GainStep);
        Assert.True(store.Forget("PI.LOCAL:1234"));
        Assert.Equal(["10.0.0.5:1234"], store.Known(RtlTcpSource.FamilyName));
        Assert.Null(store.Get("pi.local:1234").GainStep);
        Assert.False(store.Forget("nothing"));
    }
}

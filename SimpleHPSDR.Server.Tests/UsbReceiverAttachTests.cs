// SPDX-License-Identifier: GPL-2.0-or-later

using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using SimpleHPSDR.Contracts;
using SimpleHPSDR.IqSources;
using SimpleHPSDR.Protocol1;

namespace SimpleHPSDR.Server.Tests;

/// <summary>
/// The third attach path, driven with the tone source in place of a receiver: connect, samples
/// reaching the pipeline, tuning, a change of rate, every way of disconnecting, and a P2 radio after it.
/// </summary>
[Collection(EngineStores.Collection)]
public sealed class UsbReceiverAttachTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "shpsdr-usb-" + Guid.NewGuid().ToString("N"));
    private RadioService _radio = null!;
    private DspPipelineService _dsp = null!;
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
        await _dsp.StartAsync(CancellationToken.None);
        // ExecuteAsync yields first: wait until it has subscribed to the radio's state.
        await Task.Delay(300);
    }

    public async Task DisposeAsync()
    {
        try { await _dsp.StopAsync(CancellationToken.None); } catch { }
        _radio.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private ToneIqSource Tone { get { lock (_made) return _made[^1]; } }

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

    private Task<int> Connect(int rate = 768_000, string serial = ToneIqSource.DefaultSerial) =>
        _dsp.ConnectIqSourceAsync(ToneIqSource.FamilyName, serial, rate, CancellationToken.None);

    [Fact]
    public async Task ConnectingMakesItTheRadioAndSamplesFlow()
    {
        long samples = 0;
        int seenRate = 0;
        _dsp.RxIqAvailable += (rx, rate, iq) =>
        {
            Interlocked.Add(ref samples, iq.Length / 2);
            seenRate = rate;
        };
        Assert.Equal(768_000, await Connect());

        var state = _radio.Snapshot();
        Assert.Equal(ConnectionStatus.Connected, state.Status);
        Assert.Equal("USB", state.ConnectedProtocol);
        Assert.Equal("usb:" + ToneIqSource.DefaultSerial, state.Endpoint);
        Assert.Equal(768_000, state.SampleRate);
        Assert.False(state.TransmitAvailable);
        Assert.Equal(2, state.MaxReceivers);
        Assert.True(Tone.IsRunning);
        Assert.Equal(768_000, Tone.SampleRateHz);
        // Past the buffer's 150 ms, the pipeline is fed at about the radio's rate.
        Assert.True(await Eventually(() => Interlocked.Read(ref samples) > 768_000 / 2), "no samples reached the pipeline");
        Assert.Equal(768_000, seenRate);
        Assert.Equal(0, _dsp.IqSourceDroppedSamples);
    }

    [Fact]
    public async Task ItsSamplesReachThePipelineInTheHpsdrRadiosOrder()
    {
        // The tone source gives I and Q the usual way, so its 7.1 MHz carrier turns one way round
        // when it is above the centre. The HPSDR radios' frames turn the other way for a signal above
        // the centre, and the channels expect that: the pipeline must see it as from an HPSDR radio,
        // or the display and audio come out mirrored about the centre.
        _radio.SetVfo(7_080_000);
        double turn = 0;
        long blocks = 0;
        _dsp.RxIqAvailable += (rx, rate, iq) =>
        {
            var x = iq.Span;
            double sum = 0;
            for (int k = 0; k + 3 < x.Length; k += 2) sum += x[k] * x[k + 3] - x[k + 1] * x[k + 2];
            lock (_made) turn += sum;
            Interlocked.Increment(ref blocks);
        };
        await Connect(192_000);
        double offset = 7_100_000 - _radio.Snapshot().RadioLoHz;
        Assert.True(Math.Abs(offset) is > 1_000 and < 90_000, $"the carrier is {offset} Hz from the centre");
        Assert.True(await Eventually(() => Interlocked.Read(ref blocks) > 50), "no samples reached the pipeline");
        double seen;
        lock (_made) seen = turn;
        Assert.True(Math.Sign(seen) == -Math.Sign(offset), $"carrier {offset} Hz from the centre turns {seen}");
    }

    [Fact]
    public async Task SavedSettingsAreOnTheReceiverWhenItStarts()
    {
        var settings = new UsbReceiverSettings { AutoGain = true, GainStep = 2, Ppm = 1.5, Antenna = "B" };
        await _dsp.ConnectIqSourceAsync(ToneIqSource.FamilyName, ToneIqSource.DefaultSerial, 192_000,
            CancellationToken.None, antenna: settings.Antenna, settings: settings);
        Assert.True(Tone.AutoGain);
        Assert.Equal(2, Tone.GainStep);
        Assert.Equal(1.5, Tone.Ppm);
        Assert.Equal("Antenna B", Tone.Antenna);
    }

    [Fact]
    public async Task AChangeReachesTheRunningReceiverAndItsStatusSaysSo()
    {
        await Connect(192_000);
        var status = await _dsp.UpdateIqSourceAsync(
            new UsbReceiverSettings { GainStep = 3, AutoGain = true, Antenna = "Antenna B" }, CancellationToken.None);
        Assert.True(status.Connected);
        Assert.Equal(ToneIqSource.FamilyName, status.Family);
        Assert.Equal(ToneIqSource.DefaultSerial, status.Serial);
        Assert.Equal(3, status.GainStep);
        Assert.True(status.AutoGain);
        Assert.Equal("Antenna B", status.Antenna);
        Assert.Equal(ToneIqSource.AntennaNames, status.Antennas);
        Assert.False(status.HasIfGain);
        Assert.False(status.HasZeroIf);
        Assert.True(Tone.IsRunning);
        // Unchanged values are left alone.
        status = await _dsp.UpdateIqSourceAsync(new UsbReceiverSettings { Ppm = -2 }, CancellationToken.None);
        Assert.Equal(3, status.GainStep);
        Assert.Equal(-2, status.Ppm);
    }

    [Fact]
    public async Task WithNoUsbReceiverThereIsNothingToChange()
    {
        Assert.False(_dsp.IqSourceStatus().Connected);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _dsp.UpdateIqSourceAsync(new UsbReceiverSettings { GainStep = 1 }, CancellationToken.None));
    }

    [Fact]
    public void TheSMeterTakesTheReceiversGainOff()
    {
        // The tone source says 40 dB of gain: a reading 40 dB up at the converter is the same signal at the antenna.
        Assert.Equal(DspPipelineService.IqSourceMeterReferenceDb - 40,
            DspPipelineService.IqSourceMeterOffsetDb(new ToneIqSource()));
    }

    [Fact]
    public void TheRspDriverChosenIsKept()
    {
        string path = Path.Combine(_dir, "usb-driver.db");
        using (var store = new UsbReceiverSettingsStore(NullLogger<UsbReceiverSettingsStore>.Instance, path))
        {
            Assert.Null(store.RspDriver);
            store.RspDriver = "simplersp";
            store.RspDriver = "sdrplay";
            store.Merge("2001068442", new UsbReceiverSettings { GainStep = 4 });
        }
        using var again = new UsbReceiverSettingsStore(NullLogger<UsbReceiverSettingsStore>.Instance, path);
        Assert.Equal("sdrplay", again.RspDriver);
        Assert.Equal(4, again.Get("2001068442").GainStep);
    }

    [Fact]
    public void ReceiverSettingsAreSavedBySerialAndMerged()
    {
        using var store = new UsbReceiverSettingsStore(
            NullLogger<UsbReceiverSettingsStore>.Instance, Path.Combine(_dir, "usb.db"));
        Assert.Equal(new UsbReceiverSettings(), store.Get("2001068442"));
        store.Merge("2001068442", new UsbReceiverSettings { Antenna = "Antenna C", GainStep = 4 });
        store.Merge("2001068442", new UsbReceiverSettings { GainStep = 5, BiasT = false });
        var saved = store.Get(" 2001068442 ");
        Assert.Equal("Antenna C", saved.Antenna);
        Assert.Equal(5, saved.GainStep);
        Assert.False(saved.BiasT);
        Assert.Null(saved.Ppm);
        Assert.Equal(new UsbReceiverSettings(), store.Get("0000000001"));
    }

    [Fact]
    public async Task TheReceiverStartsOnTheRadiosCentreAndFollowsIt()
    {
        _radio.SetVfo(7_100_000);
        await Connect(192_000);
        long centre = _radio.Snapshot().RadioLoHz;
        Assert.Equal(centre, (long)Tone.CenterHz);

        _radio.SetVfo(14_250_000);
        long moved = _radio.Snapshot().RadioLoHz;
        Assert.NotEqual(centre, moved);
        Assert.True(await Eventually(() => (long)Tone.CenterHz == moved), $"receiver at {Tone.CenterHz}, radio at {moved}");
    }

    [Fact]
    public async Task TheDialGoesAsHighAsTheReceiver()
    {
        Assert.False(_radio.IsExternalFrequencyAvailable(146_520_000));      // no receiver: 60 MHz
        Assert.Equal(60_000_000, _radio.SetVfo(146_520_000).VfoHz);
        _radio.SetVfo(7_100_000);
        await Connect(192_000);
        Assert.True(_radio.IsExternalFrequencyAvailable(1_296_100_000));
        foreach (long hz in new[] { 146_520_000L, 446_000_000, 1_296_100_000, 2_000_000_000 })
        {
            Assert.Equal(hz, _radio.SetVfo(hz).VfoHz);
            long centre = _radio.Snapshot().RadioLoHz;
            Assert.True(await Eventually(() => (long)Tone.CenterHz == Math.Min(centre, 2_000_000_000)), $"receiver at {Tone.CenterHz}");
        }
        Assert.False(_radio.IsExternalFrequencyAvailable(2_000_000_001));
        Assert.Equal(2_000_000_000, _radio.SetVfo(2_400_000_000).VfoHz);
        Assert.Equal(2_000_000_000, UsbReceiverControl.Status(Tone, 0).MaxFrequencyHz);
    }

    [Fact]
    public async Task DisconnectingAboveSixtyMHzBringsTheDialBackToWhereItWasOnHf()
    {
        // The next radio may be a transmitter that stops at 60 MHz.
        _radio.SetVfo(7_100_000);
        await Connect(192_000);
        _radio.SetVfo(14_250_000);
        _radio.SetVfo(146_520_000);
        _radio.SetVfo(446_000_000);
        _radio.SetVfoB(146_600_000);
        await _dsp.DisconnectIqSourceAsync(CancellationToken.None);

        var state = _radio.Snapshot();
        Assert.Equal(14_250_000, state.VfoHz);
        Assert.InRange(state.RadioLoHz, 14_240_000, 14_260_000);
        Assert.Equal(14_250_000, state.Rx2().VfoHz);
        Assert.False(_radio.IsExternalFrequencyAvailable(146_520_000));
        Assert.Equal(60_000_000, _radio.ToHardwareFrequencyHz(146_520_000));
    }

    [Fact]
    public async Task DisconnectingOnHfLeavesTheDialAlone()
    {
        await Connect(192_000);
        _radio.SetVfo(146_520_000);
        _radio.SetVfo(3_573_000);
        await _dsp.DisconnectIqSourceAsync(CancellationToken.None);
        Assert.Equal(3_573_000, _radio.Snapshot().VfoHz);
    }

    [Fact]
    public void ATransverterBandIsItsOwnAndALittleAroundIt()
    {
        var settings = new TransverterSettingsDto(true, 28_000_000, 144_000_000,
        [
            new(0, true, "2m", 116_000_000, 0, 144_000_000, 148_000_000),
            new(1, false, "70cm", 404_000_000, 0, 432_000_000, 436_000_000),
        ], 0);
        Assert.Equal(0, RadioService.TransverterBandNear(145_000_000, settings)?.Id);
        Assert.Equal(0, RadioService.TransverterBandNear(143_500_000, settings)?.Id);       // the centre, with CTUN
        Assert.Null(RadioService.TransverterBandNear(162_400_000, settings));               // the receiver's own
        Assert.Null(RadioService.TransverterBandNear(433_000_000, settings));               // switched off
    }

    [Theory]
    [InlineData(HpsdrSampleRate.Rate192k, 192_000)]
    [InlineData(HpsdrSampleRate.Rate384k, 384_000)]
    [InlineData(HpsdrSampleRate.Rate48k, 192_000)]          // below its ladder: the lowest it has
    public async Task ARateChangeRestartsTheReceiverAtTheNewRate(HpsdrSampleRate asked, int expected)
    {
        await Connect(768_000);
        var state = _radio.SetSampleRate(asked);
        Assert.Equal(expected, state.SampleRate);
        Assert.True(await Eventually(() => Tone.IsRunning && Tone.SampleRateHz == expected && _dsp.IqSourcePacing is not null),
            $"receiver at {Tone.SampleRateHz}");
        long before = Tone.GeneratedSamples;
        Assert.True(await Eventually(() => Tone.GeneratedSamples > before + expected / 4));
        Assert.True(_radio.IsIqSourceActive);
    }

    [Fact]
    public async Task ItsOwnDisconnectStopsItAndFreesTheRadio()
    {
        await Connect();
        var tone = Tone;
        await _dsp.DisconnectIqSourceAsync(CancellationToken.None);

        Assert.False(tone.IsRunning);
        Assert.Null(_dsp.ActiveIqSource);
        Assert.False(_radio.IsConnected);
        Assert.False(_radio.IsIqSourceActive);
        var state = _radio.Snapshot();
        Assert.Equal(ConnectionStatus.Disconnected, state.Status);
        Assert.Null(state.ConnectedProtocol);
        Assert.True(state.TransmitAvailable);
    }

    [Fact]
    public async Task TheGeneralDisconnectStopsItToo()
    {
        // POST /api/disconnect, the session facade and a yield to another SimpleHPSDR all end here.
        await Connect();
        var tone = Tone;
        var state = await _radio.DisconnectAsync();

        Assert.Equal(ConnectionStatus.Disconnected, state.Status);
        Assert.False(tone.IsRunning);
        Assert.False(_radio.IsIqSourceActive);
        Assert.Null(_dsp.ActiveIqSource);
    }

    [Fact]
    public async Task DisconnectByEndpointGoesByTheSerial()
    {
        await Connect();
        Assert.Null(await _radio.DisconnectIfEndpointAsync("usb:SOMEOTHER"));
        Assert.True(_radio.IsIqSourceActive);
        Assert.NotNull(await _radio.DisconnectIfEndpointAsync("usb:" + ToneIqSource.DefaultSerial));
        Assert.False(_radio.IsIqSourceActive);
    }

    [Fact]
    public async Task ASecondRadioIsRefusedWhileItIsConnected()
    {
        await Connect();
        // The same receiver again: nothing to do.
        Assert.Equal(768_000, await Connect());
        var other = await Assert.ThrowsAsync<InvalidOperationException>(() => Connect(serial: "TONE0002"));
        Assert.Contains("USB", other.Message);
        var p2 = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _dsp.ConnectP2Async(new IPEndPoint(IPAddress.Loopback, 1024), 192, 2, CancellationToken.None));
        Assert.Contains("USB", p2.Message);
        var p1 = await Assert.ThrowsAsync<InvalidOperationException>(() => _radio.ConnectAsync("127.0.0.1:1024", 192_000));
        Assert.Contains("Already connected", p1.Message);
        Assert.True(_radio.IsIqSourceActive);
        Assert.True(Tone.IsRunning);
    }

    [Fact]
    public async Task AReceiverThatFailsIsDisconnected()
    {
        _dsp.SetIqSourceFactoryForTest(_ =>
        {
            var tone = new ToneIqSource { FailAfterSamples = 192_000 / 2 };
            lock (_made) _made.Add(tone);
            return tone;
        });
        await Connect(192_000);
        Assert.True(await Eventually(() => !_radio.IsIqSourceActive), "still connected after the receiver failed");
        Assert.Equal(ConnectionStatus.Disconnected, _radio.Snapshot().Status);
        Assert.Null(_dsp.ActiveIqSource);
    }

    [Fact]
    public async Task AReceiverThatWillNotStartLeavesNothingBehind()
    {
        _dsp.SetIqSourceFactoryForTest(_ => new RefusingSource());
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => Connect());
        Assert.Contains("not found", e.Message);
        Assert.False(_radio.IsConnected);
        Assert.Null(_dsp.ActiveIqSource);
    }

    [Fact]
    public async Task AProtocol2RadioTakesOverAfterIt()
    {
        await Connect();
        await _dsp.DisconnectIqSourceAsync(CancellationToken.None);
        _radio.MarkProtocol2Connected("192.168.1.20:1024", 192_000);

        var state = _radio.Snapshot();
        Assert.Equal("P2", state.ConnectedProtocol);
        Assert.True(state.TransmitAvailable);
        Assert.False(_radio.TransmitUnavailable);
        // Its rates are its own again: nothing of the USB arm is left on.
        Assert.Equal(48_000, _radio.SetSampleRate(HpsdrSampleRate.Rate48k).SampleRate);
        _radio.MarkProtocol2Disconnected();
    }

    [Fact]
    public void TheWidestRateIsAllowedThoughNoBoardIsKnown()
    {
        // State only (no pipeline behind this radio): a P1 radio or an unknown board stops at 384k.
        using var radio = new RadioService(
            NullLoggerFactory.Instance,
            new DspSettingsStore(NullLogger<DspSettingsStore>.Instance, Path.Combine(_dir, "dsp2.db")),
            new PaSettingsStore(NullLogger<PaSettingsStore>.Instance, Path.Combine(_dir, "pa2.db")));
        radio.MarkIqSourceConnected("usb:1", 192_000);
        Assert.Equal(1_536_000, radio.SetSampleRate(HpsdrSampleRate.Rate1536k).SampleRate);
        Assert.Equal(768_000, radio.SetSampleRate(HpsdrSampleRate.Rate768k).SampleRate);
        Assert.Equal(192_000, radio.SetSampleRate(HpsdrSampleRate.Rate96k).SampleRate);
    }

    [Fact]
    public async Task WithNoUsbReceiverTheRateRulesAreAsBefore()
    {
        // Disconnected: the P1 rule (384k at most), and 48k is allowed.
        Assert.Equal(384_000, _radio.SetSampleRate(HpsdrSampleRate.Rate1536k).SampleRate);
        Assert.Equal(48_000, _radio.SetSampleRate(HpsdrSampleRate.Rate48k).SampleRate);
        await Task.CompletedTask;
    }

    private sealed class RefusingSource : IIqSource
    {
        public string Family => "Test";
        public string Description => "refuser";
        public IReadOnlyList<IqRadioInfo> Radios() => [];
        public IqRadioInfo? Radio => null;
        public string? Serial { get; set; }
        public bool OnlyThisRadio { get; set; }
        public IReadOnlyList<int> SampleRates => [192_000];
        public int SampleRateHz => 0;
        public double CenterHz => 0;
        public bool IsRunning => false;
        public event IqBlockHandler? Samples { add { } remove { } }
        public event Action<string>? Failed { add { } remove { } }
        public void Start(int sampleRateHz, double centerHz) =>
            throw new InvalidOperationException($"Receiver {Serial} not found. Check that it is plugged in and that no other program is using it.");
        public void Stop() { }
        public void Tune(double centerHz) { }
        public IReadOnlyList<string> Antennas => [];
        public string Antenna { get; set; } = "";
        public bool HasBiasT => false;
        public bool BiasT { get; set; }
        public bool HasFmNotch => false;
        public bool FmNotch { get; set; }
        public double Ppm { get; set; }
        public bool AutoGain { get; set; }
        public int GainStep { get; set; }
        public int MaxGainStep => 0;
        public int MostGainSteps => 0;
        public int ActiveGainStep => 0;
        public double GainDb => 0;
        public bool Overloaded => false;
        public void Dispose() { }
    }
}

/// <summary>USB receivers in GET /api/radios: listed beside the others, and never in their way.</summary>
[Collection(EngineStores.Collection)]
public sealed class UsbRadioDiscoveryTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "shpsdr-usbd-" + Guid.NewGuid().ToString("N"));
    private readonly RadioService _radio;
    private readonly DspPipelineService _dsp;

    public UsbRadioDiscoveryTests()
    {
        Directory.CreateDirectory(_dir);
        _radio = new RadioService(
            NullLoggerFactory.Instance,
            new DspSettingsStore(NullLogger<DspSettingsStore>.Instance, Path.Combine(_dir, "dsp.db")),
            new PaSettingsStore(NullLogger<PaSettingsStore>.Instance, Path.Combine(_dir, "pa.db")));
        _dsp = new DspPipelineService(_radio, new StreamingHub(NullLogger<StreamingHub>.Instance), [], NullLoggerFactory.Instance);
    }

    public void Dispose()
    {
        _radio.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private UsbRadioDiscoveryExtension New(
        Func<IReadOnlyList<IqRadioInfo>> list, bool enabled = true, bool installed = true, bool testSource = false) =>
        new(_dsp, NullLogger<UsbRadioDiscoveryExtension>.Instance, enabled, testSource, list, () => installed);

    private static Task<RadioDiscoveryExtensionResult> Run(UsbRadioDiscoveryExtension x) =>
        x.ExtendAsync(
            Task.FromResult<IReadOnlyList<SimpleHPSDR.Protocol1.Discovery.DiscoveredRadio>>([]),
            Task.FromResult<IReadOnlyList<SimpleHPSDR.Protocol2.Discovery.DiscoveredRadio>>([]),
            CancellationToken.None);

    [Fact]
    public async Task AFreeReceiverIsListedAsAUsbRadio()
    {
        var x = New(() => [new IqRadioInfo("SDRplay", "RSPdx", "2001068442")]);
        var result = await Run(x);
        var radio = Assert.Single(result.AdditionalRadios);
        Assert.Equal("usb:2001068442", radio.IpAddress);
        Assert.Equal("RSPdx", radio.BoardId);
        Assert.False(radio.Busy);
        Assert.Equal("USB", radio.Details!["protocol"]);
        Assert.Equal("SDRplay", radio.Details["family"]);
        Assert.Equal("2001068442", radio.Details["serial"]);
        Assert.Empty(result.Protocol2Details);
        Assert.Null(x.Status().Error);
    }

    [Fact]
    public async Task AntennaInputsAreListedForThePicker()
    {
        var x = New(() =>
        [
            new IqRadioInfo("SDRplay", "RSPdx", "2001068442") { Antennas = ["Antenna A", "Antenna B", "Antenna C"] },
            new IqRadioInfo("SDRplay", "RSP1", "0000000001"),
        ]);
        var radios = (await Run(x)).AdditionalRadios;
        Assert.Equal("Antenna A|Antenna B|Antenna C", radios.Single(r => r.IpAddress == "usb:2001068442").Details!["antennas"]);
        Assert.False(radios.Single(r => r.IpAddress == "usb:0000000001").Details!.ContainsKey("antennas"));
    }

    [Fact]
    public async Task SwitchedOffItAsksNothing()
    {
        bool asked = false;
        var x = New(() => { asked = true; return []; }, enabled: false);
        Assert.Empty((await Run(x)).AdditionalRadios);
        Assert.False(asked);
        Assert.False(x.Status().Enabled);
    }

    [Fact]
    public async Task WithoutTheVendorsLibraryItAsksNothing()
    {
        bool asked = false;
        var x = New(() => { asked = true; return []; }, installed: false);
        Assert.Empty((await Run(x)).AdditionalRadios);
        Assert.False(asked);
        Assert.False(x.Status().SdrPlayInstalled);
    }

    [Fact]
    public async Task AServiceThatHangsCostsOnlyTheTimeLimitAndIsNotAskedTwice()
    {
        int asks = 0;
        using var release = new ManualResetEventSlim();
        var x = New(() =>
        {
            Interlocked.Increment(ref asks);
            release.Wait();
            return [new IqRadioInfo("SDRplay", "RSPdx", "1")];
        });
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Assert.Empty((await Run(x)).AdditionalRadios);
        Assert.InRange(sw.ElapsedMilliseconds, 1000, 2500);
        Assert.NotNull(x.Status().Error);
        Assert.Empty((await Run(x)).AdditionalRadios);
        Assert.Equal(1, asks);
        // Once it answers, the next look is a fresh one.
        release.Set();
        await Task.Delay(100);
        Assert.Single((await Run(x)).AdditionalRadios);
    }

    [Fact]
    public async Task AServiceThatIsNotAnsweringIsReportedNotThrown()
    {
        var x = New(() => throw new InvalidOperationException("The SDRplay API service is not answering (Fail)."));
        Assert.Empty((await Run(x)).AdditionalRadios);
        Assert.Contains("not answering", x.Status().Error);
    }

    [Fact]
    public async Task TheTestSourceIsListedOnlyWhenAskedFor()
    {
        Assert.Empty((await Run(New(() => [], installed: false))).AdditionalRadios);
        // The tone source, and a pretend rtl_tcp server on loopback for the RTL path.
        var radios = (await Run(New(() => [], installed: false, testSource: true))).AdditionalRadios;
        Assert.Equal(2, radios.Count);
        var radio = radios.Single(r => r.Details!["family"] == "Test");
        Assert.Equal("usb:" + ToneIqSource.DefaultSerial, radio.IpAddress);
        var rtl = radios.Single(r => r.Details!["family"] == SimpleHPSDR.IqSources.Rtl.RtlTcpSource.FamilyName);
        Assert.StartsWith("usb:127.0.0.1:", rtl.IpAddress);
    }
}

/// <summary>Test classes that open the engine's LiteDB stores run one after another:
/// LiteDB's shared mapper is not safe to use for the first time from two threads at once.</summary>
[CollectionDefinition(Collection)]
public sealed class EngineStores
{
    public const string Collection = "engine stores";
}

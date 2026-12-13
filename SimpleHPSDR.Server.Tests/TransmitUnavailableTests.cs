// SPDX-License-Identifier: GPL-2.0-or-later

using Microsoft.Extensions.Logging.Abstractions;
using SimpleHPSDR.Contracts;

namespace SimpleHPSDR.Server.Tests;

/// <summary>
/// A USB receiver has no transmitter: every keying path refuses on one, and nothing
/// changes for a Protocol 1 or Protocol 2 radio. The process policy (the private
/// receive-only engine) keeps its own refusal and wording.
/// </summary>
[Collection(EngineStores.Collection)]
public sealed class TransmitUnavailableTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "shpsdr-txu-" + Guid.NewGuid().ToString("N"));

    public TransmitUnavailableTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private RadioService NewRadio(bool receiveOnlyPolicy = false)
    {
        var logs = NullLoggerFactory.Instance;
        return new RadioService(
            logs,
            new DspSettingsStore(NullLogger<DspSettingsStore>.Instance, Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".db")),
            new PaSettingsStore(NullLogger<PaSettingsStore>.Instance, Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".db")),
            receiveOnlyPolicy: new StationReceiveOnlyPolicy(receiveOnlyPolicy));
    }

    private static TxService NewTx(RadioService radio)
    {
        var hub = new StreamingHub(NullLogger<StreamingHub>.Instance);
        var pipeline = new DspPipelineService(radio, hub, [], NullLoggerFactory.Instance);
        return new TxService(radio, pipeline, hub, new OpenBandPlan(), NullLogger<TxService>.Instance);
    }

    private sealed class OpenBandPlan : IBandPlanService
    {
        public BandRegion CurrentRegion => null!;
        public IReadOnlyList<BandSegment> CurrentPlan => [];
        public BandSegment? GetSegment(long freqHz) => null;
        public bool InBand(long freqHz, RxMode mode) => true;
        public bool TxGuardIgnore => true;
        public event Action? PlanChanged { add { } remove { } }
    }

    [Fact]
    public void NothingIsUnavailableWithNoRadio()
    {
        using var radio = NewRadio();
        Assert.False(radio.IsIqSourceActive);
        Assert.False(radio.TransmitUnavailable);
        Assert.Null(radio.Snapshot().ConnectedProtocol);
    }

    [Fact]
    public void AUsbReceiverIsConnectedAndCannotTransmit()
    {
        using var radio = NewRadio();
        radio.MarkIqSourceConnected("usb:2001068442", 768_000, "RSPdx 2001068442");

        Assert.True(radio.IsConnected);
        Assert.True(radio.IsIqSourceActive);
        Assert.False(radio.IsProtocol1Active);
        Assert.False(radio.IsProtocol2Active);
        Assert.True(radio.TransmitUnavailable);
        Assert.Equal(RadioService.NoTransmitterDenied, radio.TransmitUnavailableReason);
        var state = radio.Snapshot();
        Assert.Equal(ConnectionStatus.Connected, state.Status);
        Assert.Equal("USB", state.ConnectedProtocol);
        Assert.Equal("usb:2001068442", state.Endpoint);
        Assert.Equal(768_000, state.SampleRate);
    }

    [Fact]
    public void MoxIsRefusedOnAUsbReceiver()
    {
        using var radio = NewRadio();
        radio.MarkIqSourceConnected("usb:1", 192_000);

        var ex = Assert.Throws<InvalidOperationException>(() => radio.SetMoxAtForTest(true, 1000));
        Assert.Equal(RadioService.NoTransmitterDenied, ex.Message);
        Assert.False(radio.IsMox);
        // Un-keying is never refused.
        radio.SetMoxAtForTest(false, 1001);
    }

    [Fact]
    public void TunIsRefusedOnAUsbReceiver()
    {
        using var radio = NewRadio();
        radio.MarkIqSourceConnected("usb:1", 192_000);

        var ex = Assert.Throws<InvalidOperationException>(() => radio.NotifyTunActive(true));
        Assert.Equal(RadioService.NoTransmitterDenied, ex.Message);
        radio.NotifyTunActive(false);
    }

    [Theory]
    [InlineData(MoxSource.UI)]
    [InlineData(MoxSource.Tci)]      // TCI "trx:0,true;" (TciSession calls TrySetMox with this source)
    [InlineData(MoxSource.Cat)]
    public void TxServiceRefusesMoxOnAUsbReceiver(MoxSource source)
    {
        using var radio = NewRadio();
        var tx = NewTx(radio);
        radio.MarkIqSourceConnected("usb:1", 192_000);

        Assert.False(tx.TrySetMox(true, source, out var error));
        Assert.Equal(RadioService.NoTransmitterDenied, error);
        Assert.False(radio.IsMox);
    }

    [Theory]
    [InlineData(MoxSource.UI)]
    [InlineData(MoxSource.Tci)]      // TCI "tune:0,true;"
    public void TxServiceRefusesTunOnAUsbReceiver(MoxSource source)
    {
        using var radio = NewRadio();
        var tx = NewTx(radio);
        radio.MarkIqSourceConnected("usb:1", 192_000);

        Assert.False(tx.TrySetTun(true, source, out var error));
        Assert.Equal(RadioService.NoTransmitterDenied, error);
        Assert.False(radio.IsMox);
    }

    [Fact]
    public void AProtocol2RadioIsUnchanged()
    {
        using var radio = NewRadio();
        radio.MarkProtocol2Connected("192.168.1.20:1024", 192_000);

        Assert.True(radio.IsProtocol2Active);
        Assert.False(radio.IsIqSourceActive);
        Assert.False(radio.TransmitUnavailable);
        Assert.Equal("P2", radio.Snapshot().ConnectedProtocol);
        // The interlock lets the key through: whatever else SetMox decides, it is not this refusal.
        radio.SetMoxAtForTest(true, 1000);
        Assert.True(radio.IsMox);
        radio.SetMoxAtForTest(false, 2000);
    }

    [Fact]
    public void AProtocol1RadioIsUnchanged()
    {
        using var radio = NewRadio();
        radio.MarkConnectedNonP2ForTest("192.168.1.21:1024");

        Assert.False(radio.IsIqSourceActive);
        Assert.False(radio.TransmitUnavailable);
        radio.SetMoxAtForTest(true, 1000);
        Assert.True(radio.IsMox);
        radio.SetMoxAtForTest(false, 2000);
    }

    [Fact]
    public void DisconnectingTheUsbReceiverLiftsTheRefusal()
    {
        using var radio = NewRadio();
        radio.MarkIqSourceConnected("usb:1", 192_000);
        radio.MarkIqSourceDisconnected();

        Assert.False(radio.IsConnected);
        Assert.False(radio.TransmitUnavailable);
        Assert.Equal(ConnectionStatus.Disconnected, radio.Snapshot().Status);
        Assert.Null(radio.Snapshot().Endpoint);
        // A Protocol 2 radio connected next can key.
        radio.MarkProtocol2Connected("192.168.1.20:1024", 192_000);
        Assert.False(radio.TransmitUnavailable);
    }

    [Fact]
    public void TheProcessPolicyKeepsItsOwnRefusal()
    {
        using var radio = NewRadio(receiveOnlyPolicy: true);
        Assert.True(radio.ReceiveOnly);
        Assert.True(radio.TransmitUnavailable);
        Assert.Equal(StationReceiveOnlyPolicy.TransmitDenied, radio.TransmitUnavailableReason);
        var ex = Assert.Throws<InvalidOperationException>(() => radio.SetMoxAtForTest(true, 1000));
        Assert.Equal(StationReceiveOnlyPolicy.TransmitDenied, ex.Message);
    }

    [Fact]
    public void AUsbReceiverDoesNotTurnOnTheProcessPolicy()
    {
        using var radio = NewRadio();
        radio.MarkIqSourceConnected("usb:1", 192_000);
        // The HTTP lock-down, the loopback-only rule and the 1,766 MHz clamp go by this.
        Assert.False(radio.ReceiveOnly);
    }

    [Theory]
    [InlineData(48_000, 192_000)]
    [InlineData(192_000, 192_000)]
    [InlineData(384_000, 384_000)]
    [InlineData(768_000, 768_000)]
    [InlineData(1_536_000, 1_536_000)]
    [InlineData(3_000_000, 1_536_000)]
    public void UsbRatesAreTheTopFourOfTheLadder(int requested, int expected) =>
        Assert.Equal(expected, RadioService.ResolveIqSourceSampleRateHz(requested));
}

// SPDX-License-Identifier: GPL-2.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using SimpleHPSDR.Contracts;
using SimpleHPSDR.IqSources;
using SimpleHPSDR.IqSources.Rtl;
using SimpleHPSDR.IqSources.SdrPlay;
using P1Radio = SimpleHPSDR.Protocol1.Discovery.DiscoveredRadio;
using P2Radio = SimpleHPSDR.Protocol2.Discovery.DiscoveredRadio;

namespace SimpleHPSDR.Server;

/// <summary>What GET /api/radios/usb says.</summary>
/// <param name="Enabled">USB receivers are looked for (UsbReceivers:Enabled).</param>
/// <param name="SdrPlayInstalled">The RSP driver in use is on this computer: simplersp, or SDRplay's API library.</param>
/// <param name="Error">Why the last look for SDRplay receivers found nothing it could ask (the service not answering), or null.</param>
/// <param name="Radios">What the last look found.</param>
public sealed record UsbDiscoveryStatus(bool Enabled, bool SdrPlayInstalled, string? Error, IReadOnlyList<RadioInfo> Radios)
{
    /// <summary>librtlsdr is on this computer (or beside the engine).</summary>
    public bool RtlSdrInstalled { get; init; }
    /// <summary>Why the last look for RTL-SDR dongles failed, or null.</summary>
    public string? RtlError { get; init; }
    /// <summary>The RSP driver in use: "simplersp" or "sdrplay".</summary>
    public string RspDriver { get; init; } = RspDrivers.Id(RspDrivers.Current);
    /// <summary>The RSP drivers there are to choose from.</summary>
    public IReadOnlyList<string> RspDriverChoices { get; init; } = RspDrivers.HasSimpleRsp
        ? [RspDrivers.Id(IqSources.SdrPlay.RspDriver.SdrPlayApi), RspDrivers.Id(IqSources.SdrPlay.RspDriver.SimpleRsp)]
        : [RspDrivers.Id(IqSources.SdrPlay.RspDriver.SdrPlayApi)];

    public static UsbDiscoveryStatus Off { get; } = new(false, false, null, []);
}

/// <summary>
/// Adds USB receivers to GET /api/radios, beside the P1 and P2 radios: SDRplay RSPs, RTL-SDR
/// dongles, and the rtl_tcp servers connected to before (an rtl_tcp server cannot be found on
/// the network; it is named once in the picker and remembered).
///
/// It cannot slow the picker or disturb those radios: a vendor's library is loaded only when
/// its file is there, each look runs on its own thread with its own time limit, a look that
/// hangs is not repeated until it returns, and UsbReceivers:Enabled=false turns it all off.
/// rtl_tcp servers are listed without being asked: a server serves one client at a time, and a
/// look would take that place. UsbReceivers:TestSource=true adds a tone generator that needs no hardware.
/// </summary>
public sealed class UsbRadioDiscoveryExtension : IRadioDiscoveryExtension
{
    internal static readonly TimeSpan TimeLimit = TimeSpan.FromMilliseconds(1200);

    private readonly DspPipelineService _dsp;
    private readonly ILogger<UsbRadioDiscoveryExtension> _log;
    private readonly bool _enabled, _testSource;
    private readonly VendorLook _sdrPlay, _rtl;
    private readonly Func<IReadOnlyList<string>> _knownRtlTcp;
    private readonly object _sync = new();
    private IReadOnlyList<RadioInfo> _last = [];
    private string? _lastError, _lastRtlError;

    public UsbRadioDiscoveryExtension(
        DspPipelineService dsp, IConfiguration configuration, UsbReceiverSettingsStore settings,
        ILogger<UsbRadioDiscoveryExtension> log)
        : this(dsp, log,
            enabled: configuration.GetValue("UsbReceivers:Enabled", true),
            testSource: configuration.GetValue("UsbReceivers:TestSource", false),
            SdrPlaySource.ListRadios, SdrPlaySource.DriverLooksInstalled,
            RtlSdrSource.ListRadios, RtlSdrSource.LibraryLooksInstalled,
            () => settings.Known(RtlTcpSource.FamilyName))
    {
    }

    internal UsbRadioDiscoveryExtension(
        DspPipelineService dsp, ILogger<UsbRadioDiscoveryExtension> log, bool enabled, bool testSource,
        Func<IReadOnlyList<IqRadioInfo>> listSdrPlay, Func<bool> sdrPlayInstalled,
        Func<IReadOnlyList<IqRadioInfo>>? listRtl = null, Func<bool>? rtlInstalled = null,
        Func<IReadOnlyList<string>>? knownRtlTcp = null)
    {
        _dsp = dsp;
        _log = log;
        _enabled = enabled;
        _testSource = testSource;
        _sdrPlay = new VendorLook(listSdrPlay, sdrPlayInstalled, "The RSP driver did not answer in time.");
        _rtl = new VendorLook(listRtl ?? (() => []), rtlInstalled ?? (() => false), "librtlsdr did not answer in time.");
        _knownRtlTcp = knownRtlTcp ?? (() => []);
    }

    public UsbDiscoveryStatus Status()
    {
        bool sdrPlay = _enabled && _sdrPlay.Installed(), rtl = _enabled && _rtl.Installed();
        lock (_sync)
            return new UsbDiscoveryStatus(_enabled, sdrPlay, _lastError, _last) { RtlSdrInstalled = rtl, RtlError = _lastRtlError };
    }

    public async Task<RadioDiscoveryExtensionResult> ExtendAsync(
        Task<IReadOnlyList<P1Radio>> protocol1Task,
        Task<IReadOnlyList<P2Radio>> protocol2Task,
        CancellationToken ct)
    {
        if (!_enabled) return RadioDiscoveryExtensionResult.Empty;
        var found = new List<RadioInfo>();
        string? error = null, rtlError = null;
        try
        {
            // The receiver connected here is not "free", so the vendor's list leaves it out: say it ourselves.
            var connected = _dsp.ActiveIqSource?.Radio;
            if (connected is not null) found.Add(Map(connected, busy: true, connectedHere: true));
            if (_testSource && connected?.Family != ToneIqSource.FamilyName)
                found.Add(Map(new IqRadioInfo(ToneIqSource.FamilyName, "Tone source", ToneIqSource.DefaultSerial)
                    { Antennas = ToneIqSource.AntennaNames }, false, false));
            // The test mode's rtl_tcp server, started on loopback the first time it is listed.
            if (_testSource && TestRtlTcpServer() is { } fake && !IsConnected(connected, RtlTcpSource.FamilyName, fake.Address))
                found.Add(Map(new IqRadioInfo(RtlTcpSource.FamilyName, "rtl_tcp server (test)", fake.Address), false, false));

            var sdrPlay = _sdrPlay.LookAsync(ct);
            var rtl = _rtl.LookAsync(ct);
            var (sdrPlayRadios, sdrPlayError) = await sdrPlay.ConfigureAwait(false);
            var (rtlRadios, rtlLookError) = await rtl.ConfigureAwait(false);
            error = sdrPlayError;
            rtlError = rtlLookError;
            foreach (var r in sdrPlayRadios.Concat(rtlRadios))
                if (!IsConnected(connected, r.Family, r.Serial))
                    found.Add(Map(r, busy: false, connectedHere: false));

            try
            {
                foreach (string address in _knownRtlTcp())
                    if (!IsConnected(connected, RtlTcpSource.FamilyName, address))
                        found.Add(Map(new IqRadioInfo(RtlTcpSource.FamilyName, "rtl_tcp server", address), busy: false, connectedHere: false));
            }
            catch (Exception ex) { _log.LogDebug(ex, "usb.discovery rtl_tcp list failed"); }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            // Never the picker's problem: the P1 and P2 radios are listed regardless.
            error = ex.Message;
            _log.LogWarning(ex, "usb.discovery failed");
        }
        lock (_sync)
        {
            if (error is not null && error != _lastError) _log.LogInformation("usb.discovery: {Error}", error);
            if (rtlError is not null && rtlError != _lastRtlError) _log.LogInformation("usb.discovery rtl: {Error}", rtlError);
            _lastError = error;
            _lastRtlError = rtlError;
            _last = found;
        }
        return found.Count == 0
            ? RadioDiscoveryExtensionResult.Empty
            : new RadioDiscoveryExtensionResult(RadioDiscoveryExtensionResult.Empty.Protocol2Details, found);
    }

    private FakeRtlTcpServer? _fakeRtlTcp;
    private FakeRtlTcpServer? TestRtlTcpServer()
    {
        lock (_sync)
        {
            if (_fakeRtlTcp is not null) return _fakeRtlTcp;
            try
            {
                _fakeRtlTcp = new FakeRtlTcpServer();
                _log.LogInformation("usb.discovery test rtl_tcp server on {Address}", _fakeRtlTcp.Address);
            }
            catch (Exception ex) { _log.LogWarning(ex, "usb.discovery test rtl_tcp server could not start"); }
            return _fakeRtlTcp;
        }
    }

    private static bool IsConnected(IqRadioInfo? connected, string family, string serial) =>
        connected is not null
        && string.Equals(connected.Family, family, StringComparison.OrdinalIgnoreCase)
        && string.Equals(connected.Serial, serial, StringComparison.OrdinalIgnoreCase);

    // One vendor's list of radios: looked at only when its library is there, with a time limit, and
    // never two looks at once (a hung one, the vendor's service stuck, is waited for, not stacked).
    private sealed class VendorLook(Func<IReadOnlyList<IqRadioInfo>> list, Func<bool> installed, string tooSlow)
    {
        private readonly object _sync = new();
        private Task<IReadOnlyList<IqRadioInfo>>? _inFlight;

        public bool Installed()
        {
            try { return installed(); } catch { return false; }
        }

        public async Task<(IReadOnlyList<IqRadioInfo> Radios, string? Error)> LookAsync(CancellationToken ct)
        {
            if (!Installed()) return ([], null);
            Task<IReadOnlyList<IqRadioInfo>> look;
            lock (_sync)
            {
                _inFlight ??= Task.Run(list);
                look = _inFlight;
            }
            var first = await Task.WhenAny(look, Task.Delay(TimeLimit, ct)).ConfigureAwait(false);
            if (first != look)
            {
                ct.ThrowIfCancellationRequested();
                _ = look.ContinueWith(t =>
                {
                    _ = t.Exception;
                    lock (_sync) if (ReferenceEquals(_inFlight, t)) _inFlight = null;
                }, TaskScheduler.Default);
                return ([], tooSlow);
            }
            lock (_sync) if (ReferenceEquals(_inFlight, look)) _inFlight = null;
            try { return (await look.ConfigureAwait(false), null); }
            catch (InvalidOperationException ex)
            {
                // The library is not usable after all, or the vendor's service is not answering.
                return ([], ex.Message);
            }
        }
    }

    // The fields the picker reads for a network radio, filled with what a USB receiver has:
    // no MAC or IP address; "usb:<serial>" stands where the address goes, as in StateDto.Endpoint.
    internal static RadioInfo Map(IqRadioInfo r, bool busy, bool connectedHere)
    {
        var details = new Dictionary<string, string>
        {
            ["protocol"] = "USB",
            ["family"] = r.Family,
            ["model"] = r.Model,
            ["serial"] = r.Serial,
            ["receiveOnly"] = "true",
        };
        if (connectedHere) details["connectedHere"] = "true";
        // The inputs a connect request may name, separated by "|" (names have spaces and Ω).
        if (r.Antennas.Count > 0) details["antennas"] = string.Join('|', r.Antennas);
        return new RadioInfo(
            MacAddress: string.Empty,
            IpAddress: RadioService.IqSourceEndpointPrefix + r.Serial,
            BoardId: r.Model,
            FirmwareVersion: string.Empty,
            Busy: busy,
            Details: details);
    }
}

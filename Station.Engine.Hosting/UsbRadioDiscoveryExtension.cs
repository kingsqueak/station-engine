// SPDX-License-Identifier: GPL-2.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using SimpleHPSDR.Contracts;
using SimpleHPSDR.IqSources;
using SimpleHPSDR.IqSources.SdrPlay;
using P1Radio = SimpleHPSDR.Protocol1.Discovery.DiscoveredRadio;
using P2Radio = SimpleHPSDR.Protocol2.Discovery.DiscoveredRadio;

namespace SimpleHPSDR.Server;

/// <summary>What GET /api/radios/usb says.</summary>
/// <param name="Enabled">USB receivers are looked for (UsbReceivers:Enabled).</param>
/// <param name="SdrPlayInstalled">SDRplay's API library is on this computer.</param>
/// <param name="Error">Why the last look found nothing it could ask (the service not answering), or null.</param>
/// <param name="Radios">What the last look found.</param>
public sealed record UsbDiscoveryStatus(bool Enabled, bool SdrPlayInstalled, string? Error, IReadOnlyList<RadioInfo> Radios);

/// <summary>
/// Adds USB receivers to GET /api/radios, beside the P1 and P2 radios.
///
/// It cannot slow the picker or disturb those radios: the vendor's library is loaded only
/// when its file is there, the look runs on its own thread with its own time limit, a look
/// that hangs is not repeated until it returns, and UsbReceivers:Enabled=false turns it off.
/// UsbReceivers:TestSource=true adds a tone generator that needs no hardware.
/// </summary>
public sealed class UsbRadioDiscoveryExtension : IRadioDiscoveryExtension
{
    internal static readonly TimeSpan TimeLimit = TimeSpan.FromMilliseconds(1200);

    private readonly DspPipelineService _dsp;
    private readonly ILogger<UsbRadioDiscoveryExtension> _log;
    private readonly bool _enabled, _testSource;
    private readonly Func<IReadOnlyList<IqRadioInfo>> _listSdrPlay;
    private readonly Func<bool> _sdrPlayInstalled;
    private readonly object _sync = new();
    private Task<IReadOnlyList<IqRadioInfo>>? _inFlight;
    private IReadOnlyList<RadioInfo> _last = [];
    private string? _lastError;

    public UsbRadioDiscoveryExtension(
        DspPipelineService dsp, IConfiguration configuration, ILogger<UsbRadioDiscoveryExtension> log)
        : this(dsp, log,
            enabled: configuration.GetValue("UsbReceivers:Enabled", true),
            testSource: configuration.GetValue("UsbReceivers:TestSource", false),
            SdrPlaySource.ListRadios, SdrPlaySource.ApiLooksInstalled)
    {
    }

    internal UsbRadioDiscoveryExtension(
        DspPipelineService dsp, ILogger<UsbRadioDiscoveryExtension> log, bool enabled, bool testSource,
        Func<IReadOnlyList<IqRadioInfo>> listSdrPlay, Func<bool> sdrPlayInstalled)
    {
        _dsp = dsp;
        _log = log;
        _enabled = enabled;
        _testSource = testSource;
        _listSdrPlay = listSdrPlay;
        _sdrPlayInstalled = sdrPlayInstalled;
    }

    public UsbDiscoveryStatus Status()
    {
        bool installed = false;
        try { installed = _enabled && _sdrPlayInstalled(); } catch { }
        lock (_sync) return new UsbDiscoveryStatus(_enabled, installed, _lastError, _last);
    }

    public async Task<RadioDiscoveryExtensionResult> ExtendAsync(
        Task<IReadOnlyList<P1Radio>> protocol1Task,
        Task<IReadOnlyList<P2Radio>> protocol2Task,
        CancellationToken ct)
    {
        if (!_enabled) return RadioDiscoveryExtensionResult.Empty;
        var found = new List<RadioInfo>();
        string? error = null;
        try
        {
            // The receiver connected here is not "free", so the vendor's list leaves it out: say it ourselves.
            var connected = _dsp.ActiveIqSource?.Radio;
            if (connected is not null) found.Add(Map(connected, busy: true, connectedHere: true));
            if (_testSource && connected?.Family != ToneIqSource.FamilyName)
                found.Add(Map(new IqRadioInfo(ToneIqSource.FamilyName, "Tone source", ToneIqSource.DefaultSerial)
                    { Antennas = ToneIqSource.AntennaNames }, false, false));

            bool installed;
            try { installed = _sdrPlayInstalled(); } catch { installed = false; }
            if (installed)
            {
                Task<IReadOnlyList<IqRadioInfo>> look;
                lock (_sync)
                {
                    // One look at a time: a hung one (the vendor's service stuck) is waited for, not stacked.
                    _inFlight ??= Task.Run(_listSdrPlay);
                    look = _inFlight;
                }
                var first = await Task.WhenAny(look, Task.Delay(TimeLimit, ct)).ConfigureAwait(false);
                if (first == look)
                {
                    lock (_sync) if (ReferenceEquals(_inFlight, look)) _inFlight = null;
                    try
                    {
                        foreach (var r in await look.ConfigureAwait(false))
                            if (connected is null || r.Serial != connected.Serial)
                                found.Add(Map(r, busy: false, connectedHere: false));
                    }
                    catch (InvalidOperationException ex)
                    {
                        // The API is not installed after all, or its service is not answering.
                        error = ex.Message;
                    }
                }
                else
                {
                    ct.ThrowIfCancellationRequested();
                    error = "SDRplay's service did not answer in time.";
                    _ = look.ContinueWith(t =>
                    {
                        _ = t.Exception;
                        lock (_sync) if (ReferenceEquals(_inFlight, t)) _inFlight = null;
                    }, TaskScheduler.Default);
                }
            }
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
            _lastError = error;
            _last = found;
        }
        return found.Count == 0
            ? RadioDiscoveryExtensionResult.Empty
            : new RadioDiscoveryExtensionResult(RadioDiscoveryExtensionResult.Empty.Protocol2Details, found);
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

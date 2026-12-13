// SPDX-License-Identifier: GPL-2.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using SimpleHPSDR.Contracts;

namespace SimpleHPSDR.Server;

// A USB receiver (SDRplay RSP, later RTL-SDR) as the connected radio: the third
// kind beside Protocol 1 and Protocol 2. DspPipelineService owns the source, as
// it owns the Protocol 2 client, and marks the connection here so the shared
// state (Status, Endpoint, SampleRate) is right for the app.
//
// Such a radio has no transmitter. TransmitUnavailable is what the keying paths
// ask; ReceiveOnly stays the process policy (the locked-down private engine),
// which also restricts the HTTP surface and the radio's address.
public sealed partial class RadioService
{
    /// <summary>What a keying request is told on a radio with no transmitter.</summary>
    public const string NoTransmitterDenied = "This radio is a receiver: it has no transmitter.";

    /// <summary>The start of <see cref="StateDto.Endpoint"/> for a USB receiver: "usb:" and its serial number.</summary>
    public const string IqSourceEndpointPrefix = "usb:";

    // Volatile, not under _sync: the keying paths read it and must not wait on the settings lock.
    private volatile bool _iqActive;

    // Set once by DspPipelineService: stops its USB source and calls MarkIqSourceDisconnected.
    // Called with RadioLifecycleGate held, from the same disconnect paths a P1 radio uses.
    private Func<CancellationToken, Task>? _iqSourceDisconnector;
    internal void SetIqSourceDisconnector(Func<CancellationToken, Task>? disconnect) =>
        _iqSourceDisconnector = disconnect;

    /// <summary>True while a USB receiver is the connected radio.</summary>
    public bool IsIqSourceActive => _iqActive;

    /// <summary>
    /// Keying is refused: by the process policy (<see cref="ReceiveOnly"/>), or because the
    /// connected radio is a receiver. MOX, TUN and every transmit request ask this.
    /// </summary>
    public bool TransmitUnavailable => ReceiveOnly || _iqActive;

    /// <summary>What to tell the requester when <see cref="TransmitUnavailable"/> refuses.</summary>
    public string TransmitUnavailableReason =>
        ReceiveOnly ? StationReceiveOnlyPolicy.TransmitDenied : NoTransmitterDenied;

    /// <summary>The sample rates a USB receiver runs at: the top four of the engine's ladder.</summary>
    internal static bool IsIqSourceSampleRate(int hz) =>
        hz is 192_000 or 384_000 or 768_000 or 1_536_000;

    /// <summary>The rate a USB receiver uses for a request: one of its own, the nearest at or above, 1536k at most.</summary>
    internal static int ResolveIqSourceSampleRateHz(int requestedHz) => requestedHz switch
    {
        <= 192_000 => 192_000,
        <= 384_000 => 384_000,
        <= 768_000 => 768_000,
        _ => 1_536_000,
    };

    /// <summary>
    /// A USB receiver is streaming into the pipeline. The counterpart of
    /// <see cref="MarkProtocol2Connected"/>: no client is kept here, the pipeline has the source.
    /// </summary>
    public void MarkIqSourceConnected(string endpoint, int sampleRateHz, string? description = null)
    {
        // As for P2: taking the connection supersedes a pending P1 start-failure retry.
        NotifyOperatorConnectionAction();
        lock (_sync)
        {
            _iqActive = true;
            _connectedFirmware = description;
            // The HPSDR attenuator protection has nothing to act on here: left at rest.
            ResetPhysicalProtectionNoLock();
            _attOffsetDb = 0;
            _predictiveMagnitudeControlActive = false;
            _adcOverloadLevel = 0;
            ResetAdcProtectionWindowNoLock();
            _lastTickMs = long.MinValue;
            _lastAttAttackMs = long.MinValue;
            _adcProtectionResumeAfterMs = long.MinValue;
            _lastOverloadMs = long.MinValue;
            _lastAppliedEffectiveDb = -1;
            _lastAdcOverloadBits = 0;
            _lastAdc0MaxMagnitude = null;
            _lastAdc1MaxMagnitude = null;
            _adc0MaxMagnitudeAtOverload = 0;
            _adc1MaxMagnitudeAtOverload = 0;
            _lastAdcTelemetryUtc = null;
        }
        Mutate(s => s with
        {
            Status = ConnectionStatus.Connected,
            Endpoint = endpoint,
            SampleRate = sampleRateHz,
            PsEnabled = false,
            ZoomLevel = Math.Min(s.ZoomLevel, LegacyMaxDisplayZoomLevel),
            AttOffsetDb = 0,
            AdcOverloadWarning = false,
        });
    }

    // ---- the rig link: an analog transceiver controlled beside the receiver (RigLinkService) ----

    // Read in the state projection under _sync; written by RigLinkService's loop.
    private volatile string? _rigLinkState;
    private volatile bool _rigTransmitting;

    private volatile bool _rigKeyAvailable;
    private volatile bool _rigKeyed;
    private volatile IRigKeyer? _rigKeyer;

    /// <summary>True while the rig beside a USB receiver is keyed, as its link last reported, or is being
    /// keyed from here. What the engine's CAT and TCI servers tell their programs.</summary>
    public bool IsRigTransmitting => _iqActive && (_rigTransmitting || _rigKeyed);

    /// <summary>True while the rig is keyed from here (MOX, or a program at the CAT or TCI server).</summary>
    public bool IsRigKeyed => _iqActive && _rigKeyed;

    /// <summary>The rig link, while its service runs: what MOX is handed to when a USB receiver is the radio.</summary>
    internal IRigKeyer? RigKeyer { get => _rigKeyer; set => _rigKeyer = value; }

    /// <summary>The rig was keyed from here, or unkeyed: (keyed, who asked, why if the link ended the over
    /// itself). Raised after the state was published. TxService tells the app's MOX button.</summary>
    internal event Action<bool, MoxSource, string?>? RigKeyedChanged;

    /// <summary>Called by RigLinkService when an over it keyed begins or ends.</summary>
    internal void SetRigKeyed(bool keyed, MoxSource source, string? why)
    {
        if (_rigKeyed == keyed) return;
        _rigKeyed = keyed;
        Mutate(s => s);
        try { RigKeyedChanged?.Invoke(keyed, source, why); }
        catch (Exception ex) { _log.LogDebug(ex, "rig key listener threw"); }
    }

    /// <summary>
    /// The rig link's state for the app (<see cref="StateDto.RigLink"/>, <see cref="StateDto.RigTransmitting"/>).
    /// Publishes the state when either changed.
    /// </summary>
    internal void SetRigLinkState(string? state, bool transmitting, bool keyAvailable = false)
    {
        if (_rigLinkState == state && _rigTransmitting == transmitting && _rigKeyAvailable == keyAvailable) return;
        _rigLinkState = state;
        _rigTransmitting = transmitting;
        _rigKeyAvailable = keyAvailable;
        Mutate(s => s);
    }

    /// <summary>VFO A's frequency and mode, for the rig link's follower: read many times a second, so
    /// nothing is projected or copied.</summary>
    internal (long VfoHz, RxMode Mode) SnapshotVfoAndMode()
    {
        lock (_sync) return (_state.VfoHz, _state.Mode);
    }

    /// <summary>
    /// The rig's dial moved: bring VFO A to it. An external source like CAT (the VFO lock does not
    /// stop it and no band memory is recalled: the rig has its own mode), but with CTUN on the dial
    /// roams over a still display, as for the operator's own tuning.
    /// </summary>
    internal StateDto SetVfoFromRig(long hz) =>
        SetVfoCore(hz, fromExternal: true, paCalibrationOwner: false, fromRig: true);

    public void MarkIqSourceDisconnected()
    {
        lock (_sync)
        {
            if (!_iqActive) return;
            _iqActive = false;
            _connectedFirmware = null;
            ResetPhysicalProtectionNoLock();
            _attOffsetDb = 0;
            _predictiveMagnitudeControlActive = false;
            _adcOverloadLevel = 0;
            ResetAdcProtectionWindowNoLock();
            _lastTickMs = long.MinValue;
            _lastAttAttackMs = long.MinValue;
            _adcProtectionResumeAfterMs = long.MinValue;
            _lastOverloadMs = long.MinValue;
            _lastAppliedEffectiveDb = -1;
        }
        Mutate(s => s with
        {
            Status = ConnectionStatus.Disconnected,
            Endpoint = null,
            PsEnabled = false,
            AttOffsetDb = 0,
            AdcOverloadWarning = false,
        });
        _currentPsBoardKey = string.Empty;
        _currentPsTxAttnDb = -1;
    }
}

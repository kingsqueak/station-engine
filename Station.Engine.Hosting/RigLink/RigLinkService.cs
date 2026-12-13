// SPDX-License-Identifier: GPL-2.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using SimpleHPSDR.Contracts;

using SimpleHPSDR.Server.Cat;

namespace SimpleHPSDR.Server;

/// <summary>The rig link for the app: its settings and what it is doing now (GET /api/rig).</summary>
public sealed record RigLinkStatus
{
    public required RigLinkSettings Settings { get; init; }
    /// <summary>"off" (not set up), "waiting" (set up; runs once a USB receiver is connected), "opening",
    /// "connected", "notAnswering", "poweredOff" or "portError".</summary>
    public required string State { get; init; }
    /// <summary>A sentence for the operator, when there is something to say.</summary>
    public string? Message { get; init; }
    public string? Model { get; init; }
    public long FrequencyHz { get; init; }
    public string? Mode { get; init; }
    public bool Transmitting { get; init; }
    /// <summary>The rig is keyed from here (MOX, or a program at the engine's CAT or TCI server).</summary>
    public bool Keyed { get; init; }
    /// <summary>The serial ports this computer has, for the port list.</summary>
    public IReadOnlyList<string> Ports { get; init; } = [];
}

/// <summary>
/// Runs the rig link: while a USB receiver is the connected radio and a link is set up, it keeps
/// the link to the rig open, has <see cref="RigFollower"/> keep the two on one frequency and mode,
/// and protects the receiver's sound while the rig transmits (audio muted, automatic gain held,
/// the state marked for the app). With any other radio, or none, the port is closed, so another
/// program can have the rig.
///
/// With "key the rig" switched on in the link's settings (it is off as delivered), MOX in the app and a
/// transmit request at the engine's CAT or TCI server key the rig through the link
/// (<see cref="TryKey"/>, reached from <c>TxService.TrySetMox</c>). No transmit audio goes through the
/// engine, and its TUNE, two-tone, CW and voice keyer stay refused. The over ends when it is asked to,
/// at the link's time-out, and whenever the link is stopped: the receiver disconnected, the settings
/// changed, the engine exiting.
/// </summary>
public sealed class RigLinkService : BackgroundService, IRigKeyer
{
    /// <summary>What a request for bias T is told while a rig link is set up.</summary>
    public const string BiasTRefused =
        "Bias T stays off while a rig link is set up: the receiver's antenna may share a feed with a transmitter.";

    // The receiver's samples are 150 ms old when they are heard (its jitter buffer), and filters add
    // more: the mute and the gain hold outlast the transmission by this much.
    private const int TransmitHangMs = 350;
    // After a key was asked for: how long the link has to take the request up before it is given up.
    private const int KeyTakenMs = 2500;

    public const string KeyingOff =
        "Keying the rig from here is switched off (Configuration > Rig, \"Key the rig\").";
    private const int TickMs = 25;
    private const int IdleMs = 1000;

    private readonly ILogger<RigLinkService> _log;
    private readonly ILoggerFactory _loggers;
    private readonly RigLinkSettingsStore _store;
    private readonly RadioService _radio;
    private readonly DspPipelineService _dsp;
    private readonly UsbReceiverSettingsStore _usbSettings;
    private readonly SemaphoreSlim _wake = new(0, 1);

    private volatile RigLinkSettings _settings;
    private long _settingsVersion;
    private Func<RigLinkSettings, IRigControl?>? _linkFactoryForTest;

    // Owned by the loop; _link is read by Status() on other threads.
    private volatile IRigControl? _link;
    private RigFollower? _follower;
    private long _linkVersion = -1;
    private bool _protecting;
    private long _lastTransmitMs;

    // The over keyed from here. Written under _keyLock by TryKey (any thread) and the loop.
    private readonly object _keyLock = new();
    private volatile bool _keyWanted;
    private MoxSource _keyOwner;
    private long _keyAskedMs;
    private long _keyNumber;            // the link's number for the key request

    // What the radio's state last said, to tell a change that matters from the many that don't.
    private bool _seenUsb;
    private long _seenVfoHz;
    private RxMode _seenMode;

    public RigLinkService(
        ILogger<RigLinkService> log,
        ILoggerFactory loggers,
        RigLinkSettingsStore store,
        RadioService radio,
        DspPipelineService dsp,
        UsbReceiverSettingsStore usbSettings)
    {
        _log = log;
        _loggers = loggers;
        _store = store;
        _radio = radio;
        _dsp = dsp;
        _usbSettings = usbSettings;
        _settings = store.Get();
    }

    public RigLinkSettings Settings => _settings;

    /// <summary>A link is set up (whether or not it runs now). Bias T is refused while this is true.</summary>
    public bool IsSetUp => _settings.IsSetUp;

    /// <summary>Test seam: make the link here instead of opening a port. Returning null opens the port.</summary>
    internal void SetLinkFactoryForTest(Func<RigLinkSettings, IRigControl?>? factory) => _linkFactoryForTest = factory;

    /// <summary>Change the settings (only the values given), save them, and restart the link if it runs.</summary>
    public RigLinkStatus Update(RigLinkSettingsChange change)
    {
        var next = _settings.With(change);
        if (next != _settings)
        {
            _settings = _store.Set(next);
            Interlocked.Increment(ref _settingsVersion);
            _log.LogInformation("rig.link settings {Settings}", _settings);
            Wake();
        }
        return Status();
    }

    public RigLinkStatus Status()
    {
        var settings = _settings;
        var ports = SerialPortEnumeration.AvailablePorts();
        if (!settings.IsSetUp)
            return new RigLinkStatus { Settings = settings, State = "off", Ports = ports };
        if (_link is not { } link)
            return new RigLinkStatus
            {
                Settings = settings,
                State = "waiting",
                Message = "The rig link starts when a USB receiver is connected.",
                Ports = ports,
            };
        var snap = link.Snapshot;
        return new RigLinkStatus
        {
            Settings = settings,
            State = StateName(snap.State),
            Message = snap.Message,
            Model = snap.Model,
            FrequencyHz = snap.FrequencyHz,
            Mode = snap.State == RigLinkState.Connected && snap.Mode != RigMode.Unknown ? snap.Mode.ToString() : null,
            Transmitting = snap.Transmitting,
            Keyed = _keyWanted,
            Ports = ports,
        };
    }

    private static string StateName(RigLinkState state) => state switch
    {
        RigLinkState.Connected => "connected",
        RigLinkState.NotAnswering => "notAnswering",
        RigLinkState.PoweredOff => "poweredOff",
        RigLinkState.PortError => "portError",
        _ => "opening",
    };

    // ---- keying the rig ------------------------------------------------------------------------

    /// <summary>
    /// Key the rig, or unkey it. Keying needs "key the rig" on, the link connected and the rig receiving;
    /// only the operator's own keying and the CAT and TCI servers may (no audio goes to the rig from
    /// here, so nothing that plays or sends through the engine). Unkeying follows the engine's rule for
    /// MOX: the source that keyed, or the operator's MOX button, which always may.
    /// </summary>
    public MoxSource? KeyOwner { get { lock (_keyLock) return _keyWanted ? _keyOwner : null; } }

    public bool TryKey(bool on, MoxSource source, out string? error)
    {
        error = null;
        IRigControl? link;
        lock (_keyLock)
        {
            link = _link;
            if (!on)
            {
                if (!_keyWanted)
                {
                    // Not keyed from here: an over keyed at the rig is left alone. The state is put right
                    // in case it is not.
                    _radio.SetRigKeyed(false, source, null);
                    return true;
                }
                if (source != MoxSource.UI && source != _keyOwner)
                {
                    error = $"MOX held by {_keyOwner}; only UI can override";
                    return false;
                }
                _keyWanted = false;
                link?.RequestTransmit(false, false);
            }
            else
            {
                if (_keyWanted) return true;
                var settings = _settings;
                if (source is not (MoxSource.UI or MoxSource.Cat or MoxSource.Tci or MoxSource.Hardware or MoxSource.Midi))
                {
                    error = "The rig is keyed from here, but nothing is sent to it: use its own key, keyer or audio input.";
                    return false;
                }
                if (!settings.IsSetUp || link is null)
                {
                    error = RadioService.NoTransmitterDenied;
                    return false;
                }
                if (!settings.KeyRig)
                {
                    error = KeyingOff;
                    return false;
                }
                var snap = link.Snapshot;
                if (snap.State != RigLinkState.Connected)
                {
                    error = "The rig is not answering: it can't be keyed from here now.";
                    return false;
                }
                if (snap.Transmitting)
                {
                    error = "The rig is already transmitting.";
                    return false;
                }
                bool data = snap.Mode is RigMode.DataLsb or RigMode.DataUsb or RigMode.DataFm or RigMode.DataAm;
                // The receiver is silenced and its gain held before the key goes out, not when the rig says so.
                _dsp.SetRigTransmitting(mute: settings.MuteOnTransmit, holdGain: true);
                long number = link.RequestTransmit(true, data);
                if (number == 0)
                {
                    _dsp.SetRigTransmitting(mute: _protecting && settings.MuteOnTransmit, holdGain: _protecting);
                    error = "The rig can't be keyed from here now.";
                    return false;
                }
                _keyOwner = source;
                _keyAskedMs = Environment.TickCount64;
                _keyNumber = number;
                _keyWanted = true;
            }
            // Published under the lock: a key and the end of it reach the app in the order they happened.
            _log.LogInformation("rig.link key {What} by {Source}", on ? "down" : "up", source);
            _radio.SetRigKeyed(on, source, null);
        }
        Wake();
        return true;
    }

    // The loop's side: an over the link ended by itself, or never began, is let go of here.
    private void WatchKey(RigSnapshot snap, long now)
    {
        if (!_keyWanted) return;
        string? why = null;
        MoxSource owner;
        lock (_keyLock)
        {
            if (!_keyWanted) return;
            owner = _keyOwner;
            if (snap.KeySeen < _keyNumber)
            {
                // The link has not taken the request up yet: what it shows is about an earlier over.
                if (snap.State != RigLinkState.Connected || now - _keyAskedMs > KeyTakenMs)
                    why = "The rig stopped answering while it was being keyed from here.";
            }
            else if (snap.State != RigLinkState.Connected)
                why = snap.KeyDropped ?? "The rig stopped answering while it was keyed from here.";
            else if (!snap.Keyed)
                why = snap.KeyDropped ?? "The rig did not go to transmit.";
            if (why is null) return;
            _keyWanted = false;
            _link?.RequestTransmit(false, false);
            _log.LogWarning("rig.link key up: {Why}", why);
            _radio.SetRigKeyed(false, owner, why);
        }
    }

    private void Wake()
    {
        try { if (_wake.CurrentCount == 0) _wake.Release(); }
        catch (SemaphoreFullException) { /* already woken */ }
        catch (ObjectDisposedException) { /* shutting down */ }
    }

    // Every state publish comes through here, on the publisher's thread: only look, never work.
    private void OnRadioState(StateDto state)
    {
        bool usb = state.ConnectedProtocol == "USB";
        if (!usb && !_seenUsb) return;      // another kind of radio, or none: nothing here concerns it
        if (usb == _seenUsb && state.VfoHz == _seenVfoHz && state.Mode == _seenMode) return;
        (_seenUsb, _seenVfoHz, _seenMode) = (usb, state.VfoHz, state.Mode);
        Wake();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        _radio.StateChanged += OnRadioState;
        _radio.RigKeyer = this;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await StepAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    _log.LogError(ex, "rig.link step failed");
                }
                try
                {
                    await _wake.WaitAsync(_link is null ? IdleMs : TickMs, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { break; }
            }
        }
        finally
        {
            _radio.StateChanged -= OnRadioState;
            await StopLinkAsync().ConfigureAwait(false);
            _radio.RigKeyer = null;
        }
    }

    private async Task StepAsync(CancellationToken ct)
    {
        var settings = _settings;
        long version = Interlocked.Read(ref _settingsVersion);
        bool wanted = settings.IsSetUp && _radio.IsIqSourceActive;

        if (_link is not null && (!wanted || version != _linkVersion))
            await StopLinkAsync().ConfigureAwait(false);
        if (wanted && _link is null)
            await StartLinkAsync(settings, version, ct).ConfigureAwait(false);
        if (_link is not { } link || _follower is not { } follower) return;

        var snap = link.Snapshot;
        long now = Environment.TickCount64;
        WatchKey(snap, now);
        bool transmitting = (snap.State == RigLinkState.Connected && snap.Transmitting) || _keyWanted;
        if (transmitting) _lastTransmitMs = now;
        bool protect = transmitting || (_protecting && now - _lastTransmitMs < TransmitHangMs);
        if (protect != _protecting)
        {
            _protecting = protect;
            _dsp.SetRigTransmitting(mute: protect && settings.MuteOnTransmit, holdGain: protect);
            _log.LogInformation("rig.link the rig is {What}", protect ? "transmitting: receiver muted" : "receiving again");
        }
        _radio.SetRigLinkState(StateName(snap.State), transmitting,
            keyAvailable: settings.KeyRig && snap.State == RigLinkState.Connected);
        follower.Step(snap, now);
    }

    private async Task StartLinkAsync(RigLinkSettings settings, long version, CancellationToken ct)
    {
        // The receiver's antenna may now share a feed with a transmitter: no DC on it.
        if (_dsp.ActiveIqSource is { BiasT: true } source)
        {
            try
            {
                await _dsp.UpdateIqSourceAsync(new UsbReceiverSettings { BiasT = false }, ct).ConfigureAwait(false);
                if (source.Radio?.Serial is { Length: > 0 } serial)
                    _usbSettings.Merge(serial, new UsbReceiverSettings { BiasT = false });
                _log.LogWarning("rig.link bias T switched off: a rig link is set up");
            }
            catch (InvalidOperationException) { /* the receiver went away meanwhile */ }
        }

        var link = _linkFactoryForTest?.Invoke(settings) ?? settings.Kind switch
        {
            TciRigLink.KindName => new TciRigLink(settings, _loggers.CreateLogger<TciRigLink>()),
            HamlibRigLink.KindName or HamlibRigLink.NetKindName => new HamlibRigLink(settings, _loggers.CreateLogger<HamlibRigLink>()),
            FlrigRigLink.KindName => new FlrigRigLink(settings, _loggers.CreateLogger<FlrigRigLink>()),
            _ => (IRigControl)new KenwoodRigLink(settings, _loggers.CreateLogger<KenwoodRigLink>()),
        };
        _follower = new RigFollower(link, new EngineTarget(_radio, _log), _log)
        {
            FollowRig = settings.FollowRig,
            DriveRig = settings.DriveRig,
            CwOffsetHz = settings.CwOffsetHz,
        };
        _linkVersion = version;
        _link = link;
        link.Changed += Wake;
        link.Start();
        _log.LogInformation("rig.link started kind={Kind} at={Endpoint}", link.Kind, settings.Endpoint);
    }

    private async Task StopLinkAsync()
    {
        if (_link is not { } link) return;
        bool wasKeyed;
        MoxSource owner;
        lock (_keyLock)
        {
            // From here no key can be asked for; the link unkeys the rig itself as it is closed.
            _link = null;
            (wasKeyed, owner) = (_keyWanted, _keyOwner);
            _keyWanted = false;
            if (wasKeyed)
            {
                link.RequestTransmit(false, false);
                _log.LogWarning("rig.link key up: the rig link is stopping");
            }
            try { _radio.SetRigKeyed(false, owner, wasKeyed ? "The rig link stopped: the rig was unkeyed." : null); }
            catch (Exception ex) { _log.LogDebug(ex, "rig.link clearing the key threw"); }
        }
        _follower = null;
        link.Changed -= Wake;
        _protecting = false;
        _dsp.SetRigTransmitting(mute: false, holdGain: false);
        try { _radio.SetRigLinkState(null, false, keyAvailable: false); }
        catch (Exception ex) { _log.LogDebug(ex, "rig.link clearing the state threw"); }
        try { await link.DisposeAsync().ConfigureAwait(false); }
        catch (Exception ex) { _log.LogDebug(ex, "rig.link closing the link threw"); }
        _log.LogInformation("rig.link stopped");
    }

    public override void Dispose()
    {
        base.Dispose();
        _wake.Dispose();
    }

    // The engine as the follower sees it.
    private sealed class EngineTarget(RadioService radio, ILogger log) : IRigFollowTarget
    {
        public (long VfoHz, RxMode Mode) Read() => radio.SnapshotVfoAndMode();

        public (long VfoHz, RxMode Mode) SetFrequencyFromRig(long hz)
        {
            try
            {
                var s = radio.SetVfoFromRig(hz);
                return (s.VfoHz, s.Mode);
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "rig.link the engine refused the rig's frequency {Hz}", hz);
                return Read();
            }
        }

        public (long VfoHz, RxMode Mode) SetModeFromRig(RxMode mode)
        {
            try
            {
                var s = radio.SetMode(mode);
                return (s.VfoHz, s.Mode);
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "rig.link the engine refused the rig's mode {Mode}", mode);
                return Read();
            }
        }
    }
}

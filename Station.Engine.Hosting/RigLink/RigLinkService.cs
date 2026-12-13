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
/// In this step the rig is keyed only at the rig. Nothing here sends it a transmit command.
/// </summary>
public sealed class RigLinkService : BackgroundService
{
    /// <summary>What a request for bias T is told while a rig link is set up.</summary>
    public const string BiasTRefused =
        "Bias T stays off while a rig link is set up: the receiver's antenna may share a feed with a transmitter.";

    // The receiver's samples are 150 ms old when they are heard (its jitter buffer), and filters add
    // more: the mute and the gain hold outlast the transmission by this much.
    private const int TransmitHangMs = 350;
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
        bool transmitting = snap.State == RigLinkState.Connected && snap.Transmitting;
        if (transmitting) _lastTransmitMs = now;
        bool protect = transmitting || (_protecting && now - _lastTransmitMs < TransmitHangMs);
        if (protect != _protecting)
        {
            _protecting = protect;
            _dsp.SetRigTransmitting(mute: protect && settings.MuteOnTransmit, holdGain: protect);
            _log.LogInformation("rig.link the rig is {What}", protect ? "transmitting: receiver muted" : "receiving again");
        }
        _radio.SetRigLinkState(StateName(snap.State), transmitting);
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

        var link = _linkFactoryForTest?.Invoke(settings)
            ?? (settings.IsTci
                ? new TciRigLink(settings, _loggers.CreateLogger<TciRigLink>())
                : new KenwoodRigLink(settings, _loggers.CreateLogger<KenwoodRigLink>()));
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
        _link = null;
        _follower = null;
        link.Changed -= Wake;
        _protecting = false;
        _dsp.SetRigTransmitting(mute: false, holdGain: false);
        try { _radio.SetRigLinkState(null, false); }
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

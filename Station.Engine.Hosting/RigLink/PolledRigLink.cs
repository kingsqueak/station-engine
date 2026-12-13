// SPDX-License-Identifier: GPL-2.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using System.Net.Sockets;

namespace SimpleHPSDR.Server;

/// <summary>The server answered, but about its rig: switched off, or not answering it.</summary>
internal sealed class RigAnswerException(RigLinkState state, string message) : Exception(message)
{
    public RigLinkState State { get; } = state;
}

/// <summary>The rig, or the program in front of it, refused one command (an unknown mode, a frequency out of
/// range, a keying command it doesn't have). The link carries on.</summary>
internal sealed class RigRefusedException(string message, int code = 0) : Exception(message)
{
    /// <summary>The program's own error number, where it has one (rigctld's RPRT), else 0.</summary>
    public int Code { get; } = code;
}

/// <summary>What a polled link learns when it first reaches a rig.</summary>
internal sealed record RigIdentity(string? Model, bool DataModes);

/// <summary>
/// A rig behind a program that answers questions and says nothing unasked: rigctld (Hamlib) and
/// flrig. The link asks, every <see cref="PollMs"/>, whether the rig transmits, and while it
/// receives, its frequency and mode. One question at a time, in one loop, so there is no
/// command in flight to keep track of.
///
/// A set goes out only straight after an answer that says "receiving", the mode before the
/// frequency (a rig may move its dial with the mode), and the transmit state is asked again
/// between the two. The read that follows is the read-back (<see cref="RigSnapshot.ReadBack"/>):
/// settled when it shows what was set, or after <see cref="ReadBackWaitMs"/> with what it shows
/// (the follower then decides).
///
/// Keying (<see cref="RequestTransmit"/>) is off unless the link was made with it allowed. An over
/// keyed here is ended by this link: at the time-out, when the rig goes back to receive by itself
/// or never goes to transmit, when the rig stops answering (the unkey is sent blind), when the
/// link is closed, and, if the connection broke while keyed, first thing when it is made again.
/// The unkey goes out as soon as the question in flight is answered: these programs take one
/// question at a time anyway.
///
/// A subclass only knows its protocol: the base class does all the deciding.
/// </summary>
internal abstract class PolledRigLink : IRigControl
{
    internal const int PollMs = 200;
    internal const int ReadBackWaitMs = 800;        // under RigFollower.SettleMs
    internal const int KeyConfirmMs = 1500;         // after the key, for the rig to say it transmits
    internal const int ReopenMs = 3000;
    internal const int AskAgainMs = 1000;           // a rig that is off or not answering
    internal const int MinSetGapMs = 50;            // between sets: a dragged dial sends only its latest
    internal const int UnkeyRetryMs = 20_000;       // a refused unkey is sent again for this long

    protected readonly bool KeyAllowed;
    protected readonly int KeyTimeoutMs;
    protected readonly ILogger Log;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private Task _run = Task.CompletedTask;
    private volatile RigSnapshot _snapshot = new();
    private string? _lastError;

    private readonly object _wantLock = new();
    private long? _wantHz;
    private RigMode? _wantMode;
    private long _requests;
    private bool? _wantKey;
    private bool _wantKeyData;
    private long _keyRequests, _wantKeyNumber;
    private long _keySeen;

    // ---- the session's state: touched only by the loop ----
    private bool _connected;
    private RigLinkState _state = RigLinkState.Opening;
    private string? _message;
    private string? _model;
    private bool _dataModes = true;
    private long _rxHz;
    private RigMode _mode;
    private bool _tx;
    private long _readBack, _readBackPending, _readBackSentAt;
    private long _lastSet;
    private long? _readBackHz;
    private RigMode? _readBackMode;

    private bool _keyed, _keyConfirmed;
    private volatile bool _unkeyOwed;
    private long _unkeyOwedSince;
    private long _keySentAt, _keyDeadline;
    private string? _keyDropped;

    protected PolledRigLink(RigLinkSettings settings, ILogger log)
    {
        KeyAllowed = settings.KeyRig;
        KeyTimeoutMs = settings.KeyTimeoutMs;
        Log = log;
    }

    public abstract string Kind { get; }
    /// <summary>Where the link goes, for the log and the operator ("rigctld at 127.0.0.1:4532").</summary>
    protected abstract string Where { get; }

    public RigSnapshot Snapshot => _snapshot;
    public event Action? Changed;

    // ---- the protocol: called only from the loop, one at a time --------------------------------

    /// <summary>Make the connection (and start the program, for a link that runs its own).</summary>
    protected abstract Task OpenAsync(CancellationToken ct);
    protected abstract ValueTask CloseAsync();
    /// <summary>What the rig is, once it answers. Throws <see cref="RigAnswerException"/> while it doesn't.</summary>
    protected abstract Task<RigIdentity> IdentifyAsync(CancellationToken ct);
    protected abstract Task<bool> ReadTransmittingAsync(CancellationToken ct);
    protected abstract Task<(long Hz, RigMode Mode)> ReadFrequencyAndModeAsync(CancellationToken ct);
    /// <summary>Set the mode. False: this rig has no such mode, nothing was sent.</summary>
    protected abstract Task<bool> SetModeAsync(RigMode mode, CancellationToken ct);
    protected abstract Task SetFrequencyAsync(long hz, CancellationToken ct);
    /// <summary>Key (from the data input when <paramref name="data"/>) or unkey. The only way a link transmits.</summary>
    protected abstract Task KeyAsync(bool on, bool data, CancellationToken ct);
    /// <summary>Why the connection could not be made or broke, for the operator.</summary>
    protected virtual string Describe(Exception ex) => DescribeSocket(ex);

    // ---- IRigControl ---------------------------------------------------------------------------

    public void Start() => _run = Task.Run(() => RunAsync(_stop.Token));

    public long RequestFrequency(long hz)
    {
        long number;
        lock (_wantLock)
        {
            var s = _snapshot;
            if (s.State != RigLinkState.Connected || s.Transmitting || hz <= 0) return long.MaxValue;
            _wantHz = hz;
            number = ++_requests;
        }
        Wake();
        return number;
    }

    public long RequestMode(RigMode mode)
    {
        long number;
        lock (_wantLock)
        {
            var s = _snapshot;
            if (s.State != RigLinkState.Connected || s.Transmitting || mode == RigMode.Unknown) return long.MaxValue;
            _wantMode = mode;
            number = ++_requests;
        }
        Wake();
        return number;
    }

    public long RequestTransmit(bool on, bool data)
    {
        long number = 0;
        lock (_wantLock)
        {
            if (on)
            {
                if (!KeyAllowed || _snapshot.State != RigLinkState.Connected) return 0;
                _wantKey = true;
                _wantKeyData = data;
                number = _wantKeyNumber = ++_keyRequests;
            }
            else
            {
                _wantKey = false;       // the latest wins: an unkey takes back a key not yet sent
            }
        }
        Wake();
        return number;
    }

    public virtual async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        Wake();
        try { await _run.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
        catch { /* a wedged connection must not hold up the engine */ }
        _stop.Dispose();
    }

    private void Wake()
    {
        try { if (_wake.CurrentCount == 0) _wake.Release(); }
        catch (SemaphoreFullException) { }
        catch (ObjectDisposedException) { }
    }

    private async Task WaitAsync(int ms, CancellationToken ct)
    {
        try { await _wake.WaitAsync(ms, ct).ConfigureAwait(false); }
        catch (ObjectDisposedException) { }
    }

    // ---- the connection ------------------------------------------------------------------------

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                _connected = false;
                _state = RigLinkState.Opening;
                _message = null;
                Publish();
                await OpenAsync(ct).ConfigureAwait(false);
                _lastError = null;
                await SessionAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex)
            {
                string why = Describe(ex);
                if (why != _lastError)
                    Log.LogWarning("rig.link {Kind} {Where}: {Why}", Kind, Where, why);
                _lastError = why;
                _connected = false;
                _state = RigLinkState.PortError;
                _message = why;
                SetTransmitting(false);
                Publish();
            }
            finally
            {
                // Also after a failed open: a program started for it is stopped, a half-made connection dropped.
                try { await CloseAsync().ConfigureAwait(false); }
                catch (Exception ex) { Log.LogDebug(ex, "rig.link {Kind} closing threw", Kind); }
            }
            if (ct.IsCancellationRequested) break;
            try { await Task.Delay(ReopenMs, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task SessionAsync(CancellationToken ct)
    {
        _connected = false;
        _keyed = _keyConfirmed = false;         // _unkeyOwed is not the session's
        DropWants();
        long nextPass = Environment.TickCount64;
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                long now = Environment.TickCount64;
                // A wake comes with every request: a key or unkey is served at once, a set no sooner than
                // MinSetGapMs after the last (a dragged dial: only the latest matters), the reads on time.
                bool keyWanted, setWanted;
                lock (_wantLock)
                {
                    if (!_connected && _wantKey is not null)
                    {
                        // No rig to key or unkey: a key is dropped (the service lets it go), an unkey is already
                        // owed if an over was keyed here. Left waiting it would wake this loop without end.
                        if (_wantKey == true) _keyDropped = "The rig stopped answering.";
                        _wantKey = null;
                        _keySeen = _wantKeyNumber;
                    }
                    (keyWanted, setWanted) = (_wantKey is not null, _wantHz is not null || _wantMode is not null);
                }
                long setDue = _lastSet + MinSetGapMs;
                bool due = now >= nextPass || keyWanted || (_connected && setWanted && now >= setDue);
                if (!due)
                {
                    long until = setWanted && _connected ? Math.Min(nextPass, setDue) : nextPass;
                    await WaitAsync((int)Math.Clamp(until - now, 1, AskAgainMs), ct).ConfigureAwait(false);
                    continue;
                }
                if (_unkeyOwed && !_keyed)
                {
                    // The connection broke, or the rig stopped answering, while it was keyed from here: unkey
                    // before anything else.
                    try
                    {
                        await KeyAsync(false, false, ct).ConfigureAwait(false);
                        _unkeyOwed = false;
                        Log.LogWarning("rig.link {Kind} {Where}: the rig was left keyed; unkey sent", Kind, Where);
                    }
                    catch (RigAnswerException) { /* asked again on the next pass */ }
                    catch (RigRefusedException ex) { GiveUpUnkeyAfterAWhile(ex); }
                }
                try
                {
                    if (!_connected) await ReachRigAsync(ct).ConfigureAwait(false);
                    if (_connected) await PassAsync(ct).ConfigureAwait(false);
                }
                catch (RigAnswerException ex)
                {
                    LoseRig(ex.State, ex.Message);
                }
                Publish();
                nextPass = Environment.TickCount64 + (_connected ? PollMs : AskAgainMs);
            }
        }
        finally
        {
            // Leaving (the link closed, the engine stopping, the connection breaking): an over keyed here ends here.
            if (_keyed) await UnkeyAsync(null, leaving: true).ConfigureAwait(false);
        }
    }

    private async Task ReachRigAsync(CancellationToken ct)
    {
        var id = await IdentifyAsync(ct).ConfigureAwait(false);
        _model = id.Model ?? _model;
        _dataModes = id.DataModes;
        // Nothing of an earlier session is shown: a rig transmitting as we connect has no frequency or mode
        // here until it receives again.
        _rxHz = 0;
        _mode = RigMode.Unknown;
        _tx = await ReadTransmittingAsync(ct).ConfigureAwait(false);
        if (!_tx) (_rxHz, _mode) = await ReadFrequencyAndModeAsync(ct).ConfigureAwait(false);
        _readBackPending = 0;
        _connected = true;
        _state = RigLinkState.Connected;
        _message = null;
        DropWants();
        Log.LogInformation("rig.link {Kind} connected: {Model} through {Where}", Kind, _model ?? "a rig", Where);
    }

    private void LoseRig(RigLinkState state, string message)
    {
        if (_connected || _state != state || _message != message)
            Log.LogInformation("rig.link {Kind} {Where}: {Why}", Kind, Where, message);
        _connected = false;
        _state = state;
        _message = message;
        SetTransmitting(false);
        DropWants();
        _readBackPending = 0;
    }

    // ---- one pass while the rig answers --------------------------------------------------------

    private async Task PassAsync(CancellationToken ct)
    {
        long now = Environment.TickCount64;
        bool? want;
        bool data;
        lock (_wantLock)
        {
            (want, data) = (_wantKey, _wantKeyData);
            _wantKey = null;
            // Taken up, whatever comes of it: an unkey that overtook the key counts as that key's end too.
            _keySeen = _wantKeyNumber;
        }
        if (want == false)
        {
            // Only an over keyed from here: one keyed at the rig is the operator's own.
            if (_keyed) await UnkeyAsync(null).ConfigureAwait(false);
        }
        else if (want == true && !_keyed)
        {
            if (_tx) _keyDropped = "The rig is already transmitting.";
            else await KeyRigAsync(data, now, ct).ConfigureAwait(false);
        }

        SetTransmitting(await ReadTransmittingAsync(ct).ConfigureAwait(false));
        now = Environment.TickCount64;
        if (_keyed)
        {
            if (_tx) _keyConfirmed = true;
            if (now >= _keyDeadline)
                await UnkeyAsync($"Transmit was ended by the {KeyTimeoutMs / 1000} second time-out (Configuration > Rig).").ConfigureAwait(false);
            else if (!_tx && _keyConfirmed)
                await UnkeyAsync("The rig went back to receive by itself.").ConfigureAwait(false);
            else if (!_tx && now - _keySentAt >= KeyConfirmMs)
                await UnkeyAsync("The rig did not go to transmit.").ConfigureAwait(false);
            return;
        }
        if (_tx)
        {
            DropWants();
            return;
        }

        await SetWantedAsync(ct).ConfigureAwait(false);
        if (_tx) return;
        (_rxHz, _mode) = await ReadFrequencyAndModeAsync(ct).ConfigureAwait(false);
        SettleReadBack(Environment.TickCount64);
    }

    private async Task SetWantedAsync(CancellationToken ct)
    {
        if (Environment.TickCount64 - _lastSet < MinSetGapMs) return;     // the loop comes back for it
        long? hz;
        RigMode? mode;
        long number;
        lock (_wantLock)
        {
            if (_wantHz is null && _wantMode is null) return;
            (hz, mode, number) = (_wantHz, _wantMode, _requests);
            _wantHz = null;
            _wantMode = null;
        }
        bool modeSent = false;
        if (mode is { } m)
        {
            try { modeSent = await SetModeAsync(m, ct).ConfigureAwait(false); }
            catch (RigRefusedException ex) { Log.LogInformation("rig.link {Kind} the rig refused mode {Mode}: {Why}", Kind, m, ex.Message); }
            if (hz is not null)
            {
                // A key pressed at the rig meanwhile stops the frequency from going out.
                SetTransmitting(await ReadTransmittingAsync(ct).ConfigureAwait(false));
                if (_tx) return;
            }
        }
        if (hz is { } h)
        {
            try { await SetFrequencyAsync(h, ct).ConfigureAwait(false); }
            catch (RigRefusedException ex) { Log.LogInformation("rig.link {Kind} the rig refused {Hz} Hz: {Why}", Kind, h, ex.Message); }
        }
        _lastSet = Environment.TickCount64;
        _readBackPending = number;
        _readBackHz = hz;
        _readBackMode = modeSent ? mode : null;
        _readBackSentAt = Environment.TickCount64;
    }

    private void SettleReadBack(long now)
    {
        if (_readBackPending == 0) return;
        bool reported = (_readBackHz is not { } hz || hz == _rxHz)
            && (_readBackMode is not { } m || m == _mode || (!_dataModes && RigModeMap.Plain(m) == _mode));
        if (!reported && now - _readBackSentAt < ReadBackWaitMs) return;
        _readBack = Math.Max(_readBack, _readBackPending);
        _readBackPending = 0;
    }

    private void SetTransmitting(bool tx)
    {
        if (tx == _tx) return;
        _tx = tx;
        // Nothing is set while the rig transmits, and a set asked for before it began is not sent late: the
        // follower asks again when the over has ended.
        if (tx) DropWants();
    }

    private void DropWants()
    {
        lock (_wantLock) { _wantHz = null; _wantMode = null; }
    }

    // ---- keying --------------------------------------------------------------------------------

    private async Task KeyRigAsync(bool data, long now, CancellationToken ct)
    {
        // Marked before the send: if it fails half way, the unkey is still owed.
        _keyed = true;
        Owe();
        _keyConfirmed = false;
        _keyDropped = null;
        _keySentAt = now;
        _keyDeadline = now + KeyTimeoutMs;
        DropWants();
        Log.LogInformation("rig.link {Kind} keying the rig{Data}", Kind, data ? " (data input)" : "");
        try
        {
            await KeyAsync(true, data, ct).ConfigureAwait(false);
        }
        catch (RigRefusedException ex)
        {
            await UnkeyAsync("The rig refused the transmit command: " + ex.Message).ConfigureAwait(false);
        }
    }

    private async Task UnkeyAsync(string? dropped, bool leaving = false)
    {
        bool was = _keyed;
        _keyed = false;
        _keyConfirmed = false;
        _keyDropped = dropped;
        if (was) Owe();
        try
        {
            // Not under the session's token: it may be cancelled already, and this must still go out.
            using var quick = new CancellationTokenSource(leaving ? 1000 : 3000);
            await KeyAsync(false, false, quick.Token).ConfigureAwait(false);
            _unkeyOwed = false;
        }
        catch (RigRefusedException ex)
        {
            // Still owed: sent again each pass (the rig may still be transmitting), for a while.
            Log.LogWarning("rig.link {Kind} {Where}: the unkey was refused ({Why}); sending it again", Kind, Where, ex.Message);
        }
        catch (Exception ex) when (leaving || ex is RigAnswerException)
        {
            /* owed: sent first thing when the rig or the connection is back */
        }
        if (was)
            Log.LogInformation("rig.link {Kind} unkeyed the rig{Why}", Kind, dropped is null ? "" : ": " + dropped);
    }

    private void Owe()
    {
        if (!_unkeyOwed) _unkeyOwedSince = Environment.TickCount64;
        _unkeyOwed = true;
    }

    private void GiveUpUnkeyAfterAWhile(RigRefusedException ex)
    {
        if (Environment.TickCount64 - _unkeyOwedSince < UnkeyRetryMs) return;
        _unkeyOwed = false;
        Log.LogWarning("rig.link {Kind} {Where}: the unkey is still refused ({Why}); given up. Check the rig.", Kind, Where, ex.Message);
    }

    // ---- what the follower sees ----------------------------------------------------------------

    private void Publish()
    {
        if (!_connected && _keyed)
        {
            // The rig stopped answering while keyed from here: the over is over, the unkey owed.
            _keyed = false;
            _keyConfirmed = false;
            _keyDropped = "The rig stopped answering while it was keyed from here.";
            Owe();
        }
        var next = _connected
            ? new RigSnapshot
            {
                State = RigLinkState.Connected,
                Model = _model,
                FrequencyHz = _rxHz,
                Mode = _mode,
                Transmitting = _tx || _keyed,
                DataModes = _dataModes,
                ReadBack = _readBack,
                Keyed = _keyed,
                KeyDropped = _keyDropped,
                KeySeen = _keySeen,
            }
            : new RigSnapshot
            {
                State = _state,
                Model = _model,
                Message = _message is null ? null : _state == RigLinkState.PortError ? $"{Where}: {_message}" : _message,
                ReadBack = _readBack,
                KeyDropped = _keyDropped,
                KeySeen = _keySeen,
            };
        if (next == _snapshot) return;
        _snapshot = next;
        try { Changed?.Invoke(); }
        catch (Exception ex) { Log.LogDebug(ex, "rig.link {Kind} a listener threw", Kind); }
    }

    internal static string DescribeSocket(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is SocketException se)
                return se.SocketErrorCode switch
                {
                    SocketError.ConnectionRefused => "nothing is listening there. Is the program running?",
                    SocketError.HostNotFound or SocketError.NoData => "no such host",
                    SocketError.TimedOut => "no answer to the connection",
                    SocketError.HostUnreachable or SocketError.NetworkUnreachable => "the host can't be reached",
                    SocketError.ConnectionReset => "the connection was closed by the other end",
                    _ => se.Message,
                };
        }
        if (ex is TimeoutException or OperationCanceledException) return "no answer in time";
        if (ex is EndOfStreamException) return "the connection was closed by the other end";
        return ex.GetBaseException().Message;
    }
}

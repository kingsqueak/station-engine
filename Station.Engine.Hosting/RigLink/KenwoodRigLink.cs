// SPDX-License-Identifier: GPL-2.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using System.IO.Ports;
using System.Text;
using System.Threading.Channels;

using SimpleHPSDR.Server.Cat;

namespace SimpleHPSDR.Server;

/// <summary>
/// A Kenwood transceiver on a serial port (the TS-590S/SG's USB port first), controlled with its
/// PC control commands. Reports the rig's receive frequency, mode and transmit state, and sets
/// the frequency and mode it is asked to.
///
/// What 590Ctrl found on a TS-590SG, kept here:
/// - The rig sends nothing unless RTS is asserted. DTR is held low, always: it can be the rig's
///   CW or FSK key line. A port whose DTR cannot be lowered is not used.
/// - The first byte after opening can be garbled, so a bare ';' goes first; its "?;" is expected.
/// - The rig's error answers ("?;", "E;", "O;") name no command, so one command is in flight at a
///   time: an error belongs to that one.
/// - Auto-information (AI2) reports what is done at the front panel, at once, but not what was
///   set over this port: a set is read back. AI2 ends when the rig is switched off, and another
///   program can switch it off, so it is watched and set again. The rig's own AI setting is put
///   back on leaving.
///
/// The frequency followed is the one the rig receives on: the IF answer's, whichever VFO that
/// is. While the rig transmits nothing is read from it but the transmit state (in split the IF
/// answer is then the transmit frequency) and nothing is set. A set goes out only straight
/// after an IF answer that says "receiving": the transmit state is then a few milliseconds
/// old, whether or not the rig reports its keying by itself.
///
/// Keying (<see cref="RequestTransmit"/>) is off unless the link was made with it allowed. Then
/// <c>TX;</c> (the microphone) or <c>TX1;</c> (the data input; a rig that refuses it gets
/// <c>TX;</c>) keys the rig and <c>RX;</c> unkeys it. Nothing else that transmits is ever sent
/// (no <c>TX2;</c>, the rig's tune carrier): <see cref="Send"/> refuses it. An over keyed here is
/// ended by this link whatever happens to whoever asked for it: at the time-out, when the rig
/// stops answering (<c>RX;</c> is sent blind), when the port is closed, and, if the port failed
/// while the rig was keyed, as the first thing on the port when it opens again.
/// </summary>
internal sealed class KenwoodRigLink : IRigControl
{
    public const string KindName = "kenwood";

    private const int ReplyTimeoutMs = 500;     // a read with no answer
    private const int SetGapMs = 10;            // after a set, before the next command
    private const int IfPollMs = 200;           // transmit state, and the safety net under auto-information
    private const int DataPollMs = 1000;        // the DATA flag: the IF answer does not carry it
    private const int AiPollMs = 2000;          // is auto-information still on?
    private const int ProbeMs = 1000;           // asking a silent or switched-off rig again
    private const int SilenceMs = 1500;         // no answer for this long: not answering
    private const int OffSilenceMs = 3500;
    private const int OpeningGraceMs = 1500;    // after opening, before "not answering" is said
    private const int ReopenMs = 3000;          // after a port failure
    private const int BootIdTries = 15;         // a rig switched on takes a while to answer ID
    private const int IdleWaitMs = 25;
    private const int NoSuchLine = 25;          // ENOTTY: the device has no modem lines (a pseudo-terminal)
    private const int KeyAnswerMs = 50;         // after TX, for the rig's "?;" if it has no such command
    internal const int KeySettleMs = 400;       // after TX: an IF answer already on its way may still say "receiving"
    internal const string KeyCommand = "TX;", DataKeyCommand = "TX1;", UnkeyCommand = "RX;";

    private readonly string _portName;
    private readonly int _baud;
    private readonly bool _rts;
    private readonly bool _keyAllowed;
    private readonly int _keyTimeoutMs;
    private readonly ILogger _log;
    private readonly CancellationTokenSource _stop = new();
    private Task _run = Task.CompletedTask;
    private volatile RigSnapshot _snapshot = new();
    private volatile ChannelWriter<string>? _wake;
    private string? _lastPortError;

    // What the follower asked for, taken by the session loop: the latest of each wins. Each request has a
    // number; the snapshot says which is the latest one it shows the outcome of.
    private readonly object _wantLock = new();
    private long? _wantHz;
    private RigMode? _wantMode;
    private long _requests;
    private bool? _wantKey;             // a key or unkey asked for, not yet taken by the session loop
    private bool _wantKeyData;
    private long _keyRequests, _wantKeyNumber;
    private long _keySeen;              // the session loop's: the latest key request it has taken up

    // ---- the session's state: touched only by the session loop ----
    private enum Phase { Probe, Off, Identify, Sync, Connected }
    private readonly record struct Cmd(string Text, bool IsQuery, long ReadBack = 0, bool Key = false)
    {
        public string Prefix => Text.TrimEnd(';');
    }

    private Phase _phase;
    private readonly Queue<Cmd> _queue = new();
    private Cmd? _inFlight;
    private long _inFlightDeadline;
    private long _opened, _lastHeard, _nextProbe, _nextId, _nextIf, _nextData, _nextAi, _aiComplained;
    private int _idTries;
    private string? _model;
    private long _rxHz;
    private char _modeDigit, _function = '0';
    private bool _data, _dataKnown, _dataSupported = true;
    private int _dataRefusals;
    private readonly HashSet<char> _noDataIn = [];      // modes in which this rig refused DA
    private RigMode _mode;
    private bool _tx, _ifSeen;
    private bool _receivingJustSeen;        // an IF answer just read said "receiving", and nothing has been sent since
    private long _readBack;                 // the latest request the rig's reported state is known to follow
    private long _readBackPending;          // the request a read-back now in flight will settle
    private bool _readBackIfSeen;
    private char _aiOriginal;
    private bool _aiSet, _aiSupported = true;

    // Keying. _keyed: TX went out from here and RX has not. _unkeyOwed outlives the session: the port
    // failed while the rig was keyed from here, so RX is the first thing written when it opens again.
    private bool _keyPending, _keyPendingData, _keyed, _keyConfirmed, _noDataKey;
    private volatile bool _unkeyOwed;
    private long _keySentAt, _keyDeadline;
    private string? _keyDropped;
    private string? _keyRefused;        // the rig answered an error to the key command: unkey, with this said

    public KenwoodRigLink(RigLinkSettings settings, ILogger log)
    {
        _portName = settings.Port;
        _baud = settings.Baud;
        _rts = settings.Rts;
        _keyAllowed = settings.KeyRig;
        _keyTimeoutMs = settings.KeyTimeoutMs;
        _log = log;
    }

    public string Kind => KindName;
    public RigSnapshot Snapshot => _snapshot;
    public event Action? Changed;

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
        _wake?.TryWrite("");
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
        _wake?.TryWrite("");
        return number;
    }

    public long RequestTransmit(bool on, bool data)
    {
        long number = 0;
        lock (_wantLock)
        {
            if (on)
            {
                if (!_keyAllowed || _snapshot.State != RigLinkState.Connected) return 0;
                _wantKey = true;
                _wantKeyData = data;
                number = _wantKeyNumber = ++_keyRequests;
            }
            else
            {
                _wantKey = false;       // the latest wins: an unkey takes back a key not yet sent
            }
        }
        _wake?.TryWrite("");
        return number;
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        try { await _run.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
        catch { /* a wedged port must not hold up the engine */ }
        _stop.Dispose();
    }

    // ---- the port ------------------------------------------------------------------------------

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            SerialPort? port = null;
            try
            {
                Publish(new RigSnapshot { State = RigLinkState.Opening, Model = _model, ReadBack = _readBack });
                port = Open();
                _lastPortError = null;
                await SessionAsync(port, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex)
            {
                string why = SerialPortEnumeration.Describe(ex);
                if (why != _lastPortError)
                    _log.LogWarning("rig.link kenwood port={Port} failed: {Why}", _portName, why);
                _lastPortError = why;
                Publish(new RigSnapshot
                {
                    State = RigLinkState.PortError,
                    Model = _model,
                    Message = $"{_portName}: {why}",
                    ReadBack = _readBack,
                });
            }
            finally
            {
                _wake = null;
                if (port is not null) Close(port);
            }
            try { await Task.Delay(ReopenMs, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    private SerialPort Open()
    {
        var port = new SerialPort(_portName, _baud, Parity.None, 8, StopBits.One)
        {
            Handshake = Handshake.None,
            ReadTimeout = 500,
            WriteTimeout = 500,
            Encoding = Encoding.ASCII,
        };
        try
        {
            // Windows takes the lines' state with the open, so DTR never rises. Elsewhere the system raises
            // both lines as the port opens and DTR is lowered just after, as 590Ctrl does.
            if (OperatingSystem.IsWindows())
            {
                port.DtrEnable = false;
                port.RtsEnable = _rts;
            }
            port.Open();
            if (!OperatingSystem.IsWindows())
            {
                try { port.DtrEnable = false; }
                catch (IOException ex) when (ex.HResult == NoSuchLine) { /* no DTR to lower */ }
                catch (Exception ex)
                {
                    // DTR may be the rig's key line and may be high now: this port is not used.
                    throw new IOException("DTR could not be lowered (" + ex.Message + ")", ex);
                }
                try { port.RtsEnable = _rts; }
                catch (IOException ex) when (ex.HResult == NoSuchLine) { /* no RTS either */ }
                catch (Exception ex)
                {
                    _log.LogWarning(
                        "rig.link kenwood port={Port}: RTS could not be set ({Why}); a TS-590 answers only with RTS asserted",
                        _portName, ex.Message);
                }
            }
            try { port.DiscardInBuffer(); } catch { }
            _log.LogInformation("rig.link kenwood port={Port} open at {Baud} baud, RTS {Rts}, DTR off",
                _portName, _baud, _rts ? "on" : "off");
            if (_unkeyOwed)
            {
                // The port failed while the rig was keyed from here: unkey before anything else is said.
                port.Write(";" + UnkeyCommand);
                _unkeyOwed = false;
                _log.LogWarning("rig.link kenwood port={Port}: the rig was left keyed when the port failed; RX sent", _portName);
            }
            return port;
        }
        catch
        {
            Close(port);
            throw;
        }
    }

    // A pulled USB adapter can wedge Close in the driver: off this thread, and waited for only briefly.
    private static void Close(SerialPort port)
    {
        var closing = Task.Run(() =>
        {
            try { if (port.IsOpen) port.Close(); } catch { }
            try { port.Dispose(); } catch { }
        });
        try { closing.Wait(TimeSpan.FromMilliseconds(250)); } catch { }
    }

    private static async Task ReadLoopAsync(SerialPort port, ChannelWriter<string> frames)
    {
        try
        {
            var stream = port.BaseStream;
            var buf = new byte[512];
            var acc = new StringBuilder();
            while (true)
            {
                int n;
                try { n = await stream.ReadAsync(buf).ConfigureAwait(false); }
                catch (TimeoutException) { continue; }
                if (n <= 0)
                {
                    if (!port.IsOpen) break;
                    await Task.Delay(20).ConfigureAwait(false);
                    continue;
                }
                for (int i = 0; i < n; i++)
                {
                    char c = (char)buf[i];
                    if (c == ';')
                    {
                        if (acc.Length > 0) frames.TryWrite(acc.ToString());
                        acc.Clear();
                        continue;
                    }
                    // Noise ahead of a frame (the rig's power-on glitch): every answer starts with a capital or '?'.
                    if (acc.Length == 0 && c is not ((>= 'A' and <= 'Z') or '?')) continue;
                    acc.Append(c);
                    if (acc.Length > 256) acc.Clear();
                }
            }
        }
        catch { /* the port was closed, or pulled */ }
        finally { frames.TryComplete(); }
    }

    // ---- one session on an open port -----------------------------------------------------------

    private async Task SessionAsync(SerialPort port, CancellationToken ct)
    {
        var frames = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
        ResetSession(Environment.TickCount64);
        _wake = frames.Writer;
        _ = Task.Run(() => ReadLoopAsync(port, frames.Writer), CancellationToken.None);
        Task<bool>? waiting = null;
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                // What the rig has said comes first: a TX frame already here must stop a set from going out.
                // "Receiving" counts only when it was said in this very pass.
                _receivingJustSeen = false;
                while (frames.Reader.TryRead(out string? frame))
                    if (frame.Length > 0) OnFrame(frame, Environment.TickCount64);
                if (frames.Reader.Completion.IsCompleted) throw new IOException("the port closed");

                long now = Environment.TickCount64;
                if (_inFlight is { } late && now >= _inFlightDeadline)
                {
                    _inFlight = null;
                    if (late.IsQuery) _log.LogDebug("rig.link kenwood no answer to {Cmd}", late.Text);
                }
                ServiceKey(port, now);
                Tick(now);
                if (_phase != Phase.Connected && (_keyed || _keyPending))
                    Unkey(port, now, "The rig stopped answering while it was keyed from here.");
                if (_inFlight is null && Next(now) is { } cmd) Send(port, cmd, now);
                PublishCurrent(now);

                long until = _inFlight is null ? now + IdleWaitMs : Math.Min(now + IdleWaitMs, _inFlightDeadline);
                int wait = (int)Math.Clamp(until - Environment.TickCount64, 1, IdleWaitMs);
                waiting ??= frames.Reader.WaitToReadAsync(ct).AsTask();
                await Task.WhenAny(waiting, Task.Delay(wait, ct)).ConfigureAwait(false);
                if (waiting.IsCompleted)
                {
                    await waiting.ConfigureAwait(false);
                    waiting = null;
                }
            }
        }
        finally
        {
            // Leaving (the link closed, the engine stopping, the port failing): an over keyed here ends here.
            if (_keyed) Unkey(port, Environment.TickCount64, null, leaving: true);
            _keyPending = false;
            RestoreAutoInformation(port);
        }
    }

    // ---- keying --------------------------------------------------------------------------------

    // Each pass of the session loop: what was asked, and the three ways an over is ended from here.
    private void ServiceKey(SerialPort port, long now)
    {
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
            if (_keyed || _keyPending) Unkey(port, now, null);
        }
        else if (want == true && !_keyed)
        {
            _keyDropped = null;
            if (_phase == Phase.Connected)
            {
                _keyPending = true;
                _keyPendingData = data;
            }
            else
            {
                _keyDropped = "The rig stopped answering.";
            }
        }

        if (!_keyed) return;
        if (_keyRefused is { } refused)
        {
            // RX all the same: an error that belonged to an earlier command would leave the rig keyed.
            _keyRefused = null;
            Unkey(port, now, refused);
        }
        else if (now >= _keyDeadline)
            Unkey(port, now, $"Transmit was ended by the {_keyTimeoutMs / 1000} second time-out (Configuration > Rig).");
        else if (!_tx)
            // IF or the rig's own RX frame says it is receiving, past the moment an old answer could explain.
            Unkey(port, now, _keyConfirmed
                ? "The rig went back to receive by itself."
                : "The rig did not go to transmit.");
    }

    // RX goes out at once, not behind a command still waiting for its answer: nothing delays an unkey.
    private void Unkey(SerialPort port, long now, string? dropped, bool leaving = false)
    {
        bool was = _keyed;
        _keyPending = false;
        _keyed = false;
        _keyConfirmed = false;
        _keyRefused = null;
        _keyDropped = dropped;
        if (was) _unkeyOwed = true;         // until RX is on the wire
        // A key command still waiting for its answer is over with: an error that comes now must not be
        // taken for "try the plain command" and key the rig again behind this unkey.
        if (_inFlight is { Key: true }) _inFlight = null;
        try
        {
            port.Write(UnkeyCommand);
            if (leaving) port.BaseStream.Flush();
            _unkeyOwed = false;
        }
        catch when (leaving) { /* the port is gone: RX is owed, and sent when it opens again */ }
        _receivingJustSeen = false;
        if (_inFlight is null)
        {
            _inFlight = new Cmd(UnkeyCommand, false);
            _inFlightDeadline = now + SetGapMs + 1;
        }
        _nextIf = now;      // the rig says when it is receiving again; nothing is set before that
        if (was)
            _log.LogInformation("rig.link kenwood unkeyed the rig{Why}", dropped is null ? "" : ": " + dropped);
    }

    private void ResetSession(long now)
    {
        _phase = Phase.Probe;
        _queue.Clear();
        _inFlight = null;
        _opened = _lastHeard = now;
        _nextProbe = now;
        _idTries = 0;
        _tx = false;
        _ifSeen = false;
        _receivingJustSeen = false;
        _readBackPending = 0;
        _aiOriginal = '\0';
        _aiSet = false;
        _aiSupported = true;
        _dataSupported = true;
        _dataRefusals = 0;
        _noDataIn.Clear();
        _keyPending = _keyed = _keyConfirmed = _noDataKey = false;     // _unkeyOwed is not the session's: see Open
        _keyRefused = null;
        DropWants();
    }

    private void DropWants()
    {
        lock (_wantLock) { _wantHz = null; _wantMode = null; }
    }

    private static Cmd Query(string text) => new(text, true);
    private static Cmd Set(string text) => new(text, false);

    // What each phase does on its own as time passes.
    private void Tick(long now)
    {
        bool idle = _inFlight is null && _queue.Count == 0;
        switch (_phase)
        {
            case Phase.Probe:
                if (idle && now >= _nextProbe)
                {
                    _queue.Enqueue(Query(";"));         // clears a garbled first byte; answered "?;"
                    _queue.Enqueue(Query("PS;"));
                    _nextProbe = now + ProbeMs;
                }
                break;
            case Phase.Off:
                if (now - _lastHeard > OffSilenceMs) { GoProbe(now, "it stopped answering while switched off"); break; }
                if (idle && now >= _nextProbe)
                {
                    _queue.Enqueue(Query("PS;"));
                    _nextProbe = now + ProbeMs;
                }
                break;
            case Phase.Identify:
                if (idle && now >= _nextId)
                {
                    if (++_idTries > BootIdTries) { GoProbe(now, "it did not say what it is"); break; }
                    _queue.Enqueue(Query("ID;"));
                    _nextId = now + ProbeMs;
                }
                break;
            case Phase.Sync:
            case Phase.Connected:
                if (now - _lastHeard > SilenceMs) GoProbe(now, "it stopped answering");
                break;
        }
    }

    private bool DataAsked(char digit) => _dataSupported && KenwoodCat.HasData(digit) && !_noDataIn.Contains(digit);

    // The next command to send, or null: what is queued, then what the follower wants set, then the polls.
    private Cmd? Next(long now)
    {
        if (_keyPending)
        {
            // Ahead of everything queued: the sets among it are dropped as this goes out.
            _keyPending = false;
            if (_phase == Phase.Connected && !_keyed)
                return new Cmd(_keyPendingData && !_noDataKey ? DataKeyCommand : KeyCommand, false, Key: true);
        }
        if (_queue.TryDequeue(out var queued)) return queued;
        if (_phase is not (Phase.Sync or Phase.Connected)) return null;

        if (_phase == Phase.Connected && !_tx)
        {
            bool wanted;
            lock (_wantLock) wanted = _wantHz is not null || _wantMode is not null;
            if (wanted)
            {
                // Is the rig receiving, now? Ask, and set only on the answer: without auto-information a
                // transmission is otherwise learned of up to a poll late, and a set would land in it.
                if (!_receivingJustSeen)
                {
                    _nextIf = now + IfPollMs;
                    return Query("IF;");
                }
                long? hz;
                RigMode? mode;
                long number;
                lock (_wantLock)
                {
                    (hz, mode, number) = (_wantHz, _wantMode, _requests);
                    _wantHz = null;
                    _wantMode = null;
                }
                if (mode is { } m)
                {
                    // The mode first: a rig may move its dial when the mode changes, and the frequency set
                    // after it puts that right.
                    var frames = KenwoodCat.SetMode(m, _dataSupported);
                    foreach (string frame in frames) _queue.Enqueue(Set(frame));
                    if (frames.Count > 1)
                    {
                        // The DATA flag was set: it is read back before the mode is reported again.
                        _dataKnown = false;
                    }
                }
                if (hz is { } h && _function is '0' or '1')
                    _queue.Enqueue(Set(KenwoodCat.SetVfo(_function == '1' ? 'B' : 'A', h)));
                // The rig does not report what was set over this port: read it back. The IF answer settles
                // the request, whatever the rig made of it.
                if (!_dataKnown) _queue.Enqueue(Query("DA;"));
                _queue.Enqueue(new Cmd("IF;", true, number));
                _nextIf = now + IfPollMs;
                _nextData = now + DataPollMs;
                return _queue.Dequeue();
            }
        }

        if (!_tx && DataAsked(_modeDigit) && now >= _nextData)
        {
            _nextData = now + DataPollMs;
            return Query("DA;");
        }
        if (now >= _nextIf)
        {
            _nextIf = now + IfPollMs;
            return Query("IF;");
        }
        if (_aiSupported && now >= _nextAi)
        {
            _nextAi = now + AiPollMs;
            return Query("AI;");
        }
        return null;
    }

    private void Send(SerialPort port, Cmd cmd, long now)
    {
        // Only the keying path transmits, only when the operator allowed it, and only with these two
        // commands: nothing else that starts with TX (TX2 is the rig's tune carrier) gets out.
        if (cmd.Text.StartsWith("TX", StringComparison.OrdinalIgnoreCase)
            && !(cmd.Key && _keyAllowed && _phase == Phase.Connected && cmd.Text is KeyCommand or DataKeyCommand))
            throw new InvalidOperationException($"The rig link does not send \"{cmd.Text}\".");
        if (cmd.Key)
        {
            // Marked before the write: if the write fails half way, RX is still owed.
            _keyed = true;
            _unkeyOwed = true;
            _keyConfirmed = false;
            _keySentAt = now;
            _keyDeadline = now + _keyTimeoutMs;
            SetTransmitting(true, now);     // nothing is set from here on; the queue's sets are dropped
            _log.LogInformation("rig.link kenwood keying the rig ({Cmd})", cmd.Text);
        }
        port.Write(cmd.Text);
        _receivingJustSeen = false;
        if (cmd.Text == "AI2;") _aiSet = true;
        if (cmd.ReadBack != 0)
        {
            _readBackPending = cmd.ReadBack;
            _readBackIfSeen = false;
        }
        _inFlight = cmd;
        long wireMs = cmd.Text.Length * 10_000L / Math.Max(_baud, 1) + 1;
        // A refused key command must be known for what it is: its error is waited for a little longer.
        _inFlightDeadline = now + wireMs + (cmd.IsQuery ? ReplyTimeoutMs : cmd.Key ? KeyAnswerMs : SetGapMs);
        if (_log.IsEnabled(LogLevel.Trace)) _log.LogTrace("rig.link kenwood > {Cmd}", cmd.Text);
    }

    private void OnFrame(string frame, long now)
    {
        _lastHeard = now;
        if (_log.IsEnabled(LogLevel.Trace)) _log.LogTrace("rig.link kenwood < {Frame};", frame);
        if (frame is "?" or "E" or "O")
        {
            var refused = _inFlight;
            _inFlight = null;
            OnRefused(refused, frame, now);
        }
        else
        {
            // The bare ';' has no answer of its own but "?;": no frame completes it.
            if (_inFlight is { IsQuery: true } q && q.Prefix.Length > 0 && frame.StartsWith(q.Prefix, StringComparison.Ordinal))
                _inFlight = null;
            Handle(frame, now);
        }
        if (_readBackPending != 0 && _readBackIfSeen && _dataKnown)
        {
            _readBack = Math.Max(_readBack, _readBackPending);
            _readBackPending = 0;
        }
        if (_phase == Phase.Sync && _ifSeen && (_tx || _dataKnown))
        {
            _phase = Phase.Connected;
            _log.LogInformation("rig.link kenwood connected: {Model} on {Port}", _model ?? "a Kenwood rig", _portName);
        }
    }

    private void Handle(string frame, long now)
    {
        if (frame.Length < 2) return;
        switch (frame[..2])
        {
            case "PS" when frame.Length == 3:
                if (frame[2] == '0')
                {
                    if (_phase != Phase.Off) _log.LogInformation("rig.link kenwood the rig is switched off");
                    _phase = Phase.Off;
                    _queue.Clear();
                    SetTransmitting(false, now);
                    _nextProbe = now + ProbeMs;
                }
                else if (_phase is Phase.Probe or Phase.Off)
                {
                    GoIdentify(now);
                }
                break;

            case "ID" when frame.Length == 5:
                _model = KenwoodCat.ModelName(frame[2..]);
                if (_phase == Phase.Identify) GoSync(now);
                break;

            case "AI" when frame.Length == 3:
                if (_aiOriginal == '\0')
                {
                    _aiOriginal = frame[2];     // the rig's own setting, put back on leaving
                }
                else if (frame[2] == '0' && _aiSet)
                {
                    // Switched off behind our back (another program on the rig, or a power cycle we missed).
                    if (now - _aiComplained > 10_000)
                    {
                        _aiComplained = now;
                        _log.LogInformation("rig.link kenwood auto-information was switched off; switching it on again");
                    }
                    _queue.Enqueue(Set("AI2;"));
                }
                break;

            case "IF":
                if (!KenwoodCat.TryParseIf(frame, out var info)) break;
                _ifSeen = true;
                // Just after TX went out from here, an answer to an IF sent before it still says "receiving".
                if (_keyed && !info.Transmitting && now - _keySentAt < KeySettleMs) break;
                if (_keyed && info.Transmitting) _keyConfirmed = true;
                SetTransmitting(info.Transmitting, now);
                if (info.Transmitting) break;       // in split this is the transmit frequency
                _receivingJustSeen = true;
                if (_readBackPending != 0) _readBackIfSeen = true;
                _rxHz = info.FrequencyHz;
                _function = info.Function;
                SetModeDigit(info.ModeDigit, now);
                break;

            case "FA" or "FB":
                // The knob, reported at once under auto-information. Only the VFO the rig receives on counts.
                if (_tx || !KenwoodCat.TryParseVfo(frame, out long hz)) break;
                if ((frame[1] == 'A' && _function == '0') || (frame[1] == 'B' && _function == '1')) _rxHz = hz;
                break;

            case "MD" when frame.Length == 3:
                if (!_tx) SetModeDigit(frame[2], now);
                break;

            case "DA" when frame.Length == 3:
                _data = frame[2] == '1';
                _dataKnown = true;
                _dataRefusals = 0;
                break;

            case "TX":
                if (_keyed) _keyConfirmed = true;
                SetTransmitting(true, now);
                break;

            case "RX":
                SetTransmitting(false, now);
                break;

            case "FR" or "FT" or "MC":
                _nextIf = now;      // another VFO, split or a memory channel: read the whole state again
                break;
        }
    }

    private void SetModeDigit(char digit, long now)
    {
        if (digit == _modeDigit) return;
        _modeDigit = digit;
        if (DataAsked(digit))
        {
            // LSB or LSB-DATA? Not known until DA is read: the mode is not reported half changed.
            _dataKnown = false;
            _nextData = now;
        }
        else
        {
            _data = false;
            _dataKnown = true;
        }
    }

    private void SetTransmitting(bool tx, long now)
    {
        if (tx == _tx) return;
        _tx = tx;
        if (tx)
        {
            _receivingJustSeen = false;
            // Nothing is set while the rig transmits, and a set asked for before it began is not sent late:
            // the follower asks again when the over has ended.
            DropWants();
            if (_queue.Count > 0)
            {
                var keep = _queue.Where(c => c.IsQuery).ToArray();
                _queue.Clear();
                foreach (var c in keep) _queue.Enqueue(c);
            }
        }
        else
        {
            _nextIf = now;
        }
    }

    private void OnRefused(Cmd? cmd, string code, long now)
    {
        if (cmd is not { } c)
        {
            _log.LogDebug("rig.link kenwood {Code}; with nothing asked", code);
            return;
        }
        switch (c.Text)
        {
            case ";":
                break;      // expected
            case "PS;":
                // A rig with no PS command: it answered, so it is on.
                if (_phase is Phase.Probe or Phase.Off) GoIdentify(now);
                break;
            case "ID;":
                break;      // asked again by Tick (a rig still starting up)
            case DataKeyCommand:
                // A rig with no data keying command: its plain one, now and from here on.
                _log.LogInformation("rig.link kenwood the rig refused {Cmd}: keying with {Plain}", DataKeyCommand, KeyCommand);
                _noDataKey = true;
                if (!_keyed) break;     // unkeyed meanwhile: nothing is keyed again
                _keyed = false;         // _unkeyOwed stays: the plain command follows at once, or RX does
                _keyPending = true;
                _keyPendingData = false;
                break;
            case KeyCommand:
                if (_keyed) _keyRefused = "The rig refused the transmit command.";
                break;
            case "AI;" or "AI2;":
                if (_aiSupported) _log.LogInformation("rig.link kenwood the rig refused {Cmd}: following by polling only", c.Text);
                _aiSupported = false;
                break;
            case "DA;":
                if (_readBackPending != 0 && !_readBackIfSeen)
                {
                    // Just after a mode was set, which mode refused is not known until IF is read: asked again then.
                    _data = false;
                    _dataKnown = true;
                }
                else if (_modeDigit is '1' or '2')
                {
                    // A rig with no DATA mode at all? Asked once more at once before that is believed, so that a
                    // late error to an earlier command, taken for this one's, does not decide it.
                    if (++_dataRefusals < 2)
                    {
                        _nextData = now;
                        break;
                    }
                    if (_dataSupported) _log.LogInformation("rig.link kenwood the rig has no DATA mode command");
                    _dataSupported = false;
                    _data = false;
                    _dataKnown = true;
                }
                else
                {
                    if (KenwoodCat.HasData(_modeDigit)) _noDataIn.Add(_modeDigit);      // no DATA in this mode
                    _data = false;
                    _dataKnown = true;
                }
                break;
            default:
                _log.LogDebug("rig.link kenwood the rig answered {Code}; to {Cmd}", code, c.Text);
                break;
        }
    }

    private void GoProbe(long now, string why)
    {
        _log.LogInformation("rig.link kenwood the rig on {Port}: {Why}", _portName, why);
        _phase = Phase.Probe;
        _queue.Clear();
        _inFlight = null;
        _tx = false;
        _receivingJustSeen = false;
        _readBackPending = 0;
        _idTries = 0;
        _nextProbe = now;
        _opened = now - OpeningGraceMs - 1;     // already past the grace: say "not answering" now
        DropWants();
    }

    private void GoIdentify(long now)
    {
        _phase = Phase.Identify;
        _idTries = 0;
        _nextId = now;
    }

    private void GoSync(long now)
    {
        _phase = Phase.Sync;
        _ifSeen = false;
        // Nothing of an earlier session is shown: a rig that is transmitting as we connect has no
        // frequency or mode here until it receives again.
        _rxHz = 0;
        _mode = RigMode.Unknown;
        _modeDigit = '\0';
        _dataKnown = false;
        _dataRefusals = 0;
        _noDataIn.Clear();
        _function = '0';
        _aiSet = false;
        _lastHeard = now;
        _nextIf = now + IfPollMs;
        _nextAi = now + AiPollMs;
        _queue.Enqueue(Query("AI;"));
        _queue.Enqueue(Set("AI2;"));
        _queue.Enqueue(Query("IF;"));
    }

    // Put the rig's auto-information back as it was found. AI2 would end by itself at power-off, but a
    // logging program started next should find what it left.
    private void RestoreAutoInformation(SerialPort port)
    {
        if (!_aiSet || _aiOriginal is not ('0' or '4')) return;
        try
        {
            if (!port.IsOpen) return;
            port.Write($"AI{_aiOriginal};");
            port.BaseStream.Flush();    // out before the port closes
        }
        catch { /* the port is going away */ }
    }

    // ---- what the follower sees ----------------------------------------------------------------

    private void PublishCurrent(long now)
    {
        if (_dataKnown) _mode = KenwoodCat.Mode(_modeDigit, _data);
        RigSnapshot next = _phase switch
        {
            Phase.Connected => new RigSnapshot
            {
                State = RigLinkState.Connected,
                Model = _model,
                // Not before the mode is known: the two are taken together, the mode first.
                FrequencyHz = _dataKnown || _mode != RigMode.Unknown ? _rxHz : 0,
                Mode = _mode,
                Transmitting = _tx,
                DataModes = _dataSupported,
                ReadBack = _readBack,
                Message = _function == '2' ? "The rig is on a memory channel: it can't be tuned from here." : null,
                Keyed = _keyed || _keyPending,
                KeyDropped = _keyDropped,
                KeySeen = _keySeen,
            },
            Phase.Off => new RigSnapshot
            {
                State = RigLinkState.PoweredOff,
                Model = _model,
                ReadBack = _readBack,
                KeyDropped = _keyDropped,
                KeySeen = _keySeen,
                Message = "The rig is switched off.",
            },
            Phase.Probe when now - _opened > OpeningGraceMs => new RigSnapshot
            {
                State = RigLinkState.NotAnswering,
                Model = _model,
                ReadBack = _readBack,
                KeyDropped = _keyDropped,
                KeySeen = _keySeen,
                Message = $"No answer from the rig on {_portName}. Is it switched on, and is its USB port speed "
                    + $"(menu 68 on a TS-590SG, 62 on a TS-590S) {_baud}?",
            },
            _ => new RigSnapshot { State = RigLinkState.Opening, Model = _model, ReadBack = _readBack, KeyDropped = _keyDropped, KeySeen = _keySeen },
        };
        Publish(next);
    }

    private void Publish(RigSnapshot next)
    {
        if (next == _snapshot) return;
        _snapshot = next;
        try { Changed?.Invoke(); }
        catch (Exception ex) { _log.LogDebug(ex, "rig.link kenwood a listener threw"); }
    }
}

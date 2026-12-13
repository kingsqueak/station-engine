// SPDX-License-Identifier: GPL-2.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;

using SimpleHPSDR.Server.Tci;

namespace SimpleHPSDR.Server;

/// <summary>
/// A rig behind a TCI server (590Ctrl for the TS-590, or any other), controlled as a TCI client.
/// 590Ctrl keeps the rig's serial port; this link only talks to 590Ctrl. Reports the rig's
/// receive frequency (<c>vfo:0,0</c>), mode (<c>modulation:0</c>) and transmit state
/// (<c>trx:0</c> and <c>tune:0</c>), and sets the frequency and mode it is asked to.
///
/// On connecting the server speaks first: its state, then <c>ready;</c>. Nothing is sent before
/// that (or before <see cref="ReadyWaitMs"/> has passed, for a server that never says it), and the
/// rig's frequency and mode are taken from what it said.
///
/// A set goes out as <c>modulation:0,&lt;mode&gt;;</c> and <c>vfo:0,0,&lt;hz&gt;;</c>, followed by the
/// reads <c>vfo:0,0;</c> and <c>modulation:0;</c>. An answer is not proof the rig took the set:
/// 590Ctrl answers a frequency from its own cache at once, but a mode only once the rig has
/// answered its MD and DA reads, so the first answer to a mode read is often the old mode (and
/// DIGU to LSB passes through DIGL on the way). So the read-back (<see cref="RigSnapshot.ReadBack"/>)
/// is settled when what the server reports is what was sent, and not before
/// <see cref="QuietAfterSetMs"/> after the set: a server that polls its rig can broadcast one poll
/// taken before the set landed. If the server never reports what was sent (the rig refused it, or
/// the server has its own word for the mode) it is settled after <see cref="ReadBackWaitMs"/> with
/// what it last said, and the follower decides.
///
/// <c>vfo:0,0</c> is the receive VFO in TCI (the transmit one in split is channel 1), so it is
/// taken during an over too; the follower does nothing with it until the over ends. While the
/// server's radio is stopped nothing it says about the radio is taken: 590Ctrl's greeting then
/// repeats the last values it had, from before it lost the rig.
///
/// While the rig transmits nothing is set. The server pushes <c>trx:0,true;</c> as the rig is
/// keyed, and every frame already here is read before a set goes out.
///
/// This link never keys the rig: it sends only the four commands above, and <see cref="SendAsync"/>
/// refuses anything else (<c>trx:</c>, <c>tune:</c>, CW macros and the rest).
/// </summary>
internal sealed class TciRigLink : IRigControl
{
    public const string KindName = "tci";
    /// <summary>590Ctrl's and ExpertSDR's TCI port.</summary>
    public const int DefaultPort = 40001;

    internal const int ConnectTimeoutMs = 3000;
    internal const int ReadyWaitMs = 1500;          // a server that never says ready;
    internal const int StateWaitMs = 3000;          // after that, how long to wait for its frequency
    internal const int ReadBackWaitMs = 800;        // a server that never reports what was set (under RigFollower.SettleMs)
    internal const int QuietAfterSetMs = 300;       // a poll taken before the set landed may still arrive
    internal const int MinSendGapMs = 50;           // a dragged dial: only the latest frequency matters
    private const int ReopenMs = 3000;
    private const int IdleWaitMs = 25;

    private readonly string _host;
    private readonly int _port;
    private readonly ILogger _log;
    private readonly CancellationTokenSource _stop = new();
    private Task _run = Task.CompletedTask;
    private volatile RigSnapshot _snapshot = new();
    private volatile ChannelWriter<string>? _wake;
    private string? _lastError;

    private readonly object _wantLock = new();
    private long? _wantHz;
    private RigMode? _wantMode;
    private long _requests;

    // ---- the session's state: touched only by the session loop ----
    private long _opened, _lastSend, _lastSet;
    private bool _ready, _askedState, _askAfterOver;
    private bool? _running;             // start; / stop;  (null: the server has not said)
    private string? _device;
    private HashSet<string>? _modulations;
    private long _rxHz;
    private RigMode _mode;
    private string? _modeName;
    private bool _trx, _tune;
    private long _readBack;
    private long _readBackPending;
    private long _readBackSentAt;
    private long? _readBackHz;          // what the batch being read back sent
    private string? _readBackMode;
    private ChannelReader<string>? _frames;
    private string? _refusal;           // a reason this server is not used (it is this program's own)

    public TciRigLink(RigLinkSettings settings, ILogger log)
    {
        _host = settings.Host;
        _port = settings.TciPort;
        _log = log;
    }

    public string Kind => KindName;
    public RigSnapshot Snapshot => _snapshot;
    public event Action? Changed;

    private string Address => $"{_host}:{_port}";
    private bool Transmitting => _trx || _tune;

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

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        try { await _run.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
        catch { /* a wedged socket must not hold up the engine */ }
        _stop.Dispose();
    }

    // ---- the connection --------------------------------------------------------------------------

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            ClientWebSocket? ws = null;
            try
            {
                _refusal = null;
                Publish(new RigSnapshot { State = RigLinkState.Opening, Model = _device, ReadBack = _readBack });
                ws = await ConnectAsync(ct).ConfigureAwait(false);
                _lastError = null;
                await SessionAsync(ws, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex)
            {
                string why = _refusal ?? Describe(ex);
                if (why != _lastError)
                    _log.LogWarning("rig.link tci {Address}: {Why}", Address, why);
                _lastError = why;
                Publish(new RigSnapshot
                {
                    State = RigLinkState.PortError,
                    Model = _device,
                    Message = _refusal ?? $"TCI server {Address}: {why}",
                    ReadBack = _readBack,
                });
            }
            finally
            {
                _wake = null;
                if (ws is not null) await CloseAsync(ws).ConfigureAwait(false);
            }
            try { await Task.Delay(ReopenMs, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task<ClientWebSocket> ConnectAsync(CancellationToken ct)
    {
        var ws = new ClientWebSocket();
        // A server that vanished without closing (a computer switched off) is found by its missing pongs.
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(5);
        ws.Options.KeepAliveTimeout = TimeSpan.FromSeconds(10);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ConnectTimeoutMs);
        try
        {
            await ws.ConnectAsync(new Uri($"ws://{FormatHost(_host)}:{_port}/"), timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            ws.Dispose();
            throw new TimeoutException("no answer to the connection");
        }
        catch
        {
            ws.Dispose();
            throw;
        }
        _log.LogInformation("rig.link tci connected to {Address}", Address);
        return ws;
    }

    private static string FormatHost(string host) =>
        host.Contains(':') && !host.StartsWith('[') ? $"[{host}]" : host;     // an IPv6 address

    private static async Task CloseAsync(ClientWebSocket ws)
    {
        try
        {
            if (ws.State == WebSocketState.Open)
            {
                using var quick = new CancellationTokenSource(250);
                await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", quick.Token).ConfigureAwait(false);
            }
        }
        catch { /* going away anyway */ }
        try { ws.Abort(); } catch { }
        ws.Dispose();
    }

    internal static string Describe(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is SocketException se)
                return se.SocketErrorCode switch
                {
                    SocketError.ConnectionRefused => "nothing is listening there. Is its TCI server switched on?",
                    SocketError.HostNotFound or SocketError.NoData => "no such host",
                    SocketError.TimedOut => "no answer to the connection",
                    SocketError.HostUnreachable or SocketError.NetworkUnreachable => "the host can't be reached",
                    _ => se.Message,
                };
        }
        return ex is TimeoutException ? ex.Message : ex.GetBaseException().Message;
    }

    // Each command the server sends, one by one (a message may hold several, or end mid-command).
    private static async Task ReadLoopAsync(ClientWebSocket ws, ChannelWriter<string> commands)
    {
        try
        {
            var buf = new byte[4096];
            var acc = new StringBuilder();
            while (ws.State == WebSocketState.Open)
            {
                var r = await ws.ReceiveAsync(buf, CancellationToken.None).ConfigureAwait(false);
                if (r.MessageType == WebSocketMessageType.Close) break;
                if (r.MessageType != WebSocketMessageType.Text) continue;       // audio or IQ: not asked for
                acc.Append(Encoding.UTF8.GetString(buf, 0, r.Count));
                if (!r.EndOfMessage && acc.Length < 65536) continue;
                string text = acc.ToString();
                acc.Clear();
                int start = 0;
                for (int i = 0; i < text.Length; i++)
                {
                    if (text[i] != ';') continue;
                    string one = text[start..i].Trim();
                    if (one.Length > 0) commands.TryWrite(one);
                    start = i + 1;
                }
                if (start < text.Length && text[start..].Trim() is { Length: > 0 } rest)
                    acc.Append(rest);       // a command split across messages
            }
        }
        catch { /* the socket was closed, or broke */ }
        finally { commands.TryComplete(); }
    }

    // ---- one session on an open socket -----------------------------------------------------------

    private async Task SessionAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var frames = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
        ResetSession(Environment.TickCount64);
        _frames = frames.Reader;
        _wake = frames.Writer;
        _ = Task.Run(() => ReadLoopAsync(ws, frames.Writer), CancellationToken.None);
        Task<bool>? waiting = null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            // What the server has said comes first: a trx:0,true already here must stop a set from going out.
            Drain();
            if (_refusal is not null) throw new InvalidOperationException(_refusal);
            if (frames.Reader.Completion.IsCompleted)
                throw new IOException(ws.CloseStatus is null ? "the connection broke" : "the server closed the connection");

            long now = Environment.TickCount64;
            SettleReadBack(now);
            await SendWantedAsync(ws, now, ct).ConfigureAwait(false);
            PublishCurrent(now);

            waiting ??= frames.Reader.WaitToReadAsync(ct).AsTask();
            await Task.WhenAny(waiting, Task.Delay(IdleWaitMs, ct)).ConfigureAwait(false);
            if (waiting.IsCompleted)
            {
                await waiting.ConfigureAwait(false);
                waiting = null;
            }
        }
    }

    private void Drain()
    {
        if (_frames is null) return;
        while (_frames.TryRead(out string? frame))
            if (frame.Length > 0) OnCommand(frame, Environment.TickCount64);
    }

    private void ResetSession(long now)
    {
        _opened = now;
        _lastSend = _lastSet = now - MinSendGapMs - QuietAfterSetMs;
        _ready = false;
        _askedState = false;
        _askAfterOver = false;
        _running = null;
        _modulations = null;
        _rxHz = 0;
        _mode = RigMode.Unknown;
        _modeName = null;
        _trx = _tune = false;
        _readBackPending = 0;
        _readBackHz = null;
        _readBackMode = null;
        _refusal = null;
        DropWants();
    }

    private void DropWants()
    {
        lock (_wantLock) { _wantHz = null; _wantMode = null; }
    }

    // The server's opening state is over: it said ready;, or has been given long enough to.
    private bool Listened(long now) => _ready || now - _opened >= ReadyWaitMs;

    private bool IsConnected(long now) => Listened(now) && _running != false && _rxHz > 0;

    private void SettleReadBack(long now)
    {
        if (_readBackPending == 0) return;
        if (now - _lastSet < QuietAfterSetMs) return;
        bool reported = (_readBackHz is not { } hz || hz == _rxHz) && (_readBackMode is not { } m || m == _modeName);
        if (!reported && now - _readBackSentAt < ReadBackWaitMs) return;
        _readBack = Math.Max(_readBack, _readBackPending);
        _readBackPending = 0;
    }

    private async Task SendWantedAsync(ClientWebSocket ws, long now, CancellationToken ct)
    {
        if (!Listened(now)) return;
        if (!_askedState && _rxHz == 0 && _running != false)
        {
            // The server said nothing of its frequency or mode on connecting: ask.
            _askedState = true;
            await SendAsync(ws, "vfo:0,0;", ct).ConfigureAwait(false);
            await SendAsync(ws, "modulation:0;", ct).ConfigureAwait(false);
            return;
        }
        if (Transmitting)
        {
            // A request that slipped in after the over began (the snapshot it was checked against is a pass
            // old) is dropped, as the contract says: the follower asks again when the over has ended.
            DropWants();
            return;
        }
        if (_askAfterOver && _running != false && now - _lastSend >= MinSendGapMs)
        {
            // The over has ended: read the state again, in case a frame was missed during it.
            _askAfterOver = false;
            await SendAsync(ws, "vfo:0,0;", ct).ConfigureAwait(false);
            await SendAsync(ws, "modulation:0;", ct).ConfigureAwait(false);
            return;
        }
        if (!IsConnected(now) || now - _lastSend < MinSendGapMs) return;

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
        // The mode first: a rig may move its dial with the mode, and the frequency set after it puts that right.
        string? name = mode is { } m ? ModulationName(m) : null;
        if (name is not null)
        {
            await SendAsync(ws, $"modulation:0,{name};", ct).ConfigureAwait(false);
            // Whatever arrived meanwhile is read before the next set: an over that began stops it.
            Drain();
            if (Transmitting) hz = null;
        }
        if (hz is { } h)
            await SendAsync(ws, $"vfo:0,0,{h};", ct).ConfigureAwait(false);
        _lastSet = Environment.TickCount64;
        await SendAsync(ws, "vfo:0,0;", ct).ConfigureAwait(false);
        await SendAsync(ws, "modulation:0;", ct).ConfigureAwait(false);
        _readBackPending = number;
        _readBackHz = hz;
        _readBackMode = name;
        _readBackSentAt = Environment.TickCount64;
    }

    /// <summary>The only commands this link ever writes: a frequency or mode for receiver 0, or a read of them.</summary>
    internal static bool IsAllowed(string command)
    {
        if (command is "vfo:0,0;" or "modulation:0;") return true;
        if (command.StartsWith("vfo:0,0,", StringComparison.Ordinal) && command.EndsWith(';'))
            return long.TryParse(command.AsSpan(8, command.Length - 9), out long hz) && hz > 0;
        if (command.StartsWith("modulation:0,", StringComparison.Ordinal) && command.EndsWith(';'))
            return command.AsSpan(13, command.Length - 14) is { Length: > 0 } m && IsName(m);
        return false;

        static bool IsName(ReadOnlySpan<char> s)
        {
            foreach (char c in s) if (c is not (>= 'a' and <= 'z')) return false;
            return true;
        }
    }

    private async Task SendAsync(ClientWebSocket ws, string command, CancellationToken ct)
    {
        // Keying the rig is not this link's business: trx:, tune: and every other command are refused.
        if (!IsAllowed(command))
            throw new InvalidOperationException($"The rig link does not send \"{command}\".");
        await ws.SendAsync(Encoding.ASCII.GetBytes(command), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
        _lastSend = Environment.TickCount64;
        if (_log.IsEnabled(LogLevel.Trace)) _log.LogTrace("rig.link tci > {Cmd}", command);
    }

    private void OnCommand(string text, long now)
    {
        if (_log.IsEnabled(LogLevel.Trace)) _log.LogTrace("rig.link tci < {Cmd};", text);
        if (TciProtocol.Parse(text) is not { } parsed) return;
        var (name, args) = parsed;
        switch (name.ToLowerInvariant())
        {
            case "ready":
                _ready = true;
                break;

            case "device" when args.Length >= 1:
                _device = args[0].Length > 0 ? args[0] : null;
                // Pointed at this program's own TCI server (or another copy of it): that is not a rig, and
                // following it would chase our own tail.
                if (string.Equals(_device, TciProtocol.DeviceName, StringComparison.OrdinalIgnoreCase))
                    _refusal = $"{Address} is {TciProtocol.DeviceName}'s own TCI server, not a rig. "
                        + "Point the link at 590Ctrl's TCI server, or the rig's.";
                break;

            case "modulations_list":
                _modulations = new HashSet<string>(args.Select(a => a.ToLowerInvariant()), StringComparer.Ordinal);
                break;

            case "start":
                _running = true;
                break;

            case "stop":
                _running = false;
                SetTransmitting(trx: false, tune: false);
                _askAfterOver = false;
                // Nothing from before is shown when it starts again, and a server that only sends what
                // changed may not repeat the frequency then: it is asked.
                _rxHz = 0;
                _mode = RigMode.Unknown;
                _modeName = null;
                _askedState = false;
                break;

            // While the server's radio is stopped, what it says of the radio is from before (590Ctrl's greeting).
            case "vfo" when args.Length >= 3 && args[0] == "0" && args[1] == "0" && _running != false:
                if (TciProtocol.TryParseDouble(args[2], out double hz) && hz > 0) _rxHz = (long)Math.Round(hz);
                break;

            case "modulation" when args.Length >= 2 && args[0] == "0" && _running != false:
                _modeName = args[1].ToLowerInvariant();
                _mode = ModeFromName(_modeName);
                break;

            case "trx" when args.Length >= 2 && args[0] == "0" && _running != false:
                if (TciProtocol.TryParseBool(args[1], out bool trx)) SetTransmitting(trx, _tune);
                break;

            case "tune" when args.Length >= 2 && args[0] == "0" && _running != false:
                if (TciProtocol.TryParseBool(args[1], out bool tune)) SetTransmitting(_trx, tune);
                break;
        }
    }

    private void SetTransmitting(bool trx, bool tune)
    {
        bool was = Transmitting;
        (_trx, _tune) = (trx, tune);
        // Nothing is set while the rig transmits, and a set asked for before it began is not sent late: the
        // follower asks again when the over has ended.
        if (Transmitting && !was) DropWants();
        if (!Transmitting && was) _askAfterOver = true;
    }

    // ---- modes -----------------------------------------------------------------------------------

    /// <summary>A TCI modulation name as a rig mode. 590Ctrl's names, and ExpertSDR's.</summary>
    internal static RigMode ModeFromName(string name) => name switch
    {
        "lsb" => RigMode.Lsb,
        "usb" => RigMode.Usb,
        "cw" or "cwu" => RigMode.Cw,
        "cwr" or "cwl" => RigMode.CwR,
        "nfm" or "fm" or "wfm" => RigMode.Fm,
        "am" or "sam" => RigMode.Am,
        "digl" => RigMode.DataLsb,
        "digu" => RigMode.DataUsb,
        "fsk" or "rtty" => RigMode.Fsk,
        "fskr" => RigMode.FskR,
        _ => RigMode.Unknown,       // dsb, spec, drm: the engine is left as it is
    };

    /// <summary>The name to send for a mode: the server's own word for it when it listed its modes.</summary>
    internal string? ModulationName(RigMode mode) => ModulationName(mode, _modulations);

    internal static string? ModulationName(RigMode mode, IReadOnlySet<string>? offered)
    {
        string[] candidates = mode switch
        {
            RigMode.Lsb => ["lsb"],
            RigMode.Usb => ["usb"],
            RigMode.Cw => ["cw", "cwu"],
            RigMode.CwR => ["cwr", "cwl", "cw"],
            RigMode.Fm or RigMode.DataFm => ["nfm", "fm"],
            RigMode.Am or RigMode.DataAm => ["am"],
            RigMode.DataLsb => ["digl"],
            RigMode.DataUsb => ["digu"],
            RigMode.Fsk => ["fsk", "rtty"],
            RigMode.FskR => ["fskr"],
            _ => [],
        };
        if (candidates.Length == 0) return null;
        if (offered is null || offered.Count == 0) return candidates[0];
        foreach (string c in candidates)
            if (offered.Contains(c)) return c;
        return null;        // the server has no such mode: nothing is sent
    }

    // A server that lists no DATA modes: the engine's DIGL and DIGU go with its plain sidebands.
    private bool DataModes => _modulations is null || _modulations.Count == 0
        || (_modulations.Contains("digl") && _modulations.Contains("digu"));

    // ---- what the follower sees ------------------------------------------------------------------

    private void PublishCurrent(long now)
    {
        RigSnapshot next;
        if (IsConnected(now))
        {
            next = new RigSnapshot
            {
                State = RigLinkState.Connected,
                Model = _device,
                FrequencyHz = _rxHz,
                Mode = _mode,
                Transmitting = Transmitting,
                DataModes = DataModes,
                ReadBack = _readBack,
            };
        }
        else if (_running == false)
        {
            next = new RigSnapshot
            {
                State = RigLinkState.PoweredOff,
                Model = _device,
                ReadBack = _readBack,
                Message = $"The TCI server at {Address} says its radio is stopped (not connected to the rig, or switched off).",
            };
        }
        else if (Listened(now) && now - _opened > ReadyWaitMs + StateWaitMs)
        {
            next = new RigSnapshot
            {
                State = RigLinkState.NotAnswering,
                Model = _device,
                ReadBack = _readBack,
                Message = $"The TCI server at {Address} has not said what frequency its radio is on.",
            };
        }
        else
        {
            next = new RigSnapshot { State = RigLinkState.Opening, Model = _device, ReadBack = _readBack };
        }
        Publish(next);
    }

    private void Publish(RigSnapshot next)
    {
        if (next == _snapshot) return;
        _snapshot = next;
        try { Changed?.Invoke(); }
        catch (Exception ex) { _log.LogDebug(ex, "rig.link tci a listener threw"); }
    }
}

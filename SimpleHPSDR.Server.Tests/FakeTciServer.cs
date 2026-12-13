// SPDX-License-Identifier: GPL-2.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;

namespace SimpleHPSDR.Server.Tests;

/// <summary>
/// A TCI server in front of a TS-590SG, as 590Ctrl is: on connecting it sends the last state it
/// broadcast, sorted by key as 590Ctrl's QMap is (so <c>trx:</c> comes before <c>vfo:</c>, and while
/// its radio is stopped the values from before stay in it), then <c>ready;</c>. It answers reads of
/// <c>vfo:0,0</c> and <c>modulation:0</c>, carries out sets and broadcasts what changed (only what
/// changed). A frequency set is in its cache at once; a mode set only once the rig has answered
/// (<see cref="ModeDelayMs"/>), as 590Ctrl's is. The tests turn the rig's knob, press its mode
/// keys and key it by hand through it, and look at what the link sent.
/// </summary>
internal sealed class FakeTciServer : IDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly object _sync = new();
    private readonly List<Client> _clients = [];
    private readonly List<string> _received = [];
    private readonly List<string> _keying = [];
    private readonly List<string> _setsWhileTransmitting = [];
    private long _vfo = 14_195_000;
    private string _mode = "usb";
    private bool _trx, _tune, _running = true;
    // What was last broadcast, by 590Ctrl's keys: the greeting is made from this.
    private readonly SortedDictionary<string, string> _sent = new(StringComparer.Ordinal);

    public FakeTciServer(int port = 0)
    {
        _listener = new TcpListener(IPAddress.Loopback, port);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(AcceptLoopAsync);
    }

    public int Port { get; }
    public string Device { get; set; } = "TS-590SG";
    public string[] Modulations { get; set; } = ["lsb", "usb", "digl", "digu", "cw", "cwr", "am", "nfm", "fsk", "fskr"];
    /// <summary>Never says ready; on connecting.</summary>
    public bool NoReady { get; set; }
    /// <summary>Does not answer reads: only broadcasts what changed.</summary>
    public bool NoReads { get; set; }
    /// <summary>Take trx:0,true without a word and stay in receive.</summary>
    public bool DeafKey { get; set; }
    public bool Transmitting { get { lock (_sync) return _trx; } }
    /// <summary>Transmitting because a client's trx said so, and that client is still here.</summary>
    public bool KeyedByCommand { get { lock (_sync) return _trx && _keyedBy is not null; } }
    /// <summary>After a frequency set, broadcasts a poll of the rig taken before the set landed (the old
    /// frequency), then the new one again: what a server polling its rig can do.</summary>
    public bool StalePoll { get; set; }
    /// <summary>How long after a mode set the rig's answer reaches the server's cache and is broadcast.</summary>
    public int ModeDelayMs { get; set; } = 150;
    /// <summary>Sends the greeting as one message, with one command split across two more.</summary>
    public bool Batched { get; set; }

    public long Vfo { get { lock (_sync) return _vfo; } }
    public string Mode { get { lock (_sync) return _mode; } }
    public int Connections { get { lock (_sync) return _clients.Count; } }
    public IReadOnlyList<string> Received { get { lock (_sync) return _received.ToArray(); } }
    public IReadOnlyList<string> Sets { get { lock (_sync) return _received.Where(IsSet).ToArray(); } }
    /// <summary>Anything sent that is not a frequency or a mode, or a read of one: trx:, tune:, CW macros.</summary>
    public IReadOnlyList<string> KeyingCommands { get { lock (_sync) return _keying.ToArray(); } }
    public IReadOnlyList<string> SetsWhileTransmitting { get { lock (_sync) return _setsWhileTransmitting.ToArray(); } }

    public void ClearReceived() { lock (_sync) _received.Clear(); }

    private static bool IsSet(string c) =>
        (c.StartsWith("vfo:", StringComparison.Ordinal) && c.Split(',').Length >= 3)
        || (c.StartsWith("modulation:", StringComparison.Ordinal) && c.Contains(','));

    // ---- the rig's front panel -----------------------------------------------------------------

    /// <summary>The rig as it is now, without telling anyone (a change made while the server could not see it).</summary>
    public void Preset(long hz, string mode)
    {
        lock (_sync) { _vfo = hz; _mode = mode; }
    }

    public void TurnKnob(long hz)
    {
        lock (_sync) _vfo = hz;
        Broadcast("VFO:0,0", $"vfo:0,0,{hz};");
        Broadcast("DDS:0", $"dds:0,{hz};");
    }

    public void PressMode(string mode)
    {
        lock (_sync) _mode = mode;
        Broadcast("MODULATION:0", $"modulation:0,{mode};");
    }

    public void Key(bool on, bool tune = false)
    {
        lock (_sync) { if (tune) _tune = on; else { _trx = on; _keyedBy = null; } }
        string word = on ? "true" : "false";
        if (tune) Broadcast("TUNE:0", $"tune:0,{word};");
        else Broadcast("TRX:0", $"trx:0,{word};");
    }

    /// <summary>The rig's link to 590Ctrl lost: "stop;". What was sent before stays in the greeting, as in 590Ctrl.</summary>
    public void StopRadio()
    {
        lock (_sync) _running = false;
        Broadcast("START", "stop;");
        Broadcast("TX_ENABLE:0", "tx_enable:0,false;");
    }

    /// <summary>Back: "start;", then, once 590Ctrl has read the rig, only what differs from what was sent
    /// before it stopped.</summary>
    public void StartRadio()
    {
        lock (_sync) { _running = true; _trx = _tune = false; }
        Broadcast("START", "start;");
        Broadcast("TX_ENABLE:0", "tx_enable:0,true;");
        Thread.Sleep(150);
        long hz;
        string mode;
        lock (_sync) (hz, mode) = (_vfo, _mode);
        Broadcast("VFO:0,0", $"vfo:0,0,{hz};");
        Broadcast("MODULATION:0", $"modulation:0,{mode};");
        Broadcast("TRX:0", "trx:0,false;");
        Broadcast("TUNE:0", "tune:0,false;");
    }

    // The state as 590Ctrl's currentState() makes it. Under _sync.
    private void Remember()
    {
        string W(bool b) => b ? "true" : "false";
        _sent["START"] = "start;";
        _sent["TX_ENABLE:0"] = "tx_enable:0,true;";
        _sent["DDS:0"] = $"dds:0,{_vfo};";
        _sent["VFO:0,0"] = $"vfo:0,0,{_vfo};";
        _sent["VFO:0,1"] = $"vfo:0,1,{_vfo + 5000};";
        _sent["MODULATION:0"] = $"modulation:0,{_mode};";
        _sent["TRX:0"] = $"trx:0,{W(_trx)};";
        _sent["TUNE:0"] = $"tune:0,{W(_tune)};";
        _sent["SPLIT_ENABLE:0"] = "split_enable:0,false;";
    }

    /// <summary>590Ctrl quits: every connection is closed.</summary>
    public void DropClients()
    {
        Client[] all;
        lock (_sync) { all = [.. _clients]; _clients.Clear(); }
        foreach (var c in all)
        {
            try { c.Socket.Abort(); } catch { }
            try { c.Tcp.Dispose(); } catch { }
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        try { _listener.Stop(); } catch { }
        DropClients();
    }

    // ---- the server ----------------------------------------------------------------------------

    private sealed record Client(TcpClient Tcp, WebSocket Socket)
    {
        public readonly SemaphoreSlim SendLock = new(1, 1);
    }

    private async Task AcceptLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient tcp;
            try { tcp = await _listener.AcceptTcpClientAsync(_stop.Token); }
            catch { return; }
            _ = Task.Run(() => ServeAsync(tcp));
        }
    }

    private async Task ServeAsync(TcpClient tcp)
    {
        try
        {
            var stream = tcp.GetStream();
            if (!await HandshakeAsync(stream)) { tcp.Dispose(); return; }
            var ws = WebSocket.CreateFromStream(stream, isServer: true, subProtocol: null, keepAliveInterval: TimeSpan.Zero);
            var client = new Client(tcp, ws);
            string[] opening;
            lock (_sync)
            {
                // 590Ctrl brings its state up to date before greeting: what it would broadcast now.
                if (_running) Remember();
                else _sent["START"] = "stop;";
                var list = new List<string>
                {
                    "protocol:590Ctrl,1.9;",
                    $"device:{Device};",
                    "receive_only:false;",
                    "trx_count:1;",
                    "channels_count:2;",
                    $"modulations_list:{string.Join(',', Modulations)};",
                };
                list.AddRange(_sent.Values);        // sorted by key, as a QMap is
                if (!NoReady) list.Add("ready;");
                opening = [.. list];
                _clients.Add(client);
            }
            if (Batched)
            {
                // All of it in one message but the last command, which is split across two.
                string all = string.Concat(opening[..^1]);
                string last = opening[^1];
                await SendAsync(client, all + last[..(last.Length / 2)]);
                await SendAsync(client, last[(last.Length / 2)..]);
            }
            else
            {
                foreach (string m in opening) await SendAsync(client, m);
            }
            await ReceiveLoopAsync(client);
        }
        catch { /* the client went away */ }
    }

    private static async Task<bool> HandshakeAsync(NetworkStream stream)
    {
        var request = new StringBuilder();
        var one = new byte[1];
        while (!request.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            if (await stream.ReadAsync(one) <= 0 || request.Length > 8192) return false;
            request.Append((char)one[0]);
        }
        string? key = request.ToString().Split("\r\n")
            .FirstOrDefault(l => l.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase))?
            .Split(':', 2)[1].Trim();
        if (key is null) return false;
        string accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        string response = "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n"
            + $"Sec-WebSocket-Accept: {accept}\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(response));
        return true;
    }

    private async Task ReceiveLoopAsync(Client client)
    {
        var buf = new byte[4096];
        var acc = new StringBuilder();
        while (client.Socket.State == WebSocketState.Open)
        {
            var r = await client.Socket.ReceiveAsync(buf, CancellationToken.None);
            if (r.MessageType == WebSocketMessageType.Close) break;
            acc.Append(Encoding.UTF8.GetString(buf, 0, r.Count));
            if (!r.EndOfMessage) continue;
            string text = acc.ToString();
            acc.Clear();
            foreach (string part in text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                await HandleAsync(client, part + ";");
        }
        lock (_sync)
        {
            _clients.Remove(client);
            // As 590Ctrl: the client that keyed the rig went away, so the rig is unkeyed.
            if (_keyedBy == client) { _keyedBy = null; _trx = false; _sent["TRX:0"] = "trx:0,false;"; }
        }
    }

    private Client? _keyedBy;

    private async Task HandleAsync(Client client, string command)
    {
        string body = command.TrimEnd(';');
        int colon = body.IndexOf(':');
        string name = (colon < 0 ? body : body[..colon]).ToLowerInvariant();
        string[] args = colon < 0 ? [] : body[(colon + 1)..].Split(',');
        var replies = new List<string>();
        var broadcasts = new List<(string Key, string Message)>();
        bool stale = false;
        string? modeSet = null;
        long oldVfo;
        lock (_sync)
        {
            _received.Add(command);
            oldVfo = _vfo;
            if (name is not ("vfo" or "modulation")) _keying.Add(command);
            if (name == "trx" && args is ["0"] && _running)
                replies.Add($"trx:0,{(_trx ? "true" : "false")};");
            else if (name == "trx" && args.Length >= 2 && args[0] == "0" && _running && bool.TryParse(args[1], out bool keyOn))
            {
                // As 590Ctrl: the rig is told, and its answer is broadcast to everyone.
                if (!(keyOn && DeafKey))
                {
                    _trx = keyOn;
                    _keyedBy = keyOn ? client : null;
                    broadcasts.Add(("TRX:0", $"trx:0,{(keyOn ? "true" : "false")};"));
                }
            }
            if (IsSet(command) && (_trx || _tune)) _setsWhileTransmitting.Add(command);
            if (name == "vfo" && args is ["0", "0"] && !NoReads && _running)
                replies.Add($"vfo:0,0,{_vfo};");
            else if (name == "vfo" && args is ["0", "0", var hzText] && _running && long.TryParse(hzText, out long hz) && hz > 0)
            {
                if (hz != _vfo)
                {
                    _vfo = hz;
                    broadcasts.Add(("VFO:0,0", $"vfo:0,0,{hz};"));
                    stale = StalePoll;
                }
            }
            else if (name == "modulation" && args is ["0"] && !NoReads && _running)
                replies.Add($"modulation:0,{_mode};");
            else if (name == "modulation" && args is ["0", var m] && _running && Modulations.Contains(m.ToLowerInvariant()))
            {
                // Sent to the rig; the cache (and so reads and broadcasts) change only when it answers.
                if (m.ToLowerInvariant() != _mode) modeSet = m.ToLowerInvariant();
            }
        }
        foreach (string r in replies) await SendAsync(client, r);
        foreach (var (key, message) in broadcasts) Broadcast(key, message);
        if (modeSet is { } next)
        {
            string from = Mode;
            _ = Task.Run(async () =>
            {
                // The MD answer comes before the DA answer: DIGU to LSB passes through DIGL, as on 590Ctrl.
                await Task.Delay(ModeDelayMs / 2);
                if (from == "digu" && next == "lsb") Broadcast("MODULATION:0", "modulation:0,digl;");
                await Task.Delay(ModeDelayMs / 2);
                lock (_sync) _mode = next;
                Broadcast("MODULATION:0", $"modulation:0,{next};");
            });
        }
        if (stale)
        {
            // A poll of the rig that was already on its way: the old frequency, then the new one again.
            long newVfo = Vfo;
            _ = Task.Run(async () =>
            {
                await Task.Delay(40);
                Broadcast("VFO:0,0", $"vfo:0,0,{oldVfo};");
                await Task.Delay(120);
                Broadcast("VFO:0,0", $"vfo:0,0,{newVfo};");
            });
        }
    }

    // As 590Ctrl's broadcast(): only what differs from what was last sent under the key goes out.
    private void Broadcast(string key, string message)
    {
        Client[] all;
        lock (_sync)
        {
            if (_sent.TryGetValue(key, out string? was) && was == message) return;
            _sent[key] = message;
            all = [.. _clients];
        }
        foreach (var c in all) SendAsync(c, message).GetAwaiter().GetResult();
    }

    private static async Task SendAsync(Client client, string message)
    {
        await client.SendLock.WaitAsync();
        try
        {
            if (client.Socket.State == WebSocketState.Open)
                await client.Socket.SendAsync(Encoding.ASCII.GetBytes(message), WebSocketMessageType.Text, true, CancellationToken.None);
        }
        catch { /* gone */ }
        finally { client.SendLock.Release(); }
    }
}

// SPDX-License-Identifier: GPL-2.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security;
using System.Text;
using System.Xml.Linq;

namespace SimpleHPSDR.Server.Tests;

/// <summary>A rig behind rigctld or flrig, as the polled-link tests drive it.</summary>
public interface IFakePolledRig : IDisposable
{
    int Port { get; }
    long Vfo { get; }
    RigMode Mode { get; }
    bool Transmitting { get; }
    /// <summary>Keyed by a command from the link and not yet unkeyed by one.</summary>
    bool KeyedByCommand { get; }
    /// <summary>The keying commands received ("T 1", "rig.set_ptt 1"…).</summary>
    IReadOnlyList<string> KeyingCommands { get; }
    /// <summary>Frequency and mode sets received.</summary>
    IReadOnlyList<string> Sets { get; }
    IReadOnlyList<string> SetsWhileTransmitting { get; }
    /// <summary>Commands the program in front of the rig does not know, or the link should never send.</summary>
    IReadOnlyList<string> Strange { get; }
    /// <summary>The rig does not go to transmit when keyed by command.</summary>
    bool DeafKey { get; set; }
    void ClearReceived();
    void Preset(long hz, RigMode mode);
    void TurnKnob(long hz);
    void PressMode(RigMode mode);
    void Key(bool on);
    /// <summary>The rig is switched off (rigctld: its errors; flrig: no rig connected).</summary>
    void PowerOff();
    void PowerOn();
    /// <summary>Close every connection and stop listening; <see cref="Listen"/> starts again on the same port.</summary>
    void GoAway();
    void Listen();
}

/// <summary>The rig itself, the same for both fakes.</summary>
internal sealed class FakeRigState
{
    public readonly object Sync = new();
    public long Vfo = 14_195_000;
    public RigMode Mode = RigMode.Usb;
    public bool Ptt;
    public bool KeyedBy;
    public bool PoweredOff;
    public bool DeafKey;
    public readonly List<string> Keying = [];
    public readonly List<string> Sets = [];
    public readonly List<string> SetsWhileTx = [];
    public readonly List<string> Strange = [];

    public void Set(string what, Action apply)
    {
        lock (Sync)
        {
            Sets.Add(what);
            if (Ptt) SetsWhileTx.Add(what);
            apply();
        }
    }

    public void KeyByCommand(string what, bool on)
    {
        lock (Sync)
        {
            Keying.Add(what);
            if (on)
            {
                if (DeafKey) return;
                Ptt = true;
                KeyedBy = true;
            }
            else if (KeyedBy)
            {
                Ptt = false;
                KeyedBy = false;
            }
        }
    }
}

/// <summary>rigctld in its extended protocol, in front of <see cref="FakeRigState"/>.</summary>
internal sealed class FakeRigctld : IFakePolledRig
{
    private readonly FakeRigState _rig = new();
    private TcpListener? _listener;
    private readonly List<TcpClient> _clients = [];
    private CancellationTokenSource _cts = new();

    public FakeRigctld(int port = 0)
    {
        _listener = new TcpListener(IPAddress.Loopback, port);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = AcceptAsync(_listener, _cts.Token);
    }

    public int Port { get; }
    /// <summary>Started with --vfo: every command must name the VFO.</summary>
    public bool VfoMode { get; set; }
    /// <summary>An old rigctld: "M mode -1" is refused.</summary>
    public bool OldPassband { get; set; }
    /// <summary>A rig with no PTT from its data input: "T 3" is refused.</summary>
    public bool NoDataPtt { get; set; }
    /// <summary>A rig that can't report its transmit state: "t" is refused.</summary>
    public bool NoPttRead { get; set; }
    /// <summary>The rig does not answer: every command is a time-out.</summary>
    public bool Silent { get; set; }
    public string[] ModeList { get; set; } = ["LSB", "USB", "CW", "CWR", "AM", "FM", "RTTY", "RTTYR", "PKTLSB", "PKTUSB", "PKTFM"];
    public List<string> Received { get; } = [];

    public long Vfo { get { lock (_rig.Sync) return _rig.Vfo; } }
    public RigMode Mode { get { lock (_rig.Sync) return _rig.Mode; } }
    public bool Transmitting { get { lock (_rig.Sync) return _rig.Ptt; } }
    public bool KeyedByCommand { get { lock (_rig.Sync) return _rig.Ptt && _rig.KeyedBy; } }
    public IReadOnlyList<string> KeyingCommands { get { lock (_rig.Sync) return _rig.Keying.ToArray(); } }
    public IReadOnlyList<string> Sets { get { lock (_rig.Sync) return _rig.Sets.ToArray(); } }
    public IReadOnlyList<string> SetsWhileTransmitting { get { lock (_rig.Sync) return _rig.SetsWhileTx.ToArray(); } }
    public IReadOnlyList<string> Strange { get { lock (_rig.Sync) return _rig.Strange.ToArray(); } }
    public bool DeafKey { get => _rig.DeafKey; set => _rig.DeafKey = value; }

    public void ClearReceived() { lock (_rig.Sync) { _rig.Sets.Clear(); _rig.Keying.Clear(); Received.Clear(); } }
    public void Preset(long hz, RigMode mode) { lock (_rig.Sync) { _rig.Vfo = hz; _rig.Mode = mode; } }
    public void TurnKnob(long hz) { lock (_rig.Sync) _rig.Vfo = hz; }
    public void PressMode(RigMode mode) { lock (_rig.Sync) _rig.Mode = mode; }
    public void Key(bool on) { lock (_rig.Sync) { _rig.Ptt = on; _rig.KeyedBy = false; } }
    public void PowerOff() { lock (_rig.Sync) { _rig.PoweredOff = true; _rig.Ptt = false; _rig.KeyedBy = false; } }
    public void PowerOn() { lock (_rig.Sync) _rig.PoweredOff = false; }

    public void GoAway()
    {
        _cts.Cancel();
        try { _listener?.Stop(); } catch { }
        _listener = null;
        lock (_clients)
        {
            foreach (var c in _clients) try { c.Dispose(); } catch { }
            _clients.Clear();
        }
    }

    public void Listen()
    {
        _cts = new CancellationTokenSource();
        _listener = new TcpListener(IPAddress.Loopback, Port);
        _listener.Start();
        _ = AcceptAsync(_listener, _cts.Token);
    }

    public void Dispose() => GoAway();

    private async Task AcceptAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(ct); }
            catch { return; }
            lock (_clients) _clients.Add(client);
            _ = Task.Run(() => ServeAsync(client, ct));
        }
    }

    private async Task ServeAsync(TcpClient client, CancellationToken ct)
    {
        try
        {
            using var reader = new StreamReader(client.GetStream(), Encoding.ASCII);
            var stream = client.GetStream();
            while (!ct.IsCancellationRequested)
            {
                string? line = await reader.ReadLineAsync(ct);
                if (line is null) return;
                string answer = Answer(line.Trim());
                await stream.WriteAsync(Encoding.ASCII.GetBytes(answer), ct);
            }
        }
        catch { }
    }

    private string Answer(string line)
    {
        lock (_rig.Sync) Received.Add(line);
        if (line == "\\chk_vfo") return VfoMode ? "1\n" : "0\n";
        if (!line.StartsWith('+'))
        {
            lock (_rig.Sync) _rig.Strange.Add(line);
            return "RPRT -1\n";
        }
        string cmd = line[1..];
        string[] parts = cmd.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return "RPRT -1\n";
        string name = parts[0];
        string[] args = parts[1..];
        bool longForm = name.StartsWith('\\');
        if (VfoMode && !longForm && cmd != "M ?")
        {
            if (args.Length == 0 || args[0] != "currVFO") return $"{name}:\nRPRT -1\n";
            args = args[1..];
        }
        else if (!VfoMode && args.Length > 0 && args[0] == "currVFO")
        {
            return "RPRT -1\n";
        }
        lock (_rig.Sync)
        {
            bool off = _rig.PoweredOff;
            switch (name)
            {
                case "\\dump_caps":
                    return "dump_caps:\nCaps dump for model: 2037\nModel name:\tTS-590SG\nMfg name:\tKenwood\nRPRT 0\n";
                case "\\get_powerstat":
                    return off ? "get_powerstat:\nPower Status: 0\nRPRT 0\n" : "get_powerstat:\nPower Status: 1\nRPRT 0\n";
                case "M" when args.Length == 1 && args[0] == "?":
                    return $"set_mode: ?\n{string.Join(' ', ModeList)}\nRPRT 0\n";
            }
            if (off) return $"{name}:\nRPRT -20\n";
            if (Silent) return $"{name}:\nRPRT -5\n";
            switch (name)
            {
                case "t":
                    return NoPttRead ? "get_ptt:\nRPRT -11\n" : $"get_ptt:\nPTT: {(_rig.Ptt ? 1 : 0)}\nRPRT 0\n";
                case "f":
                    return $"get_freq:\nFrequency: {_rig.Vfo}\nRPRT 0\n";
                case "m":
                    return $"get_mode:\nMode: {Token(_rig.Mode)}\nPassband: 2400\nRPRT 0\n";
                case "F" when args.Length == 1 && long.TryParse(args[0], out long hz):
                    _rig.Set("F " + hz, () => _rig.Vfo = hz);
                    return $"set_freq: {hz}\nRPRT 0\n";
                case "M" when args.Length == 2:
                    if (OldPassband && args[1] == "-1") return $"set_mode: {args[0]} {args[1]}\nRPRT -1\n";
                    var mode = HamlibRigLink.ModeFromToken(args[0]);
                    if (mode == RigMode.Unknown || !ModeList.Contains(args[0])) return $"set_mode: {args[0]} {args[1]}\nRPRT -1\n";
                    _rig.Set("M " + args[0], () => _rig.Mode = mode);
                    return $"set_mode: {args[0]} {args[1]}\nRPRT 0\n";
                case "T" when args.Length == 1:
                    if (args[0] == "3" && NoDataPtt) return "set_ptt: 3\nRPRT -11\n";
                    if (args[0] is not ("0" or "1" or "3")) { _rig.Strange.Add(cmd); return "RPRT -1\n"; }
                    _rig.KeyByCommand("T " + args[0], args[0] != "0");
                    return $"set_ptt: {args[0]}\nRPRT 0\n";
                default:
                    _rig.Strange.Add(cmd);
                    return $"{name}:\nRPRT -4\n";
            }
        }
    }

    private static string Token(RigMode mode) => HamlibRigLink.TokenFor(mode, null) ?? "USB";
}

/// <summary>flrig's XML-RPC server, in front of <see cref="FakeRigState"/>, with a TS-590SG's mode names as flrig has them.</summary>
internal sealed class FakeFlrig : IFakePolledRig
{
    private readonly FakeRigState _rig = new();
    private HttpListener? _http;
    private readonly CancellationTokenSource _cts = new();

    public FakeFlrig()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        Port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        Listen();
    }

    public int Port { get; }
    public string Xcvr { get; set; } = "TS-590SG";
    public string[] ModeNames { get; set; } =
        ["LSB", "USB", "CW", "FM", "AM", "FSK", "CW-R", "FSK-R", "LSB-D", "USB-D", "FM-D", "AM-D"];
    public List<string> Received { get; } = [];

    public long Vfo { get { lock (_rig.Sync) return _rig.Vfo; } }
    public RigMode Mode { get { lock (_rig.Sync) return _rig.Mode; } }
    public bool Transmitting { get { lock (_rig.Sync) return _rig.Ptt; } }
    public bool KeyedByCommand { get { lock (_rig.Sync) return _rig.Ptt && _rig.KeyedBy; } }
    public IReadOnlyList<string> KeyingCommands { get { lock (_rig.Sync) return _rig.Keying.ToArray(); } }
    public IReadOnlyList<string> Sets { get { lock (_rig.Sync) return _rig.Sets.ToArray(); } }
    public IReadOnlyList<string> SetsWhileTransmitting { get { lock (_rig.Sync) return _rig.SetsWhileTx.ToArray(); } }
    public IReadOnlyList<string> Strange { get { lock (_rig.Sync) return _rig.Strange.ToArray(); } }
    public bool DeafKey { get => _rig.DeafKey; set => _rig.DeafKey = value; }

    public void ClearReceived() { lock (_rig.Sync) { _rig.Sets.Clear(); _rig.Keying.Clear(); Received.Clear(); } }
    public void Preset(long hz, RigMode mode) { lock (_rig.Sync) { _rig.Vfo = hz; _rig.Mode = mode; } }
    public void TurnKnob(long hz) { lock (_rig.Sync) _rig.Vfo = hz; }
    public void PressMode(RigMode mode) { lock (_rig.Sync) _rig.Mode = mode; }
    public void Key(bool on) { lock (_rig.Sync) { _rig.Ptt = on; _rig.KeyedBy = false; } }
    public void PowerOff() { lock (_rig.Sync) { _rig.PoweredOff = true; _rig.Ptt = false; _rig.KeyedBy = false; } }
    public void PowerOn() { lock (_rig.Sync) _rig.PoweredOff = false; }

    public void GoAway()
    {
        var h = _http;
        _http = null;
        try { h?.Abort(); } catch { }
    }

    public void Listen()
    {
        var h = new HttpListener();
        h.Prefixes.Add($"http://127.0.0.1:{Port}/");
        h.Start();
        _http = h;
        _ = ServeAsync(h);
    }

    public void Dispose()
    {
        _cts.Cancel();
        GoAway();
    }

    private async Task ServeAsync(HttpListener h)
    {
        while (h.IsListening)
        {
            HttpListenerContext ctx;
            try { ctx = await h.GetContextAsync(); }
            catch { return; }
            _ = Task.Run(async () =>
            {
                try
                {
                    string body;
                    using (var r = new StreamReader(ctx.Request.InputStream, Encoding.UTF8)) body = await r.ReadToEndAsync();
                    string answer = Answer(body);
                    byte[] bytes = Encoding.UTF8.GetBytes(answer);
                    ctx.Response.ContentType = "text/xml";
                    ctx.Response.ContentLength64 = bytes.Length;
                    await ctx.Response.OutputStream.WriteAsync(bytes);
                    ctx.Response.Close();
                }
                catch { }
            });
        }
    }

    private static string Value(string inner) =>
        $"<?xml version=\"1.0\"?>\r\n<methodResponse><params><param>\r\n\t<value>{inner}</value>\r\n</param></params></methodResponse>\r\n";

    private static string Fault(string text) =>
        "<?xml version=\"1.0\"?><methodResponse><fault><value><struct><member><name>faultCode</name><value><i4>-1</i4></value></member>"
        + $"<member><name>faultString</name><value>{SecurityElement.Escape(text)}</value></member></struct></value></fault></methodResponse>";

    private string Answer(string body)
    {
        var doc = XDocument.Parse(body);
        string method = doc.Root?.Element("methodName")?.Value ?? "";
        var arg = doc.Root?.Element("params")?.Element("param")?.Element("value")?.Elements().FirstOrDefault();
        lock (_rig.Sync)
        {
            Received.Add(arg is null ? method : $"{method} {arg.Value}");
            bool online = !_rig.PoweredOff;
            switch (method)
            {
                case "rig.get_xcvr":
                    return Value(online ? Xcvr : "");
                case "rig.get_modes":
                    if (!online) return Value("");
                    return Value("<array><data>" + string.Concat(ModeNames.Select(m => $"<value>{m}</value>")) + "</data></array>");
                case "rig.get_vfo":
                    return Value(online ? _rig.Vfo.ToString(CultureInfo.InvariantCulture) : "14070000");
                case "rig.get_mode":
                    return Value(online ? Name(_rig.Mode) : "USB");
                case "rig.get_ptt":
                    return Value($"<i4>{(_rig.Ptt ? 1 : 0)}</i4>");
                case "rig.set_vfo" when arg?.Name.LocalName == "double":
                    if (!online) return Value("<i4>0</i4>");
                    long hz = (long)double.Parse(arg.Value, CultureInfo.InvariantCulture);
                    _rig.Set("set_vfo " + hz, () => _rig.Vfo = hz);
                    return Value("");
                case "rig.set_mode" when arg is not null:
                    if (!online) return Value("<i4>0</i4>");
                    if (!ModeNames.Contains(arg.Value)) return Value("");
                    var mode = FlrigModes.Classify(arg.Value);
                    _rig.Set("set_mode " + arg.Value, () => _rig.Mode = mode);
                    return Value("<i4>1</i4>");
                case "rig.set_ptt" when arg?.Name.LocalName is "i4" or "int":
                    if (!online) return Value("<i4>0</i4>");
                    _rig.KeyByCommand("set_ptt " + arg.Value, arg.Value != "0");
                    return Value("");
                default:
                    _rig.Strange.Add(method);
                    return Fault($"No such method: {method}");
            }
        }
    }

    private string Name(RigMode mode) => FlrigModes.NameFor(mode, ModeNames) ?? "USB";
}

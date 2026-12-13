// SPDX-License-Identifier: GPL-2.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using System.Globalization;
using System.Net.Http;
using System.Security;
using System.Text;
using System.Xml.Linq;

namespace SimpleHPSDR.Server;

/// <summary>
/// A rig behind flrig, controlled through flrig's XML-RPC server (port 12345 as delivered). flrig
/// keeps the rig's serial port and knows its command set; this link only talks to flrig.
///
/// What flrig's server does, from its source (<c>src/server/xml_server.cxx</c>):
/// - With no rig connected, <c>rig.get_xcvr</c> answers "" and <c>rig.get_vfo</c> a made-up
///   14070000. So the rig's name is asked before and after every read of the frequency, and a
///   read made while it was "" is not taken.
/// - <c>rig.get_vfo</c> and <c>rig.get_mode</c> answer from flrig's own state (the VFO in use), at once.
/// - <c>rig.set_mode</c> takes only the names in <c>rig.get_modes</c>, which are the rig's own
///   ("USB-D", "DATA-U", "PKT-U", "CW-R", "RTTY-R"…): the name to send is picked from that list.
/// - <c>rig.set_ptt</c> keys with flrig's own PTT setting (CAT, RTS, DTR…) and waits up to a
///   second for the rig to say it did. flrig has no separate "data input" keying.
///
/// The methods called are a fixed few; <see cref="IsAllowed"/> refuses everything else.
/// </summary>
internal sealed class FlrigRigLink : PolledRigLink
{
    public const string KindName = "flrig";
    /// <summary>flrig's XML-RPC port as delivered.</summary>
    public const int DefaultPort = 12345;
    internal const int CallTimeoutMs = 3000;        // rig.set_ptt waits up to a second for the rig

    private readonly string _host;
    private readonly int _port;
    private HttpClient? _http;
    private string? _model;
    private List<string> _modes = [];

    public FlrigRigLink(RigLinkSettings settings, ILogger log) : base(settings, log)
    {
        _host = settings.Host;
        _port = settings.FlrigPort;
    }

    public override string Kind => KindName;
    protected override string Where => $"flrig at {FormatHost(_host)}:{_port}";

    private static string FormatHost(string host) =>
        host.Contains(':') && !host.StartsWith('[') ? $"[{host}]" : host;

    private Uri Url => new($"http://{FormatHost(_host)}:{_port}/RPC2");

    protected override async Task OpenAsync(CancellationToken ct)
    {
        _http = new HttpClient(new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromMilliseconds(3000),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(10),
            UseProxy = false,
        })
        { Timeout = Timeout.InfiniteTimeSpan };
        // flrig answers this whether or not it has a rig: it is there.
        await CallAsync("rig.get_xcvr", null, ct).ConfigureAwait(false);
        Log.LogInformation("rig.link flrig connected to {Where}", Where);
    }

    protected override ValueTask CloseAsync()
    {
        try { _http?.Dispose(); } catch { }
        _http = null;
        return ValueTask.CompletedTask;
    }

    // ---- XML-RPC -------------------------------------------------------------------------------

    /// <summary>The only calls this link makes. Keying (rig.set_ptt) only from the keying path, and
    /// keying on only when the operator allowed it.</summary>
    internal static bool IsAllowed(string method, object? arg, bool key, bool keyAllowed)
    {
        if (key) return method == "rig.set_ptt" && arg is int v && (v == 0 || (v == 1 && keyAllowed));
        return method switch
        {
            "rig.get_xcvr" or "rig.get_modes" or "rig.get_ptt" or "rig.get_vfo" or "rig.get_mode" => arg is null,
            "rig.set_vfo" => arg is double hz && hz > 0 && hz == Math.Floor(hz),
            "rig.set_mode" => arg is string { Length: > 0 and <= 16 } m && m.All(c => c is >= ' ' and <= '~'),
            _ => false,
        };
    }

    internal static string Request(string method, object? arg)
    {
        string param = arg switch
        {
            null => "",
            int i => $"<param><value><i4>{i.ToString(CultureInfo.InvariantCulture)}</i4></value></param>",
            double d => $"<param><value><double>{d.ToString("0", CultureInfo.InvariantCulture)}</double></value></param>",
            string s => $"<param><value><string>{SecurityElement.Escape(s)}</string></value></param>",
            _ => throw new ArgumentException("unsupported argument", nameof(arg)),
        };
        return $"<?xml version=\"1.0\"?><methodCall><methodName>{method}</methodName><params>{param}</params></methodCall>";
    }

    private async Task<XElement?> CallAsync(string method, object? arg, CancellationToken ct, bool key = false)
    {
        if (!IsAllowed(method, arg, key, KeyAllowed))
            throw new InvalidOperationException($"The rig link does not call \"{method}\".");
        var http = _http ?? throw new IOException("not connected");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(CallTimeoutMs);
        string body;
        try
        {
            using var content = new StringContent(Request(method, arg), Encoding.UTF8, "text/xml");
            using var response = await http.PostAsync(Url, content, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new IOException($"flrig answered HTTP {(int)response.StatusCode}");
            body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"flrig did not answer {method} in time");
        }
        if (Log.IsEnabled(LogLevel.Trace)) Log.LogTrace("rig.link flrig {Method}({Arg}) -> {Body}", method, arg, body);
        return ParseResponse(body, method);
    }

    /// <summary>The result's &lt;value&gt;, or null for a method that returns nothing. A fault is a refusal.</summary>
    internal static XElement? ParseResponse(string body, string method)
    {
        XDocument doc;
        try { doc = XDocument.Parse(body); }
        catch (Exception ex) { throw new IOException($"flrig's answer to {method} is not XML-RPC: {ex.Message}"); }
        var root = doc.Root;
        if (root?.Element("fault") is { } fault)
        {
            string text = fault.Descendants("member")
                .FirstOrDefault(m => (string?)m.Element("name") == "faultString")?.Element("value") is { } v ? Text(v) : "a fault";
            throw new RigRefusedException($"{method}: {text}");
        }
        return root?.Element("params")?.Element("param")?.Element("value");
    }

    /// <summary>A scalar value's text: &lt;value&gt;x&lt;/value&gt; is a string too.</summary>
    internal static string Text(XElement? value)
    {
        if (value is null) return "";
        var typed = value.Elements().FirstOrDefault();
        return (typed ?? value).Value.Trim();
    }

    private static List<string> Strings(XElement? value) =>
        value?.Element("array")?.Element("data")?.Elements("value").Select(Text).Where(s => s.Length > 0).ToList() ?? [];

    // ---- the rig -------------------------------------------------------------------------------

    // flrig with no rig answers made-up values: nothing it says then is taken.
    private async Task OnlineAsync(CancellationToken ct)
    {
        string name = Text(await CallAsync("rig.get_xcvr", null, ct).ConfigureAwait(false));
        if (name.Length == 0)
            throw new RigAnswerException(RigLinkState.NotAnswering,
                $"{Where} has no rig connected. Start its connection in flrig (Config > Setup > Transceiver, Init).");
        _model = name;
    }

    protected override async Task<RigIdentity> IdentifyAsync(CancellationToken ct)
    {
        await OnlineAsync(ct).ConfigureAwait(false);
        _modes = Strings(await CallAsync("rig.get_modes", null, ct).ConfigureAwait(false));
        return new RigIdentity(_model, FlrigModes.HasDataModes(_modes));
    }

    protected override async Task<bool> ReadTransmittingAsync(CancellationToken ct)
    {
        await OnlineAsync(ct).ConfigureAwait(false);
        string ptt = Text(await CallAsync("rig.get_ptt", null, ct).ConfigureAwait(false));
        return ptt is not ("" or "0");
    }

    protected override async Task<(long Hz, RigMode Mode)> ReadFrequencyAndModeAsync(CancellationToken ct)
    {
        string f = Text(await CallAsync("rig.get_vfo", null, ct).ConfigureAwait(false));
        string m = Text(await CallAsync("rig.get_mode", null, ct).ConfigureAwait(false));
        // The rig may have gone away between: its made-up 14070000 is not taken.
        await OnlineAsync(ct).ConfigureAwait(false);
        long hz = double.TryParse(f, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? (long)Math.Round(d) : 0;
        return (hz, FlrigModes.Classify(m));
    }

    protected override async Task<bool> SetModeAsync(RigMode mode, CancellationToken ct)
    {
        if (FlrigModes.NameFor(mode, _modes) is not { } name) return false;
        await CallAsync("rig.set_mode", name, ct).ConfigureAwait(false);
        return true;
    }

    protected override Task SetFrequencyAsync(long hz, CancellationToken ct) =>
        CallAsync("rig.set_vfo", (double)hz, ct);

    protected override Task KeyAsync(bool on, bool data, CancellationToken ct) =>
        CallAsync("rig.set_ptt", on ? 1 : 0, ct, key: true);
}

/// <summary>flrig's mode names, which are each rig's own, against <see cref="RigMode"/>.</summary>
internal static class FlrigModes
{
    /// <summary>What a mode name means. Names flrig uses across its rigs: "USB-D", "D-USB", "DATA-U", "PKT-U",
    /// "DIGU", "LSB-D1", "DATA" (upper, the K3's), "DATA-R" (lower), "CW-R", "CW-L" (reverse), "CW-U",
    /// "RTTY", "RTTY-R", "FSK-R", "FM-N", "AM(Sync)"…</summary>
    internal static RigMode Classify(string name)
    {
        string n = name.Trim().ToUpperInvariant().Replace(" ", "");
        if (n.Length == 0) return RigMode.Unknown;
        // PSK on its own is a Yaesu's PSK31 mode, not a plain data sideband.
        if (n is "C4FM" or "DV" or "DV-R" or "DSB" or "DRM" or "SPEC" or "SSB" or "NONE" or "N/A" or "PSK" or "PKT") return RigMode.Unknown;
        if (n.StartsWith("CW", StringComparison.Ordinal) || n is "LCW" or "UCW" or "A1A")
            return n is "LCW" || n.StartsWith("CWR", StringComparison.Ordinal) || n.StartsWith("CWL", StringComparison.Ordinal)
                || n.Contains("-R") || n.EndsWith("NR", StringComparison.Ordinal) || n.Contains("-L") || n.Contains("LSB")
                ? RigMode.CwR : RigMode.Cw;
        if (n.StartsWith("RTTY", StringComparison.Ordinal) || n.StartsWith("FSK", StringComparison.Ordinal))
            return n.Contains("-R") || n.Contains("-U") || n.Contains("(U)") ? RigMode.FskR : RigMode.Fsk;
        bool data = n.Contains("DATA") || n.Contains("PKT") || n.StartsWith("DIG", StringComparison.Ordinal)
            || n.StartsWith("USER", StringComparison.Ordinal) || n.StartsWith("PSK", StringComparison.Ordinal)
            || n.StartsWith("D-", StringComparison.Ordinal) || System.Text.RegularExpressions.Regex.IsMatch(n, @"-D\d?$");
        if (data)
        {
            if (n.Contains("FM")) return RigMode.DataFm;
            if (n.Contains("AM")) return RigMode.DataAm;
            bool lower = n.Contains("LSB") || n.EndsWith("-L", StringComparison.Ordinal) || n.Contains("(L)")
                || n == "DIGL" || n.EndsWith("-R", StringComparison.Ordinal);
            return lower ? RigMode.DataLsb : RigMode.DataUsb;
        }
        // "LSB-N", "USB-W": a sideband with a filter width.
        if (n.StartsWith("LSB", StringComparison.Ordinal)) return RigMode.Lsb;
        if (n.StartsWith("USB", StringComparison.Ordinal)) return RigMode.Usb;
        if (n.Contains("FM")) return RigMode.Fm;
        if (n.Contains("AM") || n is "SAH" or "SAL" or "H3E") return RigMode.Am;
        return RigMode.Unknown;
    }

    /// <summary>The rig has data sidebands of both kinds.</summary>
    internal static bool HasDataModes(IReadOnlyList<string> modes) =>
        modes.Count == 0 || (modes.Any(m => Classify(m) == RigMode.DataLsb) && modes.Any(m => Classify(m) == RigMode.DataUsb));

    /// <summary>The name to send for <paramref name="mode"/>: the shortest of the rig's names for it ("FM" before
    /// "FM-N", "USB-D" before "USB-D2"). A DATA mode the rig doesn't have goes as its plain mode, CW-R as CW.
    /// Null: nothing to send.</summary>
    internal static string? NameFor(RigMode mode, IReadOnlyList<string> modes)
    {
        if (modes.Count == 0)
            return mode switch
            {
                RigMode.Lsb => "LSB",
                RigMode.Usb => "USB",
                RigMode.Cw => "CW",
                RigMode.Am => "AM",
                RigMode.Fm => "FM",
                _ => null,
            };
        string? best = null;
        foreach (string m in modes)
            if (Classify(m) == mode && FlrigRigLink.IsAllowed("rig.set_mode", m, false, false) && (best is null || m.Length < best.Length))
                best = m;
        if (best is not null) return best;
        return mode switch
        {
            RigMode.DataLsb or RigMode.DataUsb or RigMode.DataFm or RigMode.DataAm => NameFor(RigModeMap.Plain(mode), modes),
            RigMode.CwR => NameFor(RigMode.Cw, modes),
            _ => null,
        };
    }
}

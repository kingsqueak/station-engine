// SPDX-License-Identifier: GPL-2.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using System.Globalization;
using System.Net.Sockets;
using System.Text;

namespace SimpleHPSDR.Server;

/// <summary>
/// A rig through Hamlib's rigctld, which knows the command sets of nearly every rig (Icom, Yaesu,
/// Elecraft, Kenwood and the rest). Two kinds:
/// - "hamlib": this engine starts rigctld itself, with the rig model and serial port from the Rig
///   page, on a local port, and stops it when the link stops. rigctld runs only while the link does.
/// - "rigctld": a rigctld someone else runs, at a host and port (4532 is its own default).
///
/// rigctld is spoken to in its extended protocol: each command goes as <c>+cmd</c> and its answer
/// ends with <c>RPRT n</c>, so the end of every answer is known and an error names its cause.
/// The commands sent are a fixed few: <c>\chk_vfo</c>, <c>\dump_caps</c>, <c>\get_powerstat</c>,
/// <c>M ?</c>, <c>t</c>, <c>f</c>, <c>m</c>, <c>F hz</c>, <c>M mode -1</c> (or <c>0</c> for an old
/// rigctld), and from the keying path only <c>T 0</c>, <c>T 1</c> and <c>T 3</c> (Hamlib's "PTT from
/// the data input"). <see cref="IsAllowed"/> refuses everything else.
/// </summary>
internal sealed class HamlibRigLink : PolledRigLink
{
    public const string KindName = "hamlib";
    public const string NetKindName = "rigctld";
    /// <summary>rigctld's own default port.</summary>
    public const int DefaultPort = 4532;

    internal const int ConnectTimeoutMs = 3000;
    internal const int AnswerTimeoutMs = 6000;      // rigctld's own retries to a slow rig come first
    internal const int StartWaitMs = 10_000;        // a rigctld started here opening its rig

    private readonly bool _startHere;
    private readonly string _host;
    private readonly int _port;
    private readonly RigctldRunner? _runner;
    private readonly string _rigPort;

    private TcpClient? _tcp;
    private NetworkStream? _stream;
    private readonly byte[] _buf = new byte[4096];
    private readonly StringBuilder _acc = new();
    private bool _vfoMode;
    private string _passband = "-1";
    private bool _desynced;             // a command timed out: its answer may still come, so nothing more is asked
    private bool _noDataKey;
    private bool _noPttRead, _pttCommanded;
    private HashSet<string>? _modes;
    private string? _model;

    public HamlibRigLink(RigLinkSettings settings, ILogger log, RigctldRunner? runner = null) : base(settings, log)
    {
        _startHere = settings.Kind == KindName;
        _rigPort = settings.Port;
        if (_startHere)
        {
            _host = "127.0.0.1";
            _port = 0;
            _runner = runner ?? new RigctldRunner(settings, log);
        }
        else
        {
            _host = settings.Host;
            _port = settings.RigctldPort;
        }
    }

    public override string Kind => _startHere ? KindName : NetKindName;

    protected override string Where => _startHere
        ? (_rigPort.Length > 0 ? $"rigctld on {_rigPort}" : "rigctld")
        : $"rigctld at {FormatHost(_host)}:{_port}";

    private static string FormatHost(string host) =>
        host.Contains(':') && !host.StartsWith('[') ? $"[{host}]" : host;

    // ---- the connection ------------------------------------------------------------------------

    protected override async Task OpenAsync(CancellationToken ct)
    {
        _vfoMode = false;
        _desynced = false;
        _noPttRead = false;
        _passband = "-1";
        _acc.Clear();
        if (_runner is not null)
        {
            int port = await _runner.StartAsync(ct).ConfigureAwait(false);
            // rigctld listens once it has opened the rig, which can take a few seconds.
            long until = Environment.TickCount64 + StartWaitMs;
            while (true)
            {
                try
                {
                    await ConnectAsync("127.0.0.1", port, ct).ConfigureAwait(false);
                    break;
                }
                catch (Exception ex) when (ex is SocketException or TimeoutException && !ct.IsCancellationRequested)
                {
                    if (_runner.HasExited) throw new IOException(_runner.WhyStopped());
                    if (Environment.TickCount64 > until) throw new IOException("rigctld did not start listening. " + _runner.LastWords());
                    await Task.Delay(200, ct).ConfigureAwait(false);
                }
            }
        }
        else
        {
            await ConnectAsync(_host, _port, ct).ConfigureAwait(false);
        }

        // rigctld started with --vfo wants a VFO in every command; asked first, in its plain protocol.
        string answer = (await RoundTripAsync("\\chk_vfo", extended: false, ct).ConfigureAwait(false)).Trim();
        _vfoMode = answer is "1" or "CHKVFO 1";
    }

    private async Task ConnectAsync(string host, int port, CancellationToken ct)
    {
        var tcp = new TcpClient { NoDelay = true };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ConnectTimeoutMs);
        try
        {
            await tcp.ConnectAsync(host, port, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            tcp.Dispose();
            throw new TimeoutException("no answer to the connection");
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
        _tcp = tcp;
        _stream = tcp.GetStream();
    }

    protected override async ValueTask CloseAsync()
    {
        try { _tcp?.Dispose(); } catch { }
        _tcp = null;
        _stream = null;
        if (_runner is not null) await _runner.StopAsync().ConfigureAwait(false);
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync().ConfigureAwait(false);
        // Whatever became of the loop, rigctld does not outlive the link.
        if (_runner is not null) await _runner.StopAsync().ConfigureAwait(false);
    }

    protected override string Describe(Exception ex)
    {
        // For a rigctld started here, what it said as it gave up says more than the socket does.
        if (_runner is not null && ex is IOException or SocketException or EndOfStreamException
            && _runner.LastWords() is { Length: > 0 } words)
            return ex is IOException io && io.Message.StartsWith("rigctld", StringComparison.Ordinal)
                ? io.Message
                : "rigctld can't use the rig: " + words;
        return DescribeSocket(ex);
    }

    // ---- commands ------------------------------------------------------------------------------

    /// <summary>The only commands this link writes (without the VFO rigctld's --vfo mode adds). Keying
    /// commands only from the keying path, and keying on only when the operator allowed it.</summary>
    internal static bool IsAllowed(string command, bool key, bool keyAllowed)
    {
        if (key) return command is "T 0" || (keyAllowed && command is "T 1" or "T 3");
        if (command is "\\chk_vfo" or "\\dump_caps" or "\\get_powerstat" or "M ?" or "t" or "f" or "m") return true;
        if (command.StartsWith("F ", StringComparison.Ordinal))
            return long.TryParse(command.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out long hz) && hz > 0;
        if (command.StartsWith("M ", StringComparison.Ordinal))
        {
            string[] parts = command.Split(' ');
            return parts.Length == 3 && parts[1].Length > 0 && parts[1].All(c => c is >= 'A' and <= 'Z')
                && parts[2] is "-1" or "0";
        }
        return false;
    }

    // A command, with the VFO in --vfo mode, as rigctld wants it.
    private string WithVfo(string command)
    {
        if (!_vfoMode || command.StartsWith('\\') || command == "M ?") return command;
        int space = command.IndexOf(' ');
        return space < 0 ? command + " currVFO" : command[..space] + " currVFO" + command[space..];
    }

    // One command in the extended protocol: its "Key: value" lines. An error answer is thrown, as the rig
    // not answering (the link waits for it) or as a refusal of this one command.
    private async Task<Dictionary<string, string>> AskAsync(string command, CancellationToken ct, bool key = false)
    {
        if (!IsAllowed(command, key, KeyAllowed))
            throw new InvalidOperationException($"The rig link does not send \"{command}\".");
        string answer = await RoundTripAsync("+" + WithVfo(command), extended: true, ct).ConfigureAwait(false);
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int rprt = 0;
        var lines = answer.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        foreach (string raw in lines)
        {
            string line = raw.TrimEnd('\r');
            if (line.StartsWith("RPRT ", StringComparison.Ordinal))
            {
                int.TryParse(line.AsSpan(5), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out rprt);
                continue;
            }
            int colon = line.IndexOf(':');
            if (colon > 0) values[line[..colon].Trim()] = line[(colon + 1)..].Trim();
            else values[""] = line.Trim();       // a bare line: M ?'s list of modes
        }
        if (rprt != 0) throw Error(rprt, command);
        return values;
    }

    // Hamlib's error numbers (rig.h, enum rig_errcode_e).
    private Exception Error(int rprt, string command) => -rprt switch
    {
        20 => new RigAnswerException(RigLinkState.PoweredOff, "The rig is switched off."),
        5 => new RigAnswerException(RigLinkState.NotAnswering, $"{Where}: the rig does not answer (time-out). Is it switched on, and is the speed right?"),
        6 => new RigAnswerException(RigLinkState.NotAnswering, $"{Where}: input/output error talking to the rig."),
        8 or 10 => new RigAnswerException(RigLinkState.NotAnswering, $"{Where}: the rig's answers make no sense (wrong rig model or speed?)."),
        13 or 14 => new RigAnswerException(RigLinkState.NotAnswering, $"{Where}: the rig's bus is busy or failing."),
        _ => new RigRefusedException($"{command}: {ErrorName(-rprt)}", rprt),
    };

    private static string ErrorName(int code) => code switch
    {
        1 => "invalid parameter",
        2 => "invalid configuration",
        4 => "not implemented",
        7 => "internal Hamlib error",
        9 => "refused by the rig",
        11 => "not available on this rig",
        12 => "not targetable",
        15 => "invalid argument",
        16 => "invalid VFO",
        17 => "out of range",
        _ => $"error {code}",
    };

    private async Task<string> RoundTripAsync(string line, bool extended, CancellationToken ct)
    {
        var stream = _stream ?? throw new IOException("not connected");
        // After a time-out the answer to that command may still arrive and be taken for the next one's (an unkey's
        // "RPRT 0"): the connection is not used again. An owed unkey goes first on the next one.
        if (_desynced) throw new IOException("rigctld stopped answering in step");
        if (Log.IsEnabled(LogLevel.Trace)) Log.LogTrace("rig.link rigctld > {Cmd}", line);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(AnswerTimeoutMs);
        try
        {
            await stream.WriteAsync(Encoding.ASCII.GetBytes(line + "\n"), timeout.Token).ConfigureAwait(false);
            while (true)
            {
                string text = _acc.ToString();
                int end = extended ? EndOfReport(text) : text.IndexOf('\n') + 1;
                if (end > 0)
                {
                    _acc.Remove(0, end);
                    if (Log.IsEnabled(LogLevel.Trace)) Log.LogTrace("rig.link rigctld < {Answer}", text[..end].TrimEnd());
                    return text[..end];
                }
                int n = await stream.ReadAsync(_buf, timeout.Token).ConfigureAwait(false);
                if (n <= 0) throw new EndOfStreamException();
                _acc.Append(Encoding.ASCII.GetString(_buf, 0, n));
                if (_acc.Length > 256 * 1024) throw new IOException("rigctld's answer is far too long");
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _desynced = true;
            throw new TimeoutException($"rigctld did not answer \"{line}\" in time");
        }
        catch (OperationCanceledException)
        {
            _desynced = true;       // cancelled mid-answer: the same
            throw;
        }
    }

    // The end of the answer: just past its "RPRT n" line. 0 while it hasn't come.
    private static int EndOfReport(string text)
    {
        int start = 0;
        while (start < text.Length)
        {
            int nl = text.IndexOf('\n', start);
            if (nl < 0) return 0;
            if (string.CompareOrdinal(text, start, "RPRT ", 0, 5) == 0) return nl + 1;
            start = nl + 1;
        }
        return 0;
    }

    // ---- the rig -------------------------------------------------------------------------------

    protected override async Task<RigIdentity> IdentifyAsync(CancellationToken ct)
    {
        if (_model is null)
        {
            try
            {
                var caps = await AskAsync("\\dump_caps", ct).ConfigureAwait(false);
                string? mfg = caps.GetValueOrDefault("Mfg name");
                string? model = caps.GetValueOrDefault("Model name");
                _model = model is { Length: > 0 }
                    ? (mfg is { Length: > 0 } && mfg != "Hamlib" && !model.StartsWith(mfg, StringComparison.OrdinalIgnoreCase) ? $"{mfg} {model}" : model)
                    : null;
            }
            catch (RigRefusedException) { }
        }
        try
        {
            var power = await AskAsync("\\get_powerstat", ct).ConfigureAwait(false);
            if (power.GetValueOrDefault("Power Status") is "0" or "2")
                throw new RigAnswerException(RigLinkState.PoweredOff, "The rig is switched off.");
        }
        catch (RigRefusedException) { /* a rig that can't say: it answers the reads below or it doesn't */ }
        if (_modes is null)
        {
            try
            {
                var list = await AskAsync("M ?", ct).ConfigureAwait(false);
                string all = string.Join(' ', list.Where(kv => kv.Key is "" or "set_mode").Select(kv => kv.Value));
                _modes = new HashSet<string>(all.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(m => m != "?"), StringComparer.Ordinal);
            }
            catch (RigRefusedException) { _modes = []; }
        }
        return new RigIdentity(_model, DataModes(_modes));
    }

    // A rig whose list has no packet sidebands: the engine's DIGL and DIGU go with its plain ones.
    internal static bool DataModes(IReadOnlySet<string>? modes) =>
        modes is null || modes.Count == 0 || (modes.Contains("PKTLSB") && modes.Contains("PKTUSB"));

    protected override async Task<bool> ReadTransmittingAsync(CancellationToken ct)
    {
        if (_noPttRead) return _pttCommanded;
        try
        {
            var v = await AskAsync("t", ct).ConfigureAwait(false);
            return v.GetValueOrDefault("PTT") is { } ptt && ptt != "0";
        }
        catch (RigRefusedException ex) when (ex.Code is -4 or -11)
        {
            // A rig that can't report it (not implemented, not available): what was last commanded from here. A
            // key pressed at the rig is then not seen, and the receiver is not muted for it.
            Log.LogInformation("rig.link rigctld the rig can't report its transmit state ({Why}): only keying from here is known", ex.Message);
            _noPttRead = true;
            return _pttCommanded;
        }
    }

    protected override async Task<(long Hz, RigMode Mode)> ReadFrequencyAndModeAsync(CancellationToken ct)
    {
        var f = await AskAsync("f", ct).ConfigureAwait(false);
        long hz = double.TryParse(f.GetValueOrDefault("Frequency"), NumberStyles.Float, CultureInfo.InvariantCulture, out double d)
            ? (long)Math.Round(d) : 0;
        var m = await AskAsync("m", ct).ConfigureAwait(false);
        return (hz, ModeFromToken(m.GetValueOrDefault("Mode") ?? ""));
    }

    protected override async Task<bool> SetModeAsync(RigMode mode, CancellationToken ct)
    {
        if (TokenFor(mode, _modes) is not { } token) return false;
        try
        {
            await AskAsync($"M {token} {_passband}", ct).ConfigureAwait(false);
        }
        catch (RigRefusedException ex) when (_passband == "-1" && ex.Code is -1 or -4)
        {
            // An older rigctld with no "keep the passband": the mode's normal one.
            _passband = "0";
            await AskAsync($"M {token} 0", ct).ConfigureAwait(false);
        }
        return true;
    }

    protected override Task SetFrequencyAsync(long hz, CancellationToken ct) =>
        AskAsync($"F {hz.ToString(CultureInfo.InvariantCulture)}", ct);

    protected override async Task KeyAsync(bool on, bool data, CancellationToken ct)
    {
        if (!on)
        {
            _pttCommanded = false;
            await AskAsync("T 0", ct, key: true).ConfigureAwait(false);
            return;
        }
        _pttCommanded = true;
        if (data && !_noDataKey)
        {
            try
            {
                await AskAsync("T 3", ct, key: true).ConfigureAwait(false);
                return;
            }
            catch (RigRefusedException ex)
            {
                Log.LogInformation("rig.link rigctld the rig refused PTT from its data input ({Why}): keying with T 1", ex.Message);
                _noDataKey = true;
            }
        }
        await AskAsync("T 1", ct, key: true).ConfigureAwait(false);
    }

    // ---- modes ---------------------------------------------------------------------------------

    /// <summary>A Hamlib mode token as a rig mode.</summary>
    internal static RigMode ModeFromToken(string token) => token.Trim().ToUpperInvariant() switch
    {
        "LSB" or "ECSSLSB" => RigMode.Lsb,
        "USB" or "ECSSUSB" => RigMode.Usb,
        "CW" => RigMode.Cw,
        "CWR" => RigMode.CwR,
        "RTTY" => RigMode.Fsk,
        "RTTYR" => RigMode.FskR,
        "AM" or "AMN" or "AMS" or "SAM" or "SAL" or "SAH" => RigMode.Am,
        "FM" or "FMN" or "WFM" => RigMode.Fm,
        "PKTLSB" => RigMode.DataLsb,
        "PKTUSB" => RigMode.DataUsb,
        "PKTFM" or "PKTFMN" => RigMode.DataFm,
        "PKTAM" or "PKTAMN" => RigMode.DataAm,
        _ => RigMode.Unknown,
    };

    /// <summary>The token to send for a mode; null when the rig's list says it has no such mode.</summary>
    internal static string? TokenFor(RigMode mode, IReadOnlySet<string>? offered)
    {
        string? token = mode switch
        {
            RigMode.Lsb => "LSB",
            RigMode.Usb => "USB",
            RigMode.Cw => "CW",
            RigMode.CwR => "CWR",
            RigMode.Fsk => "RTTY",
            RigMode.FskR => "RTTYR",
            RigMode.Am => "AM",
            RigMode.Fm => "FM",
            RigMode.DataLsb => "PKTLSB",
            RigMode.DataUsb => "PKTUSB",
            RigMode.DataFm => "PKTFM",
            RigMode.DataAm => "PKTAM",
            _ => null,
        };
        if (token is null) return null;
        if (offered is null || offered.Count == 0 || offered.Contains(token)) return token;
        // Not in the list: a DATA mode goes as its plain mode, CW-R as CW; anything else is not sent.
        return mode switch
        {
            RigMode.DataLsb or RigMode.DataUsb or RigMode.DataFm or RigMode.DataAm => TokenFor(RigModeMap.Plain(mode), offered),
            RigMode.CwR when offered.Contains("CW") => "CW",
            _ => null,
        };
    }
}

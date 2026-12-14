// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using System.Buffers.Binary;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;

namespace SimpleHPSDR.IqSources.Rtl;

/// <summary>
/// An RTL-SDR on another computer, served by <c>rtl_tcp</c> (osmocom's, or RTL-SDR Blog's). Its
/// "serial" is the server's address, "host:port".
///
/// The protocol (osmocom librtlsdr, src/rtl_tcp.c): the server greets with twelve bytes ("RTL0",
/// the tuner type and its number of gains, big-endian), then sends unsigned 8-bit I/Q without
/// framing; the client sends five-byte commands (an opcode, then the argument big-endian) that
/// are never answered. The server serves one client at a time: a second one is not greeted
/// until the first leaves. The gain values are not sent, only their number, so they come from
/// librtlsdr's table for the tuner. An R828D is taken for a Blog V4, which upconverts HF itself.
/// </summary>
public sealed class RtlTcpSource : RtlSourceBase
{
    public const string FamilyName = "rtl_tcp";
    public const int DefaultPort = 1234;
    internal static readonly TimeSpan ConnectTime = TimeSpan.FromSeconds(3);
    /// <summary>The server's stream carries samples at its old rate for a moment after a rate command.</summary>
    internal static readonly TimeSpan RateSettle = TimeSpan.FromMilliseconds(400);

    // The socket's receive buffer and the server's own queue hold more than librtlsdr's buffers do.
    protected override TimeSpan GainSettle => TimeSpan.FromMilliseconds(700);

    internal enum Cmd : byte
    {
        Freq = 0x01, SampleRate = 0x02, GainMode = 0x03, Gain = 0x04, Ppm = 0x05,
        RtlAgc = 0x08, DirectSampling = 0x09, BiasTee = 0x0e,
    }

    private readonly object _write = new();
    private TcpClient? _client;
    private NetworkStream? _stream;
    private Thread? _reader;

    public RtlTcpSource(ILogger log) : base(log) { }

    public override string Family => FamilyName;

    public override IReadOnlyList<IqRadioInfo> Radios() =>
        Radio is { } r ? [r] : Serial is { } s && NormalizeAddress(s) is { } a ? [new IqRadioInfo(FamilyName, "rtl_tcp server", a)] : [];

    /// <summary>"host:port" from what the operator typed ("pi.local", "rtl_tcp://10.0.0.5:1234", "[::1]:1235");
    /// null when it is not an address.</summary>
    public static string? NormalizeAddress(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string t = text.Trim();
        foreach (string scheme in new[] { "rtl_tcp://", "rtltcp://", "tcp://" })
            if (t.StartsWith(scheme, StringComparison.OrdinalIgnoreCase)) t = t[scheme.Length..];
        t = t.TrimEnd('/');
        string host;
        int port = DefaultPort;
        if (t.StartsWith('['))
        {
            int close = t.IndexOf(']');
            if (close < 2) return null;
            host = t[1..close];
            string rest = t[(close + 1)..];
            if (rest.Length > 0 && (!rest.StartsWith(':') || !int.TryParse(rest[1..], out port))) return null;
            host = "[" + host + "]";
        }
        else
        {
            int colon = t.LastIndexOf(':');
            if (colon >= 0 && t.IndexOf(':') == colon)
            {
                host = t[..colon];
                if (!int.TryParse(t[(colon + 1)..], out port)) return null;
            }
            else if (colon >= 0) return null;     // a bare IPv6 address needs brackets
            else host = t;
        }
        if (host.Length == 0 || port is < 1 or > 65535 || host.Any(char.IsWhiteSpace)) return null;
        return $"{host.ToLowerInvariant()}:{port}";
    }

    private static (string Host, int Port) Split(string address)
    {
        int colon = address.LastIndexOf(':');
        string host = address[..colon].Trim('[', ']');
        return (host, int.Parse(address[(colon + 1)..]));
    }

    protected override Opened OpenDevice(string? serial, bool onlyThis)
    {
        string address = NormalizeAddress(serial)
            ?? throw new InvalidOperationException($"Could not start the receiver: '{serial}' is not an rtl_tcp address (host:port).");
        var (host, port) = Split(address);
        var client = new TcpClient { NoDelay = true, ReceiveBufferSize = 1 << 20 };
        try
        {
            using (var cts = new CancellationTokenSource(ConnectTime))
            {
                try { client.ConnectAsync(host, port, cts.Token).AsTask().GetAwaiter().GetResult(); }
                catch (OperationCanceledException)
                {
                    throw new InvalidOperationException($"Could not start the receiver: no answer from the rtl_tcp server at {address}.");
                }
                catch (SocketException ex)
                {
                    throw new InvalidOperationException($"Could not start the receiver: the rtl_tcp server at {address} refused ({ex.SocketErrorCode}). Is rtl_tcp running there, with -a set to its address?");
                }
            }
            var stream = client.GetStream();
            stream.ReadTimeout = (int)ConnectTime.TotalMilliseconds;
            var greeting = new byte[12];
            try { stream.ReadExactly(greeting); }
            catch (IOException)
            {
                throw new InvalidOperationException($"Could not start the receiver: the rtl_tcp server at {address} did not greet. It serves one program at a time: close the other one.");
            }
            var (tuner, gainCount) = ParseGreeting(greeting)
                ?? throw new InvalidOperationException($"Could not start the receiver: {address} is not an rtl_tcp server (its greeting was not \"RTL0\").");
            stream.ReadTimeout = Timeout.Infinite;
            _client = client;
            _stream = stream;
            int[] gains = GainsFor(tuner);
            if (gainCount != gains.Length && gainCount > 0)
                _log.LogInformation("rtl_tcp {Address} reports {Count} gains for its {Tuner}; using librtlsdr's table of {Table}",
                    address, gainCount, TunerName(tuner), gains.Length);
            var info = new IqRadioInfo(FamilyName, $"RTL-SDR ({TunerName(tuner)}) over rtl_tcp", address);
            // A Blog V4 is an R828D, and the server's librtlsdr upconverts its HF. The protocol cannot say
            // whether the dongle has a bias T: the command is offered and a server without one ignores it.
            return new Opened(info, gains, tuner == RtlTuner.R828D, HasBiasT: true, TunerName(tuner));
        }
        catch
        {
            client.Dispose();
            _client = null;
            _stream = null;
            throw;
        }
    }

    internal static (RtlTuner Tuner, int Gains)? ParseGreeting(ReadOnlySpan<byte> g)
    {
        if (g.Length < 12 || g[0] != 'R' || g[1] != 'T' || g[2] != 'L' || g[3] != '0') return null;
        uint tuner = BinaryPrimitives.ReadUInt32BigEndian(g[4..]);
        uint gains = BinaryPrimitives.ReadUInt32BigEndian(g[8..]);
        var t = tuner <= 6 ? (RtlTuner)tuner : RtlTuner.Unknown;
        return (t, (int)Math.Min(gains, 1000));
    }

    internal static byte[] Frame(Cmd cmd, uint arg)
    {
        var f = new byte[5];
        f[0] = (byte)cmd;
        BinaryPrimitives.WriteUInt32BigEndian(f.AsSpan(1), arg);
        return f;
    }

    private void Send(Cmd cmd, uint arg)
    {
        var stream = _stream ?? throw new InvalidOperationException("rtl_tcp is not connected.");
        lock (_write) stream.Write(Frame(cmd, arg));
    }

    protected override void CloseDevice()
    {
        var client = _client;
        _client = null;
        _stream = null;
        client?.Dispose();
    }

    protected override void DeviceSetSampleRate(int hz)
    {
        Send(Cmd.SampleRate, (uint)hz);
        DiscardFor(RateSettle);
    }

    protected override void DeviceSetCenter(uint hz) => Send(Cmd.Freq, hz);
    protected override void DeviceSetDirectSampling(int mode) => Send(Cmd.DirectSampling, (uint)mode);

    protected override void DeviceSetTunerGain(int tenthsDb)
    {
        Send(Cmd.GainMode, 1);
        Send(Cmd.Gain, unchecked((uint)tenthsDb));
    }

    protected override void DeviceSetRtlAgc(bool on) => Send(Cmd.RtlAgc, on ? 1u : 0u);
    protected override void DeviceSetPpm(int ppm) => Send(Cmd.Ppm, unchecked((uint)ppm));
    protected override void DeviceSetBiasT(bool on) => Send(Cmd.BiasTee, on ? 1u : 0u);

    protected override void DeviceStartStream()
    {
        var stream = _stream ?? throw new InvalidOperationException("rtl_tcp is not connected.");
        DiscardFor(RateSettle);
        var flag = new StopFlag();
        var reader = new Thread(() => ReadLoop(stream, flag)) { IsBackground = true, Name = "rtl-tcp" };
        _readerStop = flag;
        _reader = reader;
        reader.Start();
    }

    // One per connection, so a reader that outlives its stop can't be revived by the next connection's start.
    private sealed class StopFlag { public volatile bool Set; }
    private StopFlag? _readerStop;

    private void ReadLoop(NetworkStream stream, StopFlag stop)
    {
        var buffer = new byte[65_536];
        string why = "the server closed the connection";
        try
        {
            while (!stop.Set)
            {
                int n = stream.Read(buffer);
                if (n <= 0 || stop.Set) break;
                OnRawBytes(buffer.AsSpan(0, n));
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException)
        {
            why = "the connection to the server was lost";
        }
        if (!stop.Set) OnStreamEnded(why);
    }

    protected override void DeviceStopStream()
    {
        var reader = _reader;
        _reader = null;
        if (_readerStop is { } stop) stop.Set = true;
        _readerStop = null;
        // Closing the socket ends a read in progress.
        CloseDevice();
        if (reader is not null && reader != Thread.CurrentThread) reader.Join(TimeSpan.FromSeconds(3));
    }
}

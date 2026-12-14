// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace SimpleHPSDR.IqSources.Rtl;

/// <summary>
/// An rtl_tcp server with no dongle behind it, on the loopback address: for the tests and for the
/// engine's test mode (UsbReceivers:TestSource), so the RTL path runs without hardware.
///
/// It behaves as osmocom's rtl_tcp does where a client can tell: the twelve-byte greeting, then
/// unsigned 8-bit I/Q at the rate last asked for, at the pace a dongle gives it; five-byte commands
/// read and never answered; one client at a time (another is accepted only when the first leaves).
/// The samples are carriers at fixed radio frequencies over noise, so tuning moves them across the
/// span; with direct sampling on, only carriers below 28.8 MHz are heard. Each command is recorded.
/// </summary>
public sealed class FakeRtlTcpServer : IDisposable
{
    public readonly record struct Command(byte Code, uint Arg)
    {
        public int SignedArg => unchecked((int)Arg);
        public override string ToString() => $"0x{Code:x2}:{SignedArg}";
    }

    private readonly TcpListener _listener;
    private readonly Thread _accept;
    private readonly object _gate = new();
    private readonly List<Command> _commands = [];
    private volatile bool _disposed;
    private TcpClient? _client;

    // What the client has set.
    private volatile int _rate = 2_048_000;
    private long _freq = 100_000_000;
    private volatile int _direct, _gainTenths, _gainMode;

    public FakeRtlTcpServer(RtlTuner tuner = RtlTuner.R820T, int port = 0)
    {
        Tuner = tuner;
        _listener = new TcpListener(IPAddress.Loopback, port);
        _listener.Start(1);
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _accept = new Thread(AcceptLoop) { IsBackground = true, Name = "fake-rtl_tcp" };
        _accept.Start();
    }

    public RtlTuner Tuner { get; }
    public int Port { get; }
    public string Address => $"127.0.0.1:{Port}";

    /// <summary>Carriers, in Hz, at this level (dBFS, as the converted samples read it).</summary>
    public IReadOnlyList<double> CarriersHz { get; set; } = [14_200_000, 7_100_000, 3_600_000, 10_000_000, 145_500_000];
    public double CarrierDbfs { get; set; } = -30;
    public double NoiseDbfs { get; set; } = -45;
    /// <summary>Raise every sample to full scale, so the converter clips (an overload).</summary>
    public bool Clip { get; set; }
    /// <summary>Accept but never greet: a server busy with another client looks like this from a second one.</summary>
    public bool Silent { get; set; }
    /// <summary>Stop sending samples (the connection stays open): a stalled dongle.</summary>
    public bool Stall { get; set; }
    /// <summary>Drop each connection after this many sample bytes (0: never).</summary>
    public long CloseAfterBytes { get; set; }
    /// <summary>Send in pieces of odd sizes, so an I/Q pair is split across reads.</summary>
    public bool OddChunks { get; set; }

    public int Connections { get; private set; }
    public long BytesSent => Interlocked.Read(ref _sent);
    private long _sent;

    public int SampleRate => _rate;
    public long Frequency => Interlocked.Read(ref _freq);
    public int DirectSampling => _direct;
    public int GainTenths => _gainTenths;
    public int GainMode => _gainMode;

    public IReadOnlyList<Command> Commands
    {
        get { lock (_gate) return [.. _commands]; }
    }

    public void ClearCommands()
    {
        lock (_gate) _commands.Clear();
    }

    /// <summary>Close the client's connection now (the server keeps listening).</summary>
    public void DropClient()
    {
        lock (_gate) _client?.Dispose();
    }

    private void AcceptLoop()
    {
        while (!_disposed)
        {
            TcpClient client;
            try { client = _listener.AcceptTcpClient(); }
            catch { return; }
            lock (_gate)
            {
                _client = client;
                Connections++;
            }
            try { Serve(client); }
            catch { }
            finally { client.Dispose(); }
        }
    }

    private void Serve(TcpClient client)
    {
        client.NoDelay = true;
        var stream = client.GetStream();
        if (Silent)
        {
            // Hold the connection without a word until the client gives up.
            var one = new byte[1];
            try { while (!_disposed && stream.Read(one) > 0) { } } catch { }
            return;
        }
        var greeting = new byte[12];
        "RTL0"u8.CopyTo(greeting);
        BinaryPrimitives.WriteUInt32BigEndian(greeting.AsSpan(4), (uint)Tuner);
        BinaryPrimitives.WriteUInt32BigEndian(greeting.AsSpan(8), (uint)RtlSourceBase.GainsFor(Tuner).Length);
        stream.Write(greeting);

        using var done = new CancellationTokenSource();
        var reader = new Thread(() => ReadCommands(stream, done)) { IsBackground = true, Name = "fake-rtl_tcp-cmd" };
        reader.Start();
        try { SendSamples(stream, done.Token); }
        finally
        {
            done.Cancel();
            client.Dispose();
            reader.Join(1000);
        }
    }

    private void ReadCommands(NetworkStream stream, CancellationTokenSource done)
    {
        var frame = new byte[5];
        try
        {
            while (!done.IsCancellationRequested)
            {
                stream.ReadExactly(frame);
                var c = new Command(frame[0], BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(1)));
                switch (c.Code)
                {
                    case 0x01: Interlocked.Exchange(ref _freq, c.Arg); break;
                    case 0x02: _rate = (int)c.Arg; break;
                    case 0x03: _gainMode = (int)c.Arg; break;
                    case 0x04: _gainTenths = c.SignedArg; break;
                    case 0x09: _direct = (int)c.Arg; break;
                }
                lock (_gate) _commands.Add(c);
            }
        }
        catch { }
        done.Cancel();
    }

    private void SendSamples(NetworkStream stream, CancellationToken ct)
    {
        var rng = new Random(7);
        var phase = new double[16];
        var buf = new byte[65_536];
        long start = Stopwatch.GetTimestamp(), pairsSent = 0, bytesThisConnection = 0;
        int chunkAt = 0;
        while (!ct.IsCancellationRequested && !_disposed)
        {
            Thread.Sleep(2);
            if (Stall) { start = Stopwatch.GetTimestamp(); pairsSent = 0; continue; }
            int rate = _rate;
            long due = (long)((Stopwatch.GetTimestamp() - start) * (double)rate / Stopwatch.Frequency);
            int pairs = (int)Math.Min(due - pairsSent, buf.Length / 2);
            if (pairs <= 0) continue;
            Fill(buf.AsSpan(0, 2 * pairs), rate, phase, rng);
            pairsSent += pairs;
            int bytes = 2 * pairs, at = 0;
            while (at < bytes)
            {
                int n = bytes - at;
                if (OddChunks) n = Math.Min(n, 1 + 2 * (++chunkAt % 700));     // 3, 5, ... bytes: pairs split
                stream.Write(buf, at, n);
                at += n;
            }
            Interlocked.Add(ref _sent, bytes);
            bytesThisConnection += bytes;
            if (CloseAfterBytes > 0 && bytesThisConnection >= CloseAfterBytes) return;
        }
    }

    // Carriers as rotating phasors (no trigonometry per sample) over noise from a table: the fake must
    // keep up with 1536k on a busy test machine.
    private readonly double[] _re = new double[16], _im = new double[16];
    private static readonly double[] NoiseTable = MakeNoise();
    private int _noiseAt;

    private void Fill(Span<byte> iq, int rate, double[] phase, Random rng)
    {
        int pairs = iq.Length / 2;
        double centre = Frequency;
        bool direct = _direct != 0;
        double amp = Math.Pow(10, CarrierDbfs / 20) * 128, noise = Math.Pow(10, NoiseDbfs / 20) * 128 / Math.Sqrt(2);
        var carriers = CarriersHz;
        int n = Math.Min(carriers.Count, phase.Length);
        Span<double> stepRe = stackalloc double[n], stepIm = stackalloc double[n];
        Span<bool> heard = stackalloc bool[n];
        for (int c = 0; c < n; c++)
        {
            double offset = carriers[c] - centre;
            heard[c] = !(direct && carriers[c] >= 28_800_000) && Math.Abs(offset) < rate / 2.0;
            double d = 2 * Math.PI * offset / rate;
            stepRe[c] = Math.Cos(d);
            stepIm[c] = Math.Sin(d);
            if (_re[c] == 0 && _im[c] == 0) _re[c] = 1;
            double mag = Math.Sqrt(_re[c] * _re[c] + _im[c] * _im[c]);
            _re[c] /= mag;
            _im[c] /= mag;
        }
        var table = NoiseTable;
        int at = (_noiseAt + rng.Next(table.Length)) % table.Length;
        for (int k = 0; k < pairs; k++)
        {
            double si = 0, sq = 0;
            for (int c = 0; c < n; c++)
            {
                double re = _re[c], im = _im[c];
                if (heard[c])
                {
                    si += amp * re;
                    sq += amp * im;
                }
                _re[c] = re * stepRe[c] - im * stepIm[c];
                _im[c] = re * stepIm[c] + im * stepRe[c];
            }
            si += noise * table[at];
            sq += noise * table[at + 1];
            at += 2;
            if (at + 1 >= table.Length) at = 0;
            if (Clip)
            {
                si = si >= 0 ? 200 : -200;
                sq = sq >= 0 ? 200 : -200;
            }
            iq[2 * k] = (byte)Math.Clamp(Math.Round(127.5 + si), 0, 255);
            iq[2 * k + 1] = (byte)Math.Clamp(Math.Round(127.5 + sq), 0, 255);
        }
        _noiseAt = at;
    }

    private static double[] MakeNoise()
    {
        var rng = new Random(11);
        var t = new double[1 << 16];
        for (int k = 0; k < t.Length; k++)
            t[k] = (rng.NextDouble() + rng.NextDouble() + rng.NextDouble() + rng.NextDouble() - 2.0) * 1.7320508;
        return t;
    }

    public void Dispose()
    {
        _disposed = true;
        try { _listener.Stop(); } catch { }
        lock (_gate) _client?.Dispose();
        _accept.Join(2000);
    }
}

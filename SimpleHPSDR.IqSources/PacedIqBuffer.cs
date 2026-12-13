// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using System.Diagnostics;

namespace SimpleHPSDR.IqSources;

/// <summary>
/// Takes samples as a USB receiver delivers them (in bursts: an SDRplay RSP pauses for 100 to
/// 180 ms every second or two, then catches up) and gives them out at a steady pace on a thread
/// of its own, so the DSP and the audio behind it see what a network radio gives them.
///
/// It holds <see cref="TargetMs"/> of samples on average. The pace follows the radio's own
/// clock: the hand-out rate is trimmed by up to half a percent to keep the fill at the target.
/// If the fill runs out, the hand-out waits until the target is back (counted in
/// <see cref="Underruns"/>); if the reader falls behind by more than the buffer holds, the oldest
/// samples go (<see cref="OverflowSamples"/>).
/// </summary>
public sealed class PacedIqBuffer : IDisposable
{
    /// <summary>Called on the buffer's own thread with one block, interleaved I and Q. The memory is reused for the next.</summary>
    public delegate void BlockHandler(ReadOnlyMemory<double> interleavedIq);

    public const int DefaultTargetMs = 150;

    private readonly int _rate;
    private readonly BlockHandler _sink;
    private readonly double[] _ring;            // interleaved
    private readonly int _capacity;             // complex samples
    private readonly int _target;               // complex samples
    private readonly int _block;                // complex samples in a block handed out
    private readonly double[] _out;
    private readonly object _lock = new();
    private int _read, _fill;                   // complex samples; under _lock
    private Thread? _thread;
    private volatile bool _stop;
    private long _underruns, _overflowSamples, _handedOut;
    private double _trim = 1.0;

    /// <param name="sampleRateHz">The rate of the samples written.</param>
    /// <param name="sink">Where the paced blocks go.</param>
    /// <param name="targetMs">The fill to hold, in milliseconds.</param>
    public PacedIqBuffer(int sampleRateHz, BlockHandler sink, int targetMs = DefaultTargetMs)
    {
        if (sampleRateHz <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRateHz));
        _rate = sampleRateHz;
        _sink = sink ?? throw new ArgumentNullException(nameof(sink));
        TargetMs = Math.Clamp(targetMs, 10, 1000);
        _target = (int)((long)_rate * TargetMs / 1000);
        // Room for the target, a burst as long again, and as much in hand.
        _capacity = _target * 3 + _rate / 10;
        _ring = new double[2 * _capacity];
        // About 750 blocks a second, as a network radio's packets come: 2048 samples at 1536k, 256 at 192k.
        _block = Math.Max(64, _rate / 750);
        _out = new double[2 * _block];
    }

    public int SampleRateHz => _rate;
    public int TargetMs { get; }
    /// <summary>Complex samples in each block handed out.</summary>
    public int BlockSamples => _block;
    /// <summary>Samples held now, in milliseconds.</summary>
    public double FillMs { get { lock (_lock) return _fill * 1000.0 / _rate; } }
    /// <summary>Times the fill ran out and the hand-out had to wait for it.</summary>
    public long Underruns => Interlocked.Read(ref _underruns);
    /// <summary>Samples thrown away because the reader fell behind.</summary>
    public long OverflowSamples => Interlocked.Read(ref _overflowSamples);
    /// <summary>Samples handed to the sink since the start.</summary>
    public long HandedOutSamples => Interlocked.Read(ref _handedOut);
    /// <summary>The trim on the hand-out rate now (1 is the nominal rate).</summary>
    public double RateTrim => Volatile.Read(ref _trim);

    /// <summary>Add samples (interleaved I and Q). From the radio's thread; never waits on the reader.</summary>
    public void Write(ReadOnlySpan<double> interleavedIq)
    {
        int n = interleavedIq.Length / 2;
        if (n == 0) return;
        lock (_lock)
        {
            if (n >= _capacity)
            {
                // More than the buffer holds in one go: keep the newest.
                Interlocked.Add(ref _overflowSamples, _fill + n - _target);
                interleavedIq = interleavedIq.Slice(2 * (n - _target), 2 * _target);
                n = _target;
                _read = 0;
                _fill = 0;
            }
            else if (_fill + n > _capacity)
            {
                // The reader is behind: drop the oldest, back to the target.
                int drop = Math.Min(_fill, _fill + n - _target);
                _read = (_read + drop) % _capacity;
                _fill -= drop;
                Interlocked.Add(ref _overflowSamples, drop);
            }
            int write = (_read + _fill) % _capacity;
            int first = Math.Min(n, _capacity - write);
            interleavedIq[..(2 * first)].CopyTo(_ring.AsSpan(2 * write));
            if (first < n) interleavedIq[(2 * first)..(2 * n)].CopyTo(_ring);
            _fill += n;
        }
    }

    /// <summary>Throw away what is held (the radio was retuned far, or restarted).</summary>
    public void Clear()
    {
        lock (_lock)
        {
            _read = 0;
            _fill = 0;
        }
    }

    public void Start()
    {
        if (_thread is not null) return;
        _stop = false;
        _thread = new Thread(Run)
        {
            IsBackground = true,
            Name = "iq-pace",
            Priority = ThreadPriority.AboveNormal,
        };
        _thread.Start();
    }

    /// <summary>Stop the hand-out. Returns once the sink is no longer being called
    /// (unless called from the sink itself).</summary>
    public void Stop()
    {
        _stop = true;
        var t = _thread;
        _thread = null;
        if (t is not null && t != Thread.CurrentThread) t.Join();
    }

    public void Dispose() => Stop();

    private bool Take()
    {
        lock (_lock)
        {
            if (_fill < _block) return false;
            int first = Math.Min(_block, _capacity - _read);
            _ring.AsSpan(2 * _read, 2 * first).CopyTo(_out);
            if (first < _block) _ring.AsSpan(0, 2 * (_block - first)).CopyTo(_out.AsSpan(2 * first));
            _read = (_read + _block) % _capacity;
            _fill -= _block;
            return true;
        }
    }

    private void Run()
    {
        double perTick = (double)_rate / Stopwatch.Frequency;
        bool filling = true;
        double due = 0;                 // complex samples owed to the sink
        long last = Stopwatch.GetTimestamp();
        // The fill, averaged over a few seconds: the bursts are a sawtooth on top of what the trim follows.
        double smooth = _target;
        long nextTrim = last + Stopwatch.Frequency;
        while (!_stop)
        {
            Thread.Sleep(1);
            long now = Stopwatch.GetTimestamp();
            int fill;
            lock (_lock) fill = _fill;
            if (filling)
            {
                last = now;
                if (fill < _target) continue;
                filling = false;
                due = 0;
                smooth = fill;
                nextTrim = now + Stopwatch.Frequency;
            }
            due += (now - last) * perTick * _trim;
            last = now;
            // A stalled thread is not made up for in one burst beyond what is held anyway.
            if (due > fill) due = Math.Max(fill, _block);
            smooth += (fill - smooth) * 0.002;
            if (now >= nextTrim)
            {
                nextTrim = now + Stopwatch.Frequency;
                // 100 ms over the target hands out 0.5% faster: back to the target in tens of seconds.
                double error = (smooth - _target) / _rate;
                Volatile.Write(ref _trim, 1.0 + Math.Clamp(error * 0.05, -0.005, 0.005));
            }
            while (due >= _block && !_stop)
            {
                if (!Take())
                {
                    Interlocked.Increment(ref _underruns);
                    filling = true;
                    break;
                }
                due -= _block;
                Interlocked.Add(ref _handedOut, _block);
                try { _sink(_out.AsMemory()); }
                catch { /* the sink's trouble must not stop the pace */ }
            }
        }
    }
}

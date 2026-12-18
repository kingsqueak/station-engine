// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using System.Diagnostics;

namespace SimpleHPSDR.IqSources;

/// <summary>
/// A receiver that is not there: carriers at fixed radio frequencies over a noise floor, at the
/// pace of a real one. For the engine's tests and checks, so the USB path runs with no hardware.
/// Tuning moves the carriers across the span as a real receiver's would.
/// </summary>
public sealed class ToneIqSource : IIqSource
{
    public const string FamilyName = "Test";
    public const string DefaultSerial = "TONE0001";

    private static readonly int[] RateList = [1_536_000, 768_000, 384_000, 192_000];
    private readonly object _gate = new();
    private Thread? _thread;
    private volatile bool _run;
    private double _center;
    private bool _announceRetune;
    private long _generated;

    /// <summary>The carriers, in Hz, and their level in dBFS.</summary>
    public IReadOnlyList<double> CarriersHz { get; set; } = [14_200_000, 7_100_000, 3_600_000, 10_000_000];
    public double CarrierDbfs { get; set; } = -30;
    public double NoiseDbfs { get; set; } = -90;
    /// <summary>Deliver in bursts as an RSP does: every so often nothing for this long, then all of it at once. 0 for an even flow.</summary>
    public int BurstGapMs { get; set; }
    /// <summary>Raise <see cref="Failed"/> once this many samples have gone out (0: never). For tests of a radio that goes away.</summary>
    public long FailAfterSamples { get; set; }

    public string Family => FamilyName;
    public string Description => $"Tone source {Serial ?? DefaultSerial}";
    public IReadOnlyList<IqRadioInfo> Radios() =>
        [new IqRadioInfo(FamilyName, "Tone source", Serial ?? DefaultSerial) { Antennas = Antennas }];
    public IqRadioInfo? Radio { get; private set; }
    public string? Serial { get; set; }
    public bool OnlyThisRadio { get; set; }
    public IReadOnlyList<int> SampleRates => RateList;
    public int SampleRateHz { get; private set; }
    public double CenterHz { get { lock (_gate) return _center; } }
    public double MaxFrequencyHz { get; set; } = 2_000_000_000;
    public bool IsRunning => _run;
    public long GeneratedSamples => Interlocked.Read(ref _generated);
    /// <summary>How many times <see cref="Tune"/> moved the centre.</summary>
    public int Retunes { get; private set; }

    public event IqBlockHandler? Samples;
    public event Action<string>? Failed;

    public void Start(int sampleRateHz, double centerHz)
    {
        if (!RateList.Contains(sampleRateHz))
            throw new InvalidOperationException($"Could not start the radio: {sampleRateHz / 1e3:0.###} kHz is not one of its rates.");
        lock (_gate)
        {
            if (_run) return;
            SampleRateHz = sampleRateHz;
            _center = centerHz;
            _announceRetune = true;
            Radio = Radios()[0];
            _run = true;
            _thread = new Thread(Run) { IsBackground = true, Name = "iq-tone" };
            _thread.Start();
        }
    }

    public void Stop()
    {
        Thread? t;
        lock (_gate)
        {
            _run = false;
            t = _thread;
            _thread = null;
        }
        if (t is not null && t != Thread.CurrentThread) t.Join();
    }

    public void Dispose() => Stop();

    public void Tune(double centerHz)
    {
        lock (_gate)
        {
            if (centerHz == _center) return;
            _center = centerHz;
            _announceRetune = true;
            Retunes++;
        }
    }

    public static IReadOnlyList<string> AntennaNames { get; } = ["Antenna A", "Antenna B"];
    public IReadOnlyList<string> Antennas => AntennaNames;
    public string Antenna { get; set; } = "Antenna A";
    public bool HasBiasT => false;
    public bool BiasT { get => false; set { } }
    public bool HasFmNotch => false;
    public bool FmNotch { get => false; set { } }
    public double Ppm { get; set; }
    public bool AutoGain { get; set; }
    public bool HoldGain { get; set; }
    public int GainStep { get; set; }
    public int MaxGainStep => 3;
    public int MostGainSteps => 3;
    public int ActiveGainStep => GainStep;
    public double GainDb => 40;
    public bool Overloaded => false;

    private void Run()
    {
        int rate = SampleRateHz;
        int block = rate / 200;                         // 5 ms
        var iq = new double[2 * block];
        var phase = new double[CarriersHz.Count];
        double amp = Math.Pow(10, CarrierDbfs / 20), noise = Math.Pow(10, NoiseDbfs / 20) / Math.Sqrt(2);
        var rng = new Random(1);
        long start = Stopwatch.GetTimestamp(), sent = 0, holdUntil = 0, nextGap = start + 2 * Stopwatch.Frequency;
        while (_run)
        {
            Thread.Sleep(1);
            long now = Stopwatch.GetTimestamp();
            if (BurstGapMs > 0)
            {
                if (now >= nextGap)
                {
                    holdUntil = now + BurstGapMs * Stopwatch.Frequency / 1000;
                    nextGap = now + 3 * Stopwatch.Frequency / 2;
                }
                if (now < holdUntil) continue;
            }
            long due = (long)((now - start) * (double)rate / Stopwatch.Frequency);
            while (_run && due - sent >= block)
            {
                double center;
                bool retuned;
                lock (_gate)
                {
                    center = _center;
                    retuned = _announceRetune;
                    _announceRetune = false;
                }
                Array.Clear(iq);
                for (int c = 0; c < phase.Length; c++)
                {
                    double offset = CarriersHz[c] - center;
                    if (Math.Abs(offset) >= rate * 0.49) continue;
                    double step = 2 * Math.PI * offset / rate, ph = phase[c];
                    for (int k = 0; k < block; k++)
                    {
                        iq[2 * k] += amp * Math.Cos(ph);
                        iq[2 * k + 1] += amp * Math.Sin(ph);
                        ph += step;
                    }
                    phase[c] = Math.IEEERemainder(ph, 2 * Math.PI);
                }
                for (int k = 0; k < 2 * block; k++)
                    iq[k] += noise * (rng.NextDouble() + rng.NextDouble() + rng.NextDouble() + rng.NextDouble() - 2.0) * 1.7320508;
                sent += block;
                Interlocked.Add(ref _generated, block);
                var info = new IqBlockInfo(rate, retuned, 0);
                Samples?.Invoke(iq, in info);
                if (FailAfterSamples > 0 && sent >= FailAfterSamples)
                {
                    _run = false;
                    lock (_gate) _thread = null;
                    Failed?.Invoke("the test radio was told to fail");
                    return;
                }
            }
        }
    }
}

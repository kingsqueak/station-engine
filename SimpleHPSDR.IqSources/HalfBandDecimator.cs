// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

namespace SimpleHPSDR.IqSources;

/// <summary>
/// Halves the rate of a stream of IQ samples (interleaved I and Q): a half-band low-pass,
/// then every second sample. A receiver that runs at one rate (an RTL-SDR at 1536k) gives the
/// engine's narrower spans this way, one halving for each.
///
/// 63 taps, Kaiser window: flat to 0.43 of the output rate and 70 dB down from 0.57 of it, so
/// what folds back lands in the outer edges of the span. Every second tap of a half-band filter
/// is zero, so each output sample costs 16 multiplies a component plus the centre tap.
/// Not thread-safe: one stream, one thread.
/// </summary>
public sealed class HalfBandDecimator
{
    public const int Taps = 63;
    private const int Centre = Taps / 2;            // 31
    private const int Pairs = (Centre + 1) / 2;     // 16: offsets 1, 3, ..., 31 from the centre

    // _pair[j]: the tap at Centre ± (2j + 1). The centre tap is 0.5.
    private static readonly double[] PairTaps = Design();

    private double[] _work = new double[2 * (Taps - 1)];
    private int _held;      // complex samples kept from earlier blocks
    private int _skip;      // 0 or 1: the next output starts one sample into the next block

    /// <summary>The most output samples (complex) that <paramref name="inputSamples"/> input samples can give.</summary>
    public static int MaxOutput(int inputSamples) => inputSamples / 2 + 1;

    public void Reset()
    {
        _held = 0;
        _skip = 0;
    }

    /// <summary>Halve one block. Returns the number of complex samples written to <paramref name="output"/>.</summary>
    public int Process(ReadOnlySpan<double> input, Span<double> output)
    {
        int n = input.Length / 2;
        if (n == 0) return 0;
        int need = 2 * (_held + n);
        if (_work.Length < need)
        {
            var bigger = new double[Math.Max(need, 2 * _work.Length)];
            _work.AsSpan(0, 2 * _held).CopyTo(bigger);
            _work = bigger;
        }
        input[..(2 * n)].CopyTo(_work.AsSpan(2 * _held));
        int have = _held + n;
        var w = _work;
        var h = PairTaps;
        int pos = _skip, made = 0;
        while (pos + Taps <= have)
        {
            int c = 2 * (pos + Centre);
            double i = 0.5 * w[c], q = 0.5 * w[c + 1];
            for (int j = 0; j < Pairs; j++)
            {
                int d = 2 * (2 * j + 1);
                double t = h[j];
                i += t * (w[c - d] + w[c + d]);
                q += t * (w[c - d + 1] + w[c + d + 1]);
            }
            output[2 * made] = i;
            output[2 * made + 1] = q;
            made++;
            pos += 2;
        }
        if (pos >= have)
        {
            _skip = pos - have;
            _held = 0;
        }
        else
        {
            _skip = 0;
            _held = have - pos;
            Array.Copy(w, 2 * pos, w, 0, 2 * _held);
        }
        return made;
    }

    // A Kaiser-windowed sinc cut at a quarter of the input rate. Its even offsets from the centre
    // are zero by construction; the rest are scaled so that the whole sums to 1 (levels pass unchanged).
    private static double[] Design()
    {
        const double beta = 6.755;                  // 70 dB
        double i0Beta = BesselI0(beta);
        var full = new double[Taps];
        double sum = 0;
        for (int k = 0; k < Taps; k++)
        {
            int x = k - Centre;
            double sinc = x == 0 ? 0.5 : (x % 2 == 0 ? 0 : Math.Sin(Math.PI * x / 2) / (Math.PI * x));
            double r = (double)x / Centre;
            full[k] = sinc * BesselI0(beta * Math.Sqrt(Math.Max(0, 1 - r * r))) / i0Beta;
            sum += full[k];
        }
        // Keep the centre at exactly 0.5 and put the correction on the other taps, so the
        // response stays symmetric about a quarter of the rate (the half-band property).
        double centre = full[Centre];
        double scale = 0.5 / (sum - centre);
        var pairs = new double[Pairs];
        for (int j = 0; j < Pairs; j++) pairs[j] = full[Centre + 2 * j + 1] * scale;
        return pairs;
    }

    private static double BesselI0(double x)
    {
        double s = 1, term = 1, half = x / 2;
        for (int k = 1; k < 60; k++)
        {
            term *= half / k * (half / k);
            s += term;
            if (term < 1e-17 * s) break;
        }
        return s;
    }
}

/// <summary>Halves the rate as many times as asked (1, 2, 4 or 8 to 1): a chain of <see cref="HalfBandDecimator"/>.</summary>
public sealed class IqDecimator
{
    private readonly HalfBandDecimator[] _stages;
    private double[] _a = [], _b = [];

    public IqDecimator(int factor)
    {
        if (factor < 1 || (factor & (factor - 1)) != 0 || factor > 64)
            throw new ArgumentOutOfRangeException(nameof(factor), "a power of two from 1 to 64");
        Factor = factor;
        _stages = new HalfBandDecimator[System.Numerics.BitOperations.Log2((uint)factor)];
        for (int s = 0; s < _stages.Length; s++) _stages[s] = new HalfBandDecimator();
    }

    public int Factor { get; }

    public void Reset()
    {
        foreach (var s in _stages) s.Reset();
    }

    /// <summary>
    /// Decimate one block. Returns the output samples (interleaved), valid until the next call;
    /// with a factor of 1, the input itself.
    /// </summary>
    public ReadOnlySpan<double> Process(ReadOnlySpan<double> input)
    {
        if (_stages.Length == 0) return input;
        var src = input;
        for (int s = 0; s < _stages.Length; s++)
        {
            ref double[] dst = ref (s % 2 == 0 ? ref _a : ref _b);
            int max = 2 * HalfBandDecimator.MaxOutput(src.Length / 2);
            if (dst.Length < max) dst = new double[max];
            int made = _stages[s].Process(src, dst);
            src = dst.AsSpan(0, 2 * made);
        }
        return src;
    }
}

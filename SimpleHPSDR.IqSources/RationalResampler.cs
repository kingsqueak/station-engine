// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SimpleHPSDR.IqSources;

/// <summary>
/// Changes the rate of a stream of IQ samples by a fixed ratio up/down (96/125 takes an RSP's
/// low-IF 2 MS/s family to the engine's ladder: 2000k to 1536k, 1000k to 768k, and so on).
/// A polyphase FIR: one branch of a windowed-sinc low-pass per output sample.
///
/// The filter is flat to 0.44 of the output rate and 80 dB down from 0.56 of it, so what
/// folds back lands in the outer 6% of the span, where the radio's IF filter has rolled off.
/// Not thread-safe: one stream, one thread.
/// </summary>
public sealed class RationalResampler
{
    /// <summary>Taps in each branch. 56 gives the 80 dB above at 96/125.</summary>
    public const int TapsPerPhase = 56;

    private readonly int _up, _down;
    // One row per branch: each tap twice (for I and for Q), oldest sample first.
    private readonly double[] _coef;
    // The last TapsPerPhase - 1 input samples, then the block being worked on. Interleaved.
    private double[] _work = [];
    private int _held;      // complex samples kept from earlier blocks
    private int _phase;     // the branch for the next output sample
    private int _skip;      // input samples to step over before the next output (when a block ended first)

    public RationalResampler(int up, int down)
    {
        if (up < 1 || down < 1) throw new ArgumentOutOfRangeException(nameof(up));
        int g = (int)BigInteger.GreatestCommonDivisor(up, down);
        _up = up / g;
        _down = down / g;
        _coef = Design(_up, _down);
    }

    public int Up => _up;
    public int Down => _down;

    /// <summary>The most output samples (complex) that <paramref name="inputSamples"/> input samples can give.</summary>
    public int MaxOutput(int inputSamples) => (int)(((long)inputSamples * _up + _down - 1) / _down) + 1;

    /// <summary>Forget the samples held from earlier blocks (a new stream).</summary>
    public void Reset()
    {
        _held = 0;
        _phase = 0;
        _skip = 0;
    }

    /// <summary>
    /// Resample one block. Both spans are interleaved I and Q. Returns the number of complex
    /// samples written; <paramref name="output"/> must hold <see cref="MaxOutput"/> of them.
    /// </summary>
    public int Process(ReadOnlySpan<double> input, Span<double> output)
    {
        int n = input.Length / 2;
        if (n == 0) return 0;
        const int T = TapsPerPhase;
        int need = 2 * (_held + n);
        if (_work.Length < need)
        {
            var bigger = new double[Math.Max(need, 2 * _work.Length)];
            _work.AsSpan(0, 2 * _held).CopyTo(bigger);
            _work = bigger;
        }
        input[..(2 * n)].CopyTo(_work.AsSpan(2 * _held));
        int have = _held + n;

        // The output sample at input position `pos` uses work[pos .. pos + T - 1].
        int pos = _skip, phase = _phase, made = 0;
        ref double w0 = ref MemoryMarshal.GetArrayDataReference(_work);
        ref double c0 = ref MemoryMarshal.GetArrayDataReference(_coef);
        int width = Vector<double>.Count;
        bool vector = Vector.IsHardwareAccelerated && (2 * T) % width == 0 && (width & 1) == 0;
        while (pos + T <= have)
        {
            ref double w = ref Unsafe.Add(ref w0, 2 * pos);
            ref double c = ref Unsafe.Add(ref c0, phase * 2 * T);
            double i = 0, q = 0;
            if (vector)
            {
                var acc = Vector<double>.Zero;
                for (int k = 0; k < 2 * T; k += width)
                    acc += Unsafe.As<double, Vector<double>>(ref Unsafe.Add(ref w, k))
                         * Unsafe.As<double, Vector<double>>(ref Unsafe.Add(ref c, k));
                for (int k = 0; k < width; k += 2)
                {
                    i += acc[k];
                    q += acc[k + 1];
                }
            }
            else
            {
                for (int k = 0; k < 2 * T; k += 2)
                {
                    double h = Unsafe.Add(ref c, k);
                    i += Unsafe.Add(ref w, k) * h;
                    q += Unsafe.Add(ref w, k + 1) * h;
                }
            }
            output[2 * made] = i;
            output[2 * made + 1] = q;
            made++;
            phase += _down;
            pos += phase / _up;
            phase %= _up;
        }

        // Keep what the next output still needs: from `pos` on, or nothing if it lies past this block.
        if (pos >= have)
        {
            _skip = pos - have;
            _held = 0;
        }
        else
        {
            _skip = 0;
            _held = have - pos;
            _work.AsSpan(2 * pos, 2 * _held).CopyTo(_work);
        }
        _phase = phase;
        return made;
    }

    // A Kaiser-windowed sinc at `up` times the input rate, cut at half the lower of the two rates,
    // split into `up` branches. Each branch sums to 1, so levels pass unchanged.
    private static double[] Design(int up, int down)
    {
        const int T = TapsPerPhase;
        int length = T * up;
        double cutoff = 0.5 / Math.Max(up, down);        // cycles a sample at the high rate
        const double beta = 7.857;                       // 80 dB
        var h = new double[length];
        double mid = (length - 1) / 2.0;
        double i0Beta = BesselI0(beta);
        for (int k = 0; k < length; k++)
        {
            double x = k - mid;
            double sinc = x == 0 ? 2 * cutoff : Math.Sin(2 * Math.PI * cutoff * x) / (Math.PI * x);
            double r = x / mid;
            h[k] = sinc * BesselI0(beta * Math.Sqrt(Math.Max(0, 1 - r * r))) / i0Beta;
        }
        var coef = new double[up * 2 * T];
        for (int p = 0; p < up; p++)
        {
            // Branch p takes taps p, p + up, p + 2 up, ...; the first of them goes with the newest sample.
            double sum = 0;
            for (int j = 0; j < T; j++) sum += h[p + j * up];
            for (int j = 0; j < T; j++)
            {
                double v = h[p + (T - 1 - j) * up] / sum;
                coef[p * 2 * T + 2 * j] = v;
                coef[p * 2 * T + 2 * j + 1] = v;
            }
        }
        return coef;
    }

    private static double BesselI0(double x)
    {
        double sum = 1, term = 1, half = x / 2;
        for (int k = 1; k < 60; k++)
        {
            term *= half / k * (half / k);
            sum += term;
            if (term < 1e-17 * sum) break;
        }
        return sum;
    }
}

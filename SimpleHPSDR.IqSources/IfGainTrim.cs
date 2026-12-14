// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

namespace SimpleHPSDR.IqSources;

/// <summary>
/// Our own IF gain for a radio whose IF gain reduction is set in dB (the SDRplay RSPs): the
/// reduction that keeps the samples near a set point, without following every burst.
///
/// It is given the mean power of the samples about ten times a second. A static crash or a
/// burst of noise raises one or two of those readings by many dB; acting on each of them (as
/// this first did) drops the gain and puts it back a moment later, and the spectrum jumps both
/// times. So the level followed is the median of the last few seconds' readings, which a burst
/// does not move, and the gain is changed at most once every few seconds, and only for an
/// error larger than the deadband.
///
/// Two things are still quick. Just after <see cref="Reset"/> (a band change, another antenna,
/// an LNA step) each reading is acted on at once for a moment, so the gain is right when the
/// band comes up. And a level far above the set point for several readings running (a strong
/// signal that stays) is taken down without waiting for the median.
///
/// No hardware in here.
/// </summary>
public sealed class IfGainTrim
{
    /// <summary>No change for an error smaller than this.</summary>
    public const double DeadbandDb = 3;
    /// <summary>Readings in the median: three seconds at ten a second.</summary>
    public const int Window = 30;
    /// <summary>Readings needed before the median is used.</summary>
    public const int Enough = 10;
    /// <summary>Readings between two changes made from the median.</summary>
    public const int Gap = 30;
    /// <summary>Readings acted on at once after a reset.</summary>
    public const int QuickReadings = 5;
    /// <summary>This far over the set point, for <see cref="StrongReadings"/> readings running, is acted on at once.</summary>
    public const double StrongDb = 15;
    public const int StrongReadings = 3;

    private readonly double _setPointDbfs;
    private readonly int _minGr, _maxGr;
    private readonly double[] _levels = new double[Window];     // the samples' level with the reduction taken out
    private readonly double[] _sorted = new double[Window];
    private int _at, _count, _quick = QuickReadings, _sinceChange, _strong;

    public IfGainTrim(double setPointDbfs, int minGr, int maxGr)
    {
        _setPointDbfs = setPointDbfs;
        _minGr = minGr;
        _maxGr = maxGr;
    }

    /// <summary>Forget the level: what reaches the radio has changed (the band, the antenna, an LNA step).</summary>
    /// <param name="quick">False after an overload: the next change waits for the median, as any other.</param>
    public void Reset(bool quick = true)
    {
        _at = _count = 0;
        _quick = quick ? QuickReadings : 0;
        _sinceChange = 0;
        _strong = 0;
    }

    /// <summary>
    /// The reduction that brings samples measured at <paramref name="dbfs"/> with a reduction of
    /// <paramref name="gr"/> to the set point, within the radio's range; no change for a small error.
    /// </summary>
    public static int Direct(int gr, double dbfs, double setPointDbfs, int minGr, int maxGr)
    {
        double error = dbfs - setPointDbfs;
        if (Math.Abs(error) < DeadbandDb) return gr;
        return Math.Clamp(gr + (int)Math.Round(error), minGr, maxGr);
    }

    /// <summary>
    /// The reduction to use now. <paramref name="dbfs"/> is the mean power of the samples since the
    /// last call, against full scale, measured with a reduction of <paramref name="gr"/>.
    /// </summary>
    public int Next(int gr, double dbfs)
    {
        // With the reduction added back the readings can be compared across our own gain changes.
        _levels[_at] = dbfs + gr;
        _at = (_at + 1) % Window;
        if (_count < Window) _count++;
        _sinceChange++;
        _strong = dbfs - _setPointDbfs >= StrongDb ? _strong + 1 : 0;

        if (_quick > 0)
        {
            _quick--;
            return Changed(gr, Direct(gr, dbfs, _setPointDbfs, _minGr, _maxGr));
        }
        if (_strong >= StrongReadings)
        {
            _strong = 0;
            return Changed(gr, Direct(gr, dbfs, _setPointDbfs, _minGr, _maxGr));
        }
        if (_count < Enough || _sinceChange < Gap) return gr;

        Array.Copy(_levels, _sorted, _count);
        Array.Sort(_sorted, 0, _count);
        // One of the readings, not a value between two: as a level steps, the median steps with it.
        double median = _sorted[_count / 2];
        return Changed(gr, Direct(gr, median - gr, _setPointDbfs, _minGr, _maxGr));
    }

    private int Changed(int was, int now)
    {
        if (now != was) _sinceChange = 0;
        return now;
    }
}

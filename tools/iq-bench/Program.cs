// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

// iq-bench: measurements on a USB receiver through SimpleHPSDR.IqSources, without the engine.
// Receive only: nothing here can transmit.
//
//   iq-bench list
//       the SDRplay radios plugged in and free (with "rtl": the RTL-SDR dongles)
//   iq-bench run [rates] [MHz] [seconds]
//       run at each rate in turn (kHz, commas, or "all": 1536,768,384,192) on a centre frequency
//       (14.2 MHz when not given) for the given seconds each (600 when not given). A line each second:
//       samples a second, samples lost (gaps in the radio's sample numbers), level, gain and overload;
//       every 10 s the centre spike (the DC left after the API's correction) against the noise floor
//       near it. A summary for each rate at the end.
//
//   Anywhere on the line:
//     radio=<serial or model>   which radio (otherwise the first RSPdx, or the first of any model)
//     ant=A|B|C                 RSPdx antenna socket (A when not given)
//     adc=<MHz>                 ADC rate (3.072 when not given; 6.144 also gives every rate)
//     lna=<step>                LNA state held there (otherwise automatic, from 0)
//     gr=<dB>                   IF gain reduction held there, 20 to 59 (otherwise trimmed to -30 dBFS)
//     vendoragc                 the service's own IF AGC instead of ours
//     narrow                    the decimator's averaging, not its half-band filters
//     zeroif                    zero IF (ADC 3.072 MHz, no resampling) instead of low IF, which is the default
//                               (1.620 MHz IF, 6 MHz ADC, 2 MS/s from the service, resampled 96/125 to the engine's rates)
//     lowif                     low IF's own rates, not resampled: 2000,1000,500,250
//                               ("all" then means 2000,1000,500,250); against zero IF for the centre spike
//     notch                     the MW/FM notch on
//     nohdr                     HDR mode off (an RSPdx or RSPdx-R2 through simplersp uses it below 2 MHz)
//     hdrbw=<kHz>               HDR mode's width: 200, 500, 1200 or 1700 (otherwise the one for the rate)
//     simplersp | sdrplay       the RSP driver (otherwise the one the engine uses when none is chosen)
//     stall                     after 20 s act as a jammed USB pipe: the watchdog should restart the radio
//     iq=<file>                 keep the last rate's samples as raw interleaved 32-bit float I/Q (large)
//
//   RTL-SDR instead of SDRplay:
//     rtl                       an RTL-SDR dongle on USB through librtlsdr (radio= its serial)
//     tcp=<host:port>           an RTL-SDR served by rtl_tcp on another computer
//     gain=<step>               the tuner's gain step held there, 0 the most (otherwise automatic)
//     ppm=<n>                   frequency correction, whole ppm
//   iq-bench rtl serve [port]   a pretend rtl_tcp server on 127.0.0.1 (no dongle; port 1234 when not given)
//   ant=, adc=, gr=, vendoragc, narrow, notch, stall, zeroif and lowif are SDRplay's.

using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using Microsoft.Extensions.Logging;
using SimpleHPSDR.IqSources;
using SimpleHPSDR.IqSources.Rtl;
using SimpleHPSDR.IqSources.SdrPlay;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

string? Opt(string name) => args.FirstOrDefault(a => a.StartsWith(name + "="))?[(name.Length + 1)..];
bool Flag(string name) => args.Contains(name);
string[] words = args.Where(a => !a.Contains('=') && a is not ("vendoragc" or "narrow" or "notch" or "nohdr" or "stall" or "lowif" or "zeroif" or "rtl" or "simplersp" or "sdrplay")).ToArray();
bool rtlUsb = Flag("rtl"), rtlTcp = Opt("tcp") is not null;

if (words.Length == 0 || words[0] is "-h" or "--help" or "help")
{
    Console.WriteLine("iq-bench list | run [rates kHz|all] [MHz] [seconds]  [radio=] [ant=A|B|C] [adc=MHz] [lna=] [gr=] [vendoragc] [narrow] [notch] [nohdr] [hdrbw=kHz] [stall] [zeroif] [lowif] [iq=file]");
    Console.WriteLine("iq-bench [rtl | tcp=host:port] list | run [rates kHz|all] [MHz] [seconds]  [radio=serial] [gain=step] [ppm=n] [iq=file]");
    Console.WriteLine("iq-bench rtl serve [port]");
    return 0;
}

if (rtlUsb || rtlTcp) return RtlBench.Run(words, Opt, rtlTcp);

// The driver: simplersp or SDRplay's API; otherwise the one the engine would use.
if (Flag("simplersp")) RspDrivers.Use(RspDriver.SimpleRsp);
if (Flag("sdrplay")) RspDrivers.Use(RspDriver.SdrPlayApi);
if (!SdrPlaySource.DriverLooksInstalled())
{
    Console.Error.WriteLine($"The RSP driver {RspDrivers.Id(RspDrivers.Current)} is not here (no library file).");
    return 1;
}

if (words[0] == "list")
{
    foreach (var r in SdrPlaySource.ListRadios()) Console.WriteLine($"{r.Family}\t{r.Model}\t{r.Serial}");
    return 0;
}

if (words[0] != "run")
{
    Console.Error.WriteLine($"Unknown command {words[0]}.");
    return 2;
}

int[] rates = words.Length > 1 && words[1] != "all"
    ? words[1].Split(',').Select(k => (int)Math.Round(double.Parse(k) * 1000)).ToArray()
    : Flag("lowif") ? [2_000_000, 1_000_000, 500_000, 250_000] : [.. SdrPlaySource.Rates];
double centerHz = words.Length > 2 ? double.Parse(words[2]) * 1e6 : 14.2e6;
int seconds = words.Length > 3 ? int.Parse(words[3]) : 600;

var log = new ConsoleLog();
using var src = new SdrPlaySource(log);
if (Opt("radio") is { } radioWord)
{
    // By serial, or by model name: the first of that model.
    var all = SdrPlaySource.ListRadios();
    var match = all.FirstOrDefault(r => r.Serial == radioWord)
        ?? all.FirstOrDefault(r => string.Equals(r.Model, radioWord, StringComparison.OrdinalIgnoreCase));
    if (match is null)
    {
        Console.Error.WriteLine($"No free radio {radioWord}. Free: {string.Join(", ", all.Select(r => r.Label))}");
        return 1;
    }
    src.Serial = match.Serial;
    src.OnlyThisRadio = true;
}
if (Opt("ant") is { } ant) src.Antenna = "Antenna " + ant.ToUpperInvariant();
if (Opt("adc") is { } adc) src.AdcRateHz = (int)Math.Round(double.Parse(adc) * 1e6);
if (Opt("lna") is { } lna)
{
    src.AutoGain = false;
    src.GainStep = int.Parse(lna);
}
if (Opt("gr") is { } gr)
{
    src.IfAuto = false;
    src.IfGainReductionDb = int.Parse(gr);
}
src.VendorIfAgc = Flag("vendoragc");
src.WideBandDecimation = !Flag("narrow");
src.FmNotch = Flag("notch");
src.Hdr = !Flag("nohdr");
if (Opt("hdrbw") is { } hdrBw) src.HdrBandwidthKhz = int.Parse(hdrBw);
src.LowIf = !Flag("zeroif");
string? iqFile = Opt("iq");

using var cancel = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cancel.Cancel();
};
src.Failed += why => Console.WriteLine($"FAILED: {why}");

Console.WriteLine($"iq-bench: {rates.Length} rate(s) at {centerHz / 1e6:0.######} MHz, {seconds} s each; "
    + (src.LowIf ? $"low IF 1620 kHz (ADC 6 MHz, 2 MS/s{(Flag("lowif") ? "" : ", resampled 96/125")}), " : $"zero IF, ADC {src.AdcRateHz / 1e6:0.###} MHz, ") + "decimator " + $"{(src.WideBandDecimation ? "half-band" : "averaging")}, "
    + $"IF gain {(src.VendorIfAgc ? "service AGC" : src.IfAuto ? "ours (trimmed)" : $"held at {src.IfGainReductionDb} dB")}, "
    + $"LNA {(src.AutoGain ? "automatic" : $"held at {src.GainStep}")}");

var results = new List<RateResult>();
foreach (int rate in rates)
{
    if (cancel.IsCancellationRequested) break;
    var bench = new Bench(src, rate, centerHz, seconds, Flag("stall"), rate == rates[^1] ? iqFile : null);
    try { results.Add(bench.Run(cancel.Token)); }
    catch (InvalidOperationException e)
    {
        Console.WriteLine($"{rate / 1e3:0} kHz: {e.Message}");
        results.Add(new RateResult(rate, 0, 0, 0, 0, 0, 0, 0, 0, double.NaN, double.NaN, false, e.Message));
    }
}

Report.Summary(results);
return results.All(r => r.Error is null) ? 0 : 1;

/// <summary>What one rate gave.</summary>
sealed record RateResult(int RateHz, double Seconds, double MeasuredRate, long Lost, long LostEvents, long HeldBack,
    double LongestGapMs, long Gaps50, long Gaps100, double SpikeDb, double FloorDbfs, bool Failed, string? Error = null);

/// <summary>One rate: start the radio, watch it for the time given, stop it.</summary>
sealed class Bench(IIqSource src, int rateHz, double centerHz, int seconds, bool stall, string? iqFile)
{
    private readonly SdrPlaySource? _rsp = src as SdrPlaySource;
    private long HeldBack => _rsp?.HeldBackSamples ?? 0;
    private const int FftSize = 16384, SpikeFrames = 8;
    // The API hands over a burst at the start: the rate is measured from here on.
    private const double WarmUpSeconds = 2, GapReportMs = 100;
    // The spike is measured at the centre asked for and at two others near it, and the smallest kept:
    // a signal that happens to sit on the centre is not at the centre of all three.
    private static readonly double[] SpikeOffsetsHz = [0, 7_300, -11_900];

    private readonly object _gate = new();
    private long _samples, _blocks, _lost, _lostEvents;
    private double _powerSum, _peak;
    private long _powerCount;
    private long _lastBlock, _longestGap;   // Stopwatch ticks
    private long _firstBlock, _startClock;
    // The rate: a least-squares line through (arrival time, samples so far) for every block after the warm-up,
    // so the API's bursts do not pull it about as two end points would.
    private bool _rateOpen = true;
    private long _rateFromBlock = -1, _rateFromSamples;
    private double _sn, _sx, _sy, _sxx, _sxy;
    private long _gaps50, _gaps100;
    private double _secondGapMs;
    private readonly List<string> _gapNotes = [];
    private long _heldAtStart;
    private readonly double[] _ring = new double[2 * FftSize];
    private int _ringPos;
    private long _ringFill;
    private bool _failed;
    private FileStream? _iq;
    private float[] _iqBuf = [];

    public RateResult Run(CancellationToken cancel)
    {
        if (iqFile is not null) _iq = File.Create(iqFile);
        src.Samples += OnSamples;
        src.Failed += OnFailed;
        _heldAtStart = HeldBack;
        try
        {
            src.Start(rateHz, centerHz);
            Console.WriteLine();
            if (_rsp is { } rsp)
                Console.WriteLine($"== {src.Description}: {rateHz / 1e3:0} kHz ({(rsp.IfKhz > 0 ? $"low IF {rsp.IfKhz} kHz, 2 MS/s" : $"zero IF, ADC {rsp.ActualAdcRateHz / 1e6:0.###} MHz")} / {rsp.Decimation}, "
                    + $"IF filter {rsp.IfBandwidthKhz} kHz), {centerHz / 1e6:0.######} MHz, {src.Antenna}");
            else if (src is RtlSourceBase rtl)
                Console.WriteLine($"== {src.Description}: {rateHz / 1e3:0} kHz (1536k / {RtlSourceBase.HardwareRateHz / rateHz}), {rtl.TunerChip} tuner, "
                    + $"{centerHz / 1e6:0.######} MHz, HF path {rtl.HfPath}, {(rtl.AutoGain ? "automatic gain" : $"gain step {rtl.GainStep}")}");
            Console.WriteLine("     s     S/s  lost(gaps)  blocks/s  max gap ms  level dBFS  peak dBFS  LNA  IF GR  gain dB  OVL");
            var clock = Stopwatch.StartNew();
            _startClock = Stopwatch.GetTimestamp();
            long lastSamples = 0, lastBlocks = 0;
            for (int s = 1; s <= seconds && !cancel.IsCancellationRequested; s++)
            {
                var due = TimeSpan.FromSeconds(s) - clock.Elapsed;
                if (due > TimeSpan.Zero) cancel.WaitHandle.WaitOne(due);
                if (cancel.IsCancellationRequested) break;
                if (stall && s == 20)
                {
                    Console.WriteLine("  -- acting as a jammed USB pipe: samples dropped until the watchdog restarts the radio");
                    if (_rsp is not null) _rsp.SimulateStall = true;
                }
                long samples, blocks, lost, lostEvents;
                double power, peak, gapMs;
                string[] gaps;
                lock (_gate)
                {
                    gaps = [.. _gapNotes];
                    _gapNotes.Clear();
                    gapMs = _secondGapMs;
                    _secondGapMs = 0;
                    (samples, blocks, lost, lostEvents) = (_samples, _blocks, _lost, _lostEvents);
                    power = _powerCount > 0 ? _powerSum / _powerCount : 0;
                    peak = _peak;
                    _powerSum = 0;
                    _powerCount = 0;
                    _peak = 0;
                }
                foreach (string g in gaps) Console.WriteLine(g);
                Console.WriteLine($"  {s,4} {samples - lastSamples,9} {lost,6} ({lostEvents}) {blocks - lastBlocks,8} {gapMs,11:0.0} {Db(power),11:0.0} "
                    + $"{Db(peak * peak),10:0.0} {src.ActiveGainStep,4} {_rsp?.IfGainReductionDb ?? 0,6} {src.GainDb,8:0.0}  {(src.Overloaded ? "OVL" : "")}");
                lastSamples = samples;
                lastBlocks = blocks;
            }
            double ran = clock.Elapsed.TotalSeconds;
            RateResult result;
            lock (_gate)
            {
                _rateOpen = false;          // the spike's retunes are not part of it
                double d = _sn * _sxx - _sx * _sx;
                double measured = _sn > 2 && d > 0 ? (_sn * _sxy - _sx * _sy) / d : 0;
                result = new RateResult(rateHz, ran, measured, _lost, _lostEvents, HeldBack - _heldAtStart,
                    Stopwatch.GetElapsedTime(0, _longestGap).TotalMilliseconds, _gaps50, _gaps100, double.NaN, double.NaN, _failed);
            }
            var spikes = new List<(double spike, double floor)>();
            foreach (double off in SpikeOffsetsHz)
            {
                if (cancel.IsCancellationRequested) break;
                src.Tune(centerHz + off);
                cancel.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(600));     // the retune, and the IF filter's settling
                lock (_gate) _ringFill = 0;
                if (MeasureSpike(cancel) is var (sp, fl))
                {
                    spikes.Add((sp, fl));
                    Console.WriteLine($"  centre spike at {(centerHz + off) / 1e6:0.######} MHz: {sp:+0.0;-0.0} dB over the floor near it "
                        + $"({fl:0.0} dBFS a bin, {rateHz / (double)FftSize:0.#} Hz bins)");
                }
            }
            src.Stop();
            if (spikes.Count == 0) return result;
            var least = spikes.MinBy(x => x.spike);
            return result with { SpikeDb = least.spike, FloorDbfs = least.floor };
        }
        finally
        {
            src.Samples -= OnSamples;
            src.Failed -= OnFailed;
            if (src.IsRunning) src.Stop();
            _iq?.Dispose();
        }
    }

    private void OnFailed(string why) => _failed = true;

    private void OnSamples(ReadOnlySpan<double> iq, in IqBlockInfo info)
    {
        long now = Stopwatch.GetTimestamp();
        int n = iq.Length / 2;
        double sum = 0, peak = 0;
        for (int k = 0; k < iq.Length; k += 2)
        {
            double p = iq[k] * iq[k] + iq[k + 1] * iq[k + 1];
            sum += p;
            if (p > peak) peak = p;
        }
        lock (_gate)
        {
            if (_firstBlock == 0) _firstBlock = now;
            else
            {
                long gap = now - _lastBlock;
                double ms = Stopwatch.GetElapsedTime(0, gap).TotalMilliseconds;
                if (_rateOpen)
                {
                    if (gap > _longestGap) _longestGap = gap;
                    if (ms > 50) _gaps50++;
                    if (ms > 100) _gaps100++;
                    _secondGapMs = Math.Max(_secondGapMs, ms);
                    if (ms > GapReportMs)
                        _gapNotes.Add($"  gap of {ms:0.0} ms between blocks at {Stopwatch.GetElapsedTime(_startClock, now).TotalSeconds:0.000} s");
                }
            }
            _lastBlock = now;
            _samples += n;
            if (_rateOpen && Stopwatch.GetElapsedTime(_firstBlock, now).TotalSeconds >= WarmUpSeconds)
            {
                // Held-back samples arrived too (none without a retune), so they count.
                long arrived = _samples + HeldBack - _heldAtStart;
                if (_rateFromBlock < 0)
                {
                    _rateFromBlock = now;
                    _rateFromSamples = arrived;
                }
                double x = Stopwatch.GetElapsedTime(_rateFromBlock, now).TotalSeconds, y = arrived - _rateFromSamples;
                _sn++;
                _sx += x;
                _sy += y;
                _sxx += x * x;
                _sxy += x * y;
            }
            _blocks++;
            if (info.Dropped > 0)
            {
                _lost += info.Dropped;
                _lostEvents++;
            }
            _powerSum += sum;
            _powerCount += n;
            _peak = Math.Max(_peak, Math.Sqrt(peak));
            // The newest FftSize samples, for the spike.
            for (int k = 0; k < iq.Length; k += 2)
            {
                _ring[2 * _ringPos] = iq[k];
                _ring[2 * _ringPos + 1] = iq[k + 1];
                _ringPos = (_ringPos + 1) % FftSize;
            }
            _ringFill += n;
        }
        if (_iq is not null)
        {
            if (_iqBuf.Length < iq.Length) _iqBuf = new float[iq.Length];
            for (int k = 0; k < iq.Length; k++) _iqBuf[k] = (float)iq[k];
            _iq.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(_iqBuf.AsSpan(0, iq.Length)));
        }
    }

    /// <summary>
    /// The power in the bins at the centre (DC, and one each side) against the median of the bins from an
    /// eighth to a third of the half-span out on both sides, averaged over a few frames, Hann window.
    /// </summary>
    private (double spike, double floor)? MeasureSpike(CancellationToken cancel)
    {
        var avg = new double[FftSize];
        var re = new double[FftSize];
        var im = new double[FftSize];
        int frames = 0;
        long lastFill = -1;
        var until = Stopwatch.StartNew();
        while (frames < SpikeFrames && until.Elapsed < TimeSpan.FromSeconds(3) && !cancel.IsCancellationRequested)
        {
            lock (_gate)
            {
                // A fresh frame each time: wait for a whole new one to arrive.
                if (_ringFill < FftSize || (lastFill >= 0 && _ringFill - lastFill < FftSize))
                {
                    re[0] = double.NaN;
                }
                else
                {
                    lastFill = _ringFill;
                    for (int k = 0; k < FftSize; k++)
                    {
                        int j = (_ringPos + k) % FftSize;
                        double w = 0.5 - 0.5 * Math.Cos(2 * Math.PI * k / FftSize);
                        re[k] = _ring[2 * j] * w;
                        im[k] = _ring[2 * j + 1] * w;
                    }
                }
            }
            if (double.IsNaN(re[0]))
            {
                Thread.Sleep(5);
                continue;
            }
            Fft(re, im);
            for (int k = 0; k < FftSize; k++) avg[k] += re[k] * re[k] + im[k] * im[k];
            frames++;
        }
        if (frames == 0) return null;
        // Hann: coherent gain 0.5, so a bin's power against full scale is |X|^2 / (N * 0.5)^2.
        double norm = 1.0 / ((double)FftSize * FftSize * 0.25 * frames);
        double centre = Math.Max(avg[0], Math.Max(avg[1], avg[FftSize - 1])) * norm;
        var floorBins = new List<double>();
        for (int k = FftSize / 16; k < FftSize / 6; k++)
        {
            floorBins.Add(avg[k] * norm);
            floorBins.Add(avg[FftSize - k] * norm);
        }
        floorBins.Sort();
        double floor = floorBins[floorBins.Count / 2];
        return (Db(centre) - Db(floor), Db(floor));
    }

    private static double Db(double power) => 10 * Math.Log10(power + 1e-20);

    // In place, radix 2.
    private static void Fft(double[] re, double[] im)
    {
        int n = re.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }
        for (int len = 2; len <= n; len <<= 1)
        {
            double ang = -2 * Math.PI / len;
            var wl = new Complex(Math.Cos(ang), Math.Sin(ang));
            for (int i = 0; i < n; i += len)
            {
                var w = Complex.One;
                for (int k = 0; k < len / 2; k++)
                {
                    int a = i + k, b = i + k + len / 2;
                    double br = re[b] * w.Real - im[b] * w.Imaginary, bi = re[b] * w.Imaginary + im[b] * w.Real;
                    re[b] = re[a] - br;
                    im[b] = im[a] - bi;
                    re[a] += br;
                    im[a] += bi;
                    w *= wl;
                }
            }
        }
    }
}

/// <summary>The source's log lines, with the time, to the error output.</summary>
sealed class ConsoleLog : ILogger
{
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        Console.Error.WriteLine($"{DateTime.Now:HH:mm:ss} {formatter(state, exception)}{(exception is null ? "" : " " + exception.Message)}");
}

static class Report
{
    public static void Summary(List<RateResult> results)
    {
        Console.WriteLine();
        Console.WriteLine("Summary");
        Console.WriteLine("  rate kHz   ran s   measured S/s     error ppm   lost (gaps)    held back  longest gap ms  >50ms >100ms  centre spike dB  floor dBFS/bin  verdict");
        foreach (var r in results)
        {
            if (r.Error is not null)
            {
                Console.WriteLine($"  {r.RateHz / 1e3,8:0}   {r.Error}");
                continue;
            }
            double ppm = (r.MeasuredRate / r.RateHz - 1) * 1e6;
            // Gaps under the watchdog's 3 s are the API's bursts, which the engine buffers: reported, not failed.
            string verdict = r.Lost == 0 && Math.Abs(ppm) < 100 && r.LongestGapMs < 250 && !r.Failed ? "OK" : "PROBLEM";
            Console.WriteLine($"  {r.RateHz / 1e3,8:0} {r.Seconds,7:0} {r.MeasuredRate,14:0.0} {ppm,13:0.0} {r.Lost,9} ({r.LostEvents}) {r.HeldBack,11} "
                + $"{r.LongestGapMs,15:0.0} {r.Gaps50,6} {r.Gaps100,6} {r.SpikeDb,16:0.0} {r.FloorDbfs,15:0.0}  {verdict}");
        }
    }
}

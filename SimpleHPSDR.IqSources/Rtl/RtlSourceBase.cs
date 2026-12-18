// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace SimpleHPSDR.IqSources.Rtl;

/// <summary>Which way HF reaches an RTL-SDR's converter.</summary>
public enum RtlHfPath
{
    /// <summary>Through the tuner (above its 24 MHz floor, or any frequency on a dongle with an upconverter).</summary>
    Tuner,
    /// <summary>The antenna straight into the ADC's Q branch, the tuner bypassed (RTL-SDR Blog V3 and the like, below 24 MHz).</summary>
    DirectSampling,
    /// <summary>The RTL-SDR Blog V4's own upconverter, inside the tuning call (below 28.8 MHz).</summary>
    Upconverter,
}

/// <summary>
/// What an RTL-SDR does whichever way it is reached (librtlsdr on USB, or an rtl_tcp server): 8-bit
/// samples at 1536k, halved in software for the narrower spans; HF by direct sampling on the Q branch
/// below 24 MHz for a dongle without an upconverter, by the tuning call alone on a Blog V4; the tuner's
/// gain steps as the "LNA" steps, with our own automatic gain; a watchdog that restarts a stalled or
/// lost receiver twice before giving up.
///
/// Each transport implements the Device* calls. They are made under one lock, never from the
/// stream's own thread (librtlsdr's callback runs inside libusb's event handling, where a control
/// transfer would deadlock): the automatic gain and the watchdog run on a control thread of their own.
/// </summary>
public abstract class RtlSourceBase : IIqSource
{
    /// <summary>The rate the dongle runs at: a native RTL2832U rate (28.8 MHz / 18.75), the widest span.</summary>
    public const int HardwareRateHz = 1_536_000;
    public static readonly IReadOnlyList<int> Rates = [1_536_000, 768_000, 384_000, 192_000];

    /// <summary>The R82xx tuners' floor: below it a dongle without an upconverter can only direct-sample.</summary>
    public const double TunerMinHz = 24_000_000;
    /// <summary>Back to the tuner from direct sampling only this far above its floor, so a dial parked on the
    /// crossover does not switch on every step (each switch is a gap in the stream).</summary>
    public const double HfHysteresisHz = 500_000;
    /// <summary>The R82xx tuners' ceiling.</summary>
    public const double TunerMaxHz = 1_766_000_000;

    /// <summary>The automatic gain's set point: the samples' mean power, dBFS. 8 bits leave about 48 dB.</summary>
    public const double GainSetPointDbfs = -25;
    /// <summary>A reading with more than this share of samples at the converter's rails is an overload.</summary>
    public const double ClipShare = 1e-4;
    /// <summary>After an overload the automatic gain stays at or below the gain it was cut to for this long:
    /// a band whose bursts clip while its average is low would otherwise be turned up into the next burst.</summary>
    public static readonly TimeSpan ClipHold = TimeSpan.FromSeconds(30);

    /// <summary>S-meter trims (<see cref="IIqSource.MeterTrimDb"/>). Direct sampling: a NESDR SMArt v5 on an
    /// 80 m antenna read about 40 dB over a TS-590SG with the RTL2832's AGC on (Chris, 2026-12-14); the AGC
    /// was adding about 6 dB then (iq-bench, the same minutes), and it is no longer used. Through the tuner:
    /// not measured; from an R820T's noise figure and where its noise sits at the most gain, about 31 dB.</summary>
    public const double DirectMeterTrimDb = -34, TunerMeterTrimDb = -31;

    // librtlsdr's tables (tenths of a dB, lowest first), for a server that sends only how many there are.
    internal static readonly int[] R82xxGains =
        [0, 9, 14, 27, 37, 77, 87, 125, 144, 157, 166, 197, 207, 229, 254, 280, 297, 328, 338, 364, 372, 386, 402, 421, 434, 439, 445, 480, 496];
    internal static readonly int[] E4000Gains = [-10, 15, 40, 65, 90, 115, 140, 165, 190, 215, 240, 290, 340, 420];
    internal static readonly int[] Fc0012Gains = [-99, -40, 71, 179, 192];
    internal static readonly int[] Fc0013Gains =
        [-99, -73, -65, -63, -60, -58, -54, 58, 61, 63, 65, 67, 68, 70, 71, 179, 181, 182, 184, 186, 188, 191, 197];

    internal static int[] GainsFor(RtlTuner tuner) => tuner switch
    {
        RtlTuner.R820T or RtlTuner.R828D => R82xxGains,
        RtlTuner.E4000 => E4000Gains,
        RtlTuner.Fc0012 => Fc0012Gains,
        RtlTuner.Fc0013 => Fc0013Gains,
        _ => [0],
    };

    internal static string TunerName(RtlTuner tuner) => tuner switch
    {
        RtlTuner.R820T => "R820T",
        RtlTuner.R828D => "R828D",
        RtlTuner.E4000 => "E4000",
        RtlTuner.Fc0012 => "FC0012",
        RtlTuner.Fc0013 => "FC0013",
        RtlTuner.Fc2580 => "FC2580",
        _ => "unknown tuner",
    };

    protected readonly ILogger _log;
    private readonly object _ctl = new();               // every Device* call, and the state they use
    private readonly object _statsGate = new();
    private readonly ManualResetEventSlim _stopSignal = new(false);
    private readonly IfGainTrim _trim;
    private Thread? _controlThread;
    private volatile bool _running;

    private double _center;
    private bool _directNow;
    private int[] _gains = R82xxGains;
    private int _gainStep, _activeStep;
    private bool _autoGain = true, _holdGain, _biasT;
    private double _ppm;
    // Read by the S-meter on the DSP thread: never behind the lock, which a restart holds for seconds.
    private double _gainDbNow;
    private double _meterTrimNow = TunerMeterTrimDb;
    // The step an overload cut the gain to, and until when the loop may not use more gain than that.
    private int _clipStep;
    private long _clipHoldUntilTicks;

    // The stream's thread.
    private IqDecimator _decimator = new(1);
    private double[] _conv = [];
    private int _oddByte = -1;
    private volatile bool _retunePending;
    private long _discardUntilTicks;
    private long _statsFromTicks;
    private bool _tuneFailed;
    private long _lastBytesTicks;
    private volatile string? _streamEnded;

    // Read by the control thread ten times a second.
    private double _powerSum;
    private long _powerCount, _clipCount;
    private long _overloads;
    private volatile bool _overloaded;

    protected RtlSourceBase(ILogger log)
    {
        _log = log;
        _trim = new IfGainTrim(GainSetPointDbfs, 0, 50);
    }

    // ---- what a transport provides --------------------------------------------------------

    /// <summary>What was opened: the radio, its tuner's gains (tenths of a dB, lowest first), whether it
    /// upconverts HF itself (a Blog V4) and whether it has a bias T.</summary>
    protected readonly record struct Opened(IqRadioInfo Radio, int[] Gains, bool Upconverts, bool HasBiasT, string Tuner);

    /// <summary>Open the radio named by <paramref name="serial"/> (any when null, unless <paramref name="onlyThis"/>).
    /// Throws <see cref="InvalidOperationException"/> with a sentence for the operator.</summary>
    protected abstract Opened OpenDevice(string? serial, bool onlyThis);
    protected abstract void CloseDevice();
    protected abstract void DeviceSetSampleRate(int hz);
    protected abstract void DeviceSetCenter(uint hz);
    /// <summary>0 off, 2 the Q branch.</summary>
    protected abstract void DeviceSetDirectSampling(int mode);
    /// <summary>Manual tuner gain (the tuner's own AGC is never used: its gain could not be known).</summary>
    protected abstract void DeviceSetTunerGain(int tenthsDb);
    /// <summary>The RTL2832's digital AGC.</summary>
    protected abstract void DeviceSetRtlAgc(bool on);
    protected abstract void DeviceSetPpm(int ppm);
    protected abstract void DeviceSetBiasT(bool on);
    /// <summary>Start delivering bytes to <see cref="OnRawBytes"/> on a thread of the transport's own.</summary>
    protected abstract void DeviceStartStream();
    /// <summary>Stop the stream; on return <see cref="OnRawBytes"/> is no longer called.</summary>
    protected abstract void DeviceStopStream();

    /// <summary>How long after a gain change the samples still come from before it: what the transport holds
    /// queued (librtlsdr's buffers, or a socket and the server's queue). The automatic gain ignores that much.</summary>
    protected virtual TimeSpan GainSettle => TimeSpan.FromMilliseconds(300);

    // ---- IIqSource ------------------------------------------------------------------------

    public abstract string Family { get; }
    public string Description => Radio is { } r ? $"{r.Model} {r.Serial}" : Family;
    public abstract IReadOnlyList<IqRadioInfo> Radios();
    public IqRadioInfo? Radio { get; private set; }
    public string? Serial { get; set; }
    public bool OnlyThisRadio { get; set; }
    public IReadOnlyList<int> SampleRates => Rates;
    public int SampleRateHz { get; private set; }
    public double CenterHz { get { lock (_ctl) return _center; } }
    public double MaxFrequencyHz => TunerMaxHz;
    public bool IsRunning => _running;

    public event IqBlockHandler? Samples;
    public event Action<string>? Failed;

    /// <summary>The tuner chip, once started ("R820T").</summary>
    public string TunerChip { get; private set; } = "";
    /// <summary>The dongle upconverts HF itself (RTL-SDR Blog V4): no direct sampling.</summary>
    public bool Upconverts { get; private set; }
    /// <summary>Which way the present frequency reaches the converter.</summary>
    public RtlHfPath HfPath
    {
        get
        {
            lock (_ctl)
            {
                if (_directNow) return RtlHfPath.DirectSampling;
                return Upconverts && _center < 28_800_000 ? RtlHfPath.Upconverter : RtlHfPath.Tuner;
            }
        }
    }

    /// <summary>The gain of each step, in dB, step 0 (the most gain) first.</summary>
    public IReadOnlyList<double> GainStepsDb
    {
        get { lock (_ctl) return [.. _gains.Reverse().Select(g => g / 10.0)]; }
    }

    public void Start(int sampleRateHz, double centerHz)
    {
        if (!Rates.Contains(sampleRateHz))
            throw new InvalidOperationException($"Could not start the receiver: {sampleRateHz / 1e3:0.###} kHz is not one of its rates.");
        lock (_ctl)
        {
            if (_running) return;
            _stopSignal.Reset();
            OpenAndConfigure(sampleRateHz, centerHz);
            SampleRateHz = sampleRateHz;
            _running = true;
            _controlThread = new Thread(ControlLoop) { IsBackground = true, Name = "rtl-control" };
            _controlThread.Start();
        }
        _log.LogInformation("rtl.start {Radio} tuner={Tuner} rate={Rate} centre={Centre} path={Path}",
            Description, TunerChip, sampleRateHz, centerHz, HfPath);
    }

    // Under _ctl. On failure the device is closed again and the exception passed on.
    private void OpenAndConfigure(int sampleRateHz, double centerHz)
    {
        try
        {
            var opened = OpenDevice(Serial, OnlyThisRadio);
            Radio = opened.Radio;
            _gains = opened.Gains.Length > 0 ? opened.Gains : [0];
            Upconverts = opened.Upconverts;
            HasBiasT = opened.HasBiasT;
            TunerChip = opened.Tuner;
            _gainStep = Math.Clamp(_gainStep, 0, _gains.Length - 1);
            if (!_autoGain || _activeStep < _gainStep) _activeStep = _gainStep;
            _activeStep = Math.Clamp(_activeStep, 0, _gains.Length - 1);

            _decimator = new IqDecimator(HardwareRateHz / sampleRateHz);
            _oddByte = -1;
            ResetStats();
            ForgetLevel();
            _center = Clamp(centerHz);
            _tuneFailed = false;
            DeviceSetSampleRate(HardwareRateHz);
            // Always, 0 too: an rtl_tcp server keeps the last client's correction.
            DeviceSetPpm((int)Math.Round(_ppm));
            _directNow = WantsDirect(_center, Upconverts, false);
            DeviceSetDirectSampling(_directNow ? 2 : 0);
            ApplyGainLocked();
            DeviceSetCenter((uint)_center);
            if (HasBiasT) DeviceSetBiasT(_biasT);
            _streamEnded = null;
            Volatile.Write(ref _lastBytesTicks, Stopwatch.GetTimestamp());
            DeviceStartStream();
        }
        catch
        {
            try { DeviceStopStream(); } catch { }
            try { CloseDevice(); } catch { }
            throw;
        }
    }

    public void Stop()
    {
        Thread? control;
        lock (_ctl)
        {
            control = _controlThread;
            _controlThread = null;
            _running = false;
            _stopSignal.Set();
        }
        if (control is not null && control != Thread.CurrentThread) control.Join();
        lock (_ctl)
        {
            // The Blog dongles keep their bias T on after closing (and an rtl_tcp server keeps it for the
            // next client): no DC left on the antenna once the receiver is put away.
            if (HasBiasT && _biasT)
                try { DeviceSetBiasT(false); } catch (Exception ex) { _log.LogDebug(ex, "rtl.stop bias T"); }
            try { DeviceStopStream(); } catch (Exception ex) { _log.LogDebug(ex, "rtl.stop stream"); }
            try { CloseDevice(); } catch (Exception ex) { _log.LogDebug(ex, "rtl.stop close"); }
        }
    }

    public virtual void Dispose()
    {
        Stop();
        GC.SuppressFinalize(this);
    }

    public void Tune(double centerHz)
    {
        double hz = Clamp(centerHz);
        lock (_ctl)
        {
            // The same frequency again is sent again if the last try failed, so the next dial move isn't needed.
            if (hz == _center && !_tuneFailed) return;
            _center = hz;
            if (!_running) return;
            try
            {
                bool direct = WantsDirect(hz, Upconverts, _directNow);
                if (direct != _directNow)
                {
                    _log.LogInformation("rtl.hf {Path} at {Hz}", direct ? "direct sampling (Q branch)" : "the tuner", hz);
                    DeviceSetDirectSampling(direct ? 2 : 0);
                    _directNow = direct;
                    // A tuner brought back from direct sampling is re-initialised: its gain with it.
                    ForgetLevel();
                    ApplyGainLocked();
                }
                DeviceSetCenter((uint)hz);
                _tuneFailed = false;
                _retunePending = true;
            }
            catch (Exception ex)
            {
                _tuneFailed = true;
                _log.LogWarning(ex, "rtl.tune {Hz} failed", hz);
            }
        }
    }

    private static double Clamp(double hz) => Math.Clamp(Math.Round(hz), 1, TunerMaxHz);

    /// <summary>Direct sampling for this frequency, given where the front end is now.
    /// Never on a dongle that upconverts HF itself.</summary>
    internal static bool WantsDirect(double hz, bool upconverts, bool directNow)
    {
        if (upconverts) return false;
        double threshold = directNow ? TunerMinHz + HfHysteresisHz : TunerMinHz;
        return hz < threshold;
    }

    // One input: nothing to choose.
    public IReadOnlyList<string> Antennas => [];
    public string Antenna { get => ""; set { } }

    public bool HasBiasT { get; private set; }
    public bool BiasT
    {
        get { lock (_ctl) return _biasT; }
        set
        {
            lock (_ctl)
            {
                if (_biasT == value) return;
                _biasT = value;
                if (_running && HasBiasT) Try(() => DeviceSetBiasT(value), "bias T");
            }
        }
    }

    public bool HasFmNotch => false;
    public bool FmNotch { get => false; set { } }

    /// <summary>Whole parts per million only: librtlsdr and rtl_tcp take an integer.</summary>
    public double Ppm
    {
        get { lock (_ctl) return _ppm; }
        set
        {
            double ppm = Math.Round(value);
            lock (_ctl)
            {
                if (ppm == _ppm) return;
                _ppm = ppm;
                if (_running) Try(() => DeviceSetPpm((int)ppm), "ppm");
            }
        }
    }

    public bool AutoGain
    {
        get { lock (_ctl) return _autoGain; }
        set
        {
            lock (_ctl)
            {
                if (_autoGain == value) return;
                _autoGain = value;
                if (!value) _activeStep = _gainStep;
                ForgetLevel();
                if (_running) Try(ApplyGainLocked, "gain");
            }
        }
    }

    /// <summary>Under <see cref="AutoGain"/>, the most gain the loop may use; otherwise the gain.</summary>
    public int GainStep
    {
        get { lock (_ctl) return _gainStep; }
        set
        {
            lock (_ctl)
            {
                int step = Math.Clamp(value, 0, Math.Max(0, _gains.Length - 1));
                _gainStep = step;
                if (!_autoGain || _activeStep < step) _activeStep = step;
                ForgetLevel();
                if (_running) Try(ApplyGainLocked, "gain");
            }
        }
    }

    /// <summary>No gain control while direct sampling: the tuner is bypassed.</summary>
    public int MaxGainStep { get { lock (_ctl) return _directNow ? 0 : _gains.Length - 1; } }
    public int MostGainSteps { get { lock (_ctl) return _gains.Length - 1; } }
    public int ActiveGainStep { get { lock (_ctl) return _activeStep; } }
    public double GainDb => Volatile.Read(ref _gainDbNow);
    public double MeterTrimDb => Volatile.Read(ref _meterTrimNow);
    public bool Overloaded => _overloaded;
    public long OverloadCount => Interlocked.Read(ref _overloads);

    public bool HoldGain
    {
        get { lock (_ctl) return _holdGain; }
        set
        {
            lock (_ctl)
            {
                if (_holdGain == value) return;
                // Only our own loop moves the gain, and it stands still while held: on release the gain is
                // where it was before the transmission. The level the loop had learned included the over.
                _holdGain = value;
                if (!value)
                {
                    // What is still queued was received during the over: not counted.
                    ForgetLevel();
                    Volatile.Write(ref _statsFromTicks, Stopwatch.GetTimestamp() + (long)(GainSettle.TotalSeconds * Stopwatch.Frequency));
                    ResetStats();
                }
            }
        }
    }

    // Step 0 is the most gain: the last entry of the table.
    private double StepDb(int step) => _gains[Math.Clamp(_gains.Length - 1 - step, 0, _gains.Length - 1)] / 10.0;

    // Under _ctl. While direct sampling there is no tuner gain, and nothing automatic. The RTL2832's digital
    // AGC was used there at first: on an 80 m antenna it held the samples at -9 dBFS with both rails hit
    // (-15 dBFS and no clipping without it), its gain moved with the band and could not be known for the
    // S-meter (NESDR SMArt v5, 2026-12-14). It is always off.
    private void ApplyGainLocked()
    {
        Volatile.Write(ref _gainDbNow, _directNow ? 0 : StepDb(_activeStep));
        Volatile.Write(ref _meterTrimNow, _directNow ? DirectMeterTrimDb : TunerMeterTrimDb);
        Volatile.Write(ref _statsFromTicks, Stopwatch.GetTimestamp() + (long)(GainSettle.TotalSeconds * Stopwatch.Frequency));
        DeviceSetRtlAgc(false);
        if (_directNow) return;
        DeviceSetTunerGain(_gains[Math.Clamp(_gains.Length - 1 - _activeStep, 0, _gains.Length - 1)]);
    }

    private void Try(Action a, string what)
    {
        try { a(); }
        catch (Exception ex) { _log.LogWarning(ex, "rtl.set {What} failed", what); }
    }

    // ---- the stream -----------------------------------------------------------------------

    /// <summary>For an rtl_tcp server, whose stream still carries samples at its old rate for a moment
    /// after the rate is set: bytes arriving before this are thrown away.</summary>
    protected void DiscardFor(TimeSpan span) =>
        Volatile.Write(ref _discardUntilTicks, Stopwatch.GetTimestamp() + (long)(span.TotalSeconds * Stopwatch.Frequency));

    /// <summary>Raw bytes from the converter: unsigned 8-bit I, Q, I, Q... Any length (a TCP read may split a pair).
    /// Called on the transport's stream thread only.</summary>
    protected void OnRawBytes(ReadOnlySpan<byte> raw)
    {
        long now = Stopwatch.GetTimestamp();
        Volatile.Write(ref _lastBytesTicks, now);
        if (now < Volatile.Read(ref _discardUntilTicks) || raw.IsEmpty) return;

        int pairs = (raw.Length + (_oddByte >= 0 ? 1 : 0)) / 2;
        if (_conv.Length < 2 * pairs) _conv = new double[Math.Max(2 * pairs, 2 * _conv.Length)];
        var conv = _conv;
        int at = 0, k = 0;
        long clips = 0;
        double power = 0;
        if (_oddByte >= 0 && raw.Length > 0)
        {
            byte bi = (byte)_oddByte, bq = raw[0];
            Convert(bi, bq, conv, 0, ref power, ref clips);
            at = 1;
            k = 1;
            _oddByte = -1;
        }
        for (; at + 1 < raw.Length; at += 2, k++)
            Convert(raw[at], raw[at + 1], conv, 2 * k, ref power, ref clips);
        if (at < raw.Length) _oddByte = raw[at];
        if (k == 0) return;

        // Samples still from before the last gain change are not counted: the loop would act on them twice.
        if (now >= Volatile.Read(ref _statsFromTicks))
        {
            lock (_statsGate)
            {
                _powerSum += power;
                _powerCount += k;
                _clipCount += clips;
            }
        }

        var output = _decimator.Process(conv.AsSpan(0, 2 * k));
        if (output.IsEmpty) return;
        bool retuned = _retunePending;
        if (retuned) _retunePending = false;
        var info = new IqBlockInfo(SampleRateHz, retuned, 0);
        try { Samples?.Invoke(output, in info); }
        catch (Exception ex) { _log.LogWarning(ex, "rtl.samples handler threw"); }
    }

    private static void Convert(byte bi, byte bq, double[] conv, int at, ref double power, ref long clips)
    {
        double i = (bi - 127.5) / 128.0, q = (bq - 127.5) / 128.0;
        conv[at] = i;
        conv[at + 1] = q;
        power += i * i + q * q;
        if (bi is 0 or 255 || bq is 0 or 255) clips++;
    }

    /// <summary>The transport's stream ended without being asked to (unplugged, connection closed).</summary>
    protected void OnStreamEnded(string why) => _streamEnded = why;

    private void ResetStats()
    {
        lock (_statsGate)
        {
            _powerSum = 0;
            _powerCount = 0;
            _clipCount = 0;
        }
        _overloaded = false;
    }

    // ---- the control thread: automatic gain and the watchdog -----------------------------

    private static readonly TimeSpan Reading = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan StallAfter = TimeSpan.FromSeconds(3);

    private void ControlLoop()
    {
        while (!_stopSignal.Wait(Reading))
        {
            string? why = _streamEnded;
            long quiet = Stopwatch.GetTimestamp() - Volatile.Read(ref _lastBytesTicks);
            if (why is null && quiet > StallAfter.TotalSeconds * Stopwatch.Frequency)
                why = "no samples for three seconds";
            if (why is not null)
            {
                if (!Recover(why)) return;
                continue;
            }
            GainTick();
        }
    }

    private void GainTick()
    {
        double power;
        long count, clips;
        lock (_statsGate)
        {
            power = _powerSum;
            count = _powerCount;
            clips = _clipCount;
            _powerSum = 0;
            _powerCount = 0;
            _clipCount = 0;
        }
        if (count == 0) return;
        lock (_ctl)
        {
            if (!_running) return;
            bool clipped = clips > ClipShare * count;
            if (_holdGain)
            {
                // The rig's own transmission on the shared feed: not an overload to act on or report.
                _overloaded = false;
                return;
            }
            _overloaded = clipped;
            if (clipped) Interlocked.Increment(ref _overloads);
            if (!_autoGain || _directNow) return;

            double dbfs = 10 * Math.Log10(Math.Max(power / count, 1e-12));
            int step = NextStep(_activeStep, _gainStep, clipped, dbfs);
            if (step == _activeStep) return;
            _activeStep = step;
            Try(ApplyGainLocked, "gain");
        }
    }

    // Under _ctl. An overload takes about 6 dB off at once; otherwise the level is trimmed towards the set
    // point as the SDRplay IF gain is (IfGainTrim: the median of the last seconds, not each burst). After an
    // overload the trim starts again slowly (no quick readings: they would put the gain straight back) and
    // may not go above the cut gain for ClipHold.
    private int NextStep(int active, int floor, bool clipped, double dbfs)
    {
        int last = _gains.Length - 1;
        double most = _gains[last] / 10.0;
        long now = Stopwatch.GetTimestamp();
        if (clipped)
        {
            _trim.Reset(quick: false);
            int cut = StepFor(StepDb(active) - 6, floor, last, roundDown: true);
            _clipStep = cut;
            _clipHoldUntilTicks = now + (long)(ClipHold.TotalSeconds * Stopwatch.Frequency);
            return cut;
        }
        if (now < _clipHoldUntilTicks) floor = Math.Max(floor, _clipStep);
        int gr = (int)Math.Round(most - StepDb(active));
        int next = _trim.Next(gr, dbfs);
        if (next == gr) return active;
        return StepFor(most - next, floor, last, roundDown: next > gr);
    }

    // Under _ctl. What reaches the converter has changed (the band, the path, the operator's step): an
    // earlier overload says nothing about it.
    private void ForgetLevel()
    {
        _trim.Reset();
        _clipHoldUntilTicks = 0;
    }

    // The step for a target gain: turning down, the most gain at or below the target; turning up, the least
    // gain at or above it (so a change smaller than a step still moves). Never more gain than the operator's
    // floor allows. Step 0 has the most gain, so StepDb falls as the step rises.
    private int StepFor(double targetDb, int floor, int last, bool roundDown)
    {
        int step;
        if (roundDown)
        {
            step = last;
            for (int s = 0; s <= last; s++)
                if (StepDb(s) <= targetDb + 1e-9) { step = s; break; }
        }
        else
        {
            step = 0;
            for (int s = last; s >= 0; s--)
                if (StepDb(s) >= targetDb - 1e-9) { step = s; break; }
        }
        return Math.Clamp(step, Math.Min(floor, last), last);
    }

    // The stream stopped by itself: close, wait, open again, twice; then tell the engine.
    private bool Recover(string why)
    {
        _log.LogWarning("rtl.stall {Radio}: {Why}; restarting", Description, why);
        lock (_ctl)
        {
            try { DeviceStopStream(); } catch { }
            try { CloseDevice(); } catch { }
        }
        string last = why;
        foreach (var wait in new[] { TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4) })
        {
            if (_stopSignal.Wait(wait)) return false;
            lock (_ctl)
            {
                if (!_running) return false;
                try
                {
                    // The same dongle, even if it was opened as "the first one".
                    Serial = Radio?.Serial ?? Serial;
                    OnlyThisRadio = true;
                    OpenAndConfigure(SampleRateHz, _center);
                    _log.LogInformation("rtl.recovered {Radio}", Description);
                    return true;
                }
                catch (Exception ex)
                {
                    last = ex.Message;
                    _log.LogWarning("rtl.restart failed: {Why}", ex.Message);
                }
            }
        }
        lock (_ctl)
        {
            if (!_running) return false;
            _running = false;
            _controlThread = null;
        }
        _log.LogWarning("rtl.failed {Radio}: {Why}", Description, last);
        try { Failed?.Invoke($"The receiver stopped ({why}) and could not be started again: {last}"); }
        catch (Exception ex) { _log.LogWarning(ex, "rtl.failed handler threw"); }
        return false;
    }
}

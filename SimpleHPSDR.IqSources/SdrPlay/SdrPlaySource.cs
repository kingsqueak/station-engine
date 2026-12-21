// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris
//
// Ported from SimpleScanner (src/SimpleScanner/Radio/SdrPlay/SdrPlaySource.cs, same author and
// licence) and trimmed for a panadapter: the scanner's per-tuning IF gain memory, its retune
// timing traces and its hand-over to a helper process are left out, and so is the USB replug
// (SimpleScanner's UsbReplug needs that app's own native library). The engine's sample rates come
// from a fixed ADC rate and the API's decimator.

using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace SimpleHPSDR.IqSources.SdrPlay;

/// <summary>
/// An SDRplay RSP through the vendor's API 3.x (written for the RSPdx and RSPdx-R2; the other
/// single-tuner models stream too, without antenna selection). The RSPduo is run as one receiver,
/// in its single-tuner mode, on the tuner its chosen input belongs to (see <see cref="AntennasFor"/>).
/// The API and its background service come from SDRplay's installer; the library is loaded when first used.
///
/// Rates: the engine's 1536k, 768k, 384k and 192k. At low IF (<see cref="LowIf"/>, the default) the
/// service gives 2 MS/s, the API's decimator divides that by 1 to 8 and a resampler here takes it
/// down by 96/125; the tuner's DC offset never reaches the centre of the span. At zero IF the ADC
/// runs at <see cref="AdcRateHz"/> (3.072 MHz unless set) and the decimator divides it by 2 to 16,
/// which gives the same rates exactly, with a spike left at the centre. The API's DC and IQ
/// correction are on either way.
///
/// Gain: the LNA state is fixed at <see cref="GainStep"/>, or with <see cref="AutoGain"/> moved by
/// <see cref="AutoGainStep"/>. The IF gain reduction is set from the level of the samples ten times
/// a second (<see cref="IfAuto"/>; see <see cref="NextIfGr"/>), or held where it is put. The
/// service's own IF AGC is used only when <see cref="VendorIfAgc"/> asks for it: it slows retunes
/// (measured by SimpleScanner on an RSPdx, 2026-11-24: 400 to 500 ms a retune with it on, 13 ms off).
///
/// HDR mode (<see cref="Hdr"/>): an RSPdx or RSPdx-R2 through simplersp, below 2 MHz, takes the antenna past the
/// tuner to a converter. On unless switched off.
/// </summary>
public sealed unsafe class SdrPlaySource : IIqSource
{
    public const string FamilyName = "SDRplay";

    /// <summary>The output rates, in Hz: what the engine's span ladder uses.</summary>
    public static readonly IReadOnlyList<int> Rates = [1_536_000, 768_000, 384_000, 192_000];

    /// <summary>The ADC rate used unless <see cref="AdcRateHz"/> is set: twice the widest output rate.
    /// Below 6.048 MHz the RSPs' ADC gives 14 bits (12 above it).</summary>
    public const int DefaultAdcRateHz = 3_072_000;

    private readonly ILogger _log;

    public SdrPlaySource(ILogger? log = null) => _log = log ?? NullLogger.Instance;

    /// <summary>
    /// The radios plugged in and free now. One that another program (or another source in this
    /// one) has open is not listed. Throws if the API is not installed or its service is not answering.
    /// </summary>
    public static IReadOnlyList<IqRadioInfo> ListRadios()
    {
        // The driver is not changed (ChangeDriver) while it is being asked.
        lock (ApiLock) return ListRadiosLocked();
    }

    private static IReadOnlyList<IqRadioInfo> ListRadiosLocked()
    {
        EnsureApi();
        var devices = stackalloc DeviceT[16];
        uint count = 0;
        var found = new List<IqRadioInfo>();
        Native.LockDeviceApi();
        try
        {
            if (Native.GetDevices(devices, &count, 16) != Err.Success) return found;
            for (int k = 0; k < count; k++)
                if (devices[k].Valid != 0)
                    found.Add(new IqRadioInfo(FamilyName, ModelName(devices[k].HwVer), SerialOf(&devices[k]))
                    {
                        Antennas = AntennasFor(devices[k].HwVer) is { Count: > 1 } a ? a : [],
                    });
        }
        finally { Native.UnlockDeviceApi(); }
        return found;
    }

    /// <summary>Whether SDRplay's API looks installed here (a file check; nothing is loaded).</summary>
    public static bool ApiLooksInstalled() => Native.LooksInstalled();

    /// <summary>Whether the RSP driver in use is on this computer (a file check; nothing is loaded).</summary>
    public static bool DriverLooksInstalled() => RspDrivers.Current == RspDriver.SimpleRsp ? RspDrivers.HasSimpleRsp : Native.LooksInstalled();

    public string Family => FamilyName;

    /// <summary>
    /// The serial number of the radio to open at the next <see cref="Start"/>. With none, or when
    /// that radio is not there, the first RSPdx found is opened, or else the first radio of any model.
    /// </summary>
    public string? Serial { get; set; }

    /// <summary>When the radio named by <see cref="Serial"/> is not there, <see cref="Start"/> fails;
    /// it does not open another.</summary>
    public bool OnlyThisRadio { get; set; }

    public IqRadioInfo? Radio { get; private set; }

    public IReadOnlyList<IqRadioInfo> Radios()
    {
        var free = ListRadios();
        // The API leaves out a radio that is open, ours included.
        if (_running && Radio is { } mine && !free.Contains(mine)) return [mine, .. free];
        return free;
    }

    private static string SerialOf(DeviceT* d) => Marshal.PtrToStringUTF8((nint)d->SerNo) ?? "";

    private const int AgcSetPointDbfs = -30, AgcMode50Hz = 2, MaxIfGr = 59, MinIfGr = 20;
    private const double RetuneTimeoutMs = 500;
    private const double MaxRfHz = 2e9;             // the top of the tuning range the service accepts (the bottom is above 0)
    private const double MinAdcHz = 2e6, MaxAdcHz = 10.66e6;

    private static readonly object ApiLock = new();
    private static bool _apiOpen;

    private readonly object _gate = new();
    private readonly object _lifecycle = new();      // Start and Stop never overlap; callbacks take no lock
    private DeviceT _device;
    private DeviceParamsT* _params;
    private GCHandle _self;
    private Timer? _housekeeping;
    private readonly AutoGainStep _auto = new();
    private double[] _iq = [];
    private bool _running, _autoGain = true, _biasT, _fmNotch, _ifAuto = true, _hdr = true;
    private int _hdrBwKhz;                          // 0: the width follows the sample rate
    private double _ppm;
    private int _gainStep, _activeStep, _ifGr = 40;
    private string _antenna = "Antenna A";
    private int _tuner = Native.TunerA;             // the tuner in use: B only on an RSPduo's Tuner 2
    private readonly HashSet<string> _refused = []; // the kinds of update the API has refused since the start (logged once each)
    private volatile bool _retunePending, _announceRetune, _overloadAckPending, _overloaded;
    private long _retuneStart;
    private long _lastStream;                       // when the stream callback last ran (Stopwatch ticks)
    private int _recovering;                        // 1 while a stalled radio is being restarted
    private long _lastRecovery;                     // when the last restart after a stall was made
    private long _started;
    private double _gainDb;
    // The stream's sample numbers: a gap is samples the radio lost.
    private bool _haveSampleNum;
    private uint _nextSampleNum;
    private long _dropped, _droppedEvents, _heldBack, _delivered;

    // ---- rates --------------------------------------------------------------------------------

    /// <summary>The ADC rate for the next <see cref="Start"/>, in Hz. Each output rate must divide it by 1, 2, 4, 8, 16 or 32.</summary>
    public int AdcRateHz { get; set; } = DefaultAdcRateHz;

    /// <summary>
    /// Low IF instead of zero IF, read at the start: the tuner works at a 1.620 MHz IF from a 6 MHz ADC and the
    /// service mixes it down to 2 MS/s, so the tuner's DC offset never reaches the centre of the span (measured
    /// 2026-12-13: nothing over the floor, against 3 to 20 dB at zero IF). Its own rates are 2 MS/s divided by
    /// 1 to 32 (2000k, 1000k, 500k, 250k, 125k); for one of the engine's rates the next of those above it is
    /// resampled by 96/125 (see <see cref="LowIfPlanFor"/>). The IF filter is at most 1.536 MHz.
    /// Zero IF is for a set-up where low IF does worse.
    /// </summary>
    public bool LowIf { get; set; } = true;

    /// <summary>The resampler's ratio from low IF's rates to the engine's: 2000k x 96/125 = 1536k.</summary>
    internal const int LowIfUp = 96, LowIfDown = 125;

    /// <summary>The rate the radio itself delivers, before any resampling here (the same as
    /// <see cref="SampleRateHz"/> unless <see cref="Resampling"/>).</summary>
    public int DeviceRateHz { get; private set; }
    /// <summary>The samples are resampled by 96/125 on their way out.</summary>
    public bool Resampling => _resampler is not null;

    private RationalResampler? _resampler;
    private double[] _resampled = [];

    /// <summary>
    /// How low IF gives <paramref name="outHz"/>: the radio's own rate and the API's decimation for it, and
    /// whether the result is then resampled by 96/125. One of low IF's own rates comes straight through;
    /// one of the engine's comes from the rate 125/96 above it. Null when neither fits.
    /// </summary>
    internal static (int DeviceHz, int Decimation, bool Resample)? LowIfPlanFor(int outHz)
    {
        if (LowIfDecimationFor(outHz) is int direct) return (outHz, direct, false);
        if (outHz <= 0 || (long)outHz * LowIfDown % LowIfUp != 0) return null;
        int deviceHz = (int)((long)outHz * LowIfDown / LowIfUp);
        return LowIfDecimationFor(deviceHz) is int d ? (deviceHz, d, true) : null;
    }

    /// <summary>What the service delivers at low IF before any decimation, and the ADC rate and IF that give it.</summary>
    internal const int LowIfOutHz = 2_000_000, LowIfAdcHz = 6_000_000, LowIfKhz = 1620;

    /// <summary>The decimator's half-band filters (1) rather than its plain averaging (0); read at the start.</summary>
    public bool WideBandDecimation { get; set; } = true;

    public IReadOnlyList<int> SampleRates => Rates;
    public int SampleRateHz { get; private set; }
    /// <summary>The API's decimation factor in use (1 for none).</summary>
    public int Decimation { get; private set; } = 1;
    /// <summary>The IF filter in use, in kHz.</summary>
    public int IfBandwidthKhz { get; private set; }
    /// <summary>The IF in use, in kHz: 0 for zero IF.</summary>
    public int IfKhz { get; private set; }
    /// <summary>The ADC rate in use, in Hz (6 MHz at low IF, whatever <see cref="AdcRateHz"/> asks for).</summary>
    public int ActualAdcRateHz { get; private set; }

    /// <summary>The decimation that gives <paramref name="outHz"/> at low IF (from its 2 MS/s), or null when none does.</summary>
    internal static int? LowIfDecimationFor(int outHz)
    {
        if (outHz <= 0 || LowIfOutHz % outHz != 0) return null;
        int d = LowIfOutHz / outHz;
        return d is 1 or 2 or 4 or 8 or 16 or 32 ? d : null;
    }

    /// <summary>The decimation that takes <paramref name="adcHz"/> to <paramref name="outHz"/>, or null when
    /// no factor the API has (1 to 32, a power of two) does it exactly or the ADC rate is outside its range.</summary>
    internal static int? DecimationFor(int adcHz, int outHz)
    {
        if (adcHz < MinAdcHz || adcHz > MaxAdcHz || outHz <= 0 || adcHz % outHz != 0) return null;
        int d = adcHz / outHz;
        return d is 1 or 2 or 4 or 8 or 16 or 32 ? d : null;
    }

    // ---- counters, for the bench and the engine's log ---------------------------------------

    /// <summary>Samples the radio's stream lost since the start (gaps in its sample numbers).</summary>
    public long DroppedSamples => Interlocked.Read(ref _dropped);
    /// <summary>How many gaps there were.</summary>
    public long DropEvents => Interlocked.Read(ref _droppedEvents);
    /// <summary>Samples held back while a retune was in flight (still at the old frequency).</summary>
    public long HeldBackSamples => Interlocked.Read(ref _heldBack);
    /// <summary>Samples passed on since the start.</summary>
    public long DeliveredSamples => Interlocked.Read(ref _delivered);

    // ---- IF gain ----------------------------------------------------------------------------
    private const double IfSetPointDbfs = AgcSetPointDbfs, DwellMs = 250;
    private readonly IfGainTrim _ifTrim = new(IfSetPointDbfs, MinIfGr, MaxIfGr);
    private const int PowerEvery = 8, PowerEnough = 2000;
    private readonly object _powerLock = new();     // a leaf: nothing else is taken inside it
    private double _powerSum;
    private long _powerCount;
    private int _grCmd = 40;                        // the IF gain reduction last sent
    private double _gainBase;                       // the gain with no IF reduction, from the radio's last report

    /// <summary>For testing the watchdog: drop every block, as a radio whose USB pipe has jammed does.
    /// Cleared when the watchdog restarts the radio.</summary>
    internal bool SimulateStall { get => _simulateStall; set => _simulateStall = value; }
    private volatile bool _simulateStall;

    /// <summary>
    /// The IF gain reduction to use after the samples measured <paramref name="dbfs"/> (mean power
    /// against full scale) at a reduction of <paramref name="gr"/>: what brings them to the set point,
    /// within the radio's range; no change for a small error.
    /// </summary>
    internal static int NextIfGr(int gr, double dbfs) => IfGainTrim.Direct(gr, dbfs, IfSetPointDbfs, MinIfGr, MaxIfGr);

    // The mean power of the samples since this was last called, or null with too few to go by.
    private double? TakePower()
    {
        double sum;
        long count;
        lock (_powerLock)
        {
            (sum, count) = (_powerSum, _powerCount);
            _powerSum = 0;
            _powerCount = 0;
        }
        return count >= PowerEnough ? 10 * Math.Log10(sum / count + 1e-12) : null;
    }

    /// <summary>Use the service's IF AGC, not ours; read when the radio is started.</summary>
    public bool VendorIfAgc { get; set; }

    /// <summary>Our IF gain: trimmed to the level of the samples. Off: held at <see cref="IfGainReductionDb"/>.</summary>
    public bool IfAuto
    {
        get => _ifAuto;
        set { lock (_gate) _ifAuto = value; }
    }

    /// <summary>The IF gain reduction in dB (20 to 59). Set by hand: sent at once and held while <see cref="IfAuto"/> is off.</summary>
    public int IfGainReductionDb
    {
        get => _ifGr;
        set
        {
            lock (_gate)
            {
                int gr = Math.Clamp(value, MinIfGr, MaxIfGr);
                if (!_running)
                {
                    _ifGr = _grCmd = gr;
                    return;
                }
                if (VendorIfAgc || gr == _grCmd) return;
                SetIfGr(gr, "IF gain");
            }
        }
    }

    public string Description { get; private set; } = "SDRplay RSP";
    public double CenterHz { get; private set; }
    public double MaxFrequencyHz => MaxRfHz;
    public bool IsRunning => _running;
    public event IqBlockHandler? Samples;
    public event Action<string>? Failed;

    /// <summary>The model's antenna inputs, known once the radio has been opened (none before: the choice
    /// given then is kept, and checked against the model's inputs at the start).</summary>
    public IReadOnlyList<string> Antennas { get; private set; } = [];
    // With our own IF gain the reduction just sent counts at once: the radio's report of it comes later.
    public double GainDb => VendorIfAgc ? Volatile.Read(ref _gainDb) : Volatile.Read(ref _gainBase) - Volatile.Read(ref _grCmd);
    public bool Overloaded => _overloaded;
    /// <summary>Overloads reported since the radio was made: a short one between two looks still counts.</summary>
    public long OverloadCount => Interlocked.Read(ref _overloadReports);
    private long _overloadReports;
    public int ActiveGainStep => _activeStep;
    public int MaxGainStep => MaxLnaState(CenterHz);
    /// <summary>The tuner in use (<see cref="Native.TunerA"/>, or <see cref="Native.TunerB"/> on an RSPduo's Tuner 2).</summary>
    internal int Tuner => _tuner;
    public int MostGainSteps => MostLnaStates();

    // ---- start and stop -------------------------------------------------------------------

    // The owner wants the radio running: set by Start, cleared by Stop. What a recovery goes by before it starts the
    // radio again: its own stop and start leave it alone.
    private volatile bool _wanted;

    public void Start(int sampleRateHz, double centerHz)
    {
        _wanted = true;
        bool held = _held;
        try
        {
            try { StartRadio(sampleRateHz, centerHz); }
            // Kept open and gone since, or not starting again: open it afresh.
            catch (InvalidOperationException) when (held) { StartRadio(sampleRateHz, centerHz); }
        }
        catch
        {
            _wanted = false;
            throw;
        }
    }

    // A recovery's restart: only if the radio has not been stopped by its owner meanwhile. Under the lock Stop takes,
    // so a Stop that comes during it waits and then stops the radio just started.
    private bool StartIfWanted(int sampleRateHz, double centerHz)
    {
        lock (_lifecycle)
        {
            if (!_wanted) return false;
            StartRadio(sampleRateHz, centerHz);
            return true;
        }
    }

    private void StartRadio(int sampleRateHz, double centerHz)
    {
        lock (_lifecycle)
        lock (_gate)
        {
            if (_running) return;
            // Said here, not left to the API: its answer to a centre outside the range is a plain "Fail".
            if (!(centerHz > 0 && centerHz <= MaxRfHz))
                throw new InvalidOperationException($"Could not start the radio: a centre frequency of {centerHz / 1e6:0.###} MHz is outside its range.");
            bool lowIf = LowIf;
            var lowIfPlan = lowIf ? LowIfPlanFor(sampleRateHz) : null;
            if ((lowIf ? lowIfPlan?.Decimation : DecimationFor(AdcRateHz, sampleRateHz)) is not int decimation)
                throw new InvalidOperationException(lowIf
                    ? $"Could not start the radio: {sampleRateHz / 1e3:0.###} kHz is not a rate low IF gives."
                    : $"Could not start the radio: {sampleRateHz / 1e3:0.###} kHz does not come from an ADC rate of {AdcRateHz / 1e6:0.###} MHz.");
            bool resample = lowIfPlan?.Resample == true;
            int adcHz = lowIf ? LowIfAdcHz : AdcRateHz;
            EnsureApi();

            var devices = stackalloc DeviceT[16];
            uint count = 0;
            bool held = _held;
            _held = false;
            if (held && Serial is { Length: > 0 } same && Radio?.Serial != same) { Release(); held = false; }
            if (!held) Native.LockDeviceApi();
            if (!held) try
            {
                Check(Native.GetDevices(devices, &count, 16), "list the radios");
                int pick = -1;
                bool dx = false, exact = false;
                for (int k = 0; k < count; k++)
                {
                    if (devices[k].Valid == 0) continue;
                    if (Serial is { Length: > 0 } wanted && SerialOf(&devices[k]) == wanted) { pick = k; exact = true; break; }
                    if (pick < 0) pick = k;
                    if (!dx && devices[k].HwVer is Native.HwRspDx or Native.HwRspDxR2) { pick = k; dx = true; }
                }
                if (OnlyThisRadio && Serial is { Length: > 0 } && !exact)
                    throw new InvalidOperationException($"Receiver {Serial} not found. Check that it is plugged in and that no other program is using it.");
                if (pick < 0)
                    throw new InvalidOperationException("No SDRplay radio found. Check that it is plugged in and that no other program is using it.");
                _device = devices[pick];
                _tuner = Native.TunerA;
                if (_device.HwVer == Native.HwRspDuo) ChooseDuoMode(SerialOf(&devices[pick]));
                _device.Tuner = _tuner;
                fixed (DeviceT* d = &_device) Check(Native.SelectDevice(d), "open the radio");
            }
            finally { Native.UnlockDeviceApi(); }

            bool isDx = _device.HwVer is Native.HwRspDx or Native.HwRspDxR2;
            string serial;
            fixed (DeviceT* d = &_device) serial = SerialOf(d);
            Description = $"{ModelName(_device.HwVer)} {serial}";
            Radio = new IqRadioInfo(FamilyName, ModelName(_device.HwVer), serial);
            Antennas = AntennasFor(_device.HwVer);
            if (!Antennas.Contains(_antenna)) _antenna = Antennas[0];
            _refused.Clear();

            try
            {
                DeviceParamsT* p;
                Check(Native.GetDeviceParams(_device.Dev, &p), "read the radio's settings");
                // Null for an RSPduo slave (not used here) and never expected otherwise: said plainly, not a crash.
                if (p == null || p->DevParams == null || (_tuner == Native.TunerB ? p->RxChannelB : p->RxChannelA) == null)
                    throw new InvalidOperationException("Could not read the radio's settings: the API gave none for this tuner.");
                _params = p;
                SampleRateHz = sampleRateHz;
                DeviceRateHz = lowIfPlan?.DeviceHz ?? sampleRateHz;
                _resampler = resample ? new RationalResampler(LowIfUp, LowIfDown) : null;
                Decimation = decimation;
                IfBandwidthKhz = lowIf ? Math.Min(BandwidthFor(sampleRateHz), 1536) : BandwidthFor(sampleRateHz);
                IfKhz = lowIf ? LowIfKhz : 0;
                ActualAdcRateHz = adcHz;
                CenterHz = centerHz;
                _activeStep = Math.Min(_gainStep, MaxLnaState(centerHz));
                _grCmd = _ifGr = Math.Clamp(_ifGr, MinIfGr, MaxIfGr);
                TakePower();
                _holdApplied = false;
                _heldGain = null;
                _gainHistoryAt = _gainHistoryCount = 0;
                p->DevParams->FsFreq.FsHz = adcHz;
                if (isDx) p->DevParams->RspDxParams.AntennaSel = Antennas.ToList().IndexOf(_antenna);
                WriteBiasT(p, out _, out _);
                WriteFmNotch(p, out _, out _);
                p->DevParams->Ppm = _ppm;
                var ch = Ch;
                WriteHdr(p);
                if (IsDuo && _tuner == Native.TunerA)
                    ch->RspDuoTunerParams.Tuner1AmPortSel = OnHiZ ? Native.DuoAmPortHiZ : Native.DuoAmPort50Ohm;
                ch->TunerParams.BwType = IfBandwidthKhz;
                ch->TunerParams.IfType = IfKhz;                   // 0: zero IF
                if (lowIf) ch->TunerParams.LoMode = 1;            // the API picks the LO (sdrplay_api_LO_Auto)
                ch->TunerParams.RfFreq.RfHz = centerHz;
                ch->TunerParams.Gain.GRdB = _ifGr;
                ch->TunerParams.Gain.LnaState = (byte)_activeStep;
                ch->CtrlParams.Decimation.Enable = (byte)(decimation > 1 ? 1 : 0);
                ch->CtrlParams.Decimation.DecimationFactor = (byte)decimation;
                ch->CtrlParams.Decimation.WideBandSignal = (byte)(WideBandDecimation ? 1 : 0);
                ch->CtrlParams.DcOffset.DcEnable = 1;
                ch->CtrlParams.DcOffset.IqEnable = 1;
                ch->CtrlParams.Agc.Enable = VendorIfAgc ? AgcMode50Hz : 0;
                ch->CtrlParams.Agc.SetPointDbfs = AgcSetPointDbfs;

                _self = GCHandle.Alloc(this);
                CallbackFnsT fns;
                fns.StreamA = &OnStream;
                fns.StreamB = &OnStreamB;     // used in dual-tuner mode only, which is never asked for
                fns.Event = &OnEvent;
                _retunePending = false;
                _announceRetune = true;
                _overloaded = false;
                _haveSampleNum = false;
                _auto.Reset(); _ifTrim.Reset();
                var initErr = Native.Init(_device.Dev, &fns, (void*)GCHandle.ToIntPtr(_self));
                if (initErr != Err.Success)
                    throw new InvalidOperationException($"Could not start the radio: {Native.ErrorText(initErr)}.");
            }
            catch
            {
                if (_self.IsAllocated) _self.Free();
                Release();
                _params = null;
                throw;
            }
            _running = true;
            Volatile.Write(ref _lastStream, Stopwatch.GetTimestamp());
            _started = Stopwatch.GetTimestamp();
            Log($"started at {sampleRateHz / 1e3:0.###} kHz ({(lowIf ? $"low IF {IfKhz} kHz, ADC {adcHz / 1e6:0.###} MHz, 2 MS/s" : $"zero IF, ADC {adcHz / 1e6:0.###} MHz")} "
                + $"/ {decimation}{(resample ? $", resampled {LowIfUp}/{LowIfDown}" : "")}, IF filter {IfBandwidthKhz} kHz), "
                + $"{centerHz / 1e6:0.######} MHz, {_antenna}"
                + (HdrActive ? $", HDR mode ({ActiveHdrBandwidthKhz} kHz wide)" : "")
                + (IsDuo ? $" (tuner {(_tuner == Native.TunerB ? 2 : 1)}, single-tuner mode)" : ""));
            _housekeeping = new Timer(_ => Housekeeping(), null, 100, 100);
        }
    }

    public void Stop()
    {
        _wanted = false;
        StopRadio();
    }

    /// <summary>The radio is stopped but still selected, for the start that follows (<see cref="StopForRestart"/>).</summary>
    private bool _held;

    // simplersp hands a radio it lets go of back to SDRplay's software, and then has to load its firmware again: two
    // seconds or more at every change of rate. An RSPduo is selected afresh, as its tuner may change.
    public void StopForRestart()
    {
        _wanted = false;
        StopRadio(hold: RspDrivers.Current == RspDriver.SimpleRsp && !IsDuo);
    }

    private void StopRadio(bool hold = false)
    {
        lock (_lifecycle)
        {
            Timer? timer;
            lock (_gate)
            {
                if (!_running)
                {
                    if (_held && !hold) { _held = false; Release(); }
                    return;
                }
                _running = false;
                timer = _housekeeping;
                _housekeeping = null;
            }
            timer?.Dispose();
            // Uninit waits for the stream callback to return, so it is called outside _gate,
            // which the callback's listeners may want.
            var err = Native.Uninit(_device.Dev);
            lock (_gate)
            {
                _held = hold && err == Err.Success;
                if (!_held) Release();
                _params = null;
                // If the API would not stop, a callback may still arrive: leave it a live handle
                // to find (a small leak) rather than a freed one.
                if (err == Err.Success && _self.IsAllocated) _self.Free();
            }
        }
    }

    // Under the API's own lock, as the opening is: another radio may be starting or stopping now.
    private void Release()
    {
        Native.LockDeviceApi();
        try { fixed (DeviceT* d = &_device) Native.ReleaseDevice(d); }
        finally { Native.UnlockDeviceApi(); }
    }

    public void Dispose() => Stop();

    private static void EnsureApi()
    {
        lock (ApiLock)
        {
            if (_apiOpen) return;
            Err err;
            bool simple = RspDrivers.Current == RspDriver.SimpleRsp;
            try
            {
                if (simple) RspDrivers.HandBackOnClose();
                Native.Bind();
                err = Native.Open();
            }
            catch (DllNotFoundException)
            {
                throw new InvalidOperationException(simple
                    ? "The simplersp driver could not be loaded. Choose the SDRplay API as the RSP driver, or install the program again."
                    : "The SDRplay API is not installed. Download and install it from sdrplay.com/api, then start again.");
            }
            if (err != Err.Success && simple)
                throw new InvalidOperationException($"The simplersp driver did not start ({Native.ErrorText(err)}). Start the program again.");
            if (err != Err.Success)
                throw new InvalidOperationException(
                    $"The SDRplay API service is not answering ({Native.ErrorText(err)}). Restart the service or the computer"
                    + (RspDrivers.HasSimpleRsp ? ", or choose simplersp as the RSP driver." : "."));
            float version = 0;
            Native.ApiVersion(&version);
            if (version < 3.07f)
            {
                Native.Close();
                throw new InvalidOperationException($"SDRplay API {version:F2} is too old; version 3.07 or later is needed.");
            }
            _apiOpen = true;
            if (_closesAtExit) return;
            _closesAtExit = true;
            AppDomain.CurrentDomain.ProcessExit += (_, _) => { if (_apiOpen) Native.Close(); };
        }
    }

    private static bool _closesAtExit;

    /// <summary>Close the driver in use, if it is open, and have <paramref name="change"/> choose the one loaded from now on.
    /// Only while no RSP is in use (see <see cref="RspDrivers.Use"/>).</summary>
    internal static void ChangeDriver(Action change)
    {
        // SDRplay's service can hang, and a call into it then holds the lock: that must not hang the caller as well.
        if (!Monitor.TryEnter(ApiLock, TimeSpan.FromSeconds(3)))
            throw new InvalidOperationException("The RSP driver in use is not answering. The change takes effect when the program is next started.");
        try
        {
            if (_apiOpen) Native.Close();
            _apiOpen = false;
            Native.Unbind();
            change();
        }
        finally { Monitor.Exit(ApiLock); }
    }

    // ---- controls -------------------------------------------------------------------------

    public void Tune(double centerHz)
    {
        lock (_gate)
        {
            if (!_running)
            {
                CenterHz = centerHz;
                return;
            }
            if (!(centerHz > 0 && centerHz <= MaxRfHz) || centerHz == CenterHz) return;
            // Into HDR mode or out of it: another way to the converter, with its own gain steps.
            bool farMove = Math.Abs(centerHz - CenterHz) >= 1e6 || HdrAt(centerHz) != HdrAt(CenterHz);
            if (HdrAt(centerHz) || HdrAt(CenterHz)) HdrChanged();
            CenterHz = centerHz;
            Ch->TunerParams.RfFreq.RfHz = centerHz;
            _retuneStart = Stopwatch.GetTimestamp();
            _retunePending = true;
            var err = Native.UpdateDevice(_device.Dev, _tuner, Update.TunerFrf, UpdateExt1.None);
            if (err != Err.Success)
            {
                // Refused: say so anyway, or the samples would be held back until the time-out.
                _retunePending = false;
                _announceRetune = true;
                if (_refused.Add("frequency"))
                    Log($"the API refused a retune to {centerHz / 1e6:0.######} MHz: {Native.ErrorText(err)}");
            }
            if (farMove)
            {
                _auto.Reset();
                _ifTrim.Reset();
            }
            // Each band has its own number of LNA states; one that does not exist here is refused. With
            // the gain set by hand, the step set comes back on a band that has it.
            if (!_autoGain) SetLna(Math.Min(_gainStep, MaxLnaState(centerHz)));
            else if (_activeStep > MaxLnaState(centerHz)) SetLna(MaxLnaState(centerHz));
        }
    }

    public string Antenna
    {
        get => _antenna;
        set
        {
            bool reopen = false;
            lock (_gate)
            {
                if (string.IsNullOrEmpty(value) || value == _antenna) return;
                if (!_running)
                {
                    _antenna = value;        // checked against the model's inputs when the radio is opened
                    return;
                }
                if (!Antennas.Contains(value) || Antennas.Count < 2) return;
                string was = _antenna;
                _antenna = value;
                if (IsDuo)
                {
                    // Tuner 1's two inputs are switched while it runs; Tuner 2 is another tuner, opened afresh.
                    reopen = DuoTunerFor(value) != _tuner;
                    if (!reopen) SwitchDuoPort();
                }
                else
                {
                    _params->DevParams->RspDxParams.AntennaSel = Antennas.ToList().IndexOf(value);
                    Send(Update.None, UpdateExt1.RspDxAntennaControl, "antenna");
                    _auto.Reset(); _ifTrim.Reset();
                }
                Log($"antenna {was} -> {value}{(reopen ? ": opening the radio again on the other tuner" : "")}");
            }
            if (reopen) ThreadPool.QueueUserWorkItem(_ => ReopenOnOtherTuner());
        }
    }

    // ---- the RSPduo --------------------------------------------------------------------------

    internal const string DuoTuner1 = "Tuner 1 50 Ω", DuoTuner1HiZ = "Tuner 1 Hi-Z", DuoTuner2 = "Tuner 2 50 Ω";

    /// <summary>The antenna inputs of a model.</summary>
    internal static IReadOnlyList<string> AntennasFor(byte hwVer) => hwVer switch
    {
        Native.HwRspDx or Native.HwRspDxR2 => ["Antenna A", "Antenna B", "Antenna C"],
        // Tuner 1 has a 50 Ω input and the Hi-Z input (for below 60 MHz); Tuner 2 a 50 Ω input, with the bias T.
        Native.HwRspDuo => [DuoTuner1, DuoTuner1HiZ, DuoTuner2],
        _ => ["Antenna"],
    };

    /// <summary>The RSPduo tuner an input belongs to.</summary>
    internal static int DuoTunerFor(string antenna) => antenna == DuoTuner2 ? Native.TunerB : Native.TunerA;

    private bool IsDuo => _device.HwVer == Native.HwRspDuo;

    /// <summary>For testing without a radio: as if a radio of that model had been opened on that input
    /// (the model, the input list and the tuner set as the start sets them; nothing is sent).</summary>
    internal void PretendOpened(byte hwVer, string antenna)
    {
        _device.HwVer = hwVer;
        Antennas = AntennasFor(hwVer);
        _antenna = Antennas.Contains(antenna) ? antenna : Antennas[0];
        _tuner = hwVer == Native.HwRspDuo ? DuoTunerFor(_antenna) : Native.TunerA;
    }
    private bool OnHiZ => IsDuo && _antenna == DuoTuner1HiZ;

    // The settings of the tuner in use: tuner B's are a channel of their own (API spec, the example in section 4).
    private RxChannelParamsT* Ch => _tuner == Native.TunerB ? _params->RxChannelB : _params->RxChannelA;

    /// <summary>
    /// Before SelectDevice, for an RSPduo: GetDevices gave the modes and tuners free as bit fields, and the
    /// app must set one of each (API spec 2.1 and section 4). Run as one receiver: single-tuner mode, which has
    /// the same sample rates and filters as the other models, on the tuner of the chosen input. Under the API's
    /// lock, inside the start.
    /// </summary>
    private void ChooseDuoMode(string serial)
    {
        var antennas = AntennasFor(Native.HwRspDuo);
        if (!antennas.Contains(_antenna)) _antenna = antennas[0];
        int want = DuoTunerFor(_antenna);
        Log($"RSPduo {serial}: free tuners 0x{_device.Tuner:x2}, free modes 0x{_device.RspDuoMode:x2}; "
            + $"opening tuner {(want == Native.TunerB ? 2 : 1)} ({_antenna}) in single-tuner mode");
        // Only Slave free: another program runs it as the master of two receivers.
        if ((_device.RspDuoMode & (Native.DuoSingleTuner | Native.DuoMaster)) == 0)
            throw new InvalidOperationException(
                "The RSPduo is in use by another program, as one of two receivers. Close it there, then start again.");
        if (_device.Tuner != 0 && (_device.Tuner & want) == 0)
            throw new InvalidOperationException(
                $"Tuner {(want == Native.TunerB ? 2 : 1)} of the RSPduo is in use by another program. Close it there, then start again.");
        _device.RspDuoMode = Native.DuoSingleTuner;
        _device.RspDuoSampleFreq = 0;                // set only by a master
        _tuner = want;
    }

    // Between Tuner 1's 50 Ω and Hi-Z inputs while it runs (Update_RspDuo_AmPortSelect). The Hi-Z input has
    // fewer LNA states below 60 MHz: the state is brought within them before the switch. Under _gate.
    private void SwitchDuoPort()
    {
        if (_activeStep > MaxLnaState(CenterHz)) SetLna(MaxLnaState(CenterHz));
        Ch->RspDuoTunerParams.Tuner1AmPortSel = OnHiZ ? Native.DuoAmPortHiZ : Native.DuoAmPort50Ohm;
        Send(Update.RspDuoAmPortSelect, UpdateExt1.None, "antenna");
        if (_fmNotch)
        {
            // Each input has its own notch (MW on Hi-Z, MW/FM on 50 Ω): switched in on the one now in use.
            WriteFmNotch(_params, out Update reason, out UpdateExt1 ext);
            Send(reason, ext, "MW/FM notch");
        }
        _auto.Reset(); _ifTrim.Reset();
        if (!_autoGain) SetLna(Math.Min(_gainStep, MaxLnaState(CenterHz)));
    }

    // Tuner 1 and Tuner 2 of an RSPduo: the radio is stopped and opened again on the other tuner. On a thread-pool thread.
    private void ReopenOnOtherTuner()
    {
        string? failed = null;
        lock (_lifecycle)
        {
            bool needed;
            lock (_gate) needed = _running && _wanted && DuoTunerFor(_antenna) != _tuner;
            if (!needed) return;        // stopped meanwhile (the next start opens the right tuner), or changed back
            int rate = SampleRateHz;
            try
            {
                StopRadio();
                Thread.Sleep(1000);         // the service lets go of the radio
                StartIfWanted(rate, CenterHz);
            }
            catch (Exception e)
            {
                Log($"could not open the other tuner: {e.Message}");
                failed = $"The RSPduo did not start again on {_antenna}: {e.Message}";
            }
        }
        if (failed is not null) Failed?.Invoke(failed);
    }

    /// <summary>
    /// Sends an update to the tuner in use. A refusal is logged once for each kind of update until the
    /// next start. Under _gate.
    /// </summary>
    private Err Send(Update reason, UpdateExt1 ext, string what)
    {
        var err = Native.UpdateDevice(_device.Dev, _tuner, reason, ext);
        if (err != Err.Success && _refused.Add(what))
            Log($"the API refused a change of {what} (update 0x{(uint)reason:x8}, ext 0x{(uint)ext:x8}): {Native.ErrorText(err)}");
        return err;
    }

    // No bias T on the RSP1. The RSPdx and RSP2 have it on Antenna B, the RSPduo on Tuner 2: it is switched on
    // only there. Before the radio is found the model is not known (0), and the answer is yes.
    public bool HasBiasT => _device.HwVer is not Native.HwRsp1;

    /// <summary>The socket the bias T puts DC on, once the model is known; null on a model without one.</summary>
    public string? BiasTAntenna => _device.HwVer switch
    {
        Native.HwRsp1 or 0 => null,
        Native.HwRspDx or Native.HwRspDxR2 or Native.HwRsp2 => "Antenna B",
        Native.HwRspDuo => DuoTuner2,
        _ => Antennas.Count > 0 ? Antennas[0] : "Antenna",
    };

    /// <summary>Lowest and highest IF gain reduction the radio takes, in dB.</summary>
    public const int MinIfGainReductionDb = MinIfGr, MaxIfGainReductionDb = MaxIfGr;

    public bool BiasT
    {
        get => _biasT;
        set
        {
            lock (_gate)
            {
                if (value == _biasT) return;
                _biasT = value;
                if (!_running) return;
                WriteBiasT(_params, out Update reason, out UpdateExt1 ext);
                if (reason != Update.None || ext != UpdateExt1.None)
                    Send(reason, ext, "bias T");
            }
        }
    }

    /// <summary>Puts the bias T switch into the radio's settings, in the place this model keeps it,
    /// and says which update tells a running radio about it (none on a model without one).</summary>
    internal void WriteBiasT(DeviceParamsT* p, out Update reason, out UpdateExt1 ext)
    {
        byte on = (byte)(_biasT ? 1 : 0);
        reason = Update.None;
        ext = UpdateExt1.None;
        var ch = _tuner == Native.TunerB ? p->RxChannelB : p->RxChannelA;
        switch (_device.HwVer)
        {
            case Native.HwRspDuo:                         // on Tuner 2: left alone while Tuner 1 is in use
                if (_tuner != Native.TunerB) break;
                ch->RspDuoTunerParams.BiasTEnable = on;
                reason = Update.RspDuoBiasTControl;
                break;
            case Native.HwRspDx or Native.HwRspDxR2:      // on Antenna B
                p->DevParams->RspDxParams.BiasTEnable = on;
                ext = UpdateExt1.RspDxBiasTControl;
                break;
            case Native.HwRsp1a or Native.HwRsp1b:
                ch->Rsp1aTunerParams.BiasTEnable = on;
                reason = Update.Rsp1aBiasTControl;
                break;
            case Native.HwRsp2:                           // on Antenna B
                ch->Rsp2TunerParams.BiasTEnable = on;
                reason = Update.Rsp2BiasTControl;
                break;
        }
    }

    // Same models as the bias T: the RSP1 has no notch.
    public bool HasFmNotch => HasBiasT;

    public bool FmNotch
    {
        get => _fmNotch;
        set
        {
            lock (_gate)
            {
                if (value == _fmNotch) return;
                _fmNotch = value;
                if (!_running) return;
                WriteFmNotch(_params, out Update reason, out UpdateExt1 ext);
                if (reason != Update.None || ext != UpdateExt1.None)
                    Send(reason, ext, "MW/FM notch");
                _auto.Reset(); _ifTrim.Reset();      // what overloads the radio has changed
            }
        }
    }

    internal void WriteFmNotch(DeviceParamsT* p, out Update reason, out UpdateExt1 ext)
    {
        byte on = (byte)(_fmNotch ? 1 : 0);
        reason = Update.None;
        ext = UpdateExt1.None;
        var ch = _tuner == Native.TunerB ? p->RxChannelB : p->RxChannelA;
        switch (_device.HwVer)
        {
            case Native.HwRspDuo:
                // The MW/FM notch of the 50 Ω inputs, and Tuner 1's MW notch on its Hi-Z input: both set, the
                // one for the input in use sent.
                ch->RspDuoTunerParams.RfNotchEnable = on;
                if (_tuner == Native.TunerA) ch->RspDuoTunerParams.Tuner1AmNotchEnable = on;
                reason = OnHiZ ? Update.RspDuoTuner1AmNotchControl : Update.RspDuoRfNotchControl;
                break;
            case Native.HwRspDx or Native.HwRspDxR2:
                p->DevParams->RspDxParams.RfNotchEnable = on;
                ext = UpdateExt1.RspDxRfNotchControl;
                break;
            case Native.HwRsp1a or Native.HwRsp1b:
                p->DevParams->Rsp1aParams.RfNotchEnable = on;
                reason = Update.Rsp1aRfNotchControl;
                break;
            case Native.HwRsp2:
                ch->Rsp2TunerParams.RfNotchEnable = on;
                reason = Update.Rsp2RfNotchControl;
                break;
        }
    }

    // ---- HDR mode --------------------------------------------------------------------------------

    /// <summary>HDR mode is used below this frequency, in Hz.</summary>
    public const double HdrMaxHz = 2e6;

    /// <summary>The widths HDR mode has, in kHz: what it passes around the frequency.</summary>
    public static readonly IReadOnlyList<int> HdrBandwidthsKhz = [200, 500, 1200, 1700];

    /// <summary>The highest LNA state in HDR mode: its own row of the gain tables, 0 to 60 dB.</summary>
    internal const int HdrMaxLnaState = 21;

    /// <summary>
    /// The receiver has HDR mode and the driver gives it at any frequency below 2 MHz (known once started): an
    /// RSPdx or RSPdx-R2 through simplersp. SDRplay's own API has it at ten fixed centre frequencies with a 6 MHz
    /// ADC only, which a panadapter that follows the dial cannot keep to, so it is not used there.
    /// </summary>
    public bool HasHdr => HasHdrFor(_device.HwVer, RspDrivers.Current);

    internal static bool HasHdrFor(byte hwVer, RspDriver driver) =>
        hwVer is Native.HwRspDx or Native.HwRspDxR2 && driver == RspDriver.SimpleRsp;

    /// <summary>
    /// HDR mode below 2 MHz, on unless switched off: the antenna goes past the tuner, through a low pass and an
    /// amplifier, straight to a converter. The LNA states are then HDR mode's own (0 to
    /// <see cref="HdrMaxLnaState"/>) and the IF gain is a digital one. Switching it below 2 MHz starts the
    /// stream anew inside the driver, as does tuning across 2 MHz with it on.
    /// </summary>
    public bool Hdr
    {
        get => _hdr;
        set
        {
            lock (_gate)
            {
                if (value == _hdr) return;
                bool was = HdrActive;
                _hdr = value;
                if (!_running || !HasHdr) return;
                WriteHdr(_params);
                // Below 2 MHz the driver starts the stream anew and marks its first block as it does a retune: what
                // is on its way is the old one. Set before the call, as the block may come during it.
                bool restarts = HdrActive != was;
                if (restarts)
                {
                    HdrChanged();
                    _retuneStart = Stopwatch.GetTimestamp();
                    _retunePending = true;
                }
                if (Send(Update.None, UpdateExt1.RspDxHdrEnable, "HDR mode") != Err.Success)
                {
                    _hdr = !value;
                    WriteHdr(_params);
                    if (restarts) { _retunePending = false; _announceRetune = true; }
                    return;
                }
                if (!restarts) return;                // above 2 MHz: kept for when the dial comes down
                _auto.Reset(); _ifTrim.Reset();
                if (!_autoGain) SetLna(Math.Min(_gainStep, MaxLnaState(CenterHz)));
                else if (_activeStep > MaxLnaState(CenterHz)) SetLna(MaxLnaState(CenterHz));
                Log($"HDR mode {(value ? "on" : "off")}");
            }
        }
    }

    /// <summary>
    /// What HDR mode passes around the frequency, in kHz: one of <see cref="HdrBandwidthsKhz"/>, or 0 for the
    /// narrowest that covers the sample rate (<see cref="HdrBandwidthFor"/>). Anything else is taken as 0. With
    /// a narrow one low down (the frequency plus half the width not over 500 kHz) the receiver uses its 500 kHz
    /// low pass, which keeps medium wave off the converter.
    /// </summary>
    public int HdrBandwidthKhz
    {
        get => _hdrBwKhz;
        set
        {
            lock (_gate)
            {
                int khz = HdrBandwidthsKhz.Contains(value) ? value : 0;
                if (khz == _hdrBwKhz) return;
                int was = ActiveHdrBandwidthKhz;
                _hdrBwKhz = khz;
                if (!_running || !HasHdr || ActiveHdrBandwidthKhz == was) return;
                WriteHdr(_params);
                if (HdrActive) HdrChanged();
                Send(Update.None, UpdateExt1.RspDxHdrBw, "HDR width");
                if (HdrActive) { _auto.Reset(); _ifTrim.Reset(); }     // what reaches the converter may have changed
            }
        }
    }

    /// <summary>The width HDR mode uses, in kHz: the one set, or the one for the sample rate.</summary>
    public int ActiveHdrBandwidthKhz => _hdrBwKhz != 0 ? _hdrBwKhz : HdrBandwidthFor(SampleRateHz);

    /// <summary>HDR mode is in use now: the receiver has it, it is on and the frequency is below 2 MHz.</summary>
    public bool HdrActive => _running && HdrAt(CenterHz);

    private bool HdrAt(double hz) => _hdr && HasHdr && hz < HdrMaxHz;

    // In HDR mode the frequency and the width are the driver's software: after a change its filter fills again, and
    // the samples it leaves out meanwhile show as a step in the sample numbers. Those are not samples the radio lost.
    private const double HdrRefillMs = 300;
    private long _hdrChangedAt;

    private void HdrChanged() => Volatile.Write(ref _hdrChangedAt, Stopwatch.GetTimestamp());

    private bool HdrRefilling => Volatile.Read(ref _hdrChangedAt) is var at and not 0
        && Stopwatch.GetElapsedTime(at).TotalMilliseconds < HdrRefillMs;

    /// <summary>The narrowest of HDR mode's widths that covers a sample rate, in kHz; its widest when none does.</summary>
    internal static int HdrBandwidthFor(int sampleRateHz)
    {
        foreach (int khz in HdrBandwidthsKhz)
            if (khz * 1000 >= sampleRateHz) return khz;
        return HdrBandwidthsKhz[^1];
    }

    /// <summary>Puts HDR mode and its width into the radio's settings. With a driver or a model that does not
    /// have it here, off.</summary>
    internal void WriteHdr(DeviceParamsT* p)
    {
        if (_device.HwVer is not (Native.HwRspDx or Native.HwRspDxR2)) return;
        p->DevParams->RspDxParams.HdrEnable = (byte)(_hdr && HasHdr ? 1 : 0);
        var ch = _tuner == Native.TunerB ? p->RxChannelB : p->RxChannelA;
        ch->RspDxTunerParams.HdrBw = HdrBandwidthsKhz.ToList().IndexOf(ActiveHdrBandwidthKhz);
    }

    public double Ppm
    {
        get => _ppm;
        set
        {
            lock (_gate)
            {
                if (!double.IsFinite(value) || value == _ppm) return;
                _ppm = value;
                if (!_running) return;
                _params->DevParams->Ppm = value;
                Send(Update.DevPpm, UpdateExt1.None, "ppm");
            }
        }
    }

    // A transmitter on the same feed is keyed (IIqSource.HoldGain). Only the flag is set here: the work is
    // done by Housekeeping, which has the lock, so the rig link never waits on a vendor call.
    private volatile bool _holdGain;
    private bool _holdApplied;
    private (int Lna, int IfGr)? _heldGain;
    // The LNA step and IF gain reduction of the last few housekeeping ticks, oldest first out: what the
    // gain was before a transmission began, since the loops may have moved by the time we are told of it.
    private const int GainHistoryTicks = 6;
    private readonly (int Lna, int IfGr)[] _gainHistory = new (int, int)[GainHistoryTicks];
    private int _gainHistoryAt, _gainHistoryCount;

    public bool HoldGain
    {
        get => _holdGain;
        set => _holdGain = value;
    }

    // Under _gate, with the radio running, each housekeeping tick. True while the gain is held.
    private bool HoldGainTick()
    {
        bool hold = _holdGain;
        if (hold != _holdApplied)
        {
            _holdApplied = hold;
            if (hold)
            {
                _heldGain = _gainHistoryCount == GainHistoryTicks ? _gainHistory[_gainHistoryAt] : null;
                Log("gain held: a transmitter on this feed is keyed");
            }
            else
            {
                // Back to where the gain was before the transmission, and the loops start afresh: neither the
                // level measured during it nor the hold-off it would have earned is carried over.
                if (_heldGain is { } held)
                {
                    if (_autoGain) SetLna(Math.Clamp(held.Lna, 0, MaxLnaState(CenterHz)));
                    if (_ifAuto && !VendorIfAgc && held.IfGr != _grCmd) SetIfGr(held.IfGr, "IF gain");
                }
                _heldGain = null;
                _auto.Reset();
                TakePower();
                Log("gain released");
            }
        }
        if (hold) return true;
        _gainHistory[_gainHistoryAt] = (_activeStep, _grCmd);
        _gainHistoryAt = (_gainHistoryAt + 1) % GainHistoryTicks;
        if (_gainHistoryCount < GainHistoryTicks) _gainHistoryCount++;
        return false;
    }

    public bool AutoGain
    {
        get => _autoGain;
        set
        {
            lock (_gate)
            {
                _autoGain = value;
                _auto.Reset(); _ifTrim.Reset();
                if (!value && _running) SetLna(Math.Min(_gainStep, MaxLnaState(CenterHz)));
            }
        }
    }

    public int GainStep
    {
        get => _gainStep;
        set
        {
            lock (_gate)
            {
                _gainStep = Math.Max(0, value);
                _auto.Reset(); _ifTrim.Reset();
                if (_running) SetLna(Math.Min(_gainStep, MaxLnaState(CenterHz)));
            }
        }
    }

    private void SetLna(int state)
    {
        if (state == _activeStep) return;
        Ch->TunerParams.Gain.LnaState = (byte)state;
        if (Send(Update.TunerGr, UpdateExt1.None, $"LNA state (to {state})") == Err.Success)
        {
            _activeStep = state;
            _ifTrim.Reset();        // the level at the IF has moved by the step
        }
        else
            Ch->TunerParams.Gain.LnaState = (byte)_activeStep;
    }

    // Under _gate, with the radio running.
    private void SetIfGr(int gr, string what)
    {
        Ch->TunerParams.Gain.GRdB = gr;
        if (Send(Update.TunerGr, UpdateExt1.None, what) == Err.Success)
            _grCmd = _ifGr = gr;
        else
            Ch->TunerParams.Gain.GRdB = _grCmd;
    }

    // Ten times a second: acknowledge overload reports (the API stops reporting until we do), trim the IF
    // gain, run the automatic LNA, and give up waiting for a retune the radio never confirmed.
    private void Housekeeping()
    {
        // Before the lock: a radio that has stopped answering may leave an update call stuck holding it.
        if (_running && Stopwatch.GetElapsedTime(Volatile.Read(ref _lastStream)).TotalSeconds > StallSeconds
            && Interlocked.CompareExchange(ref _recovering, 1, 0) == 0)
        {
            ThreadPool.QueueUserWorkItem(_ => Recover(Trouble.Stalled));
            return;
        }
        if (!Monitor.TryEnter(_gate)) return;
        try
        {
            if (!_running) return;
            if (_overloadAckPending)
            {
                _overloadAckPending = false;
                Send(Update.CtrlOverloadMsgAck, UpdateExt1.None, "overload acknowledgement");
            }
            if (_retunePending && Stopwatch.GetElapsedTime(_retuneStart).TotalMilliseconds > RetuneTimeoutMs)
            {
                _announceRetune = true;
                _retunePending = false;
                if (_refused.Add("retune confirmation"))
                    Log($"a retune to {CenterHz / 1e6:0.######} MHz was not confirmed within {RetuneTimeoutMs:0} ms");
            }
            // A transmitter on the same feed is keyed: both loops stand still (overload reports are still
            // acknowledged above, or the API would stop sending them).
            if (HoldGainTick()) return;
            // Trim the IF gain to the level of the samples, once a retune has settled: to their level over
            // the last seconds, not to each reading (IfGainTrim says why).
            if (_ifAuto && !VendorIfAgc && !_retunePending && Stopwatch.GetElapsedTime(_retuneStart).TotalMilliseconds > DwellMs
                && TakePower() is double dbfs)
            {
                int gr = _ifTrim.Next(_grCmd, dbfs);
                if (gr != _grCmd) SetIfGr(gr, "IF gain");
            }
            // Not in the middle of a retune: a gain change sent then holds it up.
            if (_autoGain && !_retunePending)
            {
                var now = Stopwatch.GetElapsedTime(0);
                int? next = _auto.Step(now, _overloaded, _activeStep, _gainStep, MaxLnaState(CenterHz), _ifGr, MaxIfGr);
                if (next is int s) SetLna(s);
            }
        }
        finally { Monitor.Exit(_gate); }
    }

    // ---- a stream that stops by itself ---------------------------------------------------------

    // No samples for this long and the stream is taken as dead. The callback runs every millisecond
    // or so; retunes and gain changes do not pause it.
    private const double StallSeconds = 3, RecoveryWindowSeconds = 60;

    private enum Trouble { Stalled, Removed, Failure }

    // The radio stopped sending, or the API said it was unplugged or failed. Stop it, wait for the service to
    // let go, and start it again where it was, twice at most. If that fails, or it goes wrong again within a
    // minute of the last recovery, give up and say so. (SimpleScanner also replugs the radio in software on
    // macOS before the second try; that needs its own native library and is not here.)
    private void Recover(Trouble trouble)
    {
        string name = Radio?.Model ?? "radio";
        try
        {
            bool again = _lastRecovery != 0 && Stopwatch.GetElapsedTime(_lastRecovery).TotalSeconds < RecoveryWindowSeconds;
            string what = trouble switch
            {
                Trouble.Stalled => "stopped sending samples",
                Trouble.Removed => "reported unplugged by the API",
                _ => "reported failed by the API",
            };
            Log($"{what}{(again ? " again" : "")} after {Stopwatch.GetElapsedTime(_started).TotalMinutes:0.#} min");
            int rate = SampleRateHz;
            string? serial = Serial;
            bool only = OnlyThisRadio;
            string? target = Radio?.Serial ?? serial;
            StopRadio();
            _simulateStall = false;
            string giveUp = trouble switch
            {
                Trouble.Stalled => $"The {name} stopped sending samples",
                Trouble.Removed => $"The {name} dropped off USB",
                _ => $"The {name} reported a failure",
            };
            if (again)
            {
                Failed?.Invoke($"{giveUp} again. Unplug it, plug it back in, then connect again.");
                return;
            }
            try
            {
                Serial = target;                      // this radio, not whichever is free
                OnlyThisRadio = true;
                Exception? last = null;
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    Thread.Sleep(attempt == 0 ? 2000 : 4000);
                    try
                    {
                        if (!StartIfWanted(rate, CenterHz))
                        {
                            Log("stopped meanwhile: not restarted");
                            return;
                        }
                        _lastRecovery = Stopwatch.GetTimestamp();
                        Log(attempt == 0 ? "restarted" : "restarted at the second try");
                        return;
                    }
                    catch (Exception e)
                    {
                        last = e;
                        Log($"restart failed: {e.Message}");
                    }
                }
                Failed?.Invoke(trouble == Trouble.Removed
                    ? $"{giveUp} and did not come back. Plug it back in, then connect again. ({last?.Message})"
                    : $"{giveUp} and would not restart. Unplug it, plug it back in, then connect again. ({last?.Message})");
            }
            finally
            {
                Serial = serial;
                OnlyThisRadio = only;
            }
        }
        catch (Exception e) { Log($"recovery failed: {e.Message}"); }
        finally { Volatile.Write(ref _recovering, 0); }
    }

    /// <summary>For testing the recovery: behave as when the API says the radio was unplugged (or failed).</summary>
    internal void SimulateApiEvent(bool removed)
    {
        if (Interlocked.CompareExchange(ref _recovering, 1, 0) == 0)
            ThreadPool.QueueUserWorkItem(_ => Recover(removed ? Trouble.Removed : Trouble.Failure));
    }

    private void Log(string what) => _log.LogInformation("{Radio}: {What}", Description, what);

    // ---- callbacks from the API's threads --------------------------------------------------

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnStream(short* xi, short* xq, StreamCbParamsT* p, uint numSamples, uint reset, void* context)
    {
        try
        {
            if (GCHandle.FromIntPtr((nint)context).Target is SdrPlaySource self) self.Stream(xi, xq, p, (int)numSamples, reset != 0);
        }
        catch { /* an exception must not cross into the API's thread */ }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnStreamB(short* xi, short* xq, StreamCbParamsT* p, uint numSamples, uint reset, void* context)
    {
        // The spec gives tuner B's samples here in dual-tuner mode only; in single-tuner mode both tuners use A.
        // Taken the same way, in case a version of the API sends a single tuner B here.
        try
        {
            if (GCHandle.FromIntPtr((nint)context).Target is SdrPlaySource self) self.Stream(xi, xq, p, (int)numSamples, reset != 0);
        }
        catch { }
    }

    private void Stream(short* xi, short* xq, StreamCbParamsT* p, int n, bool reset)
    {
        if (_simulateStall) return;
        Volatile.Write(ref _lastStream, Stopwatch.GetTimestamp());

        // A gap in the sample numbers is samples the radio lost. Not counted across the API's own reset.
        long dropped = 0;
        uint first = p->FirstSampleNum;
        if (_haveSampleNum && !reset && first != _nextSampleNum)
        {
            dropped = HdrRefilling ? 0 : SampleGap(_nextSampleNum, first);
            if (dropped > 0)
            {
                Interlocked.Add(ref _dropped, dropped);
                Interlocked.Increment(ref _droppedEvents);
            }
        }
        _nextSampleNum = unchecked(first + (uint)n);
        _haveSampleNum = true;

        if (_retunePending)
        {
            // A stream started anew (HDR mode switched) is the new one as well.
            if (p->RfChanged == 0 && !reset)
            {
                Interlocked.Add(ref _heldBack, n);  // still the old frequency
                return;
            }
            _retunePending = false;
            _announceRetune = true;
        }
        if (_iq.Length < 2 * n) _iq = new double[2 * n];
        const double scale = 1.0 / 32768;
        double sum = 0;
        int m = 0;
        for (int k = 0; k < n; k++)
        {
            double i = xi[k] * scale, q = xq[k] * scale;
            _iq[2 * k] = i;
            _iq[2 * k + 1] = q;
            if ((k & (PowerEvery - 1)) == 0)
            {
                sum += i * i + q * q;
                m++;
            }
        }
        lock (_powerLock)
        {
            _powerSum += sum;
            _powerCount += m;
        }
        // In one step: another thread may set it between a read and a clear, and it would be lost.
        bool retuned = Interlocked.Exchange(ref _announceRetune, false);
        var info = new IqBlockInfo(SampleRateHz, retuned, dropped);
        if (_resampler is { } resampler)
        {
            int most = 2 * resampler.MaxOutput(n);
            if (_resampled.Length < most) _resampled = new double[most];
            int made = resampler.Process(_iq.AsSpan(0, 2 * n), _resampled);
            Interlocked.Add(ref _delivered, made);
            if (made > 0) Samples?.Invoke(_resampled.AsSpan(0, 2 * made), in info);
            return;
        }
        Interlocked.Add(ref _delivered, n);
        Samples?.Invoke(_iq.AsSpan(0, 2 * n), in info);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnEvent(EventId id, int tuner, void* eventParams, void* context)
    {
        try
        {
            if (GCHandle.FromIntPtr((nint)context).Target is not SdrPlaySource self) return;
            switch (id)
            {
                case EventId.GainChange:
                    var g = (GainCbParamT*)eventParams;
                    if (self.VendorIfAgc) self._ifGr = (int)g->GRdB;
                    Volatile.Write(ref self._gainDb, g->CurrGain);
                    Volatile.Write(ref self._gainBase, g->CurrGain + g->GRdB);
                    break;
                case EventId.PowerOverloadChange:
                    self._overloaded = *(int*)eventParams == 0;      // 0 detected, 1 corrected
                    if (self._overloaded) Interlocked.Increment(ref self._overloadReports);
                    self._overloadAckPending = true;
                    break;
                case EventId.RspDuoModeChange:
                    // Master/slave news, not expected in single-tuner mode: logged, for a user's report.
                    self.Log($"RSPduo mode change event {*(int*)eventParams} on tuner {tuner}");
                    break;
                case EventId.DeviceRemoved:
                case EventId.DeviceFailure:
                    // Recover from another thread: Uninit cannot be called from inside a callback.
                    // Already recovering: this is the radio going away during it.
                    self.SimulateApiEvent(id == EventId.DeviceRemoved);
                    break;
            }
        }
        catch { }
    }

    // ---- tables ---------------------------------------------------------------------------

    private static void Check(Err err, string doing)
    {
        if (err != Err.Success)
            throw new InvalidOperationException($"Could not {doing}: {Native.ErrorText(err)}.");
    }

    /// <summary>
    /// Samples lost between the block expected (<paramref name="expected"/>, the sample number after the last
    /// block) and the one that came (<paramref name="first"/>). The numbers are 32-bit and wrap, so the step is
    /// taken as signed: a block a little behind the expected one (the API restarting its count, or repeating
    /// itself) is a fresh start, not four billion samples lost. 0 for no gap or a step back.
    /// </summary>
    internal static long SampleGap(uint expected, uint first)
    {
        int step = unchecked((int)(first - expected));
        return step > 0 ? step : 0;
    }

    internal static string ModelName(byte hwVer) => hwVer switch
    {
        1 => "RSP1", 2 => "RSP2", 3 => "RSPduo", 4 => "RSPdx", 6 => "RSP1B", 7 => "RSPdx-R2", 255 => "RSP1A", _ => "RSP",
    };

    /// <summary>The widest IF filter that fits inside the sample rate, in kHz (the API's own codes).</summary>
    internal static int BandwidthFor(double sampleRate)
    {
        int best = 200;
        foreach (int khz in new[] { 200, 300, 600, 1536, 5000, 6000, 7000, 8000 })
            if (khz * 1000.0 <= sampleRate) best = khz;
        return best;
    }

    private int MaxLnaState(double hz) => HdrAt(hz) ? HdrMaxLnaState : MaxLnaState(_device.HwVer, OnHiZ, hz);

    /// <summary>The highest LNA state at a frequency, from the gain tables of the API's specification
    /// (RSPdx as on Antenna A or B; <paramref name="hiZ"/>: an RSPduo on Tuner 1's Hi-Z input, whose
    /// table covers 0 to 60 MHz). A state the model does not have is refused by the API.</summary>
    internal static int MaxLnaState(byte hwVer, bool hiZ, double hz)
    {
        if (hwVer == Native.HwRsp1) return 3;
        if (hwVer == Native.HwRsp2) return hz < 420e6 ? 8 : 5;
        if (hwVer == Native.HwRspDuo && hiZ && hz < 60e6) return 4;
        if (hwVer is not (Native.HwRspDx or Native.HwRspDxR2))
            return hz < 60e6 ? 6 : hz < 1000e6 ? 9 : 8;
        return hz < 12e6 ? 18 : hz < 50e6 ? 19 : hz < 60e6 ? 24 : hz < 250e6 ? 26 : hz < 420e6 ? 27 : hz < 1000e6 ? 20 : 18;
    }

    /// <summary>The highest LNA state on any band (the most of <see cref="MaxLnaState"/>).</summary>
    private int MostLnaStates() => _device.HwVer switch
    {
        Native.HwRsp1 => 3,
        Native.HwRsp2 => 8,
        Native.HwRspDx or Native.HwRspDxR2 => 27,
        _ => 9,
    };
}

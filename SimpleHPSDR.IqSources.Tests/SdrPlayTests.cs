// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris
//
// Ported from SimpleScanner (tests/SimpleScanner.Tests/RadioTests.cs, same author and licence).

using System.Runtime.InteropServices;
using SimpleHPSDR.IqSources.SdrPlay;

namespace SimpleHPSDR.IqSources.Tests;

/// <summary>
/// The C# copies of the SDRplay API structures against the layout a C compiler gives the real
/// headers (API 3.15.1, 64-bit; printed by a small C program using sizeof and offsetof).
/// </summary>
public unsafe class SdrPlayLayoutTests
{
    [Fact]
    public void StructuresMatchTheCHeaders()
    {
        Assert.Equal(96, sizeof(DeviceT));
        Assert.Equal(64, sizeof(DevParamsT));
        Assert.Equal(144, sizeof(RxChannelParamsT));
        Assert.Equal(20, sizeof(StreamCbParamsT));
        Assert.Equal(16, sizeof(GainCbParamT));
        Assert.Equal(64, (int)Marshal.OffsetOf<DeviceT>("HwVer"));
        Assert.Equal(68, (int)Marshal.OffsetOf<DeviceT>("Tuner"));
        Assert.Equal(76, (int)Marshal.OffsetOf<DeviceT>("Valid"));
        Assert.Equal(80, (int)Marshal.OffsetOf<DeviceT>("RspDuoSampleFreq"));
        Assert.Equal(88, (int)Marshal.OffsetOf<DeviceT>("Dev"));
        Assert.Equal(8, (int)Marshal.OffsetOf<DevParamsT>("FsFreq"));
        Assert.Equal(24, (int)Marshal.OffsetOf<DevParamsT>("SyncUpdate"));
        Assert.Equal(32, (int)Marshal.OffsetOf<DevParamsT>("ResetFlags"));
        Assert.Equal(36, (int)Marshal.OffsetOf<DevParamsT>("Mode"));
        Assert.Equal(40, (int)Marshal.OffsetOf<DevParamsT>("SamplesPerPkt"));
        Assert.Equal(44, (int)Marshal.OffsetOf<DevParamsT>("Rsp1aParams"));
        Assert.Equal(46, (int)Marshal.OffsetOf<DevParamsT>("Rsp2Params"));
        Assert.Equal(48, (int)Marshal.OffsetOf<DevParamsT>("RspDuoParams"));
        Assert.Equal(52, (int)Marshal.OffsetOf<DevParamsT>("RspDxParams"));
        Assert.Equal(0, (int)Marshal.OffsetOf<RspDxParamsT>("HdrEnable"));
        Assert.Equal(1, (int)Marshal.OffsetOf<RspDxParamsT>("BiasTEnable"));
        Assert.Equal(4, (int)Marshal.OffsetOf<RspDxParamsT>("AntennaSel"));
        Assert.Equal(8, (int)Marshal.OffsetOf<RspDxParamsT>("RfNotchEnable"));
        Assert.Equal(12, (int)Marshal.OffsetOf<TunerParamsT>("Gain"));
        Assert.Equal(40, (int)Marshal.OffsetOf<TunerParamsT>("RfFreq"));
        Assert.Equal(56, (int)Marshal.OffsetOf<TunerParamsT>("DcOffsetTuner"));
        Assert.Equal(4, (int)Marshal.OffsetOf<GainT>("LnaState"));
        Assert.Equal(8, (int)Marshal.OffsetOf<GainT>("MinGr"));
        Assert.Equal(12, (int)Marshal.OffsetOf<GainT>("GainVals"));
        Assert.Equal(72, (int)Marshal.OffsetOf<RxChannelParamsT>("CtrlParams"));
        Assert.Equal(104, (int)Marshal.OffsetOf<RxChannelParamsT>("Rsp1aTunerParams"));
        Assert.Equal(108, (int)Marshal.OffsetOf<RxChannelParamsT>("Rsp2TunerParams"));
        Assert.Equal(124, (int)Marshal.OffsetOf<RxChannelParamsT>("RspDuoTunerParams"));
        Assert.Equal(140, (int)Marshal.OffsetOf<RxChannelParamsT>("RspDxTunerParams"));
        Assert.Equal(2, (int)Marshal.OffsetOf<ControlParamsT>("Decimation"));
        Assert.Equal(8, (int)Marshal.OffsetOf<ControlParamsT>("Agc"));
        Assert.Equal(28, (int)Marshal.OffsetOf<ControlParamsT>("AdsbMode"));
        Assert.Equal(4, (int)Marshal.OffsetOf<AgcT>("SetPointDbfs"));
        Assert.Equal(8, (int)Marshal.OffsetOf<AgcT>("AttackMs"));
        Assert.Equal(16, (int)Marshal.OffsetOf<AgcT>("SyncUpdate"));
    }

    // sdrplay_api_rspDuo.h and sdrplay_api_DeviceT (API 3.15): the fields an RSPduo is set up with.
    [Fact]
    public void TheRspDuoFieldsMatchTheHeaders()
    {
        Assert.Equal(72, (int)Marshal.OffsetOf<DeviceT>("RspDuoMode"));
        Assert.Equal(16, sizeof(RspDuoTunerParamsT));
        Assert.Equal(4, (int)Marshal.OffsetOf<RspDuoTunerParamsT>("Tuner1AmPortSel"));
        Assert.Equal(8, (int)Marshal.OffsetOf<RspDuoTunerParamsT>("Tuner1AmNotchEnable"));
        Assert.Equal(9, (int)Marshal.OffsetOf<RspDuoTunerParamsT>("RfNotchEnable"));
        Assert.Equal(11, (int)Marshal.OffsetOf<RspDuoTunerParamsT>("ResetSlaveFlags"));
        Assert.Equal((1, 2, 4, 8), (Native.DuoSingleTuner, Native.DuoDualTuner, Native.DuoMaster, Native.DuoSlave));
        Assert.Equal((1, 2), (Native.TunerA, Native.TunerB));
        Assert.Equal((1, 0), (Native.DuoAmPortHiZ, Native.DuoAmPort50Ohm));
        Assert.Equal(0x08000000u, (uint)Update.RspDuoBiasTControl);
        Assert.Equal(0x10000000u, (uint)Update.RspDuoAmPortSelect);
        Assert.Equal(0x20000000u, (uint)Update.RspDuoTuner1AmNotchControl);
        Assert.Equal(0x40000000u, (uint)Update.RspDuoRfNotchControl);
    }
}

/// <summary>The RSPduo as one receiver, and the other models' inputs and switches, without a radio.</summary>
public unsafe class SdrPlayModelTests
{
    [Theory]
    [InlineData(1000u, 1000u, 0L)]                  // no gap
    [InlineData(1000u, 1504u, 504L)]                // 504 samples lost
    [InlineData(4294967000u, 200u, 496L)]           // lost across the 32-bit wrap
    [InlineData(1000u, 900u, 0L)]                   // a step back: a fresh start, not 4,294,967,196 lost
    [InlineData(5000u, 0u, 0L)]                     // the count started again from 0
    public void ASampleGapIsCountedOnlyForward(uint expected, uint first, long lost) =>
        Assert.Equal(lost, SdrPlaySource.SampleGap(expected, first));

    [Fact]
    public void EachModelOffersItsOwnInputs()
    {
        Assert.Equal(["Antenna A", "Antenna B", "Antenna C"], SdrPlaySource.AntennasFor(Native.HwRspDx));
        Assert.Equal(["Antenna A", "Antenna B", "Antenna C"], SdrPlaySource.AntennasFor(Native.HwRspDxR2));
        Assert.Equal(["Tuner 1 50 Ω", "Tuner 1 Hi-Z", "Tuner 2 50 Ω"], SdrPlaySource.AntennasFor(Native.HwRspDuo));
        foreach (byte hw in new[] { Native.HwRsp1, Native.HwRsp1a, Native.HwRsp1b, Native.HwRsp2 })
            Assert.Equal(["Antenna"], SdrPlaySource.AntennasFor(hw));
        Assert.Equal(Native.TunerA, SdrPlaySource.DuoTunerFor(SdrPlaySource.DuoTuner1));
        Assert.Equal(Native.TunerA, SdrPlaySource.DuoTunerFor(SdrPlaySource.DuoTuner1HiZ));
        Assert.Equal(Native.TunerB, SdrPlaySource.DuoTunerFor(SdrPlaySource.DuoTuner2));
    }

    // The RSPduo's table in section 5 of the API specification 3.15.
    [Theory]
    [InlineData(false, 7e6, 6)]
    [InlineData(false, 59.9e6, 6)]
    [InlineData(false, 60e6, 9)]
    [InlineData(false, 155e6, 9)]
    [InlineData(false, 460e6, 9)]
    [InlineData(false, 1200e6, 8)]
    [InlineData(true, 0.9e6, 4)]
    [InlineData(true, 14e6, 4)]
    [InlineData(true, 59.9e6, 4)]
    [InlineData(true, 155e6, 9)]        // the Hi-Z table stops at 60 MHz
    public void TheRspDuoLnaStatesFollowTheSpecification(bool hiZ, double hz, int most) =>
        Assert.Equal(most, SdrPlaySource.MaxLnaState(Native.HwRspDuo, hiZ, hz));

    [Fact]
    public void TheOtherModelsKeepTheirLnaStates()
    {
        Assert.Equal(3, SdrPlaySource.MaxLnaState(Native.HwRsp1, false, 155e6));
        Assert.Equal(8, SdrPlaySource.MaxLnaState(Native.HwRsp2, false, 155e6));
        Assert.Equal(5, SdrPlaySource.MaxLnaState(Native.HwRsp2, false, 460e6));
        Assert.Equal(6, SdrPlaySource.MaxLnaState(Native.HwRsp1a, false, 14e6));
        Assert.Equal(9, SdrPlaySource.MaxLnaState(Native.HwRsp1a, false, 155e6));
        Assert.Equal(26, SdrPlaySource.MaxLnaState(Native.HwRspDx, false, 155e6));
        Assert.Equal(20, SdrPlaySource.MaxLnaState(Native.HwRspDx, false, 460e6));
    }

    [Fact]
    public void BeforeTheRadioOpensTheInputChosenIsKeptForTheStart()
    {
        using var src = new SdrPlaySource();
        Assert.Empty(src.Antennas);                  // not known until the model is
        src.Antenna = "Tuner 2 50 Ω";
        Assert.Equal("Tuner 2 50 Ω", src.Antenna);
        Assert.True(src.HasBiasT);
    }

    // Settings as the API hands them out: one device part and a channel for each tuner.
    private sealed class Params
    {
        public DevParamsT Dev;
        public RxChannelParamsT A, B;
    }

    private static (Update, UpdateExt1) Write(SdrPlaySource src, Params prm, bool biasT, bool notch)
    {
        src.BiasT = biasT;
        src.FmNotch = notch;
        fixed (DevParamsT* dev = &prm.Dev)
        fixed (RxChannelParamsT* a = &prm.A)
        fixed (RxChannelParamsT* b = &prm.B)
        {
            var p = new DeviceParamsT { DevParams = dev, RxChannelA = a, RxChannelB = b };
            if (biasT) { src.WriteBiasT(&p, out var r, out var e); return (r, e); }
            src.WriteFmNotch(&p, out var r2, out var e2);
            return (r2, e2);
        }
    }

    [Theory]
    [InlineData(192_000, 200)]
    [InlineData(384_000, 500)]
    [InlineData(768_000, 1200)]
    [InlineData(1_536_000, 1700)]
    [InlineData(2_000_000, 1700)]
    public void HdrModesWidthCoversTheSampleRate(int rateHz, int khz) =>
        Assert.Equal(khz, SdrPlaySource.HdrBandwidthFor(rateHz));

    [Fact]
    public void HdrModeIsTheRspDxsThroughSimpleRsp()
    {
        Assert.True(SdrPlaySource.HasHdrFor(Native.HwRspDx, RspDriver.SimpleRsp));
        Assert.True(SdrPlaySource.HasHdrFor(Native.HwRspDxR2, RspDriver.SimpleRsp));
        Assert.False(SdrPlaySource.HasHdrFor(Native.HwRspDx, RspDriver.SdrPlayApi));
        Assert.False(SdrPlaySource.HasHdrFor(Native.HwRsp1a, RspDriver.SimpleRsp));
        Assert.False(SdrPlaySource.HasHdrFor(Native.HwRspDuo, RspDriver.SimpleRsp));
        Assert.False(SdrPlaySource.HasHdrFor(0, RspDriver.SimpleRsp));      // not known yet
    }

    [Fact]
    public void HdrModeIsOnUnlessSwitchedOffAndItsWidthIsWrittenAsTheApisCode()
    {
        using var src = new SdrPlaySource();
        Assert.True(src.Hdr);
        Assert.Equal(0, src.HdrBandwidthKhz);
        src.PretendOpened(Native.HwRspDx, "Antenna C");
        var prm = new Params();
        fixed (DevParamsT* dev = &prm.Dev)
        fixed (RxChannelParamsT* a = &prm.A)
        fixed (RxChannelParamsT* b = &prm.B)
        {
            var p = new DeviceParamsT { DevParams = dev, RxChannelA = a, RxChannelB = b };
            src.HdrBandwidthKhz = 1200;
            src.WriteHdr(&p);
            Assert.Equal(2, prm.A.RspDxTunerParams.HdrBw);                  // sdrplay_api_RspDx_HDRMODE_BW_1_200
            Assert.Equal(src.HasHdr ? 1 : 0, prm.Dev.RspDxParams.HdrEnable);
            src.HdrBandwidthKhz = 333;                                      // not a width it has: follows the rate
            Assert.Equal(0, src.HdrBandwidthKhz);
            src.Hdr = false;
            src.WriteHdr(&p);
            Assert.Equal(0, prm.Dev.RspDxParams.HdrEnable);
            Assert.Equal(0, prm.A.RspDxTunerParams.HdrBw);                  // no rate yet: the narrowest
        }
    }

    [Fact]
    public void HdrModeIsNotWrittenForAModelWithoutIt()
    {
        using var src = new SdrPlaySource();
        src.PretendOpened(Native.HwRsp1a, "Antenna");
        var prm = new Params();
        prm.Dev.RspDxParams.HdrEnable = 7;
        fixed (DevParamsT* dev = &prm.Dev)
        fixed (RxChannelParamsT* a = &prm.A)
        fixed (RxChannelParamsT* b = &prm.B)
        {
            var p = new DeviceParamsT { DevParams = dev, RxChannelA = a, RxChannelB = b };
            src.WriteHdr(&p);
        }
        Assert.Equal(7, prm.Dev.RspDxParams.HdrEnable);
        Assert.False(src.HasHdr);
    }

    [Fact]
    public void TheRspDuoBiasTIsOnTuner2Only()
    {
        using var src = new SdrPlaySource();
        src.PretendOpened(Native.HwRspDuo, SdrPlaySource.DuoTuner2);
        Assert.Equal(Native.TunerB, src.Tuner);
        var prm = new Params();
        Assert.Equal((Update.RspDuoBiasTControl, UpdateExt1.None), Write(src, prm, biasT: true, notch: false));
        Assert.Equal(1, prm.B.RspDuoTunerParams.BiasTEnable);
        Assert.Equal(0, prm.A.RspDuoTunerParams.BiasTEnable);

        using var one = new SdrPlaySource();
        one.PretendOpened(Native.HwRspDuo, SdrPlaySource.DuoTuner1);
        var prm1 = new Params();
        Assert.Equal((Update.None, UpdateExt1.None), Write(one, prm1, biasT: true, notch: false));
        Assert.Equal(0, prm1.A.RspDuoTunerParams.BiasTEnable);
        Assert.Equal(0, prm1.B.RspDuoTunerParams.BiasTEnable);
    }

    [Theory]
    [InlineData(SdrPlaySource.DuoTuner1, false, 0x40000000u)]     // MW/FM notch, tuner A
    [InlineData(SdrPlaySource.DuoTuner1HiZ, false, 0x20000000u)]  // the Hi-Z input's MW notch
    [InlineData(SdrPlaySource.DuoTuner2, true, 0x40000000u)]      // MW/FM notch, tuner B
    public void TheRspDuoNotchGoesToTheInputInUse(string antenna, bool onB, uint flag)
    {
        using var src = new SdrPlaySource();
        src.PretendOpened(Native.HwRspDuo, antenna);
        var prm = new Params();
        Assert.Equal(((Update)flag, UpdateExt1.None), Write(src, prm, biasT: false, notch: true));
        var used = onB ? prm.B : prm.A;
        var other = onB ? prm.A : prm.B;
        Assert.Equal(1, used.RspDuoTunerParams.RfNotchEnable);
        Assert.Equal(onB ? 0 : 1, used.RspDuoTunerParams.Tuner1AmNotchEnable);
        Assert.Equal(0, other.RspDuoTunerParams.RfNotchEnable);
    }

    [Fact]
    public void TheOtherModelsWriteTheirSwitchesWhereTheyDidBefore()
    {
        using var dx = new SdrPlaySource();
        dx.PretendOpened(Native.HwRspDx, "Antenna B");
        var p = new Params();
        Assert.Equal((Update.None, UpdateExt1.RspDxBiasTControl), Write(dx, p, biasT: true, notch: false));
        Assert.Equal(1, p.Dev.RspDxParams.BiasTEnable);
        Assert.Equal((Update.None, UpdateExt1.RspDxRfNotchControl), Write(dx, p, biasT: false, notch: true));
        Assert.Equal(1, p.Dev.RspDxParams.RfNotchEnable);

        using var a = new SdrPlaySource();
        a.PretendOpened(Native.HwRsp1a, "Antenna");
        Assert.Equal(Native.TunerA, a.Tuner);
        var q = new Params();
        Assert.Equal((Update.Rsp1aBiasTControl, UpdateExt1.None), Write(a, q, biasT: true, notch: false));
        Assert.Equal(1, q.A.Rsp1aTunerParams.BiasTEnable);
        Assert.Equal((Update.Rsp1aRfNotchControl, UpdateExt1.None), Write(a, q, biasT: false, notch: true));
        Assert.Equal(1, q.Dev.Rsp1aParams.RfNotchEnable);

        using var two = new SdrPlaySource();
        two.PretendOpened(Native.HwRsp2, "Antenna");
        var r = new Params();
        Assert.Equal((Update.Rsp2BiasTControl, UpdateExt1.None), Write(two, r, biasT: true, notch: false));
        Assert.Equal(1, r.A.Rsp2TunerParams.BiasTEnable);
    }
}

public class AutoGainStepTests
{
    private static TimeSpan S(double s) => TimeSpan.FromSeconds(s);

    [Fact]
    public void OverloadStepsUpQuicklyAndQuietStepsBackSlowly()
    {
        var a = new AutoGainStep();
        Assert.Equal(1, a.Step(S(0), true, 0, 0, 18, 30, 59));
        Assert.Null(a.Step(S(0.1), true, 1, 0, 18, 30, 59));          // too soon after the last step
        Assert.Equal(2, a.Step(S(0.4), true, 1, 0, 18, 30, 59));
        Assert.Null(a.Step(S(5), false, 2, 0, 18, 30, 59));           // held away from the step that overloaded
        Assert.Equal(1, a.Step(S(21), false, 2, 0, 18, 30, 59));
        Assert.Null(a.Step(S(22), false, 1, 0, 18, 30, 59));
        Assert.Equal(0, a.Step(S(23.5), false, 1, 0, 18, 30, 59));
    }

    [Fact]
    public void TheAgcAtItsStopStepsUpAndATightAgcBlocksTheWayDown()
    {
        var a = new AutoGainStep();
        Assert.Equal(1, a.Step(S(0), false, 0, 0, 18, 59, 59));
        Assert.Null(a.Step(S(0.5), false, 1, 0, 18, 59, 59));
        Assert.Equal(2, a.Step(S(1.1), false, 1, 0, 18, 59, 59));
        Assert.Null(a.Step(S(100), false, 2, 0, 18, 45, 59));         // under 20 dB in hand
        Assert.Equal(1, a.Step(S(100), false, 2, 0, 18, 39, 59));
    }

    [Fact]
    public void NeverGoesBelowTheFloorOrAboveTheTop()
    {
        var a = new AutoGainStep();
        Assert.Equal(5, a.Step(S(0), false, 2, 5, 18, 30, 59));
        Assert.Null(a.Step(S(100), false, 5, 5, 18, 30, 59));
        Assert.Null(a.Step(S(200), true, 18, 5, 18, 30, 59));
    }
}

/// <summary>The engine's rates from one ADC rate and the API's decimator.</summary>
public class SdrPlayRateTests
{
    [Theory]
    [InlineData(1_536_000, 2, 1536)]
    [InlineData(768_000, 4, 600)]
    [InlineData(384_000, 8, 300)]
    [InlineData(192_000, 16, 200)]
    public void TheEngineRatesComeExactlyFromTheDefaultAdcRate(int rate, int decimation, int filterKhz)
    {
        Assert.Contains(rate, SdrPlaySource.Rates);
        Assert.Equal(decimation, SdrPlaySource.DecimationFor(SdrPlaySource.DefaultAdcRateHz, rate));
        Assert.Equal(filterKhz, SdrPlaySource.BandwidthFor(rate));
    }

    [Fact]
    public void TheWiderAdcRateGivesThemToo()
    {
        Assert.Equal(4, SdrPlaySource.DecimationFor(6_144_000, 1_536_000));
        Assert.Equal(32, SdrPlaySource.DecimationFor(6_144_000, 192_000));
    }

    [Fact]
    public void LowIfRatesAreTwoMegahertzDividedDown()
    {
        Assert.Equal(1, SdrPlaySource.LowIfDecimationFor(2_000_000));
        Assert.Equal(4, SdrPlaySource.LowIfDecimationFor(500_000));
        Assert.Equal(16, SdrPlaySource.LowIfDecimationFor(125_000));
        Assert.Null(SdrPlaySource.LowIfDecimationFor(1_536_000));     // not the engine's ladder
        Assert.Null(SdrPlaySource.LowIfDecimationFor(192_000));
    }

    [Theory]
    [InlineData(3_072_000, 48_000)]       // 64: more than the decimator has
    [InlineData(3_072_000, 1_000_000)]    // not a whole factor
    [InlineData(3_000_000, 768_000)]
    [InlineData(1_536_000, 768_000)]      // ADC below 2 MHz
    [InlineData(12_288_000, 1_536_000)]   // ADC above 10.66 MHz
    [InlineData(6_144_000, 2_048_000)]    // 3: not a power of two
    public void RatesTheDecimatorCannotMakeAreRefused(int adc, int rate) =>
        Assert.Null(SdrPlaySource.DecimationFor(adc, rate));

    [Fact]
    public void AStartAtARateThatCannotBeMadeSaysSoBeforeTouchingTheApi()
    {
        using var src = new SdrPlaySource { LowIf = false };
        var e = Assert.Throws<InvalidOperationException>(() => src.Start(1_000_000, 14.1e6));
        Assert.Contains("ADC rate", e.Message);
        Assert.False(src.IsRunning);
    }

    [Fact]
    public void AndAtLowIfToo()
    {
        using var src = new SdrPlaySource();
        var e = Assert.Throws<InvalidOperationException>(() => src.Start(300_000, 14.1e6));
        Assert.Contains("low IF", e.Message);
        Assert.False(src.IsRunning);
    }
}

/// <summary>Our IF gain for the SDRplay radios: the reduction that brings the samples to the set point (-30 dBFS).</summary>
public class IfGainTests
{
    [Fact]
    public void ASmallErrorChangesNothing()
    {
        Assert.Equal(40, SdrPlaySource.NextIfGr(40, -30));
        Assert.Equal(40, SdrPlaySource.NextIfGr(40, -27.5));
        Assert.Equal(40, SdrPlaySource.NextIfGr(40, -32.9));
    }

    [Fact]
    public void TheWholeErrorIsTakenUpAtOnce()
    {
        Assert.Equal(50, SdrPlaySource.NextIfGr(40, -20));      // too strong: more reduction
        Assert.Equal(28, SdrPlaySource.NextIfGr(40, -42.2));    // too weak: less
    }

    [Fact]
    public void ItStaysInsideTheRadiosRange()
    {
        Assert.Equal(59, SdrPlaySource.NextIfGr(50, -3));
        Assert.Equal(20, SdrPlaySource.NextIfGr(30, -70));
        Assert.Equal(20, SdrPlaySource.NextIfGr(20, -120));
    }
}

/// <summary>The IF gain follows the level of the last seconds, not each reading.</summary>
public class IfGainTrimTests
{
    private readonly IfGainTrim _trim = new(-30, 20, 59);
    private int _gr = 40;
    private int _changes;

    // One reading: the samples' level when the band's own level (with no reduction) is as given.
    private void Read(double bandLevel)
    {
        int next = _trim.Next(_gr, bandLevel - _gr);
        if (next != _gr) _changes++;
        _gr = next;
    }

    private void Settle(double bandLevel)
    {
        for (int i = 0; i < IfGainTrim.QuickReadings; i++) Read(bandLevel);
        _changes = 0;
    }

    [Fact]
    public void AfterAResetTheGainGoesStraightToTheLevel()
    {
        Read(16);       // -24 dBFS at a reduction of 40: 6 dB too strong
        Assert.Equal(46, _gr);
        Read(16);
        Assert.Equal(46, _gr);
    }

    [Fact]
    public void StaticCrashesDoNotMoveTheGain()
    {
        Settle(16);
        // A minute of a steady band with a crash of 8 to 12 dB every second or so, one or two readings long.
        for (int i = 0; i < 600; i++)
        {
            bool crash = i % 11 == 0 || i % 37 == 1;
            Read(16 + (crash ? 8 + i % 5 : (i % 3) - 1));
        }
        Assert.Equal(0, _changes);
        Assert.Equal(46, _gr);
    }

    [Fact]
    public void ALastingChangeOfLevelIsFollowedOnceWithinAFewSeconds()
    {
        Settle(16);
        for (int i = 0; i < IfGainTrim.Gap; i++) Read(16);
        int n = 0;
        while (_gr == 46 && n < 100) { Read(23); n++; }     // the band comes up 7 dB and stays
        Assert.Equal(53, _gr);
        Assert.InRange(n, IfGainTrim.Window / 2, IfGainTrim.Window);
        for (int i = 0; i < 100; i++) Read(23);
        Assert.Equal(1, _changes);
    }

    [Fact]
    public void ASmallLastingChangeIsLeftAlone()
    {
        Settle(16);
        for (int i = 0; i < 200; i++) Read(18);
        Assert.Equal(0, _changes);
    }

    [Fact]
    public void AStrongSignalThatStaysIsTakenDownAtOnce()
    {
        Settle(16);
        for (int i = 0; i < IfGainTrim.Gap; i++) Read(16);
        Read(36);       // 20 dB up: one reading could be a crash
        Read(36);
        Assert.Equal(46, _gr);
        Read(36);
        Assert.Equal(59, _gr);      // the radio's most reduction
    }

    [Fact]
    public void ChangesFromTheMedianKeepTheirDistance()
    {
        Settle(16);
        // The level climbs a dB every half second: the gain follows in steps, seconds apart.
        var at = new List<int>();
        for (int i = 0; i < 300; i++)
        {
            int before = _gr;
            Read(16 + i / 5);
            if (_gr != before) at.Add(i);
        }
        Assert.True(at.Count > 2);
        for (int i = 1; i < at.Count; i++) Assert.True(at[i] - at[i - 1] >= IfGainTrim.Gap, $"{at[i - 1]} then {at[i]}");
    }
}

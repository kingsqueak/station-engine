/* SPDX-License-Identifier: GPL-2.0-or-later */

#include "settings.h"

#include <algorithm>
#include <cmath>
#include <cstdlib>
#include <cstring>
#include <tuple>

#include "refused.h"

namespace simplersp {

namespace {

/* Reasons by the model they belong to */
constexpr uint32_t for_all =
    sdrplay_api_Update_Dev_Fs | sdrplay_api_Update_Dev_Ppm | sdrplay_api_Update_Dev_SyncUpdate
    | sdrplay_api_Update_Dev_ResetFlags | sdrplay_api_Update_Tuner_Gr | sdrplay_api_Update_Tuner_GrLimits
    | sdrplay_api_Update_Tuner_Frf | sdrplay_api_Update_Tuner_BwType | sdrplay_api_Update_Tuner_IfType
    | sdrplay_api_Update_Tuner_DcOffset | sdrplay_api_Update_Tuner_LoMode | sdrplay_api_Update_Ctrl_DCoffsetIQimbalance
    | sdrplay_api_Update_Ctrl_Decimation | sdrplay_api_Update_Ctrl_Agc | sdrplay_api_Update_Ctrl_AdsbMode
    | sdrplay_api_Update_Ctrl_OverloadMsgAck;
constexpr uint32_t for_rsp1a = sdrplay_api_Update_Rsp1a_BiasTControl | sdrplay_api_Update_Rsp1a_RfNotchControl
    | sdrplay_api_Update_Rsp1a_RfDabNotchControl;
constexpr uint32_t for_rsp2 = sdrplay_api_Update_Rsp2_BiasTControl | sdrplay_api_Update_Rsp2_AmPortSelect
    | sdrplay_api_Update_Rsp2_AntennaControl | sdrplay_api_Update_Rsp2_RfNotchControl
    | sdrplay_api_Update_Rsp2_ExtRefControl;
constexpr uint32_t for_rspduo = static_cast<uint32_t>(sdrplay_api_Update_RspDuo_ExtRefControl)
    | static_cast<uint32_t>(sdrplay_api_Update_RspDuo_BiasTControl)
    | static_cast<uint32_t>(sdrplay_api_Update_RspDuo_AmPortSelect)
    | static_cast<uint32_t>(sdrplay_api_Update_RspDuo_Tuner1AmNotchControl)
    | static_cast<uint32_t>(sdrplay_api_Update_RspDuo_RfNotchControl)
    | static_cast<uint32_t>(sdrplay_api_Update_RspDuo_RfDabNotchControl);
constexpr uint32_t ext1_for_rspdx = sdrplay_api_Update_RspDx_HdrEnable | sdrplay_api_Update_RspDx_BiasTControl
    | sdrplay_api_Update_RspDx_AntennaControl | sdrplay_api_Update_RspDx_RfNotchControl
    | sdrplay_api_Update_RspDx_RfDabNotchControl | sdrplay_api_Update_RspDx_HdrBw;

/* A C program can put any number in an enum. C++ may only read it as the number it is */
template <typename E> int number_in(const E &e)
{
    int v;

    static_assert(sizeof v == sizeof e, "the interface's enums are ints");
    std::memcpy(&v, &e, sizeof v);
    return v;
}

/* false for what is no number, too */
bool within(double x, double least, double most)
{
    return x >= least && x <= most;
}

void no_sync(int sync)
{
    if (sync) REFUSE(sdrplay_api_NotEnabled, "synchronous updates are not provided");
}

} // namespace

uint32_t Wanted::all_reasons(unsigned char model)
{
    switch (model) {
    case SDRPLAY_RSP1A_ID:
    case SDRPLAY_RSP1B_ID:  return for_all | for_rsp1a;
    case SDRPLAY_RSP2_ID:   return for_all | for_rsp2;
    case SDRPLAY_RSPduo_ID: return for_all | for_rspduo;
    default:                return for_all;
    }
}

uint32_t Wanted::all_reasons_ext1(unsigned char model)
{
    switch (model) {
    case SDRPLAY_RSPduo_ID: return sdrplay_api_Update_RspDuo_ResetSlaveFlags;
    case SDRPLAY_RSPdx_ID:
    case SDRPLAY_RSPdxR2_ID: return ext1_for_rspdx;
    default:                return 0;
    }
}

void Wanted::take(const sdrplay_api_DevParamsT &d, const sdrplay_api_RxChannelParamsT &c, uint32_t reasons,
                  uint32_t reasons_ext1, bool start, unsigned char model, std::vector<std::string> &notes)
{
    const sdrplay_api_TunerParamsT &t = c.tunerParams;
    const sdrplay_api_ControlParamsT &p = c.ctrlParams;

    if ((reasons & ~all_reasons(model)) || (reasons_ext1 & ~all_reasons_ext1(model)))
        REFUSE(sdrplay_api_InvalidParam, "a reason does not belong to this model of receiver");

    if (start) {
        bulk = number_in(d.mode) == sdrplay_api_BULK;
        if (!bulk && number_in(d.mode) != sdrplay_api_ISOCH)
            REFUSE(sdrplay_api_OutOfRange, "there is no such transfer mode");
    }
    if (reasons & sdrplay_api_Update_Dev_Fs) {
        no_sync(d.fsFreq.syncUpdate);
        if (d.fsFreq.reCal) notes.push_back("fsFreq.reCal has no effect");
        /* to a whole hertz, as libmirisdr takes it */
        fs_hz = std::round(d.fsFreq.fsHz);
    }
    if (reasons & sdrplay_api_Update_Dev_Ppm) ppm = d.ppm;
    if (reasons & sdrplay_api_Update_Dev_SyncUpdate) no_sync(d.syncUpdate.sampleNum || d.syncUpdate.period);
    if (reasons & sdrplay_api_Update_Dev_ResetFlags) {
        const auto &f = d.resetFlags;

        if (f.resetGainUpdate || f.resetRfUpdate || f.resetFsUpdate) notes.push_back("resetFlags have no effect");
    }

    if (reasons & sdrplay_api_Update_Tuner_GrLimits) {
        min_gr_db = number_in(t.gain.minGr);
        if (min_gr_db != sdrplay_api_EXTENDED_MIN_GR && min_gr_db != sdrplay_api_NORMAL_MIN_GR)
            REFUSE(sdrplay_api_OutOfRange, "minGr is neither of its two values");
    }
    if (reasons & sdrplay_api_Update_Tuner_Gr) {
        no_sync(t.gain.syncUpdate);
        gr_db = t.gain.gRdB;
        lna_state = t.gain.LNAstate;
    }
    if (reasons & sdrplay_api_Update_Tuner_Frf) {
        no_sync(t.rfFreq.syncUpdate);
        rf_hz = t.rfFreq.rfHz;
    }
    if (reasons & sdrplay_api_Update_Tuner_BwType) {
        bandwidth_khz = number_in(t.bwType);
        switch (bandwidth_khz) {
        case 200:
        case 300:
        case 600:
        case 1536:
        case 5000:
        case 6000:
        case 7000:
        case 8000:
            break;
        default:
            REFUSE(sdrplay_api_OutOfRange, "there is no such bwType");
        }
    }
    if (reasons & sdrplay_api_Update_Tuner_IfType) {
        if_khz = number_in(t.ifType);
        if (if_khz != 0 && if_khz != 450 && if_khz != 1620 && if_khz != 2048)
            REFUSE(sdrplay_api_OutOfRange, "there is no such ifType");
    }
    /* The PDF's table in 3.17 has the fields of these two reasons the other way round from
       their names, so a program may mean either by either */
    if (reasons & (sdrplay_api_Update_Tuner_LoMode | sdrplay_api_Update_Tuner_DcOffset))
        if (number_in(t.loMode) != sdrplay_api_LO_Auto)
            REFUSE(sdrplay_api_NotEnabled, "fixed LO modes are not provided");

    if (reasons & sdrplay_api_Update_Ctrl_DCoffsetIQimbalance) {
        dc = p.dcOffset.DCenable != 0;
        iq = p.dcOffset.IQenable != 0;
    }
    if (reasons & sdrplay_api_Update_Ctrl_Decimation) {
        const int f = p.decimation.decimationFactor;

        /* 5.3. wideBandSignal picks between two filters in SDRplay's library. There is one
           here, which does for both */
        decimation = 1;
        if (p.decimation.enable) {
            if (f < 1 || f > 32 || (f & (f - 1))) REFUSE(sdrplay_api_OutOfRange, "there is no such decimation factor");
            decimation = static_cast<unsigned int>(f);
        }
    }
    if (reasons & sdrplay_api_Update_Ctrl_Agc) {
        const int mode = number_in(p.agc.enable);

        no_sync(p.agc.syncUpdate);
        if (mode < sdrplay_api_AGC_DISABLE || mode > sdrplay_api_AGC_CTRL_EN)
            REFUSE(sdrplay_api_OutOfRange, "there is no such AGC mode");
        agc_mode = mode;
        set_point_dbfs = p.agc.setPoint_dBfs;
        attack_ms = p.agc.attack_ms;
        decay_ms = p.agc.decay_ms;
        decay_delay_ms = p.agc.decay_delay_ms;
        decay_threshold_db = p.agc.decay_threshold_dB;
    }
    if (reasons & sdrplay_api_Update_Ctrl_AdsbMode)
        if (number_in(p.adsbMode) != sdrplay_api_ADSB_DECIMATION)
            REFUSE(sdrplay_api_NotEnabled, "ADS-B modes are not provided");
    take_board(d, c, reasons, reasons_ext1, model);

    if (!within(fs_hz, 2000000, 10660000)) REFUSE(sdrplay_api_OutOfRange, "fsHz is not from 2 to 10.66 MHz");
    if (!within(ppm, -1000, 1000)) REFUSE(sdrplay_api_OutOfRange, "ppm is not from -1000 to 1000");
    if (!(rf_hz > 0 && rf_hz <= 2000000000.0)) REFUSE(sdrplay_api_OutOfRange, "rfHz is not above 0 and up to 2 GHz");
    if (gr_db < min_gr_db || gr_db > MAX_BB_GR) REFUSE(sdrplay_api_OutOfRange, "gRdB is not from minGr to 59");
    if (agc_mode != sdrplay_api_AGC_DISABLE) {
        /* P 2.5.3. The top is 0 with the extended range of gRdB */
        const int least = fs_hz < 8064000 ? -72 : fs_hz <= 9216000 ? -60 : -48;
        const int most = min_gr_db == sdrplay_api_EXTENDED_MIN_GR ? 0 : -20;

        if (set_point_dbfs < least || set_point_dbfs > most)
            REFUSE(sdrplay_api_OutOfRange, "setPoint_dBfs is outside what P 2.5.3 allows at this sample rate");
    }
    /* 8 */
    if (hiz && rf_hz + if_khz * 1000.0 >= 30e6)
        REFUSE(sdrplay_api_OutOfRange, "the Hi-Z input works below 30 MHz, less the IF");
}

/* 8: which model has which switch is in the reasons, and so in the program's structures. A
   switch a model has but this tuner lacks is refused when the plan is made */
void Wanted::take_board(const sdrplay_api_DevParamsT &d, const sdrplay_api_RxChannelParamsT &c, uint32_t r, uint32_t x,
                        unsigned char model)
{
    const auto has = [](uint32_t set, auto reason) { return (set & static_cast<uint32_t>(reason)) != 0; };
    /* the AM/FM notch of the PDF is libmirisdr's broadcast FM and MW notches together */
    const auto set_notch = [this](int which, bool on) { notches = on ? notches | which : notches & ~which; };

    switch (model) {
    case SDRPLAY_RSP1A_ID:
    case SDRPLAY_RSP1B_ID:
        if (has(r, sdrplay_api_Update_Rsp1a_BiasTControl)) bias = c.rsp1aTunerParams.biasTEnable != 0;
        if (has(r, sdrplay_api_Update_Rsp1a_RfNotchControl))
            set_notch(MIRISDR_NOTCH_FM | MIRISDR_NOTCH_MW, d.rsp1aParams.rfNotchEnable != 0);
        if (has(r, sdrplay_api_Update_Rsp1a_RfDabNotchControl)) set_notch(MIRISDR_NOTCH_DAB, d.rsp1aParams.rfDabNotchEnable != 0);
        break;

    case SDRPLAY_RSP2_ID: {
        const auto &t = c.rsp2TunerParams;

        if (has(r, sdrplay_api_Update_Rsp2_BiasTControl)) bias = t.biasTEnable != 0;
        if (has(r, sdrplay_api_Update_Rsp2_RfNotchControl)) set_notch(MIRISDR_NOTCH_FM | MIRISDR_NOTCH_MW, t.rfNotchEnable != 0);
        if (has(r, sdrplay_api_Update_Rsp2_ExtRefControl)) ref_out = d.rsp2Params.extRefOutputEn != 0;
        if (has(r, sdrplay_api_Update_Rsp2_AmPortSelect | sdrplay_api_Update_Rsp2_AntennaControl)) {
            const int port = number_in(t.amPortSel), sel = number_in(t.antennaSel);

            if (port != sdrplay_api_Rsp2_AMPORT_1 && port != sdrplay_api_Rsp2_AMPORT_2)
                REFUSE(sdrplay_api_OutOfRange, "there is no such amPortSel");
            if (sel != sdrplay_api_Rsp2_ANTENNA_A && sel != sdrplay_api_Rsp2_ANTENNA_B)
                REFUSE(sdrplay_api_OutOfRange, "there is no such antennaSel");
            /* libmirisdr: A, B, and C for the Hi-Z */
            hiz = port == sdrplay_api_Rsp2_AMPORT_1;
            antenna = hiz ? MIRISDR_ANTENNA_C : sel == sdrplay_api_Rsp2_ANTENNA_B ? MIRISDR_ANTENNA_B : MIRISDR_ANTENNA_A;
        }
        break;
    }

    case SDRPLAY_RSPduo_ID: {
        const auto &t = c.rspDuoTunerParams;
        const auto all = sdrplay_api_Update_RspDuo_AmPortSelect | sdrplay_api_Update_RspDuo_Tuner1AmNotchControl
                         | sdrplay_api_Update_RspDuo_RfNotchControl;

        if (has(r, sdrplay_api_Update_RspDuo_BiasTControl)) bias = t.biasTEnable != 0;
        if (has(r, sdrplay_api_Update_RspDuo_ExtRefControl)) ref_out = d.rspDuoParams.extRefOutputEn != 0;
        if (has(r, sdrplay_api_Update_RspDuo_RfDabNotchControl)) set_notch(MIRISDR_NOTCH_DAB, t.rfDabNotchEnable != 0);
        if (has(r, all)) {
            const int port = number_in(t.tuner1AmPortSel);

            if (port != sdrplay_api_RspDuo_AMPORT_1 && port != sdrplay_api_RspDuo_AMPORT_2)
                REFUSE(sdrplay_api_OutOfRange, "there is no such tuner1AmPortSel");
            /* only tuner 1 has the Hi-Z input; the other's setting is not its business */
            hiz = tuner == 0 && port == sdrplay_api_RspDuo_AMPORT_1;
            antenna = hiz ? MIRISDR_ANTENNA_HIZ : MIRISDR_ANTENNA_A;
            /* on the Hi-Z the MW notch is its own AM notch, on the other port part of the AM/FM one */
            set_notch(MIRISDR_NOTCH_FM, t.rfNotchEnable != 0);
            set_notch(MIRISDR_NOTCH_MW, hiz ? t.tuner1AmNotchEnable != 0 : t.rfNotchEnable != 0);
        }
        break;
    }

    case SDRPLAY_RSPdx_ID:
    case SDRPLAY_RSPdxR2_ID: {
        const auto &t = d.rspDxParams;

        if (has(x, sdrplay_api_Update_RspDx_BiasTControl)) bias = t.biasTEnable != 0;
        if (has(x, sdrplay_api_Update_RspDx_RfNotchControl)) set_notch(MIRISDR_NOTCH_FM | MIRISDR_NOTCH_MW, t.rfNotchEnable != 0);
        if (has(x, sdrplay_api_Update_RspDx_RfDabNotchControl)) set_notch(MIRISDR_NOTCH_DAB, t.rfDabNotchEnable != 0);
        if (has(x, sdrplay_api_Update_RspDx_AntennaControl)) {
            const int sel = number_in(t.antennaSel);

            if (sel < sdrplay_api_RspDx_ANTENNA_A || sel > sdrplay_api_RspDx_ANTENNA_C)
                REFUSE(sdrplay_api_OutOfRange, "there is no such antennaSel");
            /* the same three, in the same order */
            antenna = sel;
        }
        if (has(x, sdrplay_api_Update_RspDx_HdrEnable)) hdr = t.hdrEnable != 0;
        if (has(x, sdrplay_api_Update_RspDx_HdrBw)) {
            switch (number_in(c.rspDxTunerParams.hdrBw)) {
            case sdrplay_api_RspDx_HDRMODE_BW_0_200: hdr_bandwidth_khz = 200; break;
            case sdrplay_api_RspDx_HDRMODE_BW_0_500: hdr_bandwidth_khz = 500; break;
            case sdrplay_api_RspDx_HDRMODE_BW_1_200: hdr_bandwidth_khz = 1200; break;
            case sdrplay_api_RspDx_HDRMODE_BW_1_700: hdr_bandwidth_khz = 1700; break;
            default: REFUSE(sdrplay_api_OutOfRange, "there is no such hdrBw");
            }
        }
        break;
    }

    default:
        break;
    }
}

bool Plan::same_stream(const Plan &o) const
{
    /* to HDR mode and back: a new start (Q1). In it there is no oscillator, and the frequency
       is a matter of the software */
    if (direct != o.direct) return false;
    if (direct) return stream.rate == o.stream.rate && !std::strcmp(stream.transfer, o.stream.transfer);
    /* another IF moves the oscillator and the rate that is delivered: a new start (6.9) */
    return stream.rate == o.stream.rate && !std::strcmp(stream.transfer, o.stream.transfer)
           && tune.if_freq == o.tune.if_freq && process.shift == o.process.shift;
}

bool Plan::same_gain(const Plan &o) const
{
    const mirisdr_gain_config_t &a = tune.gain, &b = o.tune.gain;

    return a.lna == b.lna && a.mixer == b.mixer && a.mixbuffer == b.mixbuffer && a.baseband == b.baseband
           && a.amp_bypass == b.amp_bypass && tune.frontend.attenuator == o.tune.frontend.attenuator
           && gain.lna_gr == o.gain.lna_gr;
}

bool Plan::same_tuning(const Plan &o) const
{
    const mirisdr_frontend_config_t &a = tune.frontend, &b = o.tune.frontend;

    /* in HDR mode the receiver does not know the frequency, only the low pass, which goes by
       the bandwidth */
    return ((direct && o.direct) || tune.frequency == o.tune.frequency) && tune.bandwidth == o.tune.bandwidth && a.antenna == b.antenna
           && a.bias == b.bias && a.notch == b.notch && a.flags == b.flags;
}

Planner::Planner(int hw_flavour, int tuner, unsigned char model) : tuner_(tuner), model_(model)
{
    mirisdr_dev_t *dev = nullptr;

    if (mirisdr_open_null(&dev, "252_S16") != 0 || !dev) throw std::bad_alloc();
    dev_.reset(dev);
    if (mirisdr_set_hw_flavour(dev, static_cast<mirisdr_hw_flavour_t>(hw_flavour)) != 0)
        REFUSE(sdrplay_api_HwVerError, "libmirisdr does not know this board");
    if (mirisdr_get_frontend_caps(dev, tuner, &caps_) != 0) REFUSE(sdrplay_api_HwVerError, "libmirisdr does not know this tuner");
}

/* 7.2. The PDF's section 5, from the specification */
const std::vector<int> &Planner::lna_states(unsigned char model, double rf_hz, bool *ordered, bool hiz, bool hdr)
{
    static const std::vector<int> hdr_states = {0,  3,  6,  9,  12, 15, 18, 21, 24, 25, 27,
                                                30, 33, 36, 39, 42, 45, 48, 51, 54, 57, 60};
    /* the RSP2's and RSPduo's Hi-Z input, 0-60 MHz */
    static const std::vector<int> hiz_states = {0, 6, 12, 18, 37};

    struct Row {
        int from_mhz;
        std::vector<int> off;
    };
    static const std::vector<Row> rsp1 = {
        {0, {0, 24, 19, 43}},
        {420, {0, 7, 19, 26}},
        {1000, {0, 5, 19, 24}},
    };
    static const std::vector<Row> rsp1a = {
        {0, {0, 6, 12, 18, 37, 42, 61}},
        {60, {0, 6, 12, 18, 20, 26, 32, 38, 57, 62}},
        {420, {0, 7, 13, 19, 20, 27, 33, 39, 45, 64}},
        {1000, {0, 6, 12, 20, 26, 32, 38, 43, 62}},
    };
    static const std::vector<Row> rsp1b = {
        {0, rsp1a[0].off},
        {50, rsp1a[1].off},
        {420, rsp1a[2].off},
        {1000, rsp1a[3].off},
    };
    static const std::vector<Row> rsp2 = {
        {0, {0, 10, 15, 21, 24, 34, 39, 45, 64}},
        {420, {0, 7, 10, 17, 22, 41}},
        {1000, {0, 5, 21, 15, 15, 34}},
    };
    static const std::vector<Row> rspdx = {
        {0, {0, 3, 6, 9, 12, 15, 24, 27, 30, 33, 36, 39, 42, 45, 48, 51, 54, 57, 60}},
        {12, {0, 3, 6, 9, 12, 15, 18, 24, 27, 30, 33, 36, 39, 42, 45, 48, 51, 54, 57, 60}},
        {50, {0, 3, 6, 9, 12, 20, 23, 26, 29, 32, 35, 38, 44, 47, 50, 53, 56, 59, 62, 65, 68, 71, 74, 77, 80}},
        {60, {0, 3, 6, 9, 12, 15, 24, 27, 30, 33, 36, 39, 42, 45, 48, 51, 54, 57, 60, 63, 66, 69, 72, 75, 78, 81, 84}},
        {250, {0, 3, 6, 9, 12, 15, 18, 24, 27, 30, 33, 36, 39, 42, 45, 48, 51, 54, 57, 60, 63, 66, 69, 72, 75, 78, 81, 84}},
        {420, {0, 7, 10, 13, 16, 19, 22, 25, 31, 34, 37, 40, 43, 46, 49, 52, 55, 58, 61, 64, 67}},
        {1000, {0, 5, 8, 11, 14, 17, 20, 32, 35, 38, 41, 44, 47, 50, 53, 56, 59, 62, 65}},
    };
    const std::vector<Row> *rows = &rsp1;

    switch (model) {
    case SDRPLAY_RSP1A_ID:
    case SDRPLAY_RSPduo_ID:  rows = &rsp1a; break;
    case SDRPLAY_RSP1B_ID:   rows = &rsp1b; break;
    case SDRPLAY_RSP2_ID:    rows = &rsp2; break;
    case SDRPLAY_RSPdx_ID:
    case SDRPLAY_RSPdxR2_ID: rows = &rspdx; break;
    default:                 break;
    }
    /* the two whose tables go up and down */
    if (ordered) *ordered = rows != &rsp1 && rows != &rsp2;
    if (hiz && (model == SDRPLAY_RSP2_ID || model == SDRPLAY_RSPduo_ID)) return hiz_states;
    if (hdr && rows == &rspdx) return hdr_states;

    const Row *row = &rows->front();

    /* a frequency on a boundary belongs to the band above */
    for (const Row &r : *rows)
        if (rf_hz >= r.from_mhz * 1e6) row = &r;
    return row->off;
}

/* 5.2: the six cases of the PDF's 3.15 */
unsigned int Planner::low_if_ratio(double fs_hz, int bandwidth_khz, int if_khz)
{
    if (if_khz == 1620 && fs_hz == 6000000 && bandwidth_khz <= 1536) return 3;
    if (if_khz == 2048 && fs_hz == 8192000 && bandwidth_khz == 1536) return 4;
    if (if_khz == 2048 && fs_hz == 8000000 && (bandwidth_khz == 1536 || bandwidth_khz == 5000)) return 4;
    if (if_khz == 450 && fs_hz == 2000000 && bandwidth_khz <= 300) return 4;
    if (if_khz == 450 && fs_hz == 2000000 && bandwidth_khz == 600) return 2;
    return 0;
}

/* The converter has to run at 4.8 MS/s or more: the 2 MHz low pass before it comes down slowly,
   and what is over half its rate folds back. Up to 6.048 MS/s the USB carries 14 bits a sample
   in both transfer modes, and more samples for one delivered are less noise. So the most that
   fit below that, else the fewest that are enough */
unsigned int Planner::hdr_ratio(double rate_hz)
{
    constexpr double least = 4.8e6, most = 6.048e6;
    const double n = std::floor(most / rate_hz);

    return static_cast<unsigned int>(n * rate_hz >= least ? n : std::ceil(least / rate_hz));
}

/* The narrowest the tuner has at the IF that is as wide, or its widest. From libmirisdr's
   header */
int Planner::tuner_filter(int bandwidth_khz, int if_khz)
{
    static const int zero[] = {1536, 5000, 6000, 7000, 8000}, low[] = {200, 300, 600}, high[] = {600, 1536};
    const int *has = zero;
    size_t count = 5;

    if (if_khz == 450) has = low, count = 3;
    if (if_khz == 1620 || if_khz == 2048) has = high, count = 2;
    for (size_t k = 0; k < count; k++)
        if (has[k] >= bandwidth_khz) return has[k];
    return has[count - 1];
}

/* 7.4.5: measured on the tuner against its 1.536 MHz filter, from the specification */
double Planner::filter_loss(unsigned int bandwidth_hz)
{
    if (bandwidth_hz >= 8000000) return 12.2;
    if (bandwidth_hz >= 7000000) return 11;
    if (bandwidth_hz >= 6000000) return 9.7;
    if (bandwidth_hz >= 5000000) return 8;
    return 0;
}

/* libmirisdr's figures for the RSPdx's amplifier were measured on an RSPdx-R2. On an RSPdx at
   162 MHz the level fell 4 dB less than they say when the amplifier went out, and so rose from
   one LNA state to the next (the tester's report 2, T7). The tuner's own stages were right on
   both receivers. Only this band has been measured */
int Planner::amplifier_less(unsigned char model, double rf_hz)
{
    return model == SDRPLAY_RSPdx_ID && rf_hz >= 60e6 && rf_hz < 250e6 ? 4 : 0;
}

/* Every way to set the stages before the IF amplifier in the band of a tune, which has them
   all at their most. libmirisdr is asked what each stage is worth there. Their gains add up */
std::vector<Planner::Stages> Planner::ways(const mirisdr_tune_config_t &most, int total, int amp_less,
                                           int lna_less)
{
    struct Step {
        int value, off;
    };
    const auto steps = [&](int mirisdr_gain_config_t::*stage, std::initializer_list<int> values) {
        std::vector<Step> found;

        for (int v : values) {
            mirisdr_tune_config_t c = most;
            mirisdr_tune_result_t r;

            c.gain.*stage = v;
            if (mirisdr_tune_check(dev_.get(), tuner_, &c, &r) != 0) continue;

            const int off = total - (r.gain.total - r.gain.baseband);

            /* a stage that is not in the path changes nothing: one way is enough */
            if (std::none_of(found.begin(), found.end(), [&](const Step &s) { return s.off == off; }))
                found.push_back({v, off});
        }
        if (found.empty()) found.push_back({most.gain.*stage, 0});
        return found;
    };
    std::vector<Step> amps = steps(&mirisdr_gain_config_t::amp_bypass, {0, 1});

    for (Step &a : amps)
        if (a.off > amp_less) a.off -= amp_less;
    std::vector<Step> lnas = steps(&mirisdr_gain_config_t::lna, {1, 0});

    for (Step &l : lnas)
        if (l.off > lna_less) l.off -= lna_less;
    const std::vector<Step> mixers = steps(&mirisdr_gain_config_t::mixer, {1, 0});
    const std::vector<Step> buffers = steps(&mirisdr_gain_config_t::mixbuffer, {24, 18, 12, 6, 0});
    std::vector<Step> pads;
    mirisdr_frontend_caps_t caps;

    if (mirisdr_get_frontend_caps(dev_.get(), tuner_, &caps) != 0) caps.attenuator_count = 0;
    for (int k = 0; k < caps.attenuator_count; k++) {
        mirisdr_tune_config_t c = most;
        mirisdr_tune_result_t r;

        c.frontend.attenuator = caps.attenuator[k];
        if (mirisdr_tune_check(dev_.get(), tuner_, &c, &r) == 0) pads.push_back({c.frontend.attenuator, c.frontend.attenuator});
    }
    if (pads.empty()) pads.push_back({0, 0});

    std::vector<Stages> all;

    for (const Step &a : amps)
        for (const Step &l : lnas)
            for (const Step &m : mixers)
                for (const Step &b : buffers)
                    for (const Step &p : pads) {
                        Stages s;

                        s.amp_bypass = a.value;
                        s.lna = l.value;
                        s.mixer = m.value;
                        s.mixbuffer = b.value;
                        s.pads = p.value;
                        s.reduction = a.off + l.off + m.off + b.off + p.off;
                        all.push_back(s);
                    }
    return all;
}

/* 7.3. Of two that are as near, the one with more gain, so that a higher state never has
   more gain than a lower one. Of two with the same gain, the one that takes it off nearest
   the antenna with an amplifier, which keeps strong signals out of the stages after it, and
   uses the pads only for the rest: they cost noise and nothing else */
const Planner::Stages &Planner::nearest(const std::vector<Stages> &ways, int reduction)
{
    const auto key = [&](const Stages &s) {
        return std::make_tuple(std::abs(s.reduction - reduction), s.reduction, s.pads, !s.amp_bypass, s.lna, s.mixer);
    };

    return *std::min_element(ways.begin(), ways.end(), [&](const Stages &a, const Stages &b) { return key(a) < key(b); });
}

Plan Planner::plan(const Wanted &w, bool gain_named)
{
    /* libmirisdr corrects no clock. One that runs fast makes everything higher by as much,
       so it is told a little less */
    const double clock = 1 + w.ppm * 1e-6;
    mirisdr_stream_result_t stream;
    mirisdr_tune_result_t tune;
    Plan p;

    const uint32_t frequency = static_cast<uint32_t>(std::fmax(1, std::round(w.rf_hz / clock)));
    /* 5.2: samples of the converters for one before the program's decimation, 0 for as it comes */
    unsigned int ratio = low_if_ratio(w.fs_hz, w.bandwidth_khz, w.if_khz);

    p.rate_hz = w.fs_hz;
    /* 8: HDR mode, below 2 MHz. The program gets the rate it would get without it */
    p.direct = w.hdr && frequency < MIRISDR_DS_MAX_HZ;
    if (p.direct) {
        if (w.if_khz && !ratio)
            REFUSE(sdrplay_api_OutOfRange, "HDR mode needs zero IF, or a low IF that is converted down to it");

        const double rate = w.fs_hz / (ratio ? ratio : 1);

        ratio = hdr_ratio(rate);
        p.rate_hz = rate * ratio;
    }

    mirisdr_stream_config_default(&p.stream);
    p.stream.rate = static_cast<uint32_t>(std::lround(p.rate_hz / clock));
    p.stream.transfer = w.bulk ? "BULK" : "ISOC";
    p.stream.tuners = 1 << tuner_;
    p.stream.strict = 1;
    if (mirisdr_stream_check(dev_.get(), &p.stream, &stream) != 0)
        REFUSE(sdrplay_api_OutOfRange, "the receiver does not have this sample rate in this transfer mode");
    switch (stream.bits) {
    case 14: p.packet = 252; break;
    case 12: p.packet = 336; break;
    case 10: p.packet = 384; break;
    default: p.packet = 504; break;
    }

    mirisdr_tune_config_default(&p.tune);
    p.tune.frequency = frequency;
    p.tune.bandwidth = static_cast<uint32_t>(tuner_filter(w.bandwidth_khz, w.if_khz)) * 1000;
    /* the oscillator the IF above, so that the frequency asked for is what the tuner passes */
    p.tune.if_freq = static_cast<uint32_t>(w.if_khz) * 1000;
    p.tune.low_if_auto = w.if_khz != 0;
    p.tune.iq = MIRISDR_IQ_BOTH;
    if (p.direct) {
        /* The tuner rests, so its filter and IF only tell libmirisdr which low pass to take:
           with its narrowest filter the 500 kHz one, where the band fits under that, which
           keeps medium wave off the converter. With 1.536 MHz the 2 MHz one */
        const bool low = frequency + w.hdr_bandwidth_khz * 500u <= 500000;

        p.tune.frontend.direct_sampling = MIRISDR_DS_ON;
        p.tune.bandwidth = low ? 200000 : 1536000;
        p.tune.if_freq = low ? 450000 : 0;
        p.tune.low_if_auto = low;
    }

    /* 8. What this tuner of this board does not have is refused here, by name: libmirisdr
       would refuse it too, but only with "the receiver does not have this" */
    if (w.bias && !caps_.bias)
        REFUSE(sdrplay_api_NotEnabled, model_ == SDRPLAY_RSPduo_ID ? "the RSPduo's bias-T is on tuner 2 only"
                                                                   : "this receiver has no bias-T");
    if (w.notches & ~caps_.notches) REFUSE(sdrplay_api_NotEnabled, "this receiver has no such notch filter");
    if (!(caps_.antennas & (1u << w.antenna))) REFUSE(sdrplay_api_NotEnabled, "this tuner has no such antenna input");
    if (w.ref_out && !(caps_.flags & MIRISDR_FRONTEND_REF_OUT)) REFUSE(sdrplay_api_NotEnabled, "this receiver has no reference output");
    p.tune.frontend.antenna = w.antenna;
    p.tune.frontend.bias = w.bias ? 1 : 0;
    p.tune.frontend.notch = w.notches;
    p.tune.frontend.flags = w.ref_out ? MIRISDR_FRONTEND_REF_OUT : 0;
    /* more than there is: the answer has every stage of the band at its most */
    p.tune.gain.mode = MIRISDR_GAIN_TOTAL;
    p.tune.gain.total = 200;
    if (mirisdr_tune_check(dev_.get(), tuner_, &p.tune, &tune) != 0)
        REFUSE(sdrplay_api_OutOfRange, "the receiver does not have this frequency");
    p.tune.gain = tune.gain;
    p.tune.gain.mode = MIRISDR_GAIN_STAGES;
    p.tune.gain.baseband = 0;
    p.tune.strict = 1;

    /* 7.1 to 7.3: the state's figure, made of the stages the board has in this band */
    const std::vector<int> &states = lna_states(model_, w.rf_hz, nullptr, w.hiz, p.direct);
    const int amp_less = amplifier_less(model_, w.rf_hz);
    /* in HDR mode the LNA is the amplifier before the converter, of which the RSPdx has 32 dB.
       libmirisdr's null receiver is an RSPdx-R2 */
    const int lna_less = p.direct && model_ == SDRPLAY_RSPdx_ID ? MIRISDR_DS_LNA_DB - 32 : 0;
    const std::vector<Stages> all = ways(p.tune, tune.gain.total - tune.gain.baseband, amp_less, lna_less);
    int most_off = 0;

    p.lna_state = w.lna_state;
    if (p.lna_state < 0 || static_cast<size_t>(p.lna_state) >= states.size()) {
        if (gain_named || p.lna_state < 0) REFUSE(sdrplay_api_OutOfRange, "the band has no such LNAstate");
        p.lna_state = static_cast<int>(states.size()) - 1;
    }
    for (int figure : states) most_off = std::max(most_off, nearest(all, figure).reduction);

    const Stages &way = nearest(all, states[static_cast<size_t>(p.lna_state)]);

    p.tune.gain.amp_bypass = way.amp_bypass;
    p.tune.gain.lna = way.lna;
    p.tune.gain.mixer = way.mixer;
    p.tune.gain.mixbuffer = way.mixbuffer;
    p.tune.frontend.attenuator = way.pads;
    /* no IF amplifier in HDR mode: the software does its part, so gRdB and the AGC work as ever */
    p.tune.gain.baseband = p.direct ? 0 : MAX_BB_GR - w.gr_db;
    if (mirisdr_tune_check(dev_.get(), tuner_, &p.tune, &tune) != 0)
        REFUSE(sdrplay_api_OutOfRange, "the receiver does not have this combination of settings");

    /* 7.4: the gain of the stages in use. libmirisdr counts neither the pads nor what a wide
       filter costs */
    p.gain.gr = w.gr_db;
    p.gain.lna_gr = states[static_cast<size_t>(p.lna_state)];
    p.gain.now = tune.gain.total - tune.frontend.attenuator - filter_loss(tune.bandwidth);
    /* the amplifier is in, and there is one: bypassing it changes the total */
    if (!way.amp_bypass && std::any_of(all.begin(), all.end(), [](const Stages &s) { return s.amp_bypass != 0; }))
        p.gain.now -= amp_less;
    if (p.direct) p.gain.now += MAX_BB_GR - w.gr_db - (way.lna ? lna_less : 0);

    /* 5.2 to 5.4: what is left to do in software */
    p.process.rate = p.stream.rate;
    p.process.decimate = (ratio ? ratio : 1) * w.decimation;
    /* where libmirisdr says the frequency lies in the stream, moved to 0 Hz */
    if (ratio) p.process.shift = -static_cast<double>(tune.offset) / stream.rate;
    /* the tuner's filter is wider than what was asked for */
    if (static_cast<uint32_t>(w.bandwidth_khz) * 1000 < tune.bandwidth)
        p.process.pass = 0.5 * w.bandwidth_khz * 1000 / stream.rate;
    /* At a low IF the offset is not at the centre, where DCenable is about, but it would
       still land inside what is delivered at 1 MS/s. So it always goes there */
    p.process.dc = ratio ? true : w.dc;
    p.process.iq = w.iq;
    if (p.direct) {
        /* One converter, so no imbalance. Half of a real signal is at negative frequencies and
           filtered away: twice as much makes full scale full scale again */
        p.process.one = true;
        p.process.iq = false;
        p.process.pass = 0.5 * w.hdr_bandwidth_khz * 1000 / stream.rate;
        p.process.gain = 2 * std::pow(10, (MAX_BB_GR - w.gr_db) / 20.0);
    }
    p.out_rate_hz = p.rate_hz / p.process.decimate;
    p.gain.most = p.gain.now + way.reduction + w.gr_db - w.min_gr_db;
    p.gain.least = p.gain.now + way.reduction - most_off + w.gr_db - MAX_BB_GR;
    return p;
}

} // namespace simplersp

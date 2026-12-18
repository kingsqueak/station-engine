/* SPDX-License-Identifier: GPL-2.0-or-later */

#include "parameters.h"

namespace simplersp {

namespace {

/* Every field with another default than 0 is named, and so is every enum */

sdrplay_api_DevParamsT device_defaults()
{
    sdrplay_api_DevParamsT d = {};

    d.fsFreq.fsHz = 2000000.0;
    d.mode = sdrplay_api_ISOCH;
    d.rspDxParams.antennaSel = sdrplay_api_RspDx_ANTENNA_A;
    return d;
}

sdrplay_api_RxChannelParamsT channel_defaults()
{
    sdrplay_api_RxChannelParamsT c = {};
    sdrplay_api_TunerParamsT &t = c.tunerParams;
    sdrplay_api_ControlParamsT &p = c.ctrlParams;

    t.bwType = sdrplay_api_BW_0_200;
    t.ifType = sdrplay_api_IF_Zero;
    t.loMode = sdrplay_api_LO_Auto;
    t.gain.gRdB = 50;
    t.gain.minGr = sdrplay_api_NORMAL_MIN_GR;
    t.rfFreq.rfHz = 200000000.0;
    t.dcOffsetTuner.dcCal = 3;
    t.dcOffsetTuner.trackTime = 1;
    t.dcOffsetTuner.refreshRateTime = 2048;

    p.dcOffset.DCenable = 1;
    p.dcOffset.IQenable = 1;
    p.decimation.decimationFactor = 1;
    p.agc.enable = sdrplay_api_AGC_50HZ;
    p.agc.setPoint_dBfs = -60;
    p.adsbMode = sdrplay_api_ADSB_DECIMATION;

    c.rsp2TunerParams.amPortSel = sdrplay_api_Rsp2_AMPORT_2;
    c.rsp2TunerParams.antennaSel = sdrplay_api_Rsp2_ANTENNA_A;
    c.rspDuoTunerParams.tuner1AmPortSel = sdrplay_api_RspDuo_AMPORT_2;
    c.rspDxTunerParams.hdrBw = sdrplay_api_RspDx_HDRMODE_BW_1_700;
    return c;
}

} // namespace

Parameters::Parameters(unsigned char model)
    : device_(device_defaults()), channels_{channel_defaults(), channel_defaults()},
      all_{&device_, &channels_[0], model == SDRPLAY_RSPduo_ID ? &channels_[1] : nullptr}
{
}

} // namespace simplersp

/*
 * The settings of a receiver: read from the program's structures, checked, and turned into
 * what libmirisdr takes.
 *
 * SPDX-License-Identifier: GPL-2.0-or-later
 */

#ifndef SIMPLERSP_SETTINGS_H
#define SIMPLERSP_SETTINGS_H

#include <array>
#include <cstdint>
#include <memory>
#include <string>
#include <vector>

#include "mirisdr.h"
#include "samples.h"
#include "sdrplay_api.h"

namespace simplersp {

/* The kinds of change a block of samples has a flag for */
enum Kind { frequency, gain, rate };
constexpr int kinds = 3;

/* The program's settings, as far as they are built */
struct Wanted {
    double fs_hz = 0, ppm = 0, rf_hz = 0;
    bool bulk = false;
    int bandwidth_khz = 0;
    int gr_db = 0, min_gr_db = 0, lna_state = 0;
    int if_khz = 0;
    unsigned int decimation = 1;
    bool dc = false, iq = false;

    /* 8: the front end, as libmirisdr counts. tuner is the RSPduo's, 0 or 1, set before take */
    int tuner = 0;
    int antenna = MIRISDR_ANTENNA_A;
    bool hiz = false; /* antenna is the board's Hi-Z input */
    bool bias = false, ref_out = false;
    int notches = 0; /* MIRISDR_NOTCH_* */
    bool hdr = false;            /* the RSPdx's: in force below 2 MHz */
    int hdr_bandwidth_khz = 1700;

    /* 7.5 */
    int agc_mode = 0; /* sdrplay_api_AgcControlT */
    int set_point_dbfs = -60;
    int attack_ms = 0, decay_ms = 0, decay_delay_ms = 0, decay_threshold_db = 0;

    /* Copies what the reasons name out of the program's structures, which has to belong to
       this model, and checks what can be checked one by one. Throws Refused, and is of no use
       then. notes gets what was accepted but has no effect. No reason names the transfer
       mode, so it is read at the start only */
    void take(const sdrplay_api_DevParamsT &device, const sdrplay_api_RxChannelParamsT &channel, uint32_t reasons,
              uint32_t reasons_ext1, bool start, unsigned char model, std::vector<std::string> &notes);

    /* Every reason there is for a model, for Init */
    static uint32_t all_reasons(unsigned char model);
    static uint32_t all_reasons_ext1(unsigned char model);

private:
    void take_board(const sdrplay_api_DevParamsT &d, const sdrplay_api_RxChannelParamsT &c, uint32_t r, uint32_t x,
                    unsigned char model);
};

/* As the program is told, in dB */
struct Gain {
    int gr = 0, lna_gr = 0;
    double now = 0, most = 0, least = 0;

    bool operator==(const Gain &o) const
    {
        return gr == o.gr && lna_gr == o.lna_gr && now == o.now && most == o.most && least == o.least;
    }
};

/* The same settings for libmirisdr */
struct Plan {
    mirisdr_stream_config_t stream = {};
    mirisdr_tune_config_t tune = {};
    Gain gain;
    Processing process;
    double rate_hz = 0;       /* as the receiver sends them, by the program's clock figure */
    double out_rate_hz = 0;   /* delivered */
    unsigned int packet = 0;  /* samples in a USB packet */

    bool direct = false;      /* HDR mode: past the tuner, straight to the I converter */

    int lna_state = 0;        /* in force: the band may have fewer than asked for */

    bool same_stream(const Plan &other) const;
    bool same_gain(const Plan &other) const;
    /* apart from the gain */
    bool same_tuning(const Plan &other) const;
};

/* Finds out what a receiver can do without asking it: libmirisdr's null receiver, made the
   same board. The receiver itself may only be asked by its control thread, which may be busy */
class Planner {
public:
    Planner(int hw_flavour, int tuner, unsigned char model);
    /* Throws Refused when the receiver cannot do it. gain_named: the program has just set
       the gain, so an LNAstate the band does not have is its mistake. Otherwise it is left
       over from another band, and the band's last one takes its place */
    Plan plan(const Wanted &wanted, bool gain_named);
    bool has_bias() const { return caps_.bias != 0; }

    /* The LNA gain reductions of the PDF's tables for a model and frequency, by LNAstate.
       ordered: a higher state never has more gain. hdr: the RSPdx's in HDR mode, below 2 MHz */
    static const std::vector<int> &lna_states(unsigned char model, double rf_hz, bool *ordered = nullptr,
                                              bool hiz = false, bool hdr = false);
    /* HDR mode: samples the converter makes for one of rate_hz */
    static unsigned int hdr_ratio(double rate_hz);
    /* 5.2: how many samples of a low IF stream make one at 0 Hz, 0 when it is delivered as
       it comes */
    static unsigned int low_if_ratio(double fs_hz, int bandwidth_khz, int if_khz);
    /* The tuner's filter for a bwType at an IF, kHz */
    static int tuner_filter(int bandwidth_khz, int if_khz);
    /* What the tuner loses with a filter wider than 1.536 MHz, in dB */
    static double filter_loss(unsigned int bandwidth_hz);

private:
    /* One way to set the stages before the IF amplifier, and the gain it takes off */
    struct Stages {
        int amp_bypass = 0, lna = 1, mixer = 1, mixbuffer = 0, pads = 0;
        int reduction = 0;
    };

    std::vector<Stages> ways(const mirisdr_tune_config_t &most, int total, int amp_less, int lna_less);
    /* dB the board's amplifier has less than libmirisdr says */
    static int amplifier_less(unsigned char model, double rf_hz);
    static const Stages &nearest(const std::vector<Stages> &ways, int reduction);

    struct Close { void operator()(mirisdr_dev_t *dev) const { mirisdr_close(dev); } };

    std::unique_ptr<mirisdr_dev_t, Close> dev_;
    mirisdr_frontend_caps_t caps_ = {};
    const int tuner_;
    const unsigned char model_;
};

/* What the receiver is to be brought to */
struct Target {
    Wanted wanted;
    Plan plan;
    uint64_t number = 0;                /* of the last request */
    std::array<uint64_t, kinds> asked{}; /* the last request that named this kind */
};

} // namespace simplersp

#endif

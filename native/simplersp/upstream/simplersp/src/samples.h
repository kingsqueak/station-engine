/*
 * What is done to the samples between the receiver and the program: DC and IQ correction,
 * down-conversion from a low IF, filtering and decimation (sections 5.2 to 5.4).
 *
 * SPDX-License-Identifier: GPL-2.0-or-later
 */

#ifndef SIMPLERSP_SAMPLES_H
#define SIMPLERSP_SAMPLES_H

#include <cstddef>
#include <cstdint>
#include <vector>

namespace simplersp {

/* What to do. Frequencies are in cycles a sample of the receiver's rate */
struct Processing {
    bool dc = false;           /* take the DC offset off */
    bool iq = false;           /* correct the imbalance between I and Q */
    double shift = 0;          /* move the spectrum up by this much, 0 for none */
    unsigned int decimate = 1; /* samples in for one out */
    double pass = 0;           /* keep only this much to either side of 0 Hz. 0: what the decimation leaves */
    double rate = 0;           /* the receiver's samples a second, for the time constants */
    bool one = false;          /* only the I converter has a signal: what Q says is not looked at */
    double gain = 1;           /* what the samples are multiplied by at the end */

    bool operator==(const Processing &o) const
    {
        return dc == o.dc && iq == o.iq && shift == o.shift && decimate == o.decimate && pass == o.pass && rate == o.rate
               && one == o.one && gain == o.gain;
    }
    /* Samples go out as they came in */
    bool plain() const { return !dc && !iq && shift == 0 && decimate == 1 && pass == 0 && !one && gain == 1; }
};

/* One thread's. Samples are numbered by their position in the receiver's stream. A break in
   the positions is a break in time: the filter starts afresh, and gives nothing until it has
   seen as many samples as it is long */
class Processor {
public:
    /* The filter is made here, which takes a moment. origin: the samples that give one out
       are those whose position less origin divides by decimate */
    void set(const Processing &what, uint64_t origin);
    const Processing &what() const { return what_; }

    /* count samples from position pos on. Returns how many went to out_i and out_q, which
       have room for count. *first gets the position of the first that went out */
    size_t run(uint64_t pos, const short *i, const short *q, size_t count, short *out_i, short *out_q, uint64_t *first);

    /* The filter's length in samples, 0 without one */
    size_t taps() const { return taps_.size(); }

    /* A low pass for decimating by decimate, or for a narrower pass band: at least 60 dB down
       where signals would fold into the inner 80% of what goes out, flat over that 80%. most:
       the most taps it may have */
    static std::vector<float> low_pass(unsigned int decimate, double pass, size_t most);

private:
    void forget();

    Processing what_;
    uint64_t origin_ = 0;
    bool started_ = false;
    uint64_t next_ = 0;    /* the position that follows what has been seen */
    uint64_t seen_ = 0;    /* samples since the last break */
    uint64_t dc_seen_ = 0; /* samples the DC offset has been measured on */

    /* DC: the offset as it is taken off now */
    double dc_i_ = 0, dc_q_ = 0;
    /* IQ: sums of z*z and of |z|^2, fading */
    double zz_re_ = 0, zz_im_ = 0, power_ = 0;
    float fix_re_ = 0, fix_im_ = 0;
    double last_i_[2] = {0, 0}, last_q_[2] = {0, 0}; /* the two samples before */

    std::vector<float> turn_re_, turn_im_; /* one period of the oscillator, if it has a short one */
    double turns_ = 0;                     /* else where it is, in turns */
    std::vector<float> taps_;
    std::vector<float> line_re_, line_im_; /* the last samples, each twice, so they lie in a row */
    size_t at_ = 0;
    std::vector<float> work_re_, work_im_;
};

} // namespace simplersp

#endif

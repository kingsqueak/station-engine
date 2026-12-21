/* SPDX-License-Identifier: GPL-2.0-or-later */

#include "samples.h"

#include <algorithm>
#include <cmath>
#include <numeric>

namespace simplersp {

namespace {

constexpr double pi = 3.14159265358979323846;

/* How fast the corrections follow, in seconds.
   The DC offset does not hold still: it drifts after a start or a change of gain, and at some
   tunings it wanders by a few hertz all the time (test report 3, T11). 5.4 measures it in a
   1 kHz band, where the noise is far below one step of the converter, so whatever of the
   wandering is left shows. 3 ms follows it closely and takes out about 50 Hz to either side
   of the centre; a signal 200 Hz off loses 0.3 dB. The imbalance belongs to the tuner and its
   filter and hardly moves */
constexpr double dc_time = 0.003;
constexpr double iq_time = 0.5;

constexpr size_t longest_period = 4096;
constexpr double most_imbalance = 0.1;

/* Stop band of the filters, dB: 5.3 asks for 60 */
constexpr double stop_db = 70;

/* The modified Bessel function of the first kind, order 0, by its series */
double bessel(double x)
{
    double sum = 1, term = 1;

    for (int k = 1; k < 60; k++) {
        term *= (x / (2 * k)) * (x / (2 * k));
        sum += term;
        if (term < 1e-12 * sum) break;
    }
    return sum;
}

short rounded(float x)
{
    const float r = std::nearbyint(x);

    return static_cast<short>(r > 32767 ? 32767 : r < -32768 ? -32768 : r);
}

/* Four sums side by side, so that the compiler may do them at once. One sum has to be added
   up in order, and is four times slower */
float dot(const float *a, const float *b, size_t n)
{
    float s0 = 0, s1 = 0, s2 = 0, s3 = 0;
    size_t k = 0;

    for (; k + 4 <= n; k += 4) {
        s0 += a[k] * b[k];
        s1 += a[k + 1] * b[k + 1];
        s2 += a[k + 2] * b[k + 2];
        s3 += a[k + 3] * b[k + 3];
    }
    for (; k < n; k++) s0 += a[k] * b[k];
    return (s0 + s1) + (s2 + s3);
}

} // namespace

/* A windowed sinc with Kaiser's window. With decimation, what goes out spans one over decimate
   of the rate: its inner 80% ends at 0.4 of that, and what would fold into it begins at 0.6 */
std::vector<float> Processor::low_pass(unsigned int decimate, double pass, size_t most)
{
    double keep = 0.5, stop = 0.5;

    if (decimate > 1) {
        keep = 0.4 / decimate;
        stop = 0.6 / decimate;
    }
    if (pass > 0 && pass < keep) {
        /* half as much again to come down in */
        stop = std::min(stop, 1.5 * pass);
        keep = pass;
    }
    if (keep >= 0.5) return {};

    const double beta = 0.1102 * (stop_db - 8.7);
    size_t n = static_cast<size_t>(std::ceil((stop_db - 8) / (2.285 * 2 * pi * (stop - keep)))) + 1;

    /* too long for the computer: the same pass band, coming down more slowly */
    n = std::max<size_t>(3, std::min(n, most)) | 1;

    const double width = (static_cast<double>(n) - 1) * 2.285 * 2 * pi / (stop_db - 8);
    const double cut = keep + 0.5 / width; /* the middle of the way down */
    const double middle = (static_cast<double>(n) - 1) / 2;
    std::vector<double> h(n);
    double sum = 0;

    for (size_t k = 0; k < n; k++) {
        const double t = static_cast<double>(k) - middle, x = t / middle;
        const double sinc = t == 0 ? 2 * cut : std::sin(2 * pi * cut * t) / (pi * t);

        h[k] = sinc * bessel(beta * std::sqrt(std::max(0.0, 1 - x * x))) / bessel(beta);
        sum += h[k];
    }

    std::vector<float> taps(n);

    for (size_t k = 0; k < n; k++) taps[k] = static_cast<float>(h[k] / sum);
    return taps;
}

void Processor::set(const Processing &what, uint64_t origin)
{
    const bool same_filter = started_ && what.decimate == what_.decimate && what.pass == what_.pass;
    const bool same_shift = started_ && what.shift == what_.shift;

    origin_ = origin;
    if (what.dc && !(started_ && what_.dc)) dc_seen_ = 0;
    if (!same_shift) {
        turn_re_.clear();
        turn_im_.clear();
        if (what.shift != 0) {
            /* an IF over a sample rate, both round numbers, repeats soon. With a clock
               correction in it, it does not */
            size_t period = 1;

            for (; period <= longest_period; period++) {
                const double turns = what.shift * static_cast<double>(period);

                if (std::fabs(turns - std::round(turns)) < 1e-9) break;
            }
            if (period > longest_period) period = 0;
            turn_re_.resize(period);
            turn_im_.resize(period);
            for (size_t k = 0; k < period; k++) {
                const double turns = what.shift * static_cast<double>(k);
                const double angle = 2 * pi * (turns - std::floor(turns));

                turn_re_[k] = static_cast<float>(std::cos(angle));
                turn_im_[k] = static_cast<float>(std::sin(angle));
            }
        }
    }
    /* what is in the filter was turned by the old frequency: it fills again (5.7) */
    if (started_ && !same_shift) seen_ = 0;
    if (!same_filter) {
        /* what one processor core can do beside the rest, in multiplications a second */
        const double budget = 1e9;
        const double most = what.rate > 0 ? budget * what.decimate / what.rate : 4096;

        taps_ = low_pass(what.decimate, what.pass, static_cast<size_t>(std::max(15.0, std::min(most, 8192.0))));
        std::reverse(taps_.begin(), taps_.end());
        line_re_.assign(2 * taps_.size(), 0);
        line_im_.assign(2 * taps_.size(), 0);
        at_ = 0;
        seen_ = 0;
    }
    what_ = what;
    started_ = true;
}

void Processor::forget()
{
    std::fill(line_re_.begin(), line_re_.end(), 0.0f);
    std::fill(line_im_.begin(), line_im_.end(), 0.0f);
    seen_ = 0;
    /* a break is a retune or a new start, and the offset may be another */
    dc_seen_ = 0;
}

size_t Processor::run(uint64_t pos, const short *i, const short *q, size_t count, short *out_i, short *out_q,
                      uint64_t *first)
{
    if (!count) return 0;
    if (pos != next_) forget();
    next_ = pos + count;
    *first = pos;

    if (what_.plain()) {
        std::copy(i, i + count, out_i);
        std::copy(q, q + count, out_q);
        seen_ += count;
        return count;
    }

    work_re_.resize(count);
    work_im_.resize(count);

    const double n = static_cast<double>(count);
    const float gain = static_cast<float>(what_.gain);

    if (what_.dc) {
        /* Followed from sample to sample: a step once a block would leave a saw tooth. A
           plain average at first, so that it is right at once after a break */
        const double part = 1 / (what_.rate * dc_time);
        double di = dc_i_, dq = dc_q_;
        size_t k = 0;

        for (; k < count && static_cast<double>(dc_seen_) * part < 1; k++, dc_seen_++) {
            const double w = 1 / (static_cast<double>(dc_seen_) + 1);

            di += (i[k] - di) * w;
            dq += (q[k] - dq) * w;
            work_re_[k] = static_cast<float>(i[k] - di);
            work_im_[k] = static_cast<float>(q[k] - dq);
        }
        for (; k < count; k++) {
            di += (i[k] - di) * part;
            dq += (q[k] - dq) * part;
            work_re_[k] = static_cast<float>(i[k] - di);
            work_im_[k] = static_cast<float>(q[k] - dq);
        }
        dc_i_ = di;
        dc_q_ = dq;
    } else {
        for (size_t k = 0; k < count; k++) {
            work_re_[k] = static_cast<float>(i[k]);
            work_im_[k] = static_cast<float>(q[k]);
        }
    }

    if (what_.one) std::fill(work_im_.begin(), work_im_.end(), 0.0f);

    if (what_.iq) {
        /* A signal z that carries a little of its own mirror image, z = x + e conj(x), has
           a mean of z*z of 2e times its power, where a clean one has none. So e is known, and
           x = z - e conj(z).
           The DC offset has such a mean by itself, and so has an AM or CW station the
           receiver is tuned right onto, whose two sides mirror each other. Both would be
           taken for an imbalance. So the measurement is made on the second difference of
           the samples, which holds the same e and next to nothing of what is near the centre */
        double zz_re = 0, zz_im = 0, power = 0;

        for (size_t k = 0; k < count; k++) {
            const double re = i[k] - 2 * last_i_[0] + last_i_[1], im = q[k] - 2 * last_q_[0] + last_q_[1];

            last_i_[1] = last_i_[0];
            last_q_[1] = last_q_[0];
            last_i_[0] = i[k];
            last_q_[0] = q[k];
            /* the first two after a break have nothing to differ from */
            if (seen_ + k < 2) continue;
            zz_re += re * re - im * im;
            zz_im += 2 * re * im;
            power += re * re + im * im;
        }
        const double fade = 1 - std::min(1.0, n / (what_.rate * iq_time));

        zz_re_ = zz_re_ * fade + zz_re;
        zz_im_ = zz_im_ * fade + zz_im;
        power_ = power_ * fade + power;
        if (power_ > 0) {
            double re = zz_re_ / (2 * power_), im = zz_im_ / (2 * power_);
            const double size = std::hypot(re, im);

            /* no tuner is worse than this, an image 20 dB down. More is a signal that looks
               like an imbalance, and correcting for it would make an image */
            if (size > most_imbalance) {
                re *= most_imbalance / size;
                im *= most_imbalance / size;
            }
            fix_re_ = static_cast<float>(re);
            fix_im_ = static_cast<float>(im);
        }
        for (size_t k = 0; k < count; k++) {
            const float re = work_re_[k], im = work_im_[k];

            /* e conj(z) = (er re + ei im) + j (ei re - er im) */
            work_re_[k] = re - (fix_re_ * re + fix_im_ * im);
            work_im_[k] = im - (fix_im_ * re - fix_re_ * im);
        }
    }

    if (what_.shift != 0 && turn_re_.empty()) {
        /* turned on step by step. In double the error of 100 000 steps is far below a
           16 bit sample. Where it starts after a break does not matter */
        const double step_re = std::cos(2 * pi * what_.shift), step_im = std::sin(2 * pi * what_.shift);
        double re = std::cos(2 * pi * turns_), im = std::sin(2 * pi * turns_);

        for (size_t k = 0; k < count; k++) {
            const float a = work_re_[k], b = work_im_[k];
            const double next = re * step_re - im * step_im;

            work_re_[k] = a * static_cast<float>(re) - b * static_cast<float>(im);
            work_im_[k] = a * static_cast<float>(im) + b * static_cast<float>(re);
            im = re * step_im + im * step_re;
            re = next;
        }
        turns_ += what_.shift * n;
        turns_ -= std::floor(turns_);
    }
    if (!turn_re_.empty()) {
        size_t t = static_cast<size_t>(pos % turn_re_.size());

        for (size_t k = 0; k < count; k++) {
            const float re = work_re_[k], im = work_im_[k];

            work_re_[k] = re * turn_re_[t] - im * turn_im_[t];
            work_im_[k] = re * turn_im_[t] + im * turn_re_[t];
            if (++t == turn_re_.size()) t = 0;
        }
    }

    if (taps_.empty()) {
        for (size_t k = 0; k < count; k++) {
            out_i[k] = rounded(gain * work_re_[k]);
            out_q[k] = rounded(gain * work_im_[k]);
        }
        seen_ += count;
        return count;
    }

    const size_t length = taps_.size();
    size_t out = 0;

    for (size_t k = 0; k < count; k++) {
        line_re_[at_] = line_re_[at_ + length] = work_re_[k];
        line_im_[at_] = line_im_[at_ + length] = work_im_[k];
        if (++at_ == length) at_ = 0;
        seen_++;
        /* not while samples from before a break, which are not there, would count */
        if (seen_ < length || (pos + k - origin_) % what_.decimate) continue;
        if (!out) *first = pos + k;
        out_i[out] = rounded(gain * dot(&line_re_[at_], taps_.data(), length));
        out_q[out] = rounded(gain * dot(&line_im_[at_], taps_.data(), length));
        out++;
    }
    return out;
}

} // namespace simplersp

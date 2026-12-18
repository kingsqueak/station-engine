/* SPDX-License-Identifier: GPL-2.0-or-later */

#include "agc.h"

#include <algorithm>
#include <cmath>
#include <cstdlib>

#include "sdrplay_api.h"

namespace simplersp {

namespace {

/* After a change, what the tuner takes to settle and a little more */
constexpr double settle_s = 0.002;
/* A slower decay than this would hunt on a steady signal whose level wavers: 7.5 asks for no
   more than one change a second */
constexpr double least_decay_gap_s = 1;
/* What one change of a clipping signal takes off at least, dB. Its level is not known */
constexpr int clip_step_db = 10;
/* Within a second of a step up, only a level this far over the band is a new signal and not
   what the step did: anything less waits, so that the step is not taken back at once */
constexpr double rise_db = 6;
/* What a step tells about the slope only when it is this big, and the slope it may give */
constexpr int least_learning_step = 3;
constexpr double least_slope = 0.8, most_slope = 1.6;
/* A short window's level this far past the band's edge is a rise, and is met at once. Less
   may be one peak of a signal that wanders, and waits for the long mean (T20) */
constexpr double sure_db = 3;

} // namespace

void Level::add(const short *i, const short *q, size_t n)
{
    double sum = 0, si = 0, sq = 0;

    for (size_t k = 0; k < n; k++) {
        sum += static_cast<double>(i[k]) * i[k] + static_cast<double>(q[k]) * q[k];
        si += i[k];
        sq += q[k];
    }
    power += sum;
    sum_i += si;
    sum_q += sq;
    count += n;
}

double Level::signal_power() const
{
    if (!count) return 0;
    return std::max(power - (sum_i * sum_i + sum_q * sum_q) / static_cast<double>(count), 0.0);
}

void Level::take(const Level &other)
{
    power += other.power;
    sum_i += other.sum_i;
    sum_q += other.sum_q;
    count += other.count;
    clipped = clipped || other.clipped;
}

/* ------------------------------------------------------------------ */

/* Time passes: what is older than the slices together is forgotten */
void ClipWatch::go_on(double seconds)
{
    into_ += seconds;
    for (size_t k = 0; k < slices && into_ >= slice_s; k++, into_ -= slice_s) {
        at_ = (at_ + 1) % slices;
        clips_ -= slice_[at_];
        clipped_slices_ -= slice_[at_] > 0;
        slice_[at_] = 0;
    }
    if (into_ >= slice_s) into_ = 0; /* all forgotten, and no need to count further */
    quiet_ = over() ? 0 : quiet_ + seconds;
}

void ClipWatch::pass(double seconds)
{
    follows_ = false;
    go_on(seconds);
}

bool ClipWatch::feed(const short *i, const short *q, size_t count, double rate)
{
    bool any = false;

    for (size_t k = 0; k < count;) {
        const size_t to = std::min(count, k + static_cast<size_t>(std::max(1.0, std::ceil((slice_s - into_) * rate))));
        const double t = static_cast<double>(to - k) / rate;
        size_t found = 0;

        if (!follows_) {
            last_i_ = i[k];
            last_q_ = q[k];
            follows_ = true;
        }

        /* Every sample comes through here, before the program gets it: no members in the loop, as
           each access costs much under the thread sanitizer */
        int last_i = last_i_, last_q = last_q_;

        for (; k < to; k++) {
            const int a = i[k], b = q[k], da = a - last_i, db = b - last_q;

            if (a >= clip || a <= -clip || b >= clip || b <= -clip || da >= jump || da <= -jump || db >= jump || db <= -jump)
                found++;
            last_i = a;
            last_q = b;
        }
        last_i_ = last_i;
        last_q_ = last_q;
        if (found) {
            any = true;
            clipped_slices_ += !slice_[at_];
            slice_[at_] += found;
            clips_ += found;
        }
        if (over()) {
            clipping_ = true;
            heard_ = 0;
        }
        go_on(t);
        heard_ += t;
        if (clipping_ && quiet_ >= quiet_s && heard_ >= least_heard_s) clipping_ = false;
    }
    return any;
}

/* ------------------------------------------------------------------ */

void Overload::reset()
{
    clipping_ = false;
    told_ = corrected;
    waiting_ = false;
}

int Overload::now(bool clipping)
{
    clipping_ = clipping;
    return due();
}

int Overload::acknowledged()
{
    waiting_ = false;
    return due();
}

int Overload::due()
{
    const int now = clipping_ ? detected : corrected;

    if (waiting_ || now == told_) return none;
    told_ = now;
    waiting_ = true;
    return now;
}

/* ------------------------------------------------------------------ */

double Agc::dbfs(double power, size_t count)
{
    const double full = 32768.0 * 32768.0;

    return count ? 10 * std::log10(std::max(power / static_cast<double>(count) / full, 1e-12)) : -120;
}

/* The fixed modes by their names, the loop's bandwidth: a window of about one period. CTRL_EN
   takes its own times, and a 0 there means the 50 Hz mode's */
double Agc::attack_s() const
{
    switch (setting_.mode) {
    case sdrplay_api_AGC_100HZ: return 0.01;
    case sdrplay_api_AGC_5HZ:   return 0.2;
    case sdrplay_api_AGC_CTRL_EN:
        if (setting_.attack_ms) return std::max(setting_.attack_ms, 1) / 1000.0;
        return 0.02;
    default:                    return 0.02;
    }
}

double Agc::decay_s() const
{
    if (setting_.mode == sdrplay_api_AGC_CTRL_EN && setting_.decay_ms) return setting_.decay_ms / 1000.0;
    return std::max(5 * attack_s(), 0.1);
}

double Agc::decay_delay_s() const
{
    if (setting_.mode == sdrplay_api_AGC_CTRL_EN && setting_.decay_delay_ms) return setting_.decay_delay_ms / 1000.0;
    return 0.5;
}

void Agc::set(const Setting &setting)
{
    if (setting == setting_) return;
    setting_ = setting;
    restart();
}

void Agc::restart()
{
    settle_ = settle_s;
    window_ = Level();
    slow_ = Level();
}

int Agc::feed(const Level &level, int gr)
{
    if (!on() || !level.count) return -1;

    const double t = seconds(level.count);

    since_change_ += t;
    if (floor_gr_ && (floor_left_ -= t) <= 0) floor_gr_ = 0;
    if (settle_ > 0) {
        settle_ -= t;
        return -1;
    }
    window_.take(level);
    slow_.take(level);

    const double set_point = setting_.set_point_dbfs;
    const double below = std::max(band_db, static_cast<double>(setting_.decay_threshold_db));
    const double measured = seconds(window_.count);
    const double db = dbfs(window_.signal_power(), window_.count);
    /* a step down after a step up is the step up taken back: hunting, unless the signal rose */
    const double over = stepped_ < 0 && since_change_ < least_decay_gap_s ? band_db + rise_db : band_db;
    /* the rest of a fall the last step down did not finish: no hunting in that */
    const bool going_down = stepped_ > 0 && since_change_ < least_decay_gap_s;
    /* gRdB that moves the level from there to aim */
    const auto to = [this](double from, double aim) { return static_cast<int>(std::lround((from - aim) / slope_)); };
    int step = 0;
    bool clipped = false;
    double before = db;
    /* Only a step up tells the slope: it comes from a long mean of a steady level. A step down
       follows a rise, and its window may hold some of the level from before the rise */
    bool learn = false;

    if (learning_ && !window_.clipped && measured >= attack_s()) {
        const double moved = (before_db_ - db) / stepped_;

        if (moved >= least_slope && moved <= most_slope) slope_ = (slope_ + moved) / 2;
        learning_ = false;
    }
    /* Clipping, or much too loud: at once, after a short look for a clip and a full window for
       a level. To the set point */
    if (window_.clipped && measured >= 0.001) {
        step = std::max(clip_step_db, to(db, set_point));
        clipped = true;
    } else if (measured >= attack_s() && db > set_point + over + (going_down ? 0 : sure_db)) {
        step = to(db, set_point);
    } else if (measured >= attack_s()) {
        window_ = Level();
    }

    /* A little too loud, or too quiet: by the mean over the whole delay, so a level that
       wavers across the band's edges, as a fading or wandering signal does, still counts, and
       its peaks and dips do not */
    const double held = seconds(slow_.count);

    if (!step && held >= std::max(decay_s(), decay_delay_s())) {
        const double mean = dbfs(slow_.signal_power(), slow_.count);

        /* up to half the band under the set point, so that a step a little too big still
           lands in the band */
        if (mean < set_point - below && since_change_ >= least_decay_gap_s) {
            step = to(mean, set_point - band_db / 2);
            before = mean;
            learn = true;
        } else if (mean > set_point + band_db && since_change_ >= least_decay_gap_s) {
            step = to(mean, set_point);
        }
        slow_ = Level();
    }
    if (!step) return -1;
    window_ = Level();

    int next = std::clamp(gr + step, setting_.least_gr, setting_.most_gr);

    /* The gain that ends a clip is the most it takes for a while. Staying under the set point
       is better than clipping again and again */
    if (clipped) {
        floor_gr_ = std::max(floor_gr_, next);
        floor_left_ = clip_memory_s;
    } else if (step < 0) {
        next = std::max(next, floor_gr_);
    }
    if (next == gr) return -1;
    since_change_ = 0;
    learning_ = learn && std::abs(next - gr) >= least_learning_step;
    before_db_ = before;
    stepped_ = next - gr;
    restart();
    return next;
}

} // namespace simplersp

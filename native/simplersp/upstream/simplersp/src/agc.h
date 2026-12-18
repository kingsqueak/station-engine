/*
 * Overload events and the AGC (sections 7.5 and 7.6). They only decide: they are fed samples or
 * their level, and say what to tell the program or which gRdB to take.
 *
 * SPDX-License-Identifier: GPL-2.0-or-later
 */

#ifndef SIMPLERSP_AGC_H
#define SIMPLERSP_AGC_H

#include <array>
#include <cstddef>

namespace simplersp {

/* What a run of samples looks like to the AGC */
struct Level {
    double power = 0; /* the sum of i² + q², in steps of the 16 bit samples */
    double sum_i = 0, sum_q = 0;
    size_t count = 0;
    bool clipped = false; /* the converters clipped in the raw samples it came from */

    /* The power without the DC offset, which the program never sees: the set point is of the
       signal [7.5] */
    double signal_power() const;
    void take(const Level &other);

    void add(const short *i, const short *q, size_t count);
};

/* 7.6. Whether the converters are overloaded, from their own samples: before any correction, as
   that is where a level means clipping. Only samples of a settled tuner may be fed; the time in
   between passes. Nothing starts afresh with a retune, so a scanner's short stays add up */
class ClipWatch {
public:
    /* At or beyond this a sample counts as clipped. Every format libmirisdr delivers reaches it
       at full scale: 8 bits shifted up give 32512 */
    static constexpr int clip = 32000;
    /* A converter that wraps instead of clipping jumps from one end to the other, and may never
       give a sample near either. No signal the filters pass moves this far in one sample unless
       it is near full scale anyway */
    static constexpr int jump = 49152;

    /* An overload: in the last 50 ms, so many clipped samples, in so many different
       milliseconds. An impulse may ring through the filters for many samples, but not for long */
    static constexpr unsigned int enough = 10, spread = 3;
    static constexpr double slice_s = 0.001;
    static constexpr size_t slices = 50;
    /* It is over when that has not been so for this long, with this much of it heard */
    static constexpr double quiet_s = 0.1, least_heard_s = 0.01;

    /* The next samples. Returns whether any of them clipped */
    bool feed(const short *i, const short *q, size_t count, double rate);
    /* Time without samples that count */
    void pass(double seconds);
    bool clipping() const { return clipping_; }

private:
    void go_on(double seconds);
    bool over() const { return clips_ >= enough && clipped_slices_ >= spread; }

    std::array<size_t, slices> slice_{}; /* clipped samples in each, a ring */
    size_t at_ = 0;                      /* the slice now */
    double into_ = 0;                    /* s of it that are gone */
    size_t clips_ = 0, clipped_slices_ = 0;
    bool clipping_ = false;
    double quiet_ = 0, heard_ = 0; /* s */
    bool follows_ = false;         /* the next sample follows last_ */
    int last_i_ = 0, last_q_ = 0;
};

/* 7.6. One event at a time: after one, the next waits for the program's acknowledgement */
class Overload {
public:
    enum { none = -1, detected = 0, corrected = 1 };

    /* Both return the event to send now, or none */
    int now(bool clipping);
    int acknowledged();
    void reset();

private:
    int due();

    bool clipping_ = false;
    int told_ = corrected;
    bool waiting_ = false;
};

/* 7.5 */
class Agc {
public:
    struct Setting {
        int mode = 0; /* sdrplay_api_AgcControlT, 0 off */
        int set_point_dbfs = -60;
        int attack_ms = 0, decay_ms = 0, decay_delay_ms = 0, decay_threshold_db = 0;
        int least_gr = 20, most_gr = 59;
        double rate = 2e6;

        bool operator==(const Setting &o) const
        {
            return mode == o.mode && set_point_dbfs == o.set_point_dbfs && attack_ms == o.attack_ms
                   && decay_ms == o.decay_ms && decay_delay_ms == o.decay_delay_ms
                   && decay_threshold_db == o.decay_threshold_db && least_gr == o.least_gr && most_gr == o.most_gr
                   && rate == o.rate;
        }
    };

    /* Keeps what it has measured when nothing changes */
    void set(const Setting &setting);
    bool on() const { return setting_.mode != 0; }
    /* The samples from here on are of a gain just put in force, or follow a break */
    void restart();
    /* Returns the gRdB to take, or -1 to keep gr */
    int feed(const Level &level, int gr);
    /* The program changed what the receiver does: a gain that clipped may not clip now */
    void forget_clip() { floor_gr_ = 0; }

    /* How long a gain that clipped is not tried again, s (T19) */
    static constexpr double clip_memory_s = 30;

    /* Half the band the level may move in without a change, dB */
    static constexpr double band_db = 3;
    /* The level of a full scale signal is 0 dBfs */
    static double dbfs(double power, size_t count);

private:
    double seconds(size_t count) const { return static_cast<double>(count) / setting_.rate; }
    double attack_s() const;
    double decay_s() const;
    double decay_delay_s() const;

    Setting setting_;
    double settle_ = 0;          /* s still to leave out */
    Level window_;               /* the attack's */
    Level slow_;                 /* the decay's, over its delay */
    double since_change_ = 1e9;  /* s */
    /* dB the level moves for a dB of gRdB, as the last steps showed. Near the top of its range
       the receiver's gain moves more than gRdB says (T17) */
    double slope_ = 1;
    bool learning_ = false;      /* the first window after a step tells how far it went */
    double before_db_ = 0;
    int stepped_ = 0;            /* the last step, gRdB: less than 0 was up */
    /* No step up below this gRdB: less clipped, from a signal the program may not even get,
       outside its band. 0 for none */
    int floor_gr_ = 0;
    double floor_left_ = 0;      /* s */
};

} // namespace simplersp

#endif

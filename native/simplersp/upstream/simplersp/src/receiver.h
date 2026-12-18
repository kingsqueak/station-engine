/*
 * One selected receiver.
 *
 * SPDX-License-Identifier: GPL-2.0-or-later
 */

#ifndef SIMPLERSP_RECEIVER_H
#define SIMPLERSP_RECEIVER_H

#include <array>
#include <atomic>
#include <chrono>
#include <condition_variable>
#include <functional>
#include <memory>
#include <mutex>
#include <optional>
#include <string>
#include <thread>

#include "agc.h"
#include "errors.h"
#include "locks.h"
#include "parameters.h"
#include "refused.h"
#include "settings.h"
#include "stream.h"
#include "usb.h"

namespace simplersp {

/* Its control thread makes every call to the radio, from opening to closing. A radio that
   does not answer can hold that thread for seconds, and nobody else has to wait for it. The
   thread shares ownership of the receiver, so whoever gives up waiting leaves nothing
   dangling.

   Init and Update only say what the receiver is to be brought to, the target. The control
   thread brings it there, one change at a time: the next goes out when the last one has shown
   in the stream. What was asked for meanwhile goes out together */
class Receiver : public std::enable_shared_from_this<Receiver> {
public:
    /* Starts the control thread, which opens the radio. port_lock may be null. tuner is 0, or
       1 for the RSPduo's second */
    static std::shared_ptr<Receiver> start(Usb &usb, const Log &log, const Found &found, int tuner,
                                           std::unique_ptr<ProcessLock> port_lock);

    /* Until the radio is open. Throws Refused when it does not open or takes too long */
    void wait_open(Clock::time_point until);

    /* These throw Refused */
    void init(const sdrplay_api_CallbackFnsT &functions, void *context);
    void uninit();
    void update(int tuner, uint32_t reasons, uint32_t reasons_ext1);
    /* P 3.18, 3.20: while running, the stream stops, the parameters are changed, the tuner
       becomes this one, and it starts again. On a failure it goes back as it was */
    void swap(int tuner, const std::function<void(sdrplay_api_DeviceParamsT &)> &change);
    int tuner() const { return tuner_; }

    /* For good: ends the calls to the program and has the stream ended. Waits for a callback
       that is running. With a limit it gives up then, for a program that is ending anyway */
    void quiet(std::optional<Clock::time_point> limit = std::nullopt);

    /* Has the radio closed, after quiet(). Does not wait */
    void ask_close();

    /* Whether the control thread is through with the radio, waiting for it at most this long */
    bool wait_closed(Clock::time_point until);

    /* After wait_closed() has given true, and before the last owner lets go */
    void join() { thread_.join(); }

    const Found &found() const { return found_; }
    Parameters &parameters() { return parameters_; }
    ErrorRecord &error() { return error_; }

private:
    Receiver(const Log &log, const Found &found, int tuner, std::unique_ptr<ProcessLock> port_lock);

    enum class Phase { opening, open, closed };
    enum class Stream {
        off,
        starting, /* Init waits for it */
        running,
        failed /* for good, until Uninit */
    };
    /* Why a run of the stream ended */
    enum class End { asked, restart, broken };

    /* The control thread's */
    void control(Usb &usb);
    void stream(Usb &usb, std::unique_ptr<Radio> &radio);
    bool plugged_in(Usb &usb);
    void lost(sdrplay_api_EventT event);
    End run(Radio &radio);
    End follow(Radio &radio, std::unique_lock<std::mutex> &lock, Target &sent);
    int tune(Radio &radio, const mirisdr_tune_config_t &tune);
    void bias_off(Radio &radio, const char *when);
    End broken(const char *why);
    Change change_to(const Target &next);
    void tell_overload(int kind);
    void steer(const Level &level, uint64_t target);
    void heard(const short *i, const short *q, size_t count, uint64_t target, bool clipped);

    /* libmirisdr's callbacks */
    static void samples(unsigned char *buf, uint32_t len, void *receiver);
    static void changed(const mirisdr_change_t *change, void *receiver);

    bool stopping() const { return stop_ || close_; }
    void start_stream(const sdrplay_api_CallbackFnsT &functions, void *context);
    bool end_calls(std::optional<Clock::time_point> limit);
    void note(sdrplay_api_DbgLvl_t level, const char *function, const std::string &message) const;

    const Log &log_;
    const Found found_;
    std::atomic<int> tuner_; /* changed only while no stream runs */
    int flavour_ = 0;
    const bool gap_for_gain_;
    Parameters parameters_;
    ErrorRecord error_;

    /* Held over Init and Uninit, which may take seconds. Taken before mutex_. delivery_ changes
       under both */
    std::timed_mutex calls_;
    bool quiet_ = false; /* no Init any more */
    sdrplay_api_CallbackFnsT functions_{}; /* the last Init's */
    void *context_ = nullptr;

    std::mutex mutex_; /* for what follows. Never held over a call to the radio or the program */
    std::condition_variable changed_;
    Phase phase_ = Phase::opening;
    bool close_ = false;
    std::optional<Refused> refused_;
    std::unique_ptr<Planner> planner_;

    Stream stream_ = Stream::off;
    bool stop_ = false;
    std::shared_ptr<Delivery> delivery_;
    Target target_;
    std::string why_; /* the last run broke */

    /* The run's */
    std::array<uint64_t, kinds> shown_{}; /* the last request of each kind the stream has, or had, in force */
    bool first_run_ = false;
    Gain told_;                           /* the gain of the last event sent on its way */
    bool has_samples_ = false;
    bool over_ = false;
    bool flying_ = false; /* a tune has not shown in the stream yet */
    uint32_t tag_ = 0;    /* its */
    Change flying_change_;

    /* 7.5, 7.6. The USB thread's and update()'s, under mutex_ */
    Overload overload_;
    Agc agc_;
    bool agc_measuring_ = false;
    std::array<uint64_t, kinds> flying_asked_{};

    std::atomic<bool> cancel_{false};
    std::atomic<Clock::duration::rep> samples_at_{0}; /* the last ones' time */
    Radio *radio_ = nullptr;                          /* for the callbacks. Set while no run is on */

    std::unique_ptr<ProcessLock> port_lock_; /* the control thread's */
    bool bias_sent_ = false;                 /* and this: the bias-T may be on */
    bool removed_ = false;                   /* 10.1 */
    std::thread thread_;
};

} // namespace simplersp

#endif

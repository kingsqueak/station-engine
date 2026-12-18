/*
 * The way of the samples from the USB to the program.
 *
 * Everything here counts raw samples: those the converters made since the run began, lost
 * ones included. A setting holds from one of them on, a loss is a stretch of them, and the
 * numbers the program sees are worked out from them.
 *
 * SPDX-License-Identifier: GPL-2.0-or-later
 */

#ifndef SIMPLERSP_STREAM_H
#define SIMPLERSP_STREAM_H

#include <array>
#include <atomic>
#include <chrono>
#include <condition_variable>
#include <cstdint>
#include <deque>
#include <functional>
#include <memory>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

#include "agc.h"
#include "sdrplay_api.h"
#include "settings.h"

namespace simplersp {

using Clock = std::chrono::steady_clock;

/* Asks the system to run this thread ahead of ordinary work, where it lets a user's program
   do that. For the threads that move samples: a block late is a block lost to the program
   (5.4, test report 3, T13) */
void hurry_this_thread();

/* A change of settings, as the program gets to see it */
struct Change {
    std::array<bool, kinds> flags{};
    bool gap = false;      /* the samples while the tuner settles are left out */
    bool tell_gain = false; /* a GainChange event goes with it */
    Gain gain;
    Processing process;     /* what is done to the samples from then on */
    uint64_t target = 0;    /* the number of the receiver's target they come with */
};

/* One step of the story the delivery is told, in order */
struct Item {
    enum class What {
        run,   /* a new run of the stream, with all settings of change in force */
        data,  /* count samples from pos on */
        dirty, /* a change shows from pos on at the earliest */
        clean, /* ... and is complete from pos on */
        now,   /* change is in force already */
        event
    };

    explicit Item(What w) : what(w) {}

    What what;
    uint64_t pos = 0;
    size_t count = 0;
    Clock::time_point at{}; /* data: when they arrived */
    Change change;
    double rate = 0;         /* run: samples a second */
    unsigned int packet = 0; /* run: samples in a USB packet */
    unsigned int skip = 0;   /* run: samples at its start that are of no use */
    sdrplay_api_EventT event = sdrplay_api_DeviceFailure;
    int overload = 0; /* event: PowerOverloadChange's kind */
};

/* Between the USB and the delivery. The samples are in a ring. When a program is too slow and
   it is full, samples are dropped, and nothing else ever is */
class Pipe {
public:
    explicit Pipe(size_t samples);

    /* Pairs of I and Q. One thread at a time */
    void write(uint64_t pos, const int16_t *pairs, size_t count, Clock::time_point at);
    void tell(const Item &item);

    /* For the delivery. take() waits for items, and is false after stop() */
    bool take(std::deque<Item> &items);
    void stop();
    void read(size_t offset, size_t count, short *i, short *q) const; /* of the oldest samples */
    void release(size_t count);                                       /* the oldest samples */

    uint64_t dropped() const { return dropped_; }

private:
    const size_t size_;
    std::vector<int16_t> ring_;
    size_t head_ = 0; /* the writer's */
    size_t tail_ = 0; /* the delivery's */

    std::mutex mutex_; /* for what follows */
    std::condition_variable news_;
    std::deque<Item> items_;
    size_t free_;
    bool full_ = false;
    bool stop_ = false;
    std::atomic<uint64_t> dropped_{0};
};

/* Makes every call to the program, samples and events, from one thread */
class Delivery : public std::enable_shared_from_this<Delivery> {
public:
    /* Samples in a block at most: whole USB packets of most formats, and 1 ms at 2 MS/s */
    static constexpr unsigned int block = 2016;

    struct Program {
        sdrplay_api_CallbackFnsT functions;
        void *context;
        sdrplay_api_TunerSelectT tuner;
        sdrplay_api_GainValuesT *gain_values; /* in its parameters */
        /* 7.5: each block as the program gets it, the target it comes with, and whether the
           converters clipped in the samples it was made of. May be empty */
        std::function<void(const short *, const short *, size_t, uint64_t, bool)> heard;
        /* 7.6: the converters are overloaded, or no longer. May be empty */
        std::function<void(bool)> clipping;
    };

    /* owner only says whose callbacks these are. failed is called from the thread when it
       cannot go on */
    Delivery(const void *owner, Program program, size_t ring, std::function<void(const std::string &)> failed);

    /* The thread shares ownership of this, and of keep */
    void start(std::shared_ptr<void> keep);

    /* Asks it to make no more calls */
    void stop();
    /* Once this gives true the program is not being called, and will not be */
    bool wait_stopped(Clock::time_point until);
    /* After wait_stopped() gave true, or to leave the thread to itself */
    void join() { thread_.join(); }
    void detach() { thread_.detach(); }

    /* Whether this thread is in a callback of this owner, or of any */
    static bool inside(const void *owner);
    static bool inside();

    Pipe pipe;

private:
    /* Samples in the ring that follow each other in time */
    struct Piece {
        uint64_t pos;
        size_t count;
    };
    /* Samples to leave out. They may not have arrived yet */
    struct Hole {
        uint64_t from, to;
    };
    /* A setting that holds from a sample on, and has not been shown to the program */
    struct Due {
        uint64_t pos;
        Change change;
    };

    void work();
    void absorb(const Item &item);
    void begin_run(const Item &item);
    void add(const Item &item);
    void clean(uint64_t pos, const Change &change);
    void drop_before(uint64_t pos);
    void deliver();
    unsigned int call(uint64_t pos, unsigned int count);
    void watch(uint64_t pos, size_t count);
    void send(sdrplay_api_EventT event, sdrplay_api_EventParamsT &params);
    uint64_t number(uint64_t pos) const;
    uint64_t out_number(uint64_t pos) const;

    const void *const owner_;
    const Program program_;
    const std::function<void(const std::string &)> failed_;

    std::atomic<bool> stop_{false};
    std::mutex mutex_;
    std::condition_variable ended_;
    bool is_ended_ = false;
    std::thread thread_;

    /* The rest is the thread's alone */
    std::vector<short> i_, q_, raw_i_, raw_q_;
    uint64_t target_ = 0; /* of the samples now */
    Processor processor_;
    std::deque<Piece> pieces_;
    std::vector<Due> due_;

    double rate_ = 0;
    unsigned int packet_ = 0, skip_ = 0;
    bool run_begins_ = false; /* none of its samples is here yet */
    bool reset_ = false;      /* for the next block */
    uint64_t end_ = 0;        /* after the newest sample */
    Clock::time_point end_at_{};
    std::vector<Hole> holes_;

    bool held_ = false; /* a change is on its way, and nothing from held_from_ on goes out */
    bool held_gap_ = false;
    uint64_t held_from_ = 0;

    /* 7.6: raw samples that say nothing about an overload, as the tuner settled then. Not the
       same as the holes, as after a change of gain the program does get them */
    std::vector<Hole> unsettled_;
    bool dirty_ = false; /* a change shows from dirty_from_ on, and has not settled */
    uint64_t dirty_from_ = 0;
    ClipWatch clips_;
    uint64_t watched_ = 0;  /* up to here */
    bool clipped_ = false;  /* since the last block */

    /* The sample number the program sees: first_number_ at first_pos_ */
    bool numbered_ = false;
    uint64_t first_number_ = 0, first_pos_ = 0;

    /* The same in samples as they are delivered: out_base_ at the number raw_base_ above, and
       one for every decimate_ from there */
    bool out_numbered_ = false;
    uint64_t out_base_ = 0, raw_base_ = 0;
    /* a run has begun: the numbers go on from resume_out_, later by resume_gap_ seconds */
    bool resume_ = false;
    uint64_t resume_out_ = 0;
    double resume_gap_ = 0;
};

} // namespace simplersp

#endif

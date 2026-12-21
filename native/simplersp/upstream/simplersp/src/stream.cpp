/* SPDX-License-Identifier: GPL-2.0-or-later */

#if defined(__APPLE__)
#include <pthread.h>
#include <sys/qos.h>
#elif defined(_WIN32)
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>
#endif

#include "stream.h"

#include <algorithm>
#include <cmath>
#include <cstring>
#include <exception>

namespace simplersp {

namespace {

/* A gain change that takes longer than this to be confirmed holds nothing up any more. The
   program could hear the pause, and some samples of the new gain before the flag do no harm */
constexpr double gain_patience = 0.010; /* s */

/* While a change is not confirmed, samples wait in the ring: the confirmation may say that
   some of them are good. It never comes this late in a stream that works */
constexpr double longest_settling = 0.050; /* s */

/* 7.6: for an overload the tuner settles this much longer than for the program. libmirisdr says
   when the synthesizer has; a strong signal can keep the converters at their end for longer
   (test report 12). As much as is left out at the start of a run, and by the AGC */
constexpr double clip_settling = 0.002; /* s */

thread_local const void *calling_for = nullptr;

} // namespace

Pipe::Pipe(size_t samples) : size_(samples), ring_(2 * samples), free_(samples) {}

void Pipe::write(uint64_t pos, const int16_t *pairs, size_t count, Clock::time_point at)
{
    {
        std::lock_guard<std::mutex> lock(mutex_);

        /* once full, until half is free: one long hole is better than many small ones */
        if (count > free_) full_ = true;
        if (full_ && (free_ < size_ / 2 || count > free_)) {
            dropped_ += count;
            return;
        }
        full_ = false;
    }

    /* these samples of the ring are nobody else's until the item is in the list */
    const size_t first = std::min(count, size_ - head_);

    std::memcpy(&ring_[2 * head_], pairs, first * 2 * sizeof *pairs);
    std::memcpy(ring_.data(), pairs + 2 * first, (count - first) * 2 * sizeof *pairs);

    Item item(Item::What::data);

    item.pos = pos;
    item.count = count;
    item.at = at;
    {
        std::lock_guard<std::mutex> lock(mutex_);

        items_.push_back(item);
        free_ -= count;
    }
    head_ = (head_ + count) % size_;
    news_.notify_one();
}

void Pipe::tell(const Item &item)
{
    {
        std::lock_guard<std::mutex> lock(mutex_);

        items_.push_back(item);
    }
    news_.notify_one();
}

bool Pipe::take(std::deque<Item> &items)
{
    std::unique_lock<std::mutex> lock(mutex_);

    news_.wait(lock, [this] { return stop_ || !items_.empty(); });
    if (stop_) return false;
    items.swap(items_);
    return true;
}

void Pipe::stop()
{
    {
        std::lock_guard<std::mutex> lock(mutex_);

        stop_ = true;
    }
    news_.notify_one();
}

void Pipe::read(size_t offset, size_t count, short *i, short *q) const
{
    size_t from = 2 * ((tail_ + offset) % size_);

    for (size_t k = 0; k < count; k++) {
        i[k] = ring_[from];
        q[k] = ring_[from + 1];
        if ((from += 2) == ring_.size()) from = 0;
    }
}

void Pipe::release(size_t count)
{
    tail_ = (tail_ + count) % size_;

    std::lock_guard<std::mutex> lock(mutex_);

    free_ += count;
}

Delivery::Delivery(const void *owner, Program program, size_t ring, std::function<void(const std::string &)> failed)
    : pipe(ring), owner_(owner), program_(program), failed_(std::move(failed)), i_(block), q_(block)
{
}

void hurry_this_thread()
{
#if defined(__APPLE__)
    /* the class of the threads that draw what a user is looking at: no privilege needed */
    (void) pthread_set_qos_class_self_np(QOS_CLASS_USER_INTERACTIVE, 0);
#elif defined(_WIN32)
    (void) SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_ABOVE_NORMAL);
#endif
    /* Linux gives more only to a user allowed real time, and that is the program's call */
}

void Delivery::start(std::shared_ptr<void> keep)
{
    thread_ = std::thread([this, keep, me = shared_from_this()] {
        hurry_this_thread();
        calling_for = owner_;
        try {
            work();
        } catch (const std::exception &e) {
            failed_(e.what());
        }

        std::lock_guard<std::mutex> lock(mutex_);

        is_ended_ = true;
        ended_.notify_all();
    });
}

void Delivery::stop()
{
    stop_ = true;
    pipe.stop();
}

bool Delivery::wait_stopped(Clock::time_point until)
{
    std::unique_lock<std::mutex> lock(mutex_);

    return ended_.wait_until(lock, until, [this] { return is_ended_; });
}

bool Delivery::inside(const void *owner)
{
    return calling_for == owner;
}

bool Delivery::inside()
{
    return calling_for != nullptr;
}

void Delivery::work()
{
    std::deque<Item> items;

    while (pipe.take(items)) {
        for (; !items.empty() && !stop_; items.pop_front()) absorb(items.front());
        items.clear();
    }
}

void Delivery::absorb(const Item &item)
{
    sdrplay_api_EventParamsT params;

    switch (item.what) {
    case Item::What::run:
        begin_run(item);
        return;
    case Item::What::data:
        add(item);
        break;
    case Item::What::dirty:
        held_from_ = held_ ? std::min(held_from_, item.pos) : item.pos;
        held_gap_ = item.change.gap;
        held_ = true;
        dirty_from_ = dirty_ ? std::min(dirty_from_, item.pos) : item.pos;
        dirty_ = true;
        return;
    case Item::What::clean:
        clean(item.pos, item.change);
        break;
    case Item::What::now: {
        /* at once, but after every change before it: one still ahead of the samples here is
           older, and must not undo this one when its place comes (T18) */
        uint64_t at = 0;

        for (const Due &d : due_) at = std::max(at, d.pos);
        due_.push_back({at, item.change});
        return;
    }
    case Item::What::event:
        std::memset(&params, 0, sizeof params);
        if (item.event == sdrplay_api_PowerOverloadChange)
            params.powerOverloadParams.powerOverloadChangeType = static_cast<sdrplay_api_PowerOverloadCbEventIdT>(item.overload);
        send(item.event, params);
        return;
    }
    deliver();
}

/* The end of the run before was held back, or belongs to a change that was never confirmed */
void Delivery::begin_run(const Item &item)
{
    drop_before(UINT64_MAX);
    holes_.clear();
    unsettled_.clear();
    dirty_ = false;
    watched_ = 0;
    for (Due &d : due_) d.pos = 0;
    due_.push_back({0, item.change});
    held_ = false;
    rate_ = item.rate;
    packet_ = item.packet;
    skip_ = item.skip;
    run_begins_ = true;
    reset_ = true;
}

void Delivery::add(const Item &item)
{
    if (run_begins_) {
        const uint64_t from = item.pos + skip_;

        if (numbered_) {
            /* how long the program got nothing, by the computer's clock */
            const double began = static_cast<double>(item.count) / rate_ - skip_ / rate_;
            const double gap = std::chrono::duration<double>(item.at - end_at_).count() - began;

            /* in delivered samples, while the old decimation still holds */
            resume_out_ = out_number(end_);
            resume_gap_ = std::max(0.0, gap);
            resume_ = out_numbered_;
            first_number_ = number(end_) + static_cast<uint64_t>(std::llround(std::max(0.0, gap * rate_)));
        }
        first_pos_ = from;
        holes_.push_back({0, from});
        numbered_ = true;
        run_begins_ = false;
    }
    if (!pieces_.empty() && pieces_.back().pos + pieces_.back().count == item.pos)
        pieces_.back().count += item.count;
    else
        pieces_.push_back({item.pos, item.count});
    end_ = item.pos + item.count;
    end_at_ = item.at;
}

uint64_t Delivery::number(uint64_t pos) const
{
    return pos > first_pos_ ? first_number_ + (pos - first_pos_) : first_number_;
}

/* The number of the first delivered sample at pos or after it */
uint64_t Delivery::out_number(uint64_t pos) const
{
    const uint64_t raw = number(pos), d = processor_.what().decimate;

    return raw > raw_base_ ? out_base_ + (raw - raw_base_ + d - 1) / d : out_base_;
}

void Delivery::clean(uint64_t pos, const Change &change)
{
    if (change.gap) holes_.push_back({held_ ? held_from_ : pos, pos});
    held_ = false;
    unsettled_.push_back({dirty_ ? dirty_from_ : pos, pos + static_cast<uint64_t>(clip_settling * rate_)});
    dirty_ = false;
    due_.push_back({pos, change});
}

void Delivery::drop_before(uint64_t pos)
{
    while (!pieces_.empty() && pieces_.front().pos < pos) {
        Piece &p = pieces_.front();
        const size_t n = static_cast<size_t>(std::min<uint64_t>(p.count, pos - p.pos));

        pipe.release(n);
        p.pos += n;
        p.count -= n;
        if (!p.count) pieces_.pop_front();
    }
}

/* Everything that can go out now */
void Delivery::deliver()
{
    /* A change can still be reported for the newest packet */
    const uint64_t known = end_ > packet_ ? end_ - packet_ : 0;

    if (held_ && !held_gap_ && static_cast<double>(end_) - static_cast<double>(held_from_) > gain_patience * rate_)
        held_ = false;
    if (held_ && static_cast<double>(end_) - static_cast<double>(held_from_) > longest_settling * rate_)
        holes_.push_back({held_from_, end_ - static_cast<uint64_t>(longest_settling * rate_)});

    while (!stop_) {
        uint64_t to = known;

        if (pieces_.empty()) return;

        const Piece &p = pieces_.front();
        bool in_hole = false;

        for (const Hole &h : holes_) {
            if (p.pos >= h.from && p.pos < h.to) {
                drop_before(h.to);
                in_hole = true;
                break;
            }
            if (h.from > p.pos) to = std::min(to, h.from);
        }
        if (in_hole) continue;
        holes_.erase(std::remove_if(holes_.begin(), holes_.end(), [&](const Hole &h) { return h.to <= p.pos; }),
                     holes_.end());

        if (held_) to = std::min(to, held_from_);
        /* as many as make a block when they are delivered */
        to = std::min(to, p.pos + std::min<uint64_t>(p.count, uint64_t{block} * processor_.what().decimate));
        for (const Due &d : due_)
            if (d.pos > p.pos) to = std::min(to, d.pos);
        if (to <= p.pos) return;
        const uint64_t from = p.pos;

        drop_before(from + call(from, static_cast<unsigned int>(to - from)));
    }
}

/* 7.6: looks for clipping in the raw samples from pos on, which are in raw_i_ and raw_q_ */
void Delivery::watch(uint64_t pos, size_t count)
{
    const uint64_t end = pos + count;
    const bool before = clips_.clipping();
    uint64_t at = pos;

    if (pos > watched_) clips_.pass(static_cast<double>(pos - watched_) / rate_);
    watched_ = end;
    unsettled_.erase(std::remove_if(unsettled_.begin(), unsettled_.end(), [&](const Hole &h) { return h.to <= pos; }),
                     unsettled_.end());
    while (at < end) {
        uint64_t to = end;
        bool settled = true;
        const auto look = [&](uint64_t from, uint64_t until) {
            if (at >= from && at < until) {
                to = settled ? std::min(end, until) : std::max(to, std::min(end, until));
                settled = false;
            } else if (settled && from > at) {
                to = std::min(to, from);
            }
        };

        for (const Hole &h : unsettled_) look(h.from, h.to);
        /* one that is never confirmed does not hide an overload for ever */
        if (dirty_) look(dirty_from_, dirty_from_ + static_cast<uint64_t>(longest_settling * rate_));
        if (settled)
            clipped_ = clips_.feed(&raw_i_[at - pos], &raw_q_[at - pos], static_cast<size_t>(to - at), rate_) || clipped_;
        else
            clips_.pass(static_cast<double>(to - at) / rate_);
        at = to;
    }
    if (clips_.clipping() != before && program_.clipping) program_.clipping(!before);
}

/* One block */
/* Gives the program the samples from pos on, count at most, and what is due with them.
   Returns how many it took */
unsigned int Delivery::call(uint64_t pos, unsigned int count)
{
    sdrplay_api_StreamCbParamsT params = {};
    const unsigned int reset = reset_;
    Change all;
    bool any = false;

    all.process = processor_.what();
    for (auto d = due_.begin(); d != due_.end();) {
        if (d->pos > pos) {
            ++d;
            continue;
        }
        for (int k = 0; k < kinds; k++) all.flags[k] = all.flags[k] || d->change.flags[k];
        if (d->change.tell_gain) {
            all.tell_gain = true;
            all.gain = d->change.gain;
        }
        /* the last one counts */
        all.process = d->change.process;
        target_ = d->change.target;
        any = true;
        d = due_.erase(d);
    }
    if (any) clipped_ = false; /* that was before the change */

    /* Delivered samples are counted on from here when their rate changes, or a run begins */
    if (!out_numbered_ || resume_ || (any && !(all.process == processor_.what()))) {
        uint64_t next = out_numbered_ ? out_number(pos) : 0;

        if (resume_)
            next = resume_out_ + static_cast<uint64_t>(std::llround(resume_gap_ * rate_ / all.process.decimate));
        processor_.set(all.process, pos);
        out_base_ = next;
        raw_base_ = number(pos);
        out_numbered_ = true;
        resume_ = false;
    }

    if (all.tell_gain) {
        sdrplay_api_EventParamsT e;

        program_.gain_values->curr = static_cast<float>(all.gain.now);
        program_.gain_values->max = static_cast<float>(all.gain.most);
        program_.gain_values->min = static_cast<float>(all.gain.least);
        std::memset(&e, 0, sizeof e);
        e.gainParams.gRdB = static_cast<unsigned int>(all.gain.gr);
        e.gainParams.lnaGRdB = static_cast<unsigned int>(all.gain.lna_gr);
        e.gainParams.currGain = all.gain.now;
        send(sdrplay_api_GainChange, e);
        if (stop_) return count;
    }

    uint64_t first = pos;

    /* the count was made for the decimation before */
    count = static_cast<unsigned int>(std::min<uint64_t>(count, uint64_t{block} * processor_.what().decimate));
    if (raw_i_.size() < count) {
        raw_i_.resize(count);
        raw_q_.resize(count);
    }
    if (i_.size() < count) {
        i_.resize(count);
        q_.resize(count);
    }
    pipe.read(0, count, raw_i_.data(), raw_q_.data());
    /* a converter nobody listens to does not make an overload */
    if (processor_.what().one) std::fill_n(raw_q_.begin(), count, static_cast<short>(0));
    watch(pos, count);

    const size_t out = processor_.run(pos, raw_i_.data(), raw_q_.data(), count, i_.data(), q_.data(), &first);

    if (!out) {
        /* the filter is filling: the flags wait for the first block that has samples */
        all.tell_gain = false;
        all.target = target_;
        if (all.flags[gain] || all.flags[frequency] || all.flags[rate]) due_.insert(due_.begin(), {0, all});
        return count;
    }
    params.firstSampleNum = static_cast<unsigned int>(out_number(first));
    params.grChanged = all.flags[gain];
    params.rfChanged = all.flags[frequency];
    params.fsChanged = all.flags[rate];
    params.numSamples = static_cast<unsigned int>(out);
    reset_ = false;
    program_.functions.StreamACbFn(i_.data(), q_.data(), &params, static_cast<unsigned int>(out), reset, program_.context);
    if (program_.heard) program_.heard(i_.data(), q_.data(), out, target_, clipped_);
    clipped_ = false;
    return count;
}

void Delivery::send(sdrplay_api_EventT event, sdrplay_api_EventParamsT &params)
{
    if (program_.functions.EventCbFn) program_.functions.EventCbFn(event, program_.tuner, &params, program_.context);
}

} // namespace simplersp

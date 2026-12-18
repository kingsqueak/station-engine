/* SPDX-License-Identifier: GPL-2.0-or-later */

#include "receiver.h"

#include <algorithm>
#include <cmath>
#include <cstdlib>
#include <exception>

namespace simplersp {

namespace {

Agc::Setting agc_setting(const Target &t)
{
    Agc::Setting s;

    s.mode = t.wanted.agc_mode;
    s.set_point_dbfs = t.wanted.set_point_dbfs;
    s.attack_ms = t.wanted.attack_ms;
    s.decay_ms = t.wanted.decay_ms;
    s.decay_delay_ms = t.wanted.decay_delay_ms;
    s.decay_threshold_db = t.wanted.decay_threshold_db;
    s.least_gr = t.wanted.min_gr_db;
    s.most_gr = MAX_BB_GR;
    /* it hears the samples the program gets */
    s.rate = t.plan.out_rate_hz;
    return s;
}

} // namespace

namespace {

using std::chrono::milliseconds;
using std::chrono::seconds;

/* The stream holds this much at the highest rate, 8 MB. A program may take 25 ms over a
   callback now and then */
constexpr size_t ring_samples = 2 * 1024 * 1024;

/* Samples at the start of a run that are left out. The tuner was set just before and settles
   in under half of this */
constexpr double start_skip = 0.002; /* s */

constexpr milliseconds stuck{1000};          /* no samples for this long */
constexpr milliseconds unconfirmed{2000};    /* libmirisdr gives its report in half of this, whatever is lost */
constexpr milliseconds proven{2000};         /* a run this long was not a failure */
constexpr int tries = 3;                     /* runs that fail in a row */
constexpr seconds start_wait{8};             /* for all of these */
constexpr milliseconds stop_wait{1500};      /* for the radio, at Uninit */
constexpr seconds callback_patience{2};      /* then there is a line in the log */

/* For comparing the two ways: with it, samples are left out while the gain settles as they
   are for a frequency. Not for users */
bool want_gap_for_gain()
{
    const char *const v = std::getenv("SIMPLERSP_GAIN_GAP");

    return v && v[0] == '1' && !v[1];
}

} // namespace

Receiver::Receiver(const Log &log, const Found &found, int tuner, std::unique_ptr<ProcessLock> port_lock)
    : log_(log), found_(found), tuner_(tuner), gap_for_gain_(want_gap_for_gain()), parameters_(found.model),
      port_lock_(std::move(port_lock))
{
}

std::shared_ptr<Receiver> Receiver::start(Usb &usb, const Log &log, const Found &found, int tuner,
                                          std::unique_ptr<ProcessLock> port_lock)
{
    std::shared_ptr<Receiver> r(new Receiver(log, found, tuner, std::move(port_lock)));

    r->thread_ = std::thread([r, &usb] { r->control(usb); });
    return r;
}

void Receiver::note(sdrplay_api_DbgLvl_t level, const char *function, const std::string &message) const
{
    log_.write(level, function, message.c_str());
}

/* ------------------------------------------------------------------ */
/* The program's calls                                                 */
/* ------------------------------------------------------------------ */

void Receiver::init(const sdrplay_api_CallbackFnsT &functions, void *context)
{
    if (Delivery::inside(this)) REFUSE(sdrplay_api_Fail, "Init was called from a callback");

    std::lock_guard<std::timed_mutex> calls(calls_);

    start_stream(functions, context);
}

/* Init's work, with calls_ held */
void Receiver::start_stream(const sdrplay_api_CallbackFnsT &functions, void *context)
{
    std::unique_lock<std::mutex> lock(mutex_);

    if (quiet_ || phase_ != Phase::open) REFUSE(sdrplay_api_NotInitialised, "the receiver was released");
    if (delivery_) REFUSE(sdrplay_api_AlreadyInitialised, "the stream is running already");
    if (!functions.StreamACbFn) REFUSE(sdrplay_api_InvalidParam, "StreamACbFn is NULL");
    if (!changed_.wait_for(lock, stop_wait, [this] { return stream_ == Stream::off; }))
        REFUSE(sdrplay_api_Fail, "the receiver still does not answer since the last Uninit");

    sdrplay_api_DeviceParamsT &p = *parameters_.for_program();
    sdrplay_api_RxChannelParamsT &channel = tuner_ ? *p.rxChannelB : *p.rxChannelA;
    const sdrplay_api_TunerSelectT tuner = tuner_ ? sdrplay_api_Tuner_B : sdrplay_api_Tuner_A;
    std::vector<std::string> notes;
    Target t;

    t.wanted.tuner = tuner_;
    t.wanted.take(*p.devParams, channel, Wanted::all_reasons(found_.model), Wanted::all_reasons_ext1(found_.model),
                  true, found_.model, notes);
    t.plan = planner_->plan(t.wanted, true);

    const auto delivery = std::make_shared<Delivery>(
        this,
        /* the delivery thread keeps this receiver alive while it runs */
        Delivery::Program{functions, context, tuner, &channel.tunerParams.gain.gainVals,
                          [this](const short *i, const short *q, size_t n, uint64_t target, bool clipped) {
                              heard(i, q, n, target, clipped);
                          },
                          [this](bool clipping) {
                              std::lock_guard<std::mutex> lock(mutex_);

                              tell_overload(overload_.now(clipping));
                          }},
        ring_samples,
        [this](const std::string &why) {
            error_.set(__FILE__, "sdrplay_api_Init", __LINE__, why.c_str());
            note(sdrplay_api_DbgLvl_Error, "delivery", why);
        });

    delivery->start(shared_from_this());
    delivery_ = delivery;
    functions_ = functions;
    context_ = context;
    p.devParams->samplesPerPkt = Delivery::block;
    target_ = t;
    overload_.reset();
    agc_.set(agc_setting(t));
    agc_.forget_clip();
    agc_measuring_ = false;
    shown_ = t.asked;
    first_run_ = true;
    stop_ = false;
    why_.clear();
    stream_ = Stream::starting;
    changed_.notify_all();
    (void) changed_.wait_for(lock, start_wait, [this] { return stream_ != Stream::starting || close_; });

    if (stream_ != Stream::running) {
        const std::string why = why_.empty() ? "the receiver takes too long to start" : why_;

        lock.unlock();
        (void) end_calls(std::nullopt);
        REFUSE(sdrplay_api_HwError, "the stream does not start: " + why);
    }
    lock.unlock();
    for (const std::string &n : notes) note(sdrplay_api_DbgLvl_Warning, "sdrplay_api_Init", n);
}

void Receiver::uninit()
{
    if (Delivery::inside(this)) REFUSE(sdrplay_api_Fail, "Uninit was called from a callback");

    std::lock_guard<std::timed_mutex> calls(calls_);

    if (!delivery_) REFUSE(sdrplay_api_NotInitialised, "the stream is not running");
    (void) end_calls(std::nullopt);

    std::unique_lock<std::mutex> lock(mutex_);

    if (!changed_.wait_for(lock, stop_wait, [this] { return stream_ == Stream::off; }))
        note(sdrplay_api_DbgLvl_Warning, "sdrplay_api_Uninit",
             "the receiver does not answer, and cannot be started until it does");
}

void Receiver::swap(int tuner, const std::function<void(sdrplay_api_DeviceParamsT &)> &change)
{
    if (Delivery::inside(this)) REFUSE(sdrplay_api_Fail, "a swap was called from a callback");

    std::lock_guard<std::timed_mutex> calls(calls_);
    sdrplay_api_DeviceParamsT &p = *parameters_.for_program();

    if (!delivery_) REFUSE(sdrplay_api_NotInitialised, "the stream is not running: Init comes first");
    if (!p.rxChannelB) REFUSE(sdrplay_api_InvalidParam, "the receiver has one tuner");

    const int from = tuner_;
    const sdrplay_api_DevParamsT dev = *p.devParams;
    const sdrplay_api_RxChannelParamsT a = *p.rxChannelA, b = *p.rxChannelB;
    const auto functions = functions_;
    const auto context = context_;
    const auto become = [&](int to) {
        std::unique_ptr<Planner> planner(new Planner(flavour_, to, found_.model));
        std::lock_guard<std::mutex> lock(mutex_);

        tuner_ = to;
        planner_ = std::move(planner);
    };

    (void) end_calls(std::nullopt);
    {
        std::unique_lock<std::mutex> lock(mutex_);

        if (!changed_.wait_for(lock, stop_wait, [this] { return stream_ == Stream::off; }))
            REFUSE(sdrplay_api_HwError, "the receiver does not answer, and cannot be started until it does");
    }
    /* the same settings on the other tuner */
    if (tuner != from) (tuner ? *p.rxChannelB : *p.rxChannelA) = from ? b : a;
    change(p);
    try {
        become(tuner);
        start_stream(functions, context);
    } catch (const Refused &) {
        *p.devParams = dev;
        *p.rxChannelA = a;
        *p.rxChannelB = b;
        try {
            become(from);
            start_stream(functions, context);
        } catch (...) {
            note(sdrplay_api_DbgLvl_Error, "swap", "the stream could not be started again as it was");
        }
        throw;
    }
}

/* First the program's calls end, whatever the radio does. With calls_ held. Returns false
   when it gave up */
bool Receiver::end_calls(std::optional<Clock::time_point> limit)
{
    const auto began = Clock::now();
    bool ended = false, said = false;

    if (delivery_) {
        delivery_->stop();
        while (!(ended = delivery_->wait_stopped(std::min(limit.value_or(Clock::time_point::max()),
                                                          Clock::now() + callback_patience)))) {
            if (limit && Clock::now() >= *limit) break;
            if (!said)
                note(sdrplay_api_DbgLvl_Warning, "sdrplay_api_Uninit",
                     "waiting for a callback of the program that has not returned for "
                         + std::to_string(std::chrono::duration_cast<seconds>(Clock::now() - began).count()) + " s");
            said = true;
        }
        if (ended)
            delivery_->join();
        else
            delivery_->detach();
    }

    std::lock_guard<std::mutex> lock(mutex_);

    delivery_.reset();
    stop_ = true;
    changed_.notify_all();
    return ended;
}

void Receiver::quiet(std::optional<Clock::time_point> limit)
{
    /* the program ends from inside a callback: that one is not going to return */
    if (Delivery::inside(this)) limit = Clock::now();

    std::unique_lock<std::timed_mutex> calls(calls_, std::defer_lock);

    if (!limit)
        calls.lock();
    else if (!calls.try_lock_until(*limit))
        return;
    quiet_ = true;
    (void) end_calls(limit);
}

void Receiver::update(int tuner, uint32_t reasons, uint32_t reasons_ext1)
{
    std::vector<std::string> notes;

    {
        std::lock_guard<std::mutex> lock(mutex_);

        if (stop_ || (stream_ != Stream::starting && stream_ != Stream::running && stream_ != Stream::failed))
            REFUSE(sdrplay_api_NotInitialised, "the stream is not running");
        if (found_.model == SDRPLAY_RSPduo_ID ? tuner != (tuner_ ? sdrplay_api_Tuner_B : sdrplay_api_Tuner_A)
                                              : tuner != sdrplay_api_Tuner_A && tuner != sdrplay_api_Tuner_Both)
            REFUSE(sdrplay_api_InvalidParam, "that tuner is not selected");
        if (stream_ == Stream::failed && removed_) REFUSE(sdrplay_api_Fail, "the receiver was unplugged");
        if (stream_ == Stream::failed) REFUSE(sdrplay_api_Fail, "the receiver has failed, and needs an Uninit and Init");

        const sdrplay_api_DeviceParamsT &p = *parameters_.for_program();
        Target t = target_;

        /* 7.6: the next event may go */
        if (reasons & sdrplay_api_Update_Ctrl_OverloadMsgAck) tell_overload(overload_.acknowledged());

        t.wanted.take(*p.devParams, tuner_ ? *p.rxChannelB : *p.rxChannelA, reasons, reasons_ext1, false,
                      found_.model, notes);
        t.plan = planner_->plan(t.wanted, (reasons & sdrplay_api_Update_Tuner_Gr) != 0);
        t.number++;
        if (reasons & sdrplay_api_Update_Tuner_Frf) t.asked[frequency] = t.number;
        if (reasons & sdrplay_api_Update_Tuner_Gr) t.asked[gain] = t.number;
        if (reasons & (sdrplay_api_Update_Dev_Fs | sdrplay_api_Update_Dev_Ppm)) t.asked[rate] = t.number;
        /* by decimation or another IF or filter (Q8) */
        if (t.plan.out_rate_hz != target_.plan.out_rate_hz) t.asked[rate] = t.number;
        target_ = t;
        agc_.set(agc_setting(t));
        /* another frequency, gain or front end: what clipped may not clip now (T19) */
        if ((reasons & ~static_cast<uint32_t>(sdrplay_api_Update_Ctrl_OverloadMsgAck)) || reasons_ext1)
            agc_.forget_clip();
        changed_.notify_all();
    }
    for (const std::string &n : notes) note(sdrplay_api_DbgLvl_Warning, "sdrplay_api_Update", n);
}

/* ------------------------------------------------------------------ */
/* The control thread                                                  */
/* ------------------------------------------------------------------ */

void Receiver::control(Usb &usb)
{
    std::unique_ptr<Radio> radio;
    std::unique_ptr<Planner> planner;
    std::optional<Refused> refused;

    try {
        radio = usb.open(found_);
        flavour_ = mirisdr_get_hw_flavour(radio->device());
        planner.reset(new Planner(flavour_, tuner_, found_.model));
    } catch (const Refused &e) {
        refused = e;
    } catch (const std::bad_alloc &) {
        refused = Refused{sdrplay_api_OutOfMemError, "out of memory", __FILE__, __LINE__};
    } catch (const std::exception &e) {
        refused = Refused{sdrplay_api_Fail, e.what(), __FILE__, __LINE__};
    }

    /* 8: off, whatever an earlier program left on. A wrong voltage on an antenna can do damage */
    if (!refused && planner->has_bias()) {
        bias_sent_ = true;
        bias_off(*radio, "at SelectDevice");
    }
    if (!refused) {
        std::unique_lock<std::mutex> lock(mutex_);

        planner_ = std::move(planner);
        phase_ = Phase::open;
        changed_.notify_all();
        for (;;) {
            changed_.wait(lock, [this] { return close_ || stream_ == Stream::starting; });
            if (close_) break;
            lock.unlock();
            stream(usb, radio);
            lock.lock();
            stream_ = Stream::off;
            changed_.notify_all();
        }
        stream_ = Stream::off;
    }

    /* in this order: who hears that it is closed can open it at once */
    radio.reset();
    port_lock_.reset();

    std::lock_guard<std::mutex> lock(mutex_);
    refused_ = std::move(refused);
    phase_ = Phase::closed;
    changed_.notify_all();
}

/* From Init to Uninit: one run after another. A run that fails is followed by another; a
   second failure in a row closes the receiver and opens it again first [10.2] */
void Receiver::stream(Usb &usb, std::unique_ptr<Radio> &radio)
{
    int failures = 0;

    for (;;) {
        const auto began = Clock::now();
        End end = End::broken;

        try {
            if (radio)
                end = run(*radio);
            else
                end = broken("the receiver could not be opened again");
        } catch (const std::exception &e) {
            end = broken(e.what());
        }
        if (end == End::asked) {
            if (radio) bias_off(*radio, "at Uninit");
            return;
        }
        if (end == End::restart) continue;
        /* 10.1: nothing to try again, and nothing to switch off */
        if (!plugged_in(usb)) {
            lost(sdrplay_api_DeviceRemoved);
            return;
        }
        if (Clock::now() - began > proven) failures = 0;
        if (++failures >= tries) {
            lost(sdrplay_api_DeviceFailure);
            if (radio) bias_off(*radio, "after a failure");
            return;
        }
        if (failures < 2) continue;
        note(sdrplay_api_DbgLvl_Warning, "stream", "opening the receiver again");
        radio.reset();
        try {
            radio = usb.open(found_);
        } catch (const Refused &e) {
            note(sdrplay_api_DbgLvl_Error, "stream", e.message);
        } catch (const std::exception &e) {
            note(sdrplay_api_DbgLvl_Error, "stream", e.what());
        }
    }
}

/* With a receiver that is still there, the list can be wrong only for a moment: it is so
   if it cannot be read */
bool Receiver::plugged_in(Usb &usb)
{
    try {
        const auto found = usb.list();

        return std::any_of(found.begin(), found.end(), [this](const Found &f) { return f.port == found_.port; });
    } catch (const std::exception &) {
        return true;
    }
}

/* The stream is over until Uninit: the program hears so once, if it had heard it begin */
void Receiver::lost(sdrplay_api_EventT event)
{
    std::unique_lock<std::mutex> lock(mutex_);

    if (stream_ == Stream::running && delivery_) {
        Item gone(Item::What::event);

        gone.event = event;
        delivery_->pipe.tell(gone);
    }
    removed_ = event == sdrplay_api_DeviceRemoved;
    if (removed_) why_ = "the receiver was unplugged";
    stream_ = Stream::failed;
    changed_.notify_all();
    changed_.wait(lock, [this] { return stopping(); });
}

/* 8. With the last settings otherwise, so that nothing else changes. The stream is not running */
void Receiver::bias_off(Radio &radio, const char *when)
{
    mirisdr_tune_config_t config;

    if (!bias_sent_) return;
    {
        std::lock_guard<std::mutex> lock(mutex_);

        config = target_.plan.tune;
    }
    if (!config.frequency) {
        /* before any Init */
        mirisdr_tune_config_default(&config);
        config.frequency = 100000000;
    }
    config.frontend.bias = 0;
    config.change_tag = 0;
    if (tune(radio, config) >= 0)
        bias_sent_ = false;
    else
        note(sdrplay_api_DbgLvl_Error, "stream", std::string("the bias-T could not be switched off ") + when);
}

Receiver::End Receiver::broken(const char *why)
{
    {
        std::lock_guard<std::mutex> lock(mutex_);

        why_ = why;
    }
    error_.set(__FILE__, "stream", __LINE__, why);
    note(sdrplay_api_DbgLvl_Error, "stream", why);
    return End::broken;
}

/* A second try, as one lost USB request is no reason for a restart */
int Receiver::tune(Radio &radio, const mirisdr_tune_config_t &tune)
{
    if (tune.frontend.bias) bias_sent_ = true;
    if (radio.tune(tuner_, tune) >= 0) return 0;
    note(sdrplay_api_DbgLvl_Warning, "stream", "the receiver did not take a setting, trying again");
    return radio.tune(tuner_, tune);
}

/* 7.6. With mutex_ held */
void Receiver::tell_overload(int kind)
{
    if (kind == Overload::none || !delivery_) return;

    Item item(Item::What::event);

    item.event = sdrplay_api_PowerOverloadChange;
    item.overload = kind;
    delivery_->pipe.tell(item);
}

/* 7.5: the AGC hears only samples of the gain the target has, and its gain goes into the
   target as the program's would, without grChanged. With mutex_ held */
/* From the delivery thread, with each block the program got */
void Receiver::heard(const short *i, const short *q, size_t count, uint64_t target, bool clipped)
{
    Level level;

    level.add(i, q, count);

    std::lock_guard<std::mutex> lock(mutex_);

    if (!agc_.on()) return;
    /* a clip shows only in the raw samples: the filters smooth it away */
    level.clipped = clipped;
    steer(level, target);
}

void Receiver::steer(const Level &level, uint64_t target)
{
    if (flying_ || target != target_.number) {
        agc_measuring_ = false;
        return;
    }
    if (!agc_measuring_) {
        agc_.restart();
        agc_measuring_ = true;
    }

    const int gr = agc_.feed(level, target_.wanted.gr_db);

    if (gr < 0) return;

    Target t = target_;

    t.wanted.gr_db = gr;
    try {
        t.plan = planner_->plan(t.wanted, false);
    } catch (const Refused &) {
        return;
    }
    t.number++;
    target_ = t;
    agc_measuring_ = false;
    changed_.notify_all();
}

/* What brings the program from shown_ to next. With mutex_ held */
Change Receiver::change_to(const Target &next)
{
    Change c;

    for (int k = 0; k < kinds; k++) c.flags[k] = next.asked[k] > shown_[k];
    /* 7.4.1: whoever changed it. Another band or filter has another gain */
    c.tell_gain = c.flags[gain] || first_run_ || !(told_ == next.plan.gain);
    if (c.tell_gain) told_ = next.plan.gain;
    c.process = next.plan.process;
    c.gain = next.plan.gain;
    c.target = next.number;
    return c;
}

/* One run of the stream, from setting up the receiver to the last transfer */
Receiver::End Receiver::run(Radio &radio)
{
    Target sent;
    Item start(Item::What::run);

    {
        std::lock_guard<std::mutex> lock(mutex_);

        if (stopping()) return End::asked;
        sent = target_;
        start.change = change_to(sent);
    }
    start.rate = sent.plan.rate_hz;
    start.packet = sent.plan.packet;
    start.skip = static_cast<unsigned int>(std::ceil(start_skip * sent.plan.rate_hz));

    /* no reports: there is no stream they could be about */
    (void) radio.watch(nullptr, nullptr);
    if (radio.set_stream(sent.plan.stream) < 0) return broken("the receiver did not take the sample rate");
    if (tune(radio, sent.plan.tune) < 0) return broken("the receiver did not take its settings");
    if (radio.watch(&Receiver::changed, this) < 0) return broken("libmirisdr gives no reports on changes");

    {
        std::lock_guard<std::mutex> lock(mutex_);

        if (stopping()) return End::asked;
        first_run_ = false;
        has_samples_ = over_ = flying_ = false;
        shown_ = sent.asked;
        delivery_->pipe.tell(start);
    }
    cancel_ = false;
    radio_ = &radio;
    samples_at_ = Clock::now().time_since_epoch().count();

    std::thread usb([this, &radio] {
        hurry_this_thread();
        (void) radio.run(&Receiver::samples, this);

        std::lock_guard<std::mutex> lock(mutex_);

        over_ = true;
        changed_.notify_all();
    });
    End end = End::broken;
    std::exception_ptr unexpected;
    std::unique_lock<std::mutex> lock(mutex_);

    try {
        end = follow(radio, lock, sent);
    } catch (...) {
        unexpected = std::current_exception();
    }

    /* A cancel that comes before the run has begun is lost, so it is repeated until the run is
       over. libmirisdr gives up on its transfers after 5 s */
    if (!lock) lock.lock();
    cancel_ = true;
    while (!over_) {
        lock.unlock();
        radio.cancel();
        lock.lock();
        (void) changed_.wait_for(lock, milliseconds(10), [this] { return over_; });
    }
    lock.unlock();
    usb.join();
    if (unexpected) std::rethrow_exception(unexpected);
    return end;
}

/* While the stream runs: brings the receiver to the target. With mutex_ held, except over
   calls */
Receiver::End Receiver::follow(Radio &radio, std::unique_lock<std::mutex> &lock, Target &sent)
{
    const auto fail = [&](const char *why) {
        lock.unlock();
        return broken(why);
    };
    Clock::time_point sent_at{};

    for (;;) {
        const auto now = Clock::now();

        if (stopping()) return End::asked;
        if (over_) return fail("the USB stream ended");
        if (now - Clock::time_point(Clock::duration(samples_at_)) > stuck) return fail("no samples for 1 s");
        if (flying_ && now - sent_at > unconfirmed) return fail("a change never showed in the stream");
        if (has_samples_ && stream_ == Stream::starting) {
            stream_ = Stream::running;
            changed_.notify_all();
        }

        if (has_samples_ && !flying_ && target_.number != sent.number) {
            const Target next = target_;
            Change c = change_to(next);

            if (!next.plan.same_stream(sent.plan)) return End::restart;
            if (next.plan.same_tuning(sent.plan) && next.plan.same_gain(sent.plan)) {
                Item item(Item::What::now);

                item.change = c;
                if (delivery_) delivery_->pipe.tell(item);
                shown_ = next.asked;
                sent = next;
                continue;
            }
            c.gap = gap_for_gain_ || !next.plan.same_tuning(sent.plan);

            mirisdr_tune_config_t config = next.plan.tune;

            if (config.frontend.bias) bias_sent_ = true;
            config.change_tag = ++tag_;
            flying_change_ = c;
            flying_asked_ = next.asked;
            flying_ = true;
            sent_at = now;
            sent = next;
            lock.unlock();

            int r = radio.tune(tuner_, config);

            if (r < 0) {
                note(sdrplay_api_DbgLvl_Warning, "stream", "the receiver did not take a change, trying again");
                lock.lock();
                config.change_tag = ++tag_;
                lock.unlock();
                r = radio.tune(tuner_, config);
            }
            lock.lock();
            if (r < 0) return fail("the receiver did not take a change");
            continue;
        }
        changed_.wait_for(lock, milliseconds(100));
    }
}

/* ------------------------------------------------------------------ */
/* libmirisdr's callbacks, from the USB thread or, while that waits for */
/* the USB, the control thread. They must not throw                    */
/* ------------------------------------------------------------------ */

void Receiver::samples(unsigned char *buf, uint32_t len, void *receiver)
{
    Receiver &r = *static_cast<Receiver *>(receiver);
    const auto now = Clock::now();
    mirisdr_buffer_info_t info;

    if (r.cancel_) {
        r.radio_->cancel();
        return;
    }
    /* what the format AUTO gives at zero IF is always this */
    if (mirisdr_get_buffer_info(r.radio_->device(), &info) < 0 || info.adc != MIRISDR_IQ_BOTH
        || info.type != MIRISDR_SAMPLE_S16)
        return;

    const int16_t *const pairs = reinterpret_cast<const int16_t *>(buf);
    const uint32_t count = len / (2 * sizeof *pairs);
    uint64_t pos = info.index;
    uint32_t at = 0;

    r.samples_at_ = now.time_since_epoch().count();
    try {
        std::shared_ptr<Delivery> delivery;

        {
            std::lock_guard<std::mutex> lock(r.mutex_);

            delivery = r.delivery_;
            if (!r.has_samples_) {
                r.has_samples_ = true;
                r.changed_.notify_all();
            }
        }
        if (!delivery || !count) return;
        for (uint32_t g = 0; g <= info.gaps_len; g++) {
            const uint32_t to = g < info.gaps_len ? std::min(info.gaps[g].offset, count) : count;

            /* a gap before the first sample is in the index already */
            if (g < info.gaps_len && !info.gaps[g].offset) continue;
            if (to > at) delivery->pipe.write(pos, pairs + 2 * size_t{at}, to - at, now);
            pos += to - at;
            if (g < info.gaps_len) pos += info.gaps[g].samples;
            at = to;
        }
    } catch (const std::exception &) {
        /* out of memory: these are lost, and the numbers will tell */
    }
}

void Receiver::changed(const mirisdr_change_t *change, void *receiver)
{
    Receiver &r = *static_cast<Receiver *>(receiver);

    try {
        std::lock_guard<std::mutex> lock(r.mutex_);
        const bool dirty = change->kind == MIRISDR_CHANGE_DIRTY;
        Item item(dirty ? Item::What::dirty : Item::What::clean);

        if (!r.flying_) return;
        /* of a try that failed: the next one will be confirmed */
        if (!dirty && (change->tag != r.tag_ || (change->flags & MIRISDR_CHANGE_FAILED))) return;
        item.pos = change->index;
        item.change = r.flying_change_;
        if (r.delivery_) r.delivery_->pipe.tell(item);
        if (dirty) return;
        r.flying_ = false;
        r.shown_ = r.flying_asked_;
        r.changed_.notify_all();
    } catch (const std::exception &) {
        /* out of memory: never confirmed, so the stream starts again */
    }
}

/* ------------------------------------------------------------------ */
/* Opening and closing                                                 */
/* ------------------------------------------------------------------ */

void Receiver::wait_open(Clock::time_point until)
{
    std::unique_lock<std::mutex> lock(mutex_);

    if (!changed_.wait_until(lock, until, [this] { return phase_ != Phase::opening; }))
        REFUSE(sdrplay_api_Fail, "the receiver takes too long to open");
    if (refused_) throw *refused_;
    if (phase_ != Phase::open) REFUSE(sdrplay_api_Fail, "the receiver was closed while it opened");
}

void Receiver::ask_close()
{
    std::lock_guard<std::mutex> lock(mutex_);

    close_ = true;
    changed_.notify_all();
}

bool Receiver::wait_closed(Clock::time_point until)
{
    std::unique_lock<std::mutex> lock(mutex_);

    return changed_.wait_until(lock, until, [this] { return phase_ == Phase::closed; });
}

} // namespace simplersp

/* SPDX-License-Identifier: GPL-2.0-or-later */

#include "library.h"

#include <algorithm>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <set>
#include <thread>

#ifdef _WIN32
#define WIN32_LEAN_AND_MEAN
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>
#else
#include <dlfcn.h>
#endif

namespace simplersp {

namespace {

/* Keeps this library in memory when the program unloads it: a thread is still running in it */
void stay_loaded()
{
#ifdef _WIN32
    HMODULE m;

    GetModuleHandleExA(GET_MODULE_HANDLE_EX_FLAG_PIN | GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS,
                       reinterpret_cast<LPCSTR>(&stay_loaded), &m);
#else
    Dl_info info;

    if (dladdr(reinterpret_cast<void *>(&stay_loaded), &info) && info.dli_fname)
        (void) dlopen(info.dli_fname, RTLD_NOW | RTLD_NODELETE);
#endif
}

/* "1:10" after "1:2" */
std::vector<int> port_order(const std::string &port)
{
    std::vector<int> v;

    for (size_t i = 0; i < port.size(); i++) {
        v.push_back(std::atoi(port.c_str() + i));
        while (i < port.size() && port[i] != ':' && port[i] != '.') i++;
    }
    return v;
}

/* As it fits in the structure */
std::string serial_text(const char *s, size_t n)
{
    size_t len = 0;

    while (len < n && s[len]) len++;
    return std::string(s, len).substr(0, SDRPLAY_MAX_SER_NO_LEN - 1);
}

} // namespace

/* Never destroyed: a thread of the program, or one of ours that a radio holds up, may still
   be here while the program ends */
Library &Library::get()
{
    static Library *const l = new Library;
    return *l;
}

Library::Library()
{
    settings_.usb = real_usb();
}

void Library::configure(Settings settings)
{
    std::lock_guard<std::timed_mutex> session(session_);

    if (open_ || usb_started_) REFUSE(sdrplay_api_Fail, "the library is in use");
    settings_ = std::move(settings);
    if (!settings_.usb) settings_.usb = real_usb();
}

void Library::open()
{
    std::lock_guard<std::timed_mutex> session(session_);

    if (open_) return;
    reap();
#ifndef _WIN32
    /* Windows tells a DLL only after its threads are gone, too late to use the USB */
    if (!exit_registered_) exit_registered_ = std::atexit([] { get().at_exit(); }) == 0;
#endif
    error.clear();
    log.set(sdrplay_api_DbgLvl_Disable);
    open_ = true;
}

void Library::close()
{
    if (Delivery::inside()) REFUSE(sdrplay_api_Fail, "Close was called from a callback");
    if (!open_.exchange(false)) REFUSE(sdrplay_api_Fail, "sdrplay_api_Open() has to come first");
    /* before the lock, as a callback this waits for may be waiting for that */
    for (const auto &r : selected()) r->quiet();

    std::lock_guard<std::timed_mutex> session(session_);

    close(settings_.close_wait + slow_close(), std::nullopt);
}

/* Receivers that go back to their ROM take longer to close */
std::chrono::milliseconds Library::slow_close() const
{
    return usb_started_ ? settings_.usb->slow_close() : std::chrono::milliseconds(0);
}

std::vector<std::shared_ptr<Receiver>> Library::selected()
{
    std::lock_guard<std::mutex> lock(table_mutex_);
    std::vector<std::shared_ptr<Receiver>> all;

    for (const auto &entry : table_) all.push_back(entry.second);
    return all;
}

/* Also closes receivers for a program that ends without doing it, or is unloading this
   library. Another thread may be stuck in a call, which must not keep the program alive */
void Library::at_exit()
{
    std::unique_lock<std::timed_mutex> session(session_, std::chrono::seconds(1));

    if (session && open_) close(settings_.release_wait + slow_close(), Clock::now() + std::chrono::seconds(1));
}

void Library::close(std::chrono::milliseconds limit, std::optional<Clock::time_point> callbacks)
{
    open_ = false;
    /* one may have been selected since */
    for (const auto &r : selected()) r->quiet(callbacks);

    const auto until = Clock::now() + limit;

    {
        std::lock_guard<std::mutex> lock(table_mutex_);

        stragglers_.reserve(stragglers_.size() + table_.size());
        for (auto &entry : table_) stragglers_.push_back(entry.second);
        table_.clear();
    }
    for (auto &r : stragglers_) r->ask_close();
    for (auto &r : stragglers_) (void) r->wait_closed(until);
    reap();

    {
        std::lock_guard<std::mutex> lock(api_mutex_);

        api_lock_.reset();
    }
    if (!stragglers_.empty()) {
        stay_loaded();
        return;
    }
    if (usb_started_) settings_.usb->stop();
    usb_started_ = false;
}

/* Lets go of the released receivers whose control thread is through */
void Library::reap()
{
    const auto done = [](std::shared_ptr<Receiver> &r) {
        if (!r->wait_closed(Clock::now())) return false;
        r->join();
        return true;
    };

    stragglers_.erase(std::remove_if(stragglers_.begin(), stragglers_.end(), done), stragglers_.end());
}

void Library::lock_api()
{
    const auto until = Clock::now() + settings_.api_lock_wait;

    for (;;) {
        {
            std::lock_guard<std::mutex> lock(api_mutex_);

            /* seen under the mutex, or Close could have let the lock go just before */
            if (!open_) REFUSE(sdrplay_api_Fail, "the library was closed");
            if (api_lock_) return;
            switch (ProcessLock::take(settings_.lock_prefix + "api", api_lock_)) {
            case ProcessLock::Result::held:       return;
            case ProcessLock::Result::elsewhere:  break;
            case ProcessLock::Result::impossible: REFUSE(sdrplay_api_Fail, "the system does not let this program lock");
            }
        }
        if (Clock::now() >= until) REFUSE(sdrplay_api_Fail, "another program holds the lock");
        std::this_thread::sleep_for(std::chrono::milliseconds(10));
    }
}

void Library::unlock_api()
{
    std::lock_guard<std::mutex> lock(api_mutex_);

    if (!api_lock_) REFUSE(sdrplay_api_Fail, "this program does not hold the lock");
    api_lock_.reset();
}

std::string Library::lock_name(const std::string &port) const
{
    std::string name = settings_.lock_prefix + "usb-" + port;

    std::replace(name.begin(), name.end(), ':', '-');
    return name;
}

bool Library::in_use_here(const std::string &port)
{
    std::lock_guard<std::mutex> lock(table_mutex_);

    for (const auto &entry : table_)
        if (entry.second->found().port == port) return true;
    for (const auto &r : stragglers_)
        if (r->found().port == port) return true;
    return false;
}

/* Every receiver, in the order of their USB ports, with the name programs know it by */
std::vector<Library::Entry> Library::survey()
{
    std::vector<Entry> entries;
    std::set<std::string> taken;
    unsigned int next = 1;

    reap();
    /* only now, so that a program that just asks for the version leaves the USB alone */
    if (!usb_started_) settings_.usb->start();
    usb_started_ = true;
    for (Found &f : settings_.usb->list()) entries.push_back({std::move(f), Usb::State::busy, ""});
    std::sort(entries.begin(), entries.end(), [](const Entry &a, const Entry &b) {
        return port_order(a.found.port) < port_order(b.found.port);
    });

    for (Entry &e : entries) {
        std::unique_ptr<ProcessLock> lock;

        /* with the lock, as another program may be about to open it. Without, look() still
           finds out, so a system that gives no locks does not matter here */
        if (!in_use_here(e.found.port)
            && ProcessLock::take(lock_name(e.found.port), lock) != ProcessLock::Result::elsewhere)
            e.state = settings_.usb->look(e.found);
        e.name = serial_text(e.found.serial.c_str(), e.found.serial.size());
        if (!e.name.empty()) taken.insert(e.name);
    }

    /* Programs keep settings under the number, so it must not depend on who is using what.
       An RSP1 never has a serial. Another model without one may only be unable to tell it
       now, so those come last */
    for (const bool rsp1 : {true, false})
        for (Entry &e : entries) {
            if (!e.name.empty() || (e.found.model == SDRPLAY_RSP1_ID) != rsp1) continue;
            do {
                char number[16];

                std::snprintf(number, sizeof number, "%010u", next++);
                e.name = number;
            } while (taken.count(e.name));
        }
    return entries;
}

std::vector<sdrplay_api_DeviceT> Library::list()
{
    std::lock_guard<std::timed_mutex> session(session_);
    std::vector<sdrplay_api_DeviceT> devices;
    std::string missing;

    if (!open_) REFUSE(sdrplay_api_Fail, "the library was closed");
    for (const Entry &e : survey()) {
        sdrplay_api_DeviceT d = {};

        if (e.state == Usb::State::denied || (e.state == Usb::State::busy && !in_use_here(e.found.port))) {
            const std::string message = (e.state == Usb::State::busy
                                             ? "another program is using the receiver on USB port "
                                             : "the system does not let this user open the receiver on USB port ")
                                        + e.found.port + (e.found.serial.empty() ? "" : " (" + e.found.serial + ")");

            /* the call succeeds, but a user wondering where the receiver is finds out */
            missing += (missing.empty() ? "" : "; ") + message;
            log.write(e.state == Usb::State::busy ? sdrplay_api_DbgLvl_Message : sdrplay_api_DbgLvl_Warning,
                      "sdrplay_api_GetDevices", message.c_str());
        }
        if (e.state != Usb::State::free) continue;
        std::memcpy(d.SerNo, e.name.c_str(), e.name.size() + 1);
        d.hwVer = e.found.model;
        d.tuner = sdrplay_api_Tuner_A;
        d.rspDuoMode = sdrplay_api_RspDuoMode_Unknown;
        if (d.hwVer == SDRPLAY_RSPduo_ID) {
            d.tuner = sdrplay_api_Tuner_Both;
            d.rspDuoMode = sdrplay_api_RspDuoMode_Single_Tuner;
        }
        d.valid = 1;
        devices.push_back(d);
    }
    if (!missing.empty()) error.set(__FILE__, "sdrplay_api_GetDevices", __LINE__, missing.c_str());
    return devices;
}

void Library::select(sdrplay_api_DeviceT &device)
{
    std::lock_guard<std::timed_mutex> session(session_);
    const std::string name = serial_text(device.SerNo, sizeof device.SerNo);
    sdrplay_api_TunerSelectT tuner = sdrplay_api_Tuner_A;
    sdrplay_api_RspDuoModeT mode = sdrplay_api_RspDuoMode_Unknown;

    if (!open_) REFUSE(sdrplay_api_Fail, "the library was closed");

    const std::vector<Entry> entries = survey();
    /* the model too, as a receiver without a serial has only a number, and that can be
       another's by now */
    const auto e = std::find_if(entries.begin(), entries.end(), [&](const Entry &x) {
        return x.name == name && x.found.model == device.hwVer;
    });

    if (e == entries.end()) REFUSE(sdrplay_api_Fail, "the receiver is not there");
    if (device.hwVer == SDRPLAY_RSPduo_ID) {
        mode = sdrplay_api_RspDuoMode_Single_Tuner;
        if (device.rspDuoMode != mode) REFUSE(sdrplay_api_InvalidMode, "only single tuner mode is available");
        if (device.tuner == sdrplay_api_Tuner_Neither) REFUSE(sdrplay_api_InvalidParam, "no tuner is named");
        if (device.tuner == sdrplay_api_Tuner_B) tuner = sdrplay_api_Tuner_B;
    }
    switch (e->state) {
    case Usb::State::free:   break;
    case Usb::State::busy:   REFUSE(sdrplay_api_Fail, "the receiver is in use");
    case Usb::State::denied: REFUSE(sdrplay_api_Fail, "the system does not let this user open the receiver");
    case Usb::State::gone:   REFUSE(sdrplay_api_Fail, "the receiver was just unplugged");
    }

    std::unique_ptr<ProcessLock> lock;

    if (ProcessLock::take(lock_name(e->found.port), lock) == ProcessLock::Result::elsewhere)
        REFUSE(sdrplay_api_Fail, "the receiver is in use");
    if (!lock) log.write(sdrplay_api_DbgLvl_Warning, "select", "the system gives no lock, going on without");

    const HANDLE dev = reinterpret_cast<HANDLE>(++next_handle_);

    /* From the start of its thread on, the receiver has to be in one of the two lists: the
       thread must be joined before the last owner lets go */
    stragglers_.reserve(stragglers_.size() + 1);
    stragglers_.push_back(Receiver::start(*settings_.usb, log, e->found, tuner == sdrplay_api_Tuner_B, std::move(lock)));
    try {
        stragglers_.back()->wait_open(Clock::now() + settings_.open_wait);

        std::lock_guard<std::mutex> table(table_mutex_);

        table_.emplace(dev, stragglers_.back());
    } catch (...) {
        stragglers_.back()->ask_close();
        reap();
        throw;
    }
    stragglers_.pop_back();
    device.tuner = tuner;
    device.rspDuoMode = mode;
    device.dev = dev;
}

void Library::release(HANDLE dev)
{
    std::shared_ptr<Receiver> r = find(dev);

    if (!r) REFUSE(sdrplay_api_NotInitialised, "no receiver is selected under this handle");
    if (Delivery::inside(r.get())) REFUSE(sdrplay_api_Fail, "ReleaseDevice was called from a callback");
    /* before the lock, as a callback this waits for may be waiting for that */
    r->quiet();

    std::lock_guard<std::timed_mutex> session(session_);

    {
        std::lock_guard<std::mutex> table(table_mutex_);
        const auto i = table_.find(dev);

        if (i == table_.end()) REFUSE(sdrplay_api_NotInitialised, "another call has released this receiver");
        stragglers_.push_back(r);
        table_.erase(i);
    }
    r->ask_close();
    if (!r->wait_closed(Clock::now() + settings_.release_wait + slow_close()))
        log.write(sdrplay_api_DbgLvl_Warning, "release", "the receiver does not answer, and stays busy until it does");
    reap();
}

std::shared_ptr<Receiver> Library::find(HANDLE dev)
{
    std::lock_guard<std::mutex> table(table_mutex_);
    const auto i = table_.find(dev);

    return i == table_.end() ? nullptr : i->second;
}

} // namespace simplersp

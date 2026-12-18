/*
 * The library as a whole: open or closed, the list of receivers, and those selected.
 *
 * SPDX-License-Identifier: GPL-2.0-or-later
 */

#ifndef SIMPLERSP_LIBRARY_H
#define SIMPLERSP_LIBRARY_H

#include <atomic>
#include <chrono>
#include <map>
#include <memory>
#include <mutex>
#include <optional>
#include <string>
#include <vector>

#include "errors.h"
#include "locks.h"
#include "receiver.h"
#include "sdrplay_api.h"
#include "usb.h"

namespace simplersp {

/* What the tests change */
struct Settings {
    std::unique_ptr<Usb> usb;
    std::string lock_prefix = ProcessLock::default_prefix;
    std::chrono::milliseconds api_lock_wait{5000};
    std::chrono::milliseconds open_wait{15000};
    std::chrono::milliseconds release_wait{1500};
    std::chrono::milliseconds close_wait{4000};
};

class Library {
public:
    static Library &get();

    /* Only while closed */
    void configure(Settings settings);

    void open();
    void close();
    bool is_open() const { return open_; }

    void lock_api();
    void unlock_api();

    std::vector<sdrplay_api_DeviceT> list();
    void select(sdrplay_api_DeviceT &device);
    void release(HANDLE dev);

    /* null when there is none. Never waits for the USB */
    std::shared_ptr<Receiver> find(HANDLE dev);

    ErrorRecord error;
    Log log;

private:
    Library();

    struct Entry {
        Found found;
        Usb::State state;
        std::string name; /* the serial programs see */
    };

    std::vector<Entry> survey();
    std::string lock_name(const std::string &port) const;
    bool in_use_here(const std::string &port);
    void reap();
    std::vector<std::shared_ptr<Receiver>> selected();
    /* callbacks limits how long to wait for the program's */
    void close(std::chrono::milliseconds limit, std::optional<Clock::time_point> callbacks);
    std::chrono::milliseconds slow_close() const;
    void at_exit();

    /* Taken in this order. The first is held over USB work, which can take seconds, so
       nothing a running receiver needs may take it */
    std::timed_mutex session_;
    std::mutex table_mutex_;

    std::atomic<bool> open_{false};
    Settings settings_;
    bool usb_started_ = false;
    bool exit_registered_ = false;

    std::map<HANDLE, std::shared_ptr<Receiver>> table_;
    size_t next_handle_ = 0x1000;
    std::vector<std::shared_ptr<Receiver>> stragglers_; /* released, but not closed yet */

    std::mutex api_mutex_;
    std::unique_ptr<ProcessLock> api_lock_;
};

} // namespace simplersp

#endif

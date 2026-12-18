/*
 * The receivers as the rest of simplersp sees them. There are two versions: the real one,
 * on libmirisdr and libusb, and one of made-up receivers in the tests.
 *
 * SPDX-License-Identifier: GPL-2.0-or-later
 */

#ifndef SIMPLERSP_USB_H
#define SIMPLERSP_USB_H

#include <chrono>
#include <memory>
#include <string>
#include <vector>

#include "mirisdr.h"

namespace simplersp {

/* A receiver on the USB */
struct Found {
    std::string port;        /* "<bus>:<port>[.<port>...]", the same while it stays plugged in */
    std::string serial;      /* empty when it has none, or has not told yet */
    unsigned char model = 0; /* SDRPLAY_..._ID */
};

/* An open receiver. Only its control thread uses it, but for run() and cancel(). Destroying
   it closes it. Nothing here throws: libmirisdr's answers come back as they are */
class Radio {
public:
    virtual ~Radio() = default;

    /* For the calls that only read */
    virtual mirisdr_dev_t *device() const = 0;

    virtual int set_stream(const mirisdr_stream_config_t &stream) = 0;
    virtual int tune(int tuner, const mirisdr_tune_config_t &tune) = 0;
    /* Reports on tunes from here on, for the stream. null ends them */
    virtual int watch(mirisdr_change_cb_t changed, void *context) = 0;

    /* A run of the stream. Returns when it is over. From a thread of its own */
    virtual int run(mirisdr_read_async_cb_t samples, void *context) = 0;
    /* Ends it, from any thread. One that comes before the run began is lost */
    virtual void cancel() = 0;
};

class Usb {
public:
    enum class State {
        free,
        busy,   /* another program has it */
        denied, /* the system does not let this user have it */
        gone
    };

    virtual ~Usb() = default;

    /* Around everything else. start() throws Refused */
    virtual void start() = 0;
    virtual void stop() = 0;

    /* Every receiver simplersp supports, without opening any. Throws Refused */
    virtual std::vector<Found> list() = 0;

    /* Whether a receiver could be opened, without a word to one that is in use. Fills in the
       serial of a free one that does not tell it by itself */
    virtual State look(Found &receiver) = 0;

    /* Opens it with the bias-T off. Throws Refused. Called from several threads at once */
    virtual std::unique_ptr<Radio> open(const Found &receiver) = 0;

    /* How much longer than usual closing a receiver may take. Known after start() */
    virtual std::chrono::milliseconds slow_close() const { return std::chrono::milliseconds(0); }
};

/* The one on libmirisdr */
std::unique_ptr<Usb> real_usb();

} // namespace simplersp

#endif

/* SPDX-License-Identifier: GPL-2.0-or-later */

#include <chrono>
#include <cstdlib>
#include <cstring>
#include <thread>

#include <libusb.h>

#include "mirisdr.h"
#include "refused.h"
#include "usb.h"

namespace simplersp {

namespace {

/* Another program may hold a receiver for some 10 ms while it lists. One that streams holds
   it for good, and each of those costs a listing this long */
constexpr std::chrono::milliseconds look_wait{50};
constexpr std::chrono::milliseconds look_step{2};

/* Back to its ROM, a receiver leaves the USB and comes back. libmirisdr waits for that:
   about a second, more on a slow system */
constexpr std::chrono::milliseconds rom_close{4000};

/* After a listing has claimed a receiver and let go, the system can show it as taken for a
   moment more */
constexpr std::chrono::milliseconds let_go_wait{300};
constexpr std::chrono::milliseconds let_go_step{10};

/* A receiver without a USB configuration that still has none after this long is not on its
   way in or out: it sits there, as macOS leaves one that nobody has opened yet */
constexpr std::chrono::milliseconds unconfigured_wait{20};

/* By libmirisdr's name for the board. Those not here are other makes, or have no number in
   SDRplay's API */
unsigned char model_of(const char *product)
{
    static const struct { const char *product; unsigned char model; } models[] = {
        {"MSi2500", SDRPLAY_RSP1_ID},
        {"RSP1A",   SDRPLAY_RSP1A_ID},
        {"RSP1B",   SDRPLAY_RSP1B_ID},
        {"RSP2",    SDRPLAY_RSP2_ID},
        {"RSPduo",  SDRPLAY_RSPduo_ID},
        {"RSPdx",   SDRPLAY_RSPdx_ID},
        {"RSPdxR2", SDRPLAY_RSPdxR2_ID},
    };

    if (product)
        for (const auto &m : models)
            if (!std::strcmp(m.product, product)) return m.model;
    return 0;
}

/* As libmirisdr writes it */
std::string port_of(libusb_device *d)
{
    uint8_t ports[16];
    const int n = libusb_get_port_numbers(d, ports, sizeof ports);
    std::string s = std::to_string(libusb_get_bus_number(d));

    for (int i = 0; i < n; i++) s += (i ? "." : ":") + std::to_string(ports[i]);
    return s;
}

class RealRadio : public Radio {
public:
    explicit RealRadio(mirisdr_dev_t *dev) : dev_(dev) {}
    /* libmirisdr switches the bias-T and the amplifiers off as it closes */
    ~RealRadio() override { mirisdr_close(dev_); }
    RealRadio(const RealRadio &) = delete;
    RealRadio &operator=(const RealRadio &) = delete;

    mirisdr_dev_t *device() const override { return dev_; }
    int set_stream(const mirisdr_stream_config_t &stream) override { return mirisdr_set_stream(dev_, &stream, nullptr); }
    int tune(int tuner, const mirisdr_tune_config_t &tune) override
    {
        return mirisdr_tune(dev_, tuner, &tune, nullptr);
    }
    int watch(mirisdr_change_cb_t changed, void *context) override
    {
        return mirisdr_set_change_callback(dev_, changed, context);
    }
    int run(mirisdr_read_async_cb_t samples, void *context) override
    {
        /* buffers as they come from the USB, so nothing waits for one to fill */
        return mirisdr_read_async(dev_, samples, context, 0, 0);
    }
    void cancel() override { (void) mirisdr_cancel_async(dev_); }

private:
    mirisdr_dev_t *dev_;
};

class RealUsb : public Usb {
public:
    /* libmirisdr has a context for each receiver and each listing. libusb on macOS can hang
       when its last one closes while a receiver leaves the USB, as loading the firmware makes
       it do. With one more open here, libmirisdr's is never the last */
    void start() override
    {
        if (libusb_init(&ctx_) < 0) {
            ctx_ = nullptr;
            REFUSE(sdrplay_api_Fail, "libusb does not start");
        }

        /* 4.17: read here, so a program can set it before sdrplay_api_Open() */
        const char *const v = std::getenv("SIMPLERSP_ROM_ON_CLOSE");

        rom_on_close_ = v && v[0] == '1' && !v[1];
    }

    std::chrono::milliseconds slow_close() const override
    {
        return rom_on_close_ ? rom_close : std::chrono::milliseconds(0);
    }

    void stop() override
    {
        if (ctx_) libusb_exit(ctx_);
        ctx_ = nullptr;
    }

    std::vector<Found> list() override
    {
        std::vector<mirisdr_receiver_t> all;
        std::vector<Found> found;
        int n;

        /* more may be plugged in between the two calls */
        while ((n = mirisdr_list_receivers(nullptr, nullptr, all.data(), static_cast<int>(all.size())))
               > static_cast<int>(all.size()))
            all.resize(static_cast<size_t>(n));
        if (n < 0) REFUSE(sdrplay_api_Fail, "the USB devices cannot be listed");
        all.resize(static_cast<size_t>(n));

        for (const mirisdr_receiver_t &r : all) {
            Found f;

            if (!(f.model = model_of(r.product))) continue;
            f.port = r.usb_port;
            f.serial = r.serial;
            found.push_back(f);
        }
        return found;
    }

    State look(Found &receiver) override
    {
        const State state = claim(receiver.port);

        if (state == State::free && receiver.serial.empty()) {
            mirisdr_list_config_t cfg;
            mirisdr_receiver_t r;

            mirisdr_list_config_default(&cfg);
            cfg.usb_port = receiver.port.c_str();
            cfg.flags = MIRISDR_LIST_PROBE_SERIAL;
            if (mirisdr_list_receivers_ex(&cfg, &r, 1) == 1) receiver.serial = r.serial;
        }
        return state;
    }

    std::unique_ptr<Radio> open(const Found &receiver) override
    {
        mirisdr_open_config_t cfg;
        mirisdr_dev_t *dev = nullptr;

        mirisdr_open_config_default(&cfg);
        cfg.usb_port = receiver.port.c_str();
        if (!receiver.serial.empty()) {
            cfg.serial = receiver.serial.c_str();
            cfg.flags = MIRISDR_OPEN_PROBE_SERIAL;
        }
        /* SDRplay's service wants a receiver as it comes from the factory. The close then
           takes a second longer, and so does the next open */
        if (rom_on_close_) cfg.flags |= MIRISDR_OPEN_ROM_ON_CLOSE;
        let_go(receiver.port);
        if (mirisdr_open_ex(&dev, &cfg) != 0 || !dev)
            REFUSE(sdrplay_api_Fail, "the receiver does not open. libmirisdr gives the reason on standard error");

        std::unique_ptr<Radio> radio(new RealRadio(dev));

        if (model_of(mirisdr_get_board_name(dev)) != receiver.model)
            REFUSE(sdrplay_api_Fail, "another receiver has taken its place on the USB");
        /* a program that crashed may have left it on */
        if (mirisdr_set_bias(dev, 0) != 0) REFUSE(sdrplay_api_HwError, "the bias-T cannot be switched off");
        return radio;
    }

private:
    /* libmirisdr takes a receiver that still shows as taken for one with Linux's driver on
       it, and says so on standard error, which worries people. So give the system a moment.
       Where that driver is real, it stays, and so does the message */
    void let_go(const std::string &port)
    {
#ifndef DETACH_KERNEL_DRIVER
        const auto until = std::chrono::steady_clock::now() + let_go_wait;

        while (taken(port) && std::chrono::steady_clock::now() < until) std::this_thread::sleep_for(let_go_step);
#else
        (void) port;
#endif
    }

    bool taken(const std::string &port)
    {
        libusb_device **all;
        const ssize_t n = libusb_get_device_list(ctx_, &all);
        bool is = false;

        if (n < 0) return false;
        for (ssize_t i = 0; i < n; i++) {
            libusb_device_descriptor d;
            libusb_device_handle *h;

            if (libusb_get_device_descriptor(all[i], &d) < 0 || !mirisdr_device_known(d.idVendor, d.idProduct)
                || port_of(all[i]) != port)
                continue;
            if (libusb_open(all[i], &h) == 0) {
                is = libusb_kernel_driver_active(h, 0) == 1;
                libusb_close(h);
            }
            break;
        }
        libusb_free_device_list(all, 1);
        return is;
    }

    State claim(const std::string &port)
    {
        libusb_device **all;
        const ssize_t n = libusb_get_device_list(ctx_, &all);
        State state = State::gone;

        if (n < 0) return state;
        for (ssize_t i = 0; i < n; i++) {
            libusb_device_descriptor d;

            if (libusb_get_device_descriptor(all[i], &d) < 0 || !mirisdr_device_known(d.idVendor, d.idProduct)
                || port_of(all[i]) != port)
                continue;
            state = claim(all[i]);
            break;
        }
        libusb_free_device_list(all, 1);
        return state;
    }

    static State claim(libusb_device *d)
    {
        const auto until = std::chrono::steady_clock::now() + look_wait;
        State state;

        while ((state = claim_once(d)) == State::busy && std::chrono::steady_clock::now() < until)
            std::this_thread::sleep_for(look_step);
        return state;
    }

    static State claim_once(libusb_device *d)
    {
        libusb_device_handle *h;
        int r = libusb_open(d, &h);

        if (r < 0) return state_of(r);
#ifdef DETACH_KERNEL_DRIVER
        /* Linux's own driver, which libmirisdr sends away when it opens the receiver */
        if (libusb_kernel_driver_active(h, 0) == 1) {
            libusb_close(h);
            return State::free;
        }
#endif
        /* A claim is a matter between this program and the system: the receiver hears nothing.
           Only, without a configuration libusb may set one for it, so there is no claim then.
           macOS gives a receiver no configuration until a program opens it: fresh from the
           plug, or back on its ROM. No program can be using one in that state, so it is free.
           Linux and Windows configure it within milliseconds, hence the second look */
        int configuration = 0;

        if (libusb_get_configuration(h, &configuration) < 0) {
            libusb_close(h);
            return State::gone;
        }
        if (configuration == 0) {
            std::this_thread::sleep_for(unconfigured_wait);
            if (libusb_get_configuration(h, &configuration) < 0) {
                libusb_close(h);
                return State::gone;
            }
            if (configuration == 0) {
                libusb_close(h);
                return State::free;
            }
        }
        r = libusb_claim_interface(h, 0);
        if (r == 0) libusb_release_interface(h, 0);
        libusb_close(h);
        return r < 0 ? state_of(r) : State::free;
    }

    static State state_of(int error)
    {
#if defined(_WIN32) || defined(__APPLE__)
        /* How Windows and macOS say that another program has it: neither keeps a user from
           a USB device. On macOS that is what SDRplay's service streaming it looks like
           (test report 3, T8b) */
        if (error == LIBUSB_ERROR_ACCESS) return State::busy;
#endif
        if (error == LIBUSB_ERROR_BUSY) return State::busy;
        return error == LIBUSB_ERROR_ACCESS ? State::denied : State::gone;
    }

    libusb_context *ctx_ = nullptr;
    bool rom_on_close_ = false;
};

} // namespace

std::unique_ptr<Usb> real_usb()
{
    return std::unique_ptr<Usb>(new RealUsb);
}

} // namespace simplersp

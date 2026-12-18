/*
 * The 20 functions a program calls. They check the order of calls and the arguments, and
 * keep every exception inside.
 *
 * SPDX-License-Identifier: GPL-2.0-or-later
 */

/* The only names visible outside. The rest is built with -fvisibility=hidden */
#if defined(__GNUC__) && !defined(_WIN32)
#pragma GCC visibility push(default)
#include "sdrplay_api.h"
#pragma GCC visibility pop
#endif

#include <cstring>
#include <exception>
#include <memory>
#include <new>

#include "abi_checks.h"
#include "library.h"
#include "sdrplay_api.h"

namespace {

using namespace simplersp;

Library &library()
{
    return Library::get();
}

/* One call of a function */
class Call {
public:
    explicit Call(const char *function) : function_(function) {}

    /* These refuse by throwing */
    void need_open() const
    {
        if (!library().is_open()) REFUSE(sdrplay_api_Fail, "sdrplay_api_Open() has to come first");
    }

    static void need(const void *argument, const char *name)
    {
        if (!argument) REFUSE(sdrplay_api_InvalidParam, std::string("the argument ") + name + " is NULL");
    }

    /* From here on, an error of this call is the receiver's too */
    Receiver &need_selected(HANDLE dev)
    {
        receiver_ = library().find(dev);
        if (!receiver_) REFUSE(sdrplay_api_NotInitialised, "no receiver is selected under this handle");
        return *receiver_;
    }

    sdrplay_api_ErrT failed(sdrplay_api_ErrT err, const char *file, int line, const char *message)
    {
        library().error.set(file, function_, line, message);
        if (receiver_) receiver_->error().set(file, function_, line, message);
        library().log.write(sdrplay_api_DbgLvl_Error, function_, message);
        return err;
    }

private:
    const char *function_;
    std::shared_ptr<Receiver> receiver_;
};

/* Runs the body of a function. What it throws becomes the error code */
template <typename Body> sdrplay_api_ErrT call(const char *function, Body body) noexcept
{
    Call c(function);

    try {
        try {
            body(c);
            return sdrplay_api_Success;
        } catch (const Refused &e) {
            return c.failed(e.err, e.file, e.line, e.message.c_str());
        } catch (const std::bad_alloc &) {
            return c.failed(sdrplay_api_OutOfMemError, __FILE__, __LINE__, "out of memory");
        } catch (const std::exception &e) {
            return c.failed(sdrplay_api_Fail, __FILE__, __LINE__, e.what());
        }
    } catch (...) {
        return sdrplay_api_Fail;
    }
}

/* A C program can put any number in an enum. Reading one C++ does not know as that enum
   is undefined, so it is read as the number it is */
template <typename E> int raw(const E &e)
{
    int v;

    static_assert(sizeof v == sizeof e, "the interface's enums are ints");
    std::memcpy(&v, &e, sizeof v);
    return v;
}

/* The pointer a program gets has to stay good without a lock and without a call to free
   it. Each thread has its own, so one's error does not change under another's eyes */
sdrplay_api_ErrorInfoT &reported()
{
    static thread_local sdrplay_api_ErrorInfoT info;
    return info;
}

} // namespace

#define NEED(argument) Call::need((argument), #argument)

extern "C" {

sdrplay_api_ErrT SIMPLERSP_CALL sdrplay_api_Open(void)
{
    return call(__func__, [](Call &) { library().open(); });
}

sdrplay_api_ErrT SIMPLERSP_CALL sdrplay_api_Close(void)
{
    return call(__func__, [](Call &) { library().close(); });
}

sdrplay_api_ErrT SIMPLERSP_CALL sdrplay_api_ApiVersion(float *apiVer)
{
    return call(__func__, [&](Call &c) {
        c.need_open();
        NEED(apiVer);
        *apiVer = SDRPLAY_API_VERSION;
    });
}

sdrplay_api_ErrT SIMPLERSP_CALL sdrplay_api_LockDeviceApi(void)
{
    return call(__func__, [](Call &c) {
        c.need_open();
        library().lock_api();
    });
}

sdrplay_api_ErrT SIMPLERSP_CALL sdrplay_api_UnlockDeviceApi(void)
{
    return call(__func__, [](Call &c) {
        c.need_open();
        library().unlock_api();
    });
}

sdrplay_api_ErrT SIMPLERSP_CALL sdrplay_api_GetDevices(sdrplay_api_DeviceT *devices, unsigned int *numDevs,
                                                       unsigned int maxDevs)
{
    return call(__func__, [&](Call &c) {
        /* for programs that go by the number alone */
        if (numDevs) *numDevs = 0;
        c.need_open();
        NEED(devices);
        NEED(numDevs);
        for (const sdrplay_api_DeviceT &d : library().list()) {
            if (*numDevs == maxDevs) break;
            devices[(*numDevs)++] = d;
        }
    });
}

sdrplay_api_ErrT SIMPLERSP_CALL sdrplay_api_SelectDevice(sdrplay_api_DeviceT *device)
{
    return call(__func__, [&](Call &c) {
        c.need_open();
        NEED(device);
        library().select(*device);
    });
}

sdrplay_api_ErrT SIMPLERSP_CALL sdrplay_api_ReleaseDevice(sdrplay_api_DeviceT *device)
{
    return call(__func__, [&](Call &c) {
        c.need_open();
        NEED(device);
        library().release(device->dev);
        device->dev = nullptr;
    });
}

const char *SIMPLERSP_CALL sdrplay_api_GetErrorString(sdrplay_api_ErrT err)
{
    return error_string(raw(err));
}

/* These two are for after a failure, so they work whether the library is open or not.
   Without a selected receiver there are only the library's own errors. That covers a
   SelectDevice that failed, whose device has no handle yet */
sdrplay_api_ErrorInfoT *SIMPLERSP_CALL sdrplay_api_GetLastError(sdrplay_api_DeviceT *device)
{
    try {
        const std::shared_ptr<Receiver> r = device ? library().find(device->dev) : nullptr;

        (r ? r->error() : library().error).get(reported(), nullptr);
    } catch (...) {
        /* what was there before is as good as anything */
    }
    return &reported();
}

sdrplay_api_ErrorInfoT *SIMPLERSP_CALL sdrplay_api_GetLastErrorByType(sdrplay_api_DeviceT *device, int type,
                                                                      unsigned long long *time)
{
    enum { of_library = 0, of_receiver = 1 }; /* 2 and 3 are the service's, which does not exist here */

    if (time) *time = 0;
    try {
        if (type == of_library) return library().error.get(reported(), time) ? &reported() : nullptr;
        if (type == of_receiver && device) {
            const std::shared_ptr<Receiver> r = library().find(device->dev);

            if (r && r->error().get(reported(), time)) return &reported();
        }
    } catch (...) {
        /* no error to tell of */
    }
    return nullptr;
}

sdrplay_api_ErrT SIMPLERSP_CALL sdrplay_api_DisableHeartbeat(void)
{
    return call(__func__, [](Call &c) { c.need_open(); });
}

sdrplay_api_ErrT SIMPLERSP_CALL sdrplay_api_DebugEnable(HANDLE dev, sdrplay_api_DbgLvl_t enable)
{
    return call(__func__, [&](Call &c) {
        c.need_open();
        if (dev) c.need_selected(dev);
        if (!Log::valid(raw(enable))) REFUSE(sdrplay_api_InvalidParam, "there is no such debug level");
        library().log.set(enable);
    });
}

sdrplay_api_ErrT SIMPLERSP_CALL sdrplay_api_GetDeviceParams(HANDLE dev, sdrplay_api_DeviceParamsT **deviceParams)
{
    return call(__func__, [&](Call &c) {
        /* for programs that go by the pointer alone */
        if (deviceParams) *deviceParams = nullptr;
        c.need_open();
        NEED(deviceParams);
        *deviceParams = c.need_selected(dev).parameters().for_program();
    });
}

sdrplay_api_ErrT SIMPLERSP_CALL sdrplay_api_Init(HANDLE dev, sdrplay_api_CallbackFnsT *callbackFns, void *cbContext)
{
    return call(__func__, [&](Call &c) {
        c.need_open();
        NEED(callbackFns);
        c.need_selected(dev).init(*callbackFns, cbContext);
    });
}

sdrplay_api_ErrT SIMPLERSP_CALL sdrplay_api_Uninit(HANDLE dev)
{
    return call(__func__, [&](Call &c) {
        c.need_open();
        c.need_selected(dev).uninit();
    });
}

sdrplay_api_ErrT SIMPLERSP_CALL sdrplay_api_Update(HANDLE dev, sdrplay_api_TunerSelectT tuner,
                                                   sdrplay_api_ReasonForUpdateT reasonForUpdate,
                                                   sdrplay_api_ReasonForUpdateExtension1T reasonForUpdateExt1)
{
    return call(__func__, [&](Call &c) {
        c.need_open();
        c.need_selected(dev).update(raw(tuner), static_cast<uint32_t>(raw(reasonForUpdate)),
                                    static_cast<uint32_t>(raw(reasonForUpdateExt1)));
    });
}

sdrplay_api_ErrT SIMPLERSP_CALL sdrplay_api_SwapRspDuoActiveTuner(HANDLE dev, sdrplay_api_TunerSelectT *currentTuner,
                                                                  sdrplay_api_RspDuo_AmPortSelectT tuner1AmPortSel)
{
    return call(__func__, [&](Call &c) {
        c.need_open();
        NEED(currentTuner);

        Receiver &r = c.need_selected(dev);

        if (r.found().model != SDRPLAY_RSPduo_ID) REFUSE(sdrplay_api_InvalidParam, "only the RSPduo has two tuners");
        if (raw(tuner1AmPortSel) != sdrplay_api_RspDuo_AMPORT_1 && raw(tuner1AmPortSel) != sdrplay_api_RspDuo_AMPORT_2)
            REFUSE(sdrplay_api_OutOfRange, "tuner1AmPortSel is neither port");

        const int to = r.tuner() ? 0 : 1;

        r.swap(to, [&](sdrplay_api_DeviceParamsT &p) {
            /* the Hi-Z input is tuner 1's alone, and its bias-T tuner 2's */
            if (to == 0) {
                p.rxChannelA->rspDuoTunerParams.tuner1AmPortSel = tuner1AmPortSel;
                p.rxChannelA->rspDuoTunerParams.biasTEnable = 0;
            }
        });
        *currentTuner = to ? sdrplay_api_Tuner_B : sdrplay_api_Tuner_A;
    });
}

sdrplay_api_ErrT SIMPLERSP_CALL sdrplay_api_SwapRspDuoDualTunerModeSampleRate(HANDLE dev, double *currentSampleRate,
                                                                              double newSampleRate)
{
    return call(__func__, [&](Call &c) {
        c.need_open();
        NEED(currentSampleRate);
        c.need_selected(dev);
        (void) newSampleRate;
        /* S62 */
        REFUSE(sdrplay_api_InvalidParam, "only in dual tuner or master and slave mode, which are not offered");
    });
}

sdrplay_api_ErrT SIMPLERSP_CALL sdrplay_api_SwapRspDuoMode(sdrplay_api_DeviceT *currDevice,
                                                           sdrplay_api_DeviceParamsT **deviceParams,
                                                           sdrplay_api_RspDuoModeT rspDuoMode, double sampleRate,
                                                           sdrplay_api_TunerSelectT tuner, sdrplay_api_Bw_MHzT bwType,
                                                           sdrplay_api_If_kHzT ifType,
                                                           sdrplay_api_RspDuo_AmPortSelectT tuner1AmPortSel)
{
    return call(__func__, [&](Call &c) {
        c.need_open();
        NEED(currDevice);
        NEED(deviceParams);
        Receiver &r = c.need_selected(currDevice->dev);

        if (r.found().model != SDRPLAY_RSPduo_ID) REFUSE(sdrplay_api_InvalidParam, "only the RSPduo has modes");
        /* 2.5 */
        if (raw(rspDuoMode) != sdrplay_api_RspDuoMode_Single_Tuner)
            REFUSE(sdrplay_api_InvalidMode, "only single tuner mode is available");
        if (raw(tuner) != sdrplay_api_Tuner_A && raw(tuner) != sdrplay_api_Tuner_B)
            REFUSE(sdrplay_api_InvalidParam, "single tuner mode takes tuner A or B");
        if (raw(tuner1AmPortSel) != sdrplay_api_RspDuo_AMPORT_1 && raw(tuner1AmPortSel) != sdrplay_api_RspDuo_AMPORT_2)
            REFUSE(sdrplay_api_OutOfRange, "tuner1AmPortSel is neither port");

        const int to = raw(tuner) == sdrplay_api_Tuner_B ? 1 : 0;

        /* values out of range are found by the Init inside, which then goes back */
        r.swap(to, [&](sdrplay_api_DeviceParamsT &p) {
            sdrplay_api_RxChannelParamsT &channel = to ? *p.rxChannelB : *p.rxChannelA;

            p.devParams->fsFreq.fsHz = sampleRate;
            channel.tunerParams.bwType = bwType;
            channel.tunerParams.ifType = ifType;
            if (to == 0) {
                channel.rspDuoTunerParams.tuner1AmPortSel = tuner1AmPortSel;
                channel.rspDuoTunerParams.biasTEnable = 0;
            }
        });
        currDevice->tuner = tuner;
        currDevice->rspDuoMode = rspDuoMode;
        *deviceParams = r.parameters().for_program();
    });
}

} // extern "C"

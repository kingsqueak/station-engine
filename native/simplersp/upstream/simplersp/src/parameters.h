/*
 * The parameter structures a program gets from sdrplay_api_GetDeviceParams().
 *
 * SPDX-License-Identifier: GPL-2.0-or-later
 */

#ifndef SIMPLERSP_PARAMETERS_H
#define SIMPLERSP_PARAMETERS_H

#include "sdrplay_api.h"

namespace simplersp {

/* With SDRplay's defaults. Not to be copied: the structures point at each other, and the
   program holds pointers to them */
class Parameters {
public:
    explicit Parameters(unsigned char model);
    Parameters(const Parameters &) = delete;
    Parameters &operator=(const Parameters &) = delete;

    sdrplay_api_DeviceParamsT *for_program() { return &all_; }

private:
    sdrplay_api_DevParamsT device_;
    sdrplay_api_RxChannelParamsT channels_[SDRPLAY_MAX_TUNERS_PER_DEVICE];
    sdrplay_api_DeviceParamsT all_;
};

} // namespace simplersp

#endif

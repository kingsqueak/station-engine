/*
 * The exception that carries an error code to the program's call.
 *
 * SPDX-License-Identifier: GPL-2.0-or-later
 */

#ifndef SIMPLERSP_REFUSED_H
#define SIMPLERSP_REFUSED_H

#include <string>

#include "sdrplay_api.h"

namespace simplersp {

struct Refused {
    sdrplay_api_ErrT err;
    std::string message;
    const char *file;
    int line;
};

} // namespace simplersp

#define REFUSE(err, message) throw ::simplersp::Refused{(err), (message), __FILE__, __LINE__}

#endif

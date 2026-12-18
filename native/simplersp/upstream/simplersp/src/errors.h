/*
 * What went wrong last, and logging.
 *
 * SPDX-License-Identifier: GPL-2.0-or-later
 */

#ifndef SIMPLERSP_ERRORS_H
#define SIMPLERSP_ERRORS_H

#include <atomic>
#include <mutex>

#include "sdrplay_api.h"

namespace simplersp {

/* The last failure of the library or of one receiver */
class ErrorRecord {
public:
    void set(const char *file, const char *function, int line, const char *message);
    void clear();

    /* A copy for the program: false, and an empty one, when nothing has failed */
    bool get(sdrplay_api_ErrorInfoT &out, unsigned long long *time) const;

private:
    mutable std::mutex mutex_;
    sdrplay_api_ErrorInfoT info_ = {};
    unsigned long long time_ = 0; /* ms since 1970 */
    bool any_ = false;
};

/* Standard error, by level. Off until a program asks for it */
class Log {
public:
    static bool valid(int level);
    void set(sdrplay_api_DbgLvl_t level) { level_ = level; }
    void write(sdrplay_api_DbgLvl_t kind, const char *function, const char *message) const;

private:
    std::atomic<int> level_{sdrplay_api_DbgLvl_Disable};
};

const char *error_string(int err);

} // namespace simplersp

#endif

/* SPDX-License-Identifier: GPL-2.0-or-later */

#include "errors.h"

#include <chrono>
#include <cstdio>
#include <cstring>

namespace simplersp {

namespace {

template <size_t N> void copy_text(char (&to)[N], const char *from)
{
    std::snprintf(to, N, "%s", from ? from : "");
}

/* The build machine's folders are nobody's business */
const char *base_name(const char *path)
{
    const char *base = path;

    for (const char *c = path; *c; c++)
        if (*c == '/' || *c == '\\') base = c + 1;
    return base;
}

/* The levels' numbers are in no useful order */
int severity(int level)
{
    switch (level) {
    case sdrplay_api_DbgLvl_Verbose: return 1;
    case sdrplay_api_DbgLvl_Warning: return 2;
    case sdrplay_api_DbgLvl_Error:   return 3;
    case sdrplay_api_DbgLvl_Message: return 4;
    default:                         return 0;
    }
}

} // namespace

void ErrorRecord::set(const char *file, const char *function, int line, const char *message)
{
    using namespace std::chrono;
    std::lock_guard<std::mutex> lock(mutex_);

    copy_text(info_.file, base_name(file));
    copy_text(info_.function, function);
    copy_text(info_.message, message);
    info_.line = line;
    time_ = static_cast<unsigned long long>(
        duration_cast<milliseconds>(system_clock::now().time_since_epoch()).count());
    any_ = true;
}

void ErrorRecord::clear()
{
    std::lock_guard<std::mutex> lock(mutex_);

    info_ = {};
    time_ = 0;
    any_ = false;
}

bool ErrorRecord::get(sdrplay_api_ErrorInfoT &out, unsigned long long *time) const
{
    std::lock_guard<std::mutex> lock(mutex_);

    out = info_;
    if (time) *time = time_;
    return any_;
}

bool Log::valid(int level)
{
    return level == sdrplay_api_DbgLvl_Disable || severity(level) > 0;
}

void Log::write(sdrplay_api_DbgLvl_t kind, const char *function, const char *message) const
{
    const int level = level_;

    if (level == sdrplay_api_DbgLvl_Disable || severity(kind) < severity(level)) return;
    std::fprintf(stderr, "simplersp: %s: %s\n", function, message);
}

const char *error_string(int err)
{
    switch (err) {
    case sdrplay_api_Success:               return "No error";
    case sdrplay_api_Fail:                  return "The call failed";
    case sdrplay_api_InvalidParam:          return "An argument is missing or makes no sense here";
    case sdrplay_api_OutOfRange:            return "A setting is outside what the receiver can do";
    case sdrplay_api_GainUpdateError:       return "The gain could not be changed";
    case sdrplay_api_RfUpdateError:         return "The frequency could not be changed";
    case sdrplay_api_FsUpdateError:         return "The sample rate could not be changed";
    case sdrplay_api_HwError:               return "The receiver did not do as told";
    case sdrplay_api_AliasingError:         return "These settings would fold other signals into the band";
    case sdrplay_api_AlreadyInitialised:    return "The stream is running already";
    case sdrplay_api_NotInitialised:        return "No receiver is selected, or its stream is not running";
    case sdrplay_api_NotEnabled:            return "This library does not provide that feature";
    case sdrplay_api_HwVerError:            return "This model of receiver is not known";
    case sdrplay_api_OutOfMemError:         return "Out of memory";
    case sdrplay_api_ServiceNotResponding:  return "The background service does not answer";
    case sdrplay_api_StartPending:          return "The start waits for the other program on this receiver";
    case sdrplay_api_StopPending:           return "The stop waits for the other program on this receiver";
    case sdrplay_api_InvalidMode:           return "This RSPduo mode is not available";
    case sdrplay_api_FailedVerification1:   return "Check 1 of the receiver failed";
    case sdrplay_api_FailedVerification2:   return "Check 2 of the receiver failed";
    case sdrplay_api_FailedVerification3:   return "Check 3 of the receiver failed";
    case sdrplay_api_FailedVerification4:   return "Check 4 of the receiver failed";
    case sdrplay_api_FailedVerification5:   return "Check 5 of the receiver failed";
    case sdrplay_api_FailedVerification6:   return "Check 6 of the receiver failed";
    case sdrplay_api_InvalidServiceVersion: return "The background service has another version";
    default:                                return "Unknown error code";
    }
}

} // namespace simplersp

/*
 * Locks between programs. The system drops them when a program ends, however it ends.
 *
 * SPDX-License-Identifier: GPL-2.0-or-later
 */

#ifndef SIMPLERSP_LOCKS_H
#define SIMPLERSP_LOCKS_H

#include <memory>
#include <string>

namespace simplersp {

class ProcessLock {
public:
    enum class Result {
        held,       /* by this object, until it is destroyed */
        elsewhere,  /* by another program, or another object here */
        impossible  /* the system does not let us make the lock */
    };

    /* What the names of the library's own locks begin with. On macOS and Linux a name is a
       path: /tmp and not TMPDIR, which on macOS is each user's own */
#ifdef _WIN32
    static constexpr const char *default_prefix = "Global\\simplersp-";
#else
    static constexpr const char *default_prefix = "/tmp/simplersp-";
#endif

    /* Does not wait */
    static Result take(const std::string &name, std::unique_ptr<ProcessLock> &lock);

    ~ProcessLock();
    ProcessLock(const ProcessLock &) = delete;
    ProcessLock &operator=(const ProcessLock &) = delete;

private:
#ifdef _WIN32
    using Native = void *;
#else
    using Native = int;
#endif
    explicit ProcessLock(Native native) : native_(native) {}
    Native native_;
};

} // namespace simplersp

#endif

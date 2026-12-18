/* SPDX-License-Identifier: GPL-2.0-or-later */

#include "locks.h"

#ifdef _WIN32
#define WIN32_LEAN_AND_MEAN
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>
#else
#include <atomic>
#include <cerrno>
#include <fcntl.h>
#include <sys/file.h>
#include <sys/stat.h>
#include <unistd.h>
#endif

namespace simplersp {

#ifdef _WIN32

/* An event that exists is a lock that is held. A mutex would belong to one thread and go
   with it, while a program may lock in one thread and unlock in another */
ProcessLock::Result ProcessLock::take(const std::string &name, std::unique_ptr<ProcessLock> &lock)
{
    const HANDLE h = CreateEventA(nullptr, TRUE, FALSE, name.c_str());
    const DWORD error = GetLastError();

    /* another user's is there, but not for us to open */
    if (!h) return error == ERROR_ACCESS_DENIED ? Result::elsewhere : Result::impossible;
    if (error == ERROR_ALREADY_EXISTS) {
        CloseHandle(h);
        return Result::elsewhere;
    }
    lock.reset(new ProcessLock(h));
    return Result::held;
}

ProcessLock::~ProcessLock()
{
    CloseHandle(native_);
}

#else

namespace {

/* Read only will do for a lock, so the file can be another user's */
int open_existing(const std::string &path)
{
    const int fd = open(path.c_str(), O_RDONLY | O_CLOEXEC | O_NOFOLLOW | O_NONBLOCK);
    struct stat s;

    /* anyone can put anything in /tmp */
    if (fd >= 0 && (fstat(fd, &s) != 0 || !S_ISREG(s.st_mode))) {
        close(fd);
        errno = EINVAL;
        return -1;
    }
    return fd;
}

/* Makes it under another name first. It gets the real one when every user can open it,
   whatever this one's umask is, and not if another program was quicker */
bool make_file(const std::string &path)
{
    static std::atomic<unsigned int> number{0};
    const std::string draft = path + "." + std::to_string(getpid()) + "." + std::to_string(number++);
    const int fd = open(draft.c_str(), O_RDONLY | O_CREAT | O_EXCL | O_CLOEXEC | O_NOFOLLOW, 0644);
    bool made;

    if (fd < 0) return false;
    made = fchmod(fd, 0644) == 0 && (link(draft.c_str(), path.c_str()) == 0 || errno == EEXIST);
    unlink(draft.c_str());
    close(fd);
    return made;
}

} // namespace

ProcessLock::Result ProcessLock::take(const std::string &name, std::unique_ptr<ProcessLock> &lock)
{
    const std::string path = name + ".lock";

    /* The file stays after use: deleting it would let two programs lock two files of the
       same name */
    for (int i = 0; i < 100; i++) {
        const int fd = open_existing(path);
        struct stat ours, now;
        int r;

        if (fd < 0) {
            if (errno != ENOENT || !make_file(path)) return Result::impossible;
            continue;
        }
        while ((r = flock(fd, LOCK_EX | LOCK_NB)) < 0 && errno == EINTR) {}
        if (r < 0) {
            const bool held = errno == EWOULDBLOCK;

            close(fd);
            return held ? Result::elsewhere : Result::impossible;
        }
        /* the system clears /tmp now and then: a lock on a file that is gone is none */
        if (fstat(fd, &ours) == 0 && lstat(path.c_str(), &now) == 0 && ours.st_ino == now.st_ino
            && ours.st_dev == now.st_dev) {
            lock.reset(new ProcessLock(fd));
            return Result::held;
        }
        close(fd);
    }
    return Result::impossible;
}

ProcessLock::~ProcessLock()
{
    close(native_);
}

#endif

} // namespace simplersp

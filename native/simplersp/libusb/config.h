/* SPDX-License-Identifier: GPL-3.0-or-later
   SPDX-FileCopyrightText: 2026 KC2RGW Chris
   libusb's configuration, in place of the one its configure would write: macOS, and Windows with MinGW. */
#define ENABLE_LOGGING 1
#define PRINTF_FORMAT(a, b) __attribute__ ((__format__ (__printf__, a, b)))
#define _GNU_SOURCE 1
#define HAVE_SYS_TIME_H 1
#ifdef _WIN32
#define DEFAULT_VISIBILITY
#define PLATFORM_WINDOWS 1
#define HAVE_STRUCT_TIMESPEC 1
#else
#define DEFAULT_VISIBILITY __attribute__ ((visibility ("default")))
#define PLATFORM_POSIX 1
#define HAVE_NFDS_T 1
#define HAVE_PTHREAD_THREADID_NP 1
#endif

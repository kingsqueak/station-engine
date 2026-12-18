#!/bin/sh
# SPDX-License-Identifier: GPL-3.0-or-later
# SPDX-FileCopyrightText: 2026 KC2RGW Chris
# Take simplersp's source anew from a clone of https://github.com/kingsqueak/simplersp, at the commit checked out there:
#   native/simplersp/update.sh <clone>
# Only the files the library is built from. Afterwards: the commit in SOURCE, build.sh, the tests.
set -eu
from=$(cd "$1" && pwd)
cd "$(dirname "$0")"
[ -z "$(git -C "$from" status --porcelain --untracked-files=no)" ] || { echo "$from has changes that are not committed" >&2; exit 1; }
rm -rf upstream
mkdir -p upstream
# libmirisdr.c includes the core's other C files. Its programs, tests and SoapySDR module are left out.
git -C "$from" archive HEAD COPYING include src simplersp/include simplersp/src | tar -xf - -C upstream
cd upstream
rm -rf src/soapy src/getopt src/miri_*.c src/miri_*.cpp src/miri_*.h src/Makefile* src/CMakeLists.txt include/CMakeLists.txt src/libusb.h.*
git -C "$from" log -1 --format='simplersp %H, %cd' --date=short

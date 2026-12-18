#!/bin/sh
# SPDX-License-Identifier: GPL-3.0-or-later
# SPDX-FileCopyrightText: 2026 KC2RGW Chris
# Build simplersp (GPL-2.0-or-later, in upstream/), the driver for SDRplay RSP receivers, into native/simplersp/out.
# See SOURCE. Its own build system is not used.
# macOS: one library for both Apple silicon and Intel. Windows: run in Git Bash with MinGW's gcc. Both have libusb
# (LGPL-2.1-or-later, in libusb/) inside.
# Linux: with the system's libusb (libusb-1.0-0-dev), which the packages depend on.
#
# Exported are the functions of the API only, so nothing in it meets librtlsdr's copy of libusb in the same program.
set -eu
cd "$(dirname "$0")"
mkdir -p out
OBJ=$(mktemp -d)
trap 'rm -rf "$OBJ"' EXIT
S=upstream/simplersp/src
U=libusb/libusb
FUNCTIONS="Open Close ApiVersion LockDeviceApi UnlockDeviceApi GetDevices SelectDevice ReleaseDevice
  GetErrorString GetLastError GetLastErrorByType DisableHeartbeat DebugEnable GetDeviceParams
  Init Uninit Update SwapRspDuoActiveTuner SwapRspDuoDualTunerModeSampleRate SwapRspDuoMode"
CORE="-O2 -std=gnu11 -w -Dmirisdr_STATIC -Iupstream/include"
CPP="-O2 -std=c++17 -Wall -Wextra -Dmirisdr_STATIC -Iupstream/include -Iupstream/simplersp/include -I$S"
USB="$U/core.c $U/descriptor.c $U/hotplug.c $U/io.c $U/strerror.c $U/sync.c"

# compile <compiler> <flags> <file>...: all at once, a failure of any ends the build
compile() {
  cc="$1" flags="$2"; shift 2
  pids=""
  for f in "$@"; do
    $cc $flags -c "$f" -o "$OBJ/$(basename "$f").o" &
    pids="$pids $!"
  done
  for p in $pids; do wait "$p"; done
}

case "$(uname -s)" in
  Darwin)
    export MACOSX_DEPLOYMENT_TARGET="${MACOSX_DEPLOYMENT_TARGET:-14.0}"
    ARCH="-arch arm64 -arch x86_64 -fvisibility=hidden"
    compile "${CC:-cc}" "$CORE $ARCH -I$U" upstream/src/libmirisdr.c
    compile "${CXX:-c++}" "$CPP $ARCH -I$U" $S/*.cpp
    compile "${CC:-cc}" "-O2 -std=gnu11 -w $ARCH -Ilibusb -I$U -I$U/os" $USB \
      $U/os/darwin_usb.c $U/os/events_posix.c $U/os/threads_posix.c
    for f in $FUNCTIONS; do echo "_sdrplay_api_$f"; done > "$OBJ/exports"
    ${CXX:-c++} $ARCH -dynamiclib -install_name @rpath/libsimplersp.dylib -Wl,-exported_symbols_list,"$OBJ/exports" \
      -o out/libsimplersp.dylib "$OBJ"/*.o -lobjc -framework IOKit -framework CoreFoundation -framework Security ;;
  MINGW*|MSYS*|CYGWIN*)
    compile "${CC:-gcc}" "$CORE -I$U" upstream/src/libmirisdr.c
    compile "${CXX:-g++}" "$CPP -I$U" $S/*.cpp
    compile "${CC:-gcc}" "-O2 -std=gnu11 -w -Ilibusb -I$U -I$U/os" $USB \
      $U/os/events_windows.c $U/os/threads_windows.c $U/os/windows_common.c $U/os/windows_usbdk.c $U/os/windows_winusb.c
    { echo EXPORTS; for f in $FUNCTIONS; do echo "    sdrplay_api_$f"; done; } > "$OBJ/exports.def"
    ${CXX:-g++} -shared -static -o out/simplersp.dll "$OBJ"/*.o "$OBJ/exports.def" ;;
  *)
    LIBUSB=$(pkg-config --cflags libusb-1.0)
    compile "${CC:-cc}" "$CORE -fPIC -fvisibility=hidden -DDETACH_KERNEL_DRIVER=1 $LIBUSB" upstream/src/libmirisdr.c
    compile "${CXX:-c++}" "$CPP -fPIC -fvisibility=hidden $LIBUSB" $S/*.cpp
    { echo "{ global:"; for f in $FUNCTIONS; do echo "    sdrplay_api_$f;"; done; echo "  local: *; };"; } > "$OBJ/exports.map"
    # The C++ runtime inside: one built on a newer system than the program runs on would not load.
    ${CXX:-c++} -shared -static-libstdc++ -static-libgcc -Wl,--version-script="$OBJ/exports.map" -Wl,-Bsymbolic-functions \
      -o out/libsimplersp.so "$OBJ"/*.o $(pkg-config --libs libusb-1.0) -lpthread -lm -ldl ;;
esac
ls -l out

# SPDX-License-Identifier: GPL-2.0-or-later
# native/rtlsdr/CMakeLists.txt — librtlsdr for the Mac and Windows packages
#
# Produces:
#   macOS   : librtlsdr.dylib (arm64, x86_64), libusb linked in statically
#   Windows : rtlsdr.dll      (x64, arm64),    libusb linked in statically
#   Linux   : not built here; the engine uses the system's librtlsdr package.
#
# The engine P/Invokes librtlsdr for RTL-SDR dongles (SimpleHPSDR.IqSources/Rtl).
# Only the library is built: the five tuner drivers and librtlsdr.c, compiled the
# way upstream's own CMake compiles its shared target (rtlsdr_EXPORTS, hidden
# visibility), without its tools, udev rules or pkg-config files.
#
# Upstream pin
# ------------
#     osmocom rtl-sdr  tag v2.0.3  (commit 797f8143266d983c56d8f35d2d442527529dd8a5)
#
# 2.0.3 knows the RTL-SDR Blog V4 and V4L (it switches their built-in HF
# upconverter itself inside rtlsdr_set_center_freq) and no longer hangs when a
# USB transfer fails. To update: bump RTLSDR_GIT_TAG to the new upstream commit,
# let the Native libraries workflow build it, and commit its artifacts.
#
# libusb
# ------
# Not fetched here. The workflow passes a static libusb 1.0.30 (built from the
# release tarball, checked by SHA-256, on macOS; vcpkg's static triplets on
# Windows) through LIBUSB_INCLUDE_DIR and LIBUSB_LIBRARY, or CMAKE_PREFIX_PATH.

cmake_minimum_required(VERSION 3.20)
project(simplehpsdr_rtlsdr VERSION 2.0.3 LANGUAGES C)

set(RTLSDR_GIT_REPOSITORY "https://gitea.osmocom.org/sdr/rtl-sdr.git" CACHE STRING "rtl-sdr upstream")
set(RTLSDR_GIT_TAG "797f8143266d983c56d8f35d2d442527529dd8a5" CACHE STRING "rtl-sdr commit (v2.0.3)")

include(FetchContent)
# SOURCE_SUBDIR names a folder with no CMakeLists.txt, so MakeAvailable only
# downloads the source and never runs upstream's own build.
FetchContent_Declare(rtlsdr_upstream
    GIT_REPOSITORY "${RTLSDR_GIT_REPOSITORY}"
    GIT_TAG        "${RTLSDR_GIT_TAG}"
    GIT_SHALLOW    FALSE
    SOURCE_SUBDIR  simplehpsdr-source-only)
FetchContent_MakeAvailable(rtlsdr_upstream)
set(U "${rtlsdr_upstream_SOURCE_DIR}")

find_path(LIBUSB_INCLUDE_DIR libusb.h PATH_SUFFIXES libusb-1.0 REQUIRED)
find_library(LIBUSB_LIBRARY NAMES usb-1.0 libusb-1.0 REQUIRED)
message(STATUS "libusb: ${LIBUSB_INCLUDE_DIR} ${LIBUSB_LIBRARY}")

add_library(rtlsdr SHARED
    "${U}/src/librtlsdr.c"
    "${U}/src/tuner_e4k.c"
    "${U}/src/tuner_fc0012.c"
    "${U}/src/tuner_fc0013.c"
    "${U}/src/tuner_fc2580.c"
    "${U}/src/tuner_r82xx.c")
target_include_directories(rtlsdr PRIVATE "${U}/include" "${LIBUSB_INCLUDE_DIR}")
set_target_properties(rtlsdr PROPERTIES
    DEFINE_SYMBOL "rtlsdr_EXPORTS"
    C_VISIBILITY_PRESET hidden)
if(APPLE)
    # libusb marks its API with default visibility, so a plain static link
    # would export all of it from librtlsdr.dylib. -load_hidden links the
    # archive with every symbol hidden; the CI's export check fails otherwise.
    target_link_options(rtlsdr PRIVATE "LINKER:-load_hidden,${LIBUSB_LIBRARY}")
else()
    target_link_libraries(rtlsdr PRIVATE "${LIBUSB_LIBRARY}")
endif()

if(APPLE)
    # What a static libusb needs on macOS (its libusb-1.0.pc Libs.private).
    target_link_libraries(rtlsdr PRIVATE objc
        "-framework IOKit" "-framework CoreFoundation" "-framework Security")
    set_target_properties(rtlsdr PROPERTIES INSTALL_NAME_DIR "@rpath")
elseif(WIN32)
    target_compile_definitions(rtlsdr PRIVATE _CRT_SECURE_NO_WARNINGS)
    # rtlsdr.dll, no "lib" prefix, as the engine looks for it.
    set_target_properties(rtlsdr PROPERTIES OUTPUT_NAME rtlsdr PREFIX "")
endif()

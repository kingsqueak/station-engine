/*
 * Compile-time checks that sdrplay_api.h has the sizes, offsets and values programs
 * were built with. Included by the library and by a C test, so both languages are held.
 *
 * SPDX-License-Identifier: GPL-2.0-or-later
 */

#ifndef SIMPLERSP_ABI_CHECKS_H
#define SIMPLERSP_ABI_CHECKS_H

#include <stddef.h>

#include "sdrplay_api.h"

#ifdef __cplusplus
#define ABI_ASSERT static_assert
#else
#define ABI_ASSERT _Static_assert
#endif

/* The table is for 64 bit, the only kind supported */
ABI_ASSERT(sizeof(void *) == 8, "simplersp is for 64 bit systems");

#define SIZE(type, bytes) ABI_ASSERT(sizeof(sdrplay_api_##type) == (bytes), "size of " #type);
#define OFFSET(type, field, at) ABI_ASSERT(offsetof(sdrplay_api_##type, field) == (at), "offset of " #type "." #field);
/* as 32 bits, so that 0x80000000 compares the same whatever sign the compiler gives it */
#define VALUE(name, value) ABI_ASSERT((unsigned int) (name) == (unsigned int) (value), "value of " #name);

#include "abi_checks.inc"

ABI_ASSERT(SDRPLAY_API_VERSION == 3.15f, "value of SDRPLAY_API_VERSION");

#undef SIZE
#undef OFFSET
#undef VALUE

#endif

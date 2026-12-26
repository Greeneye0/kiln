/* SPDX-License-Identifier: MIT
 * Kiln-internal (NOT core/abi, NOT kiln-abi, NOT the SDK): checked with the build stamp, never an ABI promise.
 *
 * kiln.internal.ui.memory v1 (client): the card's memory, for the host's memory line (Kiln.Host, "memory use: ...").
 *
 * video(used, budget): what this process holds of the card's own memory (every device-local heap together) and what the
 * driver says it may hold, in bytes, from VK_EXT_memory_budget; 1. 0, with both untouched: no device yet, the driver has
 * no VK_EXT_memory_budget, or it reports no budget. Any thread; never throws.
 */
#pragma once
#include <stdint.h>

#include "kiln_api.h"

#ifdef __cplusplus
extern "C" {
#endif

typedef struct KilnUiMemoryApi {
    KilnServiceHeader header; /* { sizeof(KilnUiMemoryApi), 1 } */
    uint32_t(KILN_CALL* video)(uint64_t* used, uint64_t* budget);
} KilnUiMemoryApi;

#ifdef __cplusplus
}
#endif

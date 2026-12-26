/* SPDX-License-Identifier: MIT
 * Kiln-internal (NOT core/abi, NOT kiln-abi, NOT the SDK): checked with the build stamp and layout_size, never an ABI promise.
 *
 * kiln.internal.rules v1 (since 0.2.0-dev.33.37): what kiln-rules.dll answers to managed Kiln.Rules alone, inside a wrapped
 * movement stage. */
#pragma once
#include <stddef.h>
#include <stdint.h>

#include "kiln_api.h"

#define KILN_RULES_INTERNAL_SERVICE "kiln.internal.rules"
#define KILN_RULES_INTERNAL_VERSION 1u

#ifdef __cplusplus
extern "C" {
#endif

typedef struct KilnRulesInternalApi {
    KilnServiceHeader header; /* { sizeof(KilnRulesInternalApi), KILN_RULES_INTERNAL_VERSION } */
    uint32_t layout_size;     /* sizeof(KilnRulesInternalApi) (24) */
    uint32_t reserved;
    /* Null context: probe (null clock), or current server clock on its tick thread. Otherwise only
     * from a resolve_actor_collider stage. Zero connection on prediction. No pointers retained. */
    KilnResult(KILN_CALL* air_step)(void* ctx, void* actor, uint32_t entity, uint32_t connection, uint64_t step,
                                  uint32_t* clock, uint32_t* ticks);
} KilnRulesInternalApi;

#ifdef __cplusplus
}  // extern "C"

static_assert(sizeof(KilnRulesInternalApi) == 24 && offsetof(KilnRulesInternalApi, layout_size) == 8 &&
                  offsetof(KilnRulesInternalApi, air_step) == 16,
              "KilnRulesInternalApi v1 (Kiln-internal)");
#endif

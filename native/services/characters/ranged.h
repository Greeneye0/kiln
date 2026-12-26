// SPDX-License-Identifier: MIT
// Private bridge to Kiln.Client (1.0). The one managed dispatcher lives for the process, never a mod callback.
#pragma once
#include "kiln_api.h"

#define KILN_RANGED_SERVICE "kiln.characters.ranged"
struct KilnRangedRow {
    uint32_t entity, item, kind, step;  // kind 0 none, 1..3 bow/staff/wand. step 0 unknown, 1..5 Holster..FireEaseOut
    uint64_t account;                   // identity only, never exposed to the mod
    uint32_t travel, slot;
};
using KilnRangedFrame = void(KILN_CALL*)(uint32_t stopping);
struct KilnRangedApi {
    KilnServiceHeader header;
    // Client thread. A single entity, or 0 for all sixteen slots. Only the known rows are returned.
    KilnResult(KILN_CALL* read)(uint32_t entity, KilnRangedRow* rows, uint32_t capacity, uint32_t* count, uint32_t* session);
    // Any thread. Null stops delivery. A call already in flight can still reach the dispatcher.
    KilnResult(KILN_CALL* watch)(KilnRangedFrame frame);
};

namespace ranged {
void initialize(const KilnApi* api, KilnOwner owner);
void KILN_CALL ready(void*);
}

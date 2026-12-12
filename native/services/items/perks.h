// SPDX-License-Identifier: MIT
#pragma once
#include "kiln_api.h"
#include "services/kiln_items.h"

namespace kitems {
void perks_resolve(const KilnApi* api, KilnOwner owner);
void perks_world_reset();
void perks_pre();
KilnResult KILN_CALL perk_slots_read(KilnEntity entity, uint32_t stamp, KilnItemsPerkSlots* out);
KilnResult KILN_CALL perk_slots_write(KilnOwner owner, const KilnItemsPerkSlots* request);
}  // namespace kitems

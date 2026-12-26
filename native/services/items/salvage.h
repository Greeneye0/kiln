// SPDX-License-Identifier: MIT
// kiln.items salvage (1.0): a piece of gear salvaged as the game does it, and what came out. Server world only; nothing
// is hooked until something is salvaged (salvage.cpp).
#pragma once
#include "services/kiln_items.h"

namespace kitems::salvage {

void resolve(const KilnApi* api, KilnOwner owner);  // once at service start; installs nothing
void end_owner(KilnOwner owner);                    // a mod unloads: its requests end
void world_reset();                                 // a new world

uint32_t KILN_CALL t_status();
KilnResult KILN_CALL t_salvage(KilnOwner owner, KilnEntity player, uint64_t slot, uint64_t* ticket);
KilnResult KILN_CALL t_salvage_take(uint64_t ticket, KilnSalvageResult* out);

}  // namespace kitems::salvage

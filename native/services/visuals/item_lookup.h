// SPDX-License-Identifier: MIT
// The record of an item this game really has, for looks: null when it has none.
// gate: header-only
// The game's own lookup, asked through Kiln's hook on it, never comes back empty in the client world: an id nobody here
// knows gets a copy that says "Missing mod item" (kiln.content), because the game reads what it asked for unchecked. A look
// has something better than that copy, the character's own head, hair or worn piece, so it asks below that hook.
#pragma once
#include <cstdint>

#include "kiln_api.h"
#include "game_functions/content.g.h"

namespace kvis {

inline kiln::gate::functions::CallResult<void*> find_own_item(KilnOwner owner, uint32_t item, const void* registry) noexcept {
    // 0: kiln.content's subscription to the lookup has this priority.
    return kiln::gate::functions::content::itemRegistryFind::call_downstream(owner, 0, item, const_cast<void*>(registry));
}

}  // namespace kvis

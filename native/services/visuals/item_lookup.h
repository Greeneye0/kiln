// SPDX-License-Identifier: MIT
// The record of an item this game really has, for looks: null when it has none.
// gate: header-only
// The game's own lookup through Kiln's client hook can return a record even for an unknown mod item. The hook
// gives it a copy that says "Missing mod item" (kiln.content), because the game reads what it asked for unchecked. A look
// has something better than that copy, the character's own head, hair or worn piece, so it asks below that hook.
#pragma once
#include <cstdint>

#include "../content/item_find_priority.h"
#include "kiln_api.h"
#include "game_functions/content.g.h"

namespace kvis {

inline kiln::gate::functions::CallResult<void*> find_own_item(KilnOwner owner, uint32_t item, const void* registry) noexcept {
    return kiln::gate::functions::content::itemRegistryFind::call_downstream(
        owner, kc::kItemFindPriority, item, const_cast<void*>(registry));
}

}  // namespace kvis

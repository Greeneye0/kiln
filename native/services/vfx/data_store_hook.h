// SPDX-License-Identifier: MIT
// Puts data_store.h's plan into the game: the effects' data buffer and its allocator are made with room for the mods' effects.
// Without effects of mods nothing of the game is hooked, read or changed.
#pragma once

#include <vector>

#include "data_store.h"
#include "kiln_api.h"

namespace kvx::datastore {

// kiln_plugin_main on a real game client. Changes nothing yet: set_mods does, when there is a reason to.
// `table_places`: what the VFX table holds in this start (expand_runtime.h), asked when the game makes the store; null: 2,048.
void start(const KilnApi* api, KilnOwner owner, uint32_t (*table_places)() = nullptr);

// The mods' effects as served (boot.cpp, before the game's first instruction: it makes the store once). The first that brings any
// hooks the store's buffer and allocator. {}: none (a build that was taken back).
void set_mods(std::vector<Effect> effects);

// Adds one extra mod effect (e.g., a boot-copied game VfxResource served in when_resources_ready) to the data store plan
// without replacing cooked effects, installing the buffer/allocator hooks if not already installed.
void add_effect(Effect effect);

// The bytes preloads may hold for the session: what Kiln added to the store, nothing while the mods' textures do not fit their pool,
// and a part of the game's own where it is the game's.
uint32_t hold_limit();

// A copy of the plan the store was made with, for the lines that say what is in it.
Plan current_plan();

}  // namespace kvx::datastore

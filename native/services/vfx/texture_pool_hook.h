// SPDX-License-Identifier: MIT
// Puts texture_pool.h's plan into the game: the effects' texture loader is made with a pool that holds the mods' textures too.
#pragma once

#include <vector>

#include "kiln_api.h"
#include "texture_pool.h"

namespace kvx::texpool {

// kiln_plugin_main on a real game client, before the game's first instruction: hook the effects' texture loader, and watch the
// game's log for a texture that finds no room. Once.
void start(const KilnApi* api, KilnOwner owner);

// The mods' effects as served (kiln.vfx's on_ready, still before the game runs): their textures, and whether any effect of a
// mod was served at all. {} and false: none (a build that was taken back).
void set_mods(std::vector<Texture> textures, bool effects);

// Whether Kiln may hold effects' textures for the whole session (Vfx.Preload): a texture held is never given back, so only
// while everything the mods bring fits the pool. Without mod textures: yes.
bool hold_textures();

}  // namespace kvx::texpool

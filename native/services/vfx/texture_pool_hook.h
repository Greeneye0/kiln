// SPDX-License-Identifier: MIT
// Puts texture_pool.h's plan into the game: the effects' texture loader is made with a pool that holds the mods' textures too.
// Without effect textures of mods nothing of the game is hooked, read or changed.
#pragma once

#include <vector>

#include "kiln_api.h"
#include "texture_pool.h"

namespace kvx::texpool {

// kiln_plugin_main on a real game client. Changes nothing yet: set_mods does, when there is a reason to.
void start(const KilnApi* api, KilnOwner owner);

// The textures of the mods' effects as served (boot.cpp, before the game's first instruction: its renderer makes the pool once).
// The first that brings any hooks the effects' texture loader and watches the game's log for a texture that finds no room.
// {}: none (a build that was taken back).
void set_mods(std::vector<Texture> textures);

// Whether Kiln may hold effects' textures for the whole session (Vfx.Preload): a texture held is never given back, so only
// while everything the mods bring fits the pool. Without mod textures: yes.
bool hold_textures();

}  // namespace kvx::texpool

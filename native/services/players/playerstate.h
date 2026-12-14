// SPDX-License-Identifier: MIT
// kiln.playerstate inside kiln-players.dll (kiln_playerstate.h): what players.cpp calls.
#pragma once
#include <string>

#include "kiln_api.h"

namespace kiln::playerstate {

// kiln_plugin_main: resolves the symbols and publishes "kiln.playerstate".
void main(const KilnApi* api, KilnOwner owner);
// on_ready: looks up the services it reads (kiln.build's base list, kiln.client's local player).
void ready();
// kiln.players' gameplay flag (since 0.2.0-dev.32.17): PlayerInput.fromClientIsReadyForGameplay of `entity` in `world`, by
// the game's reflection. Call on that world's thread with no sim step running (kiln.players' Pre). 1 ready, 0 not yet,
// -1 not read (no PlayerInput on the entity, a fault, or the field is not on this build: gameplay_known says which).
int gameplay_ready(uintptr_t world, KilnEntity entity);
// Whether this build's reflection has the flag (resolves the reflection on the first call); *why says what is missing.
bool gameplay_known(std::string* why);
// Guarded read of keen::ecs::PlayerState.playerStateMask on the calling world's thread (server Pre/Post or client main).
KilnResult read_player_state_mask(KilnEntity entity, uint32_t component_size, uint64_t mask_offset, uint32_t* out_mask, uint32_t* out_world);

// The server world's PlayerInput component of `entity` in `world`, writable, with its size; null when there is none. Valid
// only inside the DeliverEvents hook (the game's input copy has run, no program has), on the server world's thread: the
// hold on the player's Hide settings (gear_visibility.cpp) writes through it.
uint8_t* player_input_bytes(uintptr_t world, KilnEntity entity, uint64_t* size);

}  // namespace kiln::playerstate

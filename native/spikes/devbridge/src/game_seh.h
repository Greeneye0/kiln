// SPDX-License-Identifier: MIT
#pragma once
// The few places the dev bridge touches the game's memory or code directly, each behind a structured exception handler so a
// bad address or a changed function costs one refused request and never the game. Only the plugin DLL builds this (Windows);
// the host tests see menu_wire.h instead. Kept in its own file: a function with __try holds no C++ object with a destructor.
#include <cstddef>
#include <cstdint>

namespace kiln::devbridge::game {

// Copies n bytes from the game's memory. False when the address is null or the read faults.
bool seh_read(uintptr_t address, void* out, size_t n);

// The game's command posters (the function addresses are checked by the caller: menu_wire.h poster_problem). Each returns
// false when the call faulted; otherwise true with *queued = what the poster answered (true: the command is queued).
bool call_post_character(uintptr_t fn, void* ui, uint16_t slot, bool* queued);  // (ui, player 0, slot)
bool call_post_slot(uintptr_t fn, void* ui, uint16_t slot, bool* queued);       // (ui, slot)
bool call_post_area(uintptr_t fn, void* ui, uint8_t area, bool* queued);        // (ui, area)
bool call_post_start(uintptr_t fn, void* ui, bool* queued);                     // (ui)

}  // namespace kiln::devbridge::game

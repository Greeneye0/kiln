// SPDX-License-Identifier: MIT
// kiln.combat's god-mode table (combat.cpp g_god / g_god_floor) when a player goes: header-only, so the step is tested
// on its own (tests/god_table_test.cpp).
#pragma once

#include <cstdint>
#include <vector>

namespace kc {

// A player left, or another joined the slot: Combat.SetInvulnerable names a bare entity id, and player ids are reused, so
// the mods that held god mode on it let go (the next player in the slot is not in god mode, nor healed to the old
// floor). The Gate's own holder stays: its pin is keyed by the slot too, and the Gate decides about it. Returns the owners
// that let go (the caller ends their Gate pins, outside its lock).
template <class GodMap, class FloorMap, class Owner>
std::vector<Owner> god_player_gone(GodMap& god, FloorMap& floor, uint32_t e, Owner gate_holder) {
    std::vector<Owner> gone;
    const auto it = god.find(e);
    if (it == god.end()) return gone;
    for (const Owner o : it->second)
        if (o != gate_holder) gone.push_back(o);
    for (const Owner o : gone) it->second.erase(o);
    if (it->second.empty()) {
        god.erase(it);
        floor.erase(e);
    }
    return gone;
}

}  // namespace kc

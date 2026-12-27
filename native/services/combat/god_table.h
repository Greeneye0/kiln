// SPDX-License-Identifier: MIT
// kiln.combat's god-mode table (combat.cpp g_god / g_god_floor) when a player goes: header-only, so the step is tested
// on its own (tests/god_table_test.cpp).
#pragma once

#include <cstdint>
#include <vector>

namespace kc {

// kiln.players publishes the whole scan before calling its subscribers. A subscriber earlier in the list
// can already have set a hold for the new player, even when LEFT and JOINED are in the same scan.
struct GodHold {
    uint64_t roster_seq;
    int32_t health;
};

// A player left, or another joined the slot: Combat.SetInvulnerable names a bare entity id, and player ids are reused, so
// the mods that held god mode on it let go (the next player in the slot is not in god mode, nor healed to the old
// floor). The Gate's own holder stays: its pin is keyed by the slot too, and the Gate decides about it. Returns the owners
// that let go (the caller ends their Gate pins, outside its lock).
template <class GodMap, class FloorMap, class Owner>
std::vector<Owner> god_player_gone(GodMap& god, FloorMap& floor, uint32_t e, Owner gate_holder, uint64_t event_seq) {
    std::vector<Owner> gone;
    const auto it = god.find(e);
    if (it == god.end()) return gone;
    int32_t fresh_floor = 0;
    bool fresh = false;
    for (const auto& [o, hold] : it->second) {
        if (o == gate_holder) continue;
        if (hold.roster_seq < event_seq) gone.push_back(o);
        else {
            if (!fresh || hold.health > fresh_floor) fresh_floor = hold.health;
            fresh = true;
        }
    }
    for (const Owner o : gone) it->second.erase(o);
    if (it->second.empty()) {
        god.erase(it);
        floor.erase(e);
    } else if (fresh) {
        floor[e] = fresh_floor;
    }
    return gone;
}

}  // namespace kc

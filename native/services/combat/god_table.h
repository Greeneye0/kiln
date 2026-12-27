// SPDX-License-Identifier: MIT
// kiln.combat's god-mode table (combat.cpp g_god / g_god_floor) when a player goes: header-only, so the step is tested
// on its own (tests/god_table_test.cpp).
#pragma once

#include <cstdint>
#include <cstddef>

namespace kc {

// kiln.players publishes the whole scan before calling its subscribers. A subscriber earlier in the list
// can already have set a hold for the new player, even when LEFT and JOINED are in the same scan.
struct GodHold {
    uint64_t roster_seq;
    int32_t health;
};

// On 33.x SetInvulnerable holds the entity id until the mod releases it or unloads. Never carry the old
// occupant's health into a new session. The Gate owns its separate, session-scoped sentinel.
template <class GodMap, class FloorMap, class Owner>
std::size_t god_player_change(const GodMap& god, FloorMap& floor, uint32_t e, Owner gate_holder, uint64_t event_seq) {
    auto it = god.find(e);
    if (it == god.end()) return 0;
    std::size_t prior = 0;
    int32_t fresh_floor = INT32_MIN;  // the first successful read after the scan starts the new floor
    bool fresh = false;
    for (const auto& [o, hold] : it->second) {
        if (o == gate_holder) continue;
        if (hold.roster_seq < event_seq) ++prior;
        else {
            if (hold.health > fresh_floor) fresh_floor = hold.health;
            fresh = true;
        }
    }
    if (prior || fresh) floor[e] = fresh_floor;
    return prior;
}

}  // namespace kc

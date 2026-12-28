// SPDX-License-Identifier: MIT
// Which creatures the game's own "enemies nearby" test counts around a point (KilnPlayerStateApi.enemies_near), without
// Windows or engine dependencies: tests/near_enemies_test.cpp. The rule is the building cursor's (docs/re/player-state.md,
// "Enemies nearby"): the creature's template has Enemy01BehaviorState, its faction is hostile to players, and it stands
// inside a box around the point. Asleep, awake, seen or not makes no difference to it.
#pragma once
#include <array>
#include <cmath>
#include <cstdint>

#include "services/kiln_playerstate.h"

namespace kiln::playerstate::near_enemies {

inline constexpr uint8_t kPlayerFaction = 7;  // kiln-game-value: kiln.types keen::FactionType.Player

inline bool inside(const double at[3], const double centre[3], double reach) {
    for (int i = 0; i < 3; ++i)
        if (!(std::abs(at[i] - centre[i]) < reach)) return false;  // a NaN is outside
    return true;
}

// The radius of a ball around the box: what a search by distance has to cover.
inline double ball(double reach) { return reach * 1.7320508075688774; }

// `Game`: bool position(e, double[3]); bool faction(e, uint8_t*); bool enemy(e) (has the template component);
// int hostile(uint8_t faction): 1 yes, 0 no, -1 the game did not answer. The cheap questions come first, and hostile is
// asked once for each faction. False: the game did not answer, so the list says nothing.
template <class Game>
bool collect(Game& game, const KilnEntity* ids, uint32_t n, KilnEntity self, const double centre[3], double reach,
             KilnNearEnemy* out, uint32_t capacity, uint32_t* count) {
    std::array<int8_t, 256> asked{};  // 0 not yet, 1 no, 2 yes
    *count = 0;
    for (uint32_t i = 0; i < n; ++i) {
        const KilnEntity e = ids[i];
        double at[3];
        uint8_t faction = 0;
        if (!e || e == self || !game.position(e, at) || !inside(at, centre, reach) || !game.faction(e, &faction)) continue;
        if (!asked[faction]) {
            const int h = game.hostile(faction);
            if (h < 0) return false;
            asked[faction] = h ? 2 : 1;
        }
        if (asked[faction] != 2 || !game.enemy(e)) continue;
        const double dx = at[0] - centre[0], dy = at[1] - centre[1], dz = at[2] - centre[2];
        if (*count < capacity) out[*count] = {e, faction, {at[0], at[1], at[2]}, std::sqrt(dx * dx + dy * dy + dz * dz)};
        ++*count;
    }
    return true;
}

}  // namespace kiln::playerstate::near_enemies

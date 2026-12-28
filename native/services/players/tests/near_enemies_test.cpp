// SPDX-License-Identifier: MIT
// "Enemies nearby" (near_enemies.h): the game's rule. A hostile creature with the enemy brain inside the box counts, whatever
// it is doing; the player, friends, game animals and whoever stands outside do not.
#include "../near_enemies.h"

#include <cassert>
#include <cmath>
#include <map>

using namespace kiln::playerstate;

struct Body {
    double at[3];
    int faction;  // -1: none
    bool brain;
};

struct World {
    std::map<KilnEntity, Body> all;
    int asked_hostile = 0;
    bool answers = true;
    bool position(KilnEntity e, double at[3]) {
        const auto it = all.find(e);
        if (it == all.end()) return false;
        for (int i = 0; i < 3; ++i) at[i] = it->second.at[i];
        return true;
    }
    bool faction(KilnEntity e, uint8_t* f) {
        if (all.at(e).faction < 0) return false;
        *f = static_cast<uint8_t>(all.at(e).faction);
        return true;
    }
    bool enemy(KilnEntity e) { return all.at(e).brain; }
    int hostile(uint8_t f) {
        ++asked_hostile;
        return !answers ? -1 : f != 7 && f != 8 && f != 11 && f != 12;
    }
};

int main() {
    World w;
    const double at[3] = {1000, 50, -300};
    w.all = {
        {2, {{1000, 50, -300}, 7, true}},      // the player: never their own enemy
        {3, {{1019.9, 50, -300}, 3, true}},    // a Vukah just inside
        {4, {{1020, 50, -300}, 3, true}},      // exactly on the edge: outside, as in the game
        {5, {{1019, 69, -319}, 4, true}},      // in the corner: 33 m away, and in the box
        {6, {{1001, 50, -300}, 5, false}},     // a deer: hostile by faction, no enemy brain
        {7, {{1001, 50, -300}, 11, true}},     // the players' ally
        {8, {{1001, 50, -300}, -1, true}},     // no faction
        {9, {{1000, 71, -300}, 3, true}},      // right above, too high
        {10, {{1000, std::nan(""), -300}, 3, true}},
        {11, {{990, 50, -300}, 3, true}},
    };
    const KilnEntity ids[] = {2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 0, 99};
    KilnNearEnemy out[8]{};
    uint32_t n = 0;
    assert(near_enemies::collect(w, ids, 12, 2, at, 20, out, 8, &n));
    assert(n == 3 && out[0].entity == 3 && out[1].entity == 5 && out[2].entity == 11);
    assert(out[1].faction == 4 && out[1].position.x == 1019 && out[1].position.y == 69 && out[1].position.z == -319);
    assert(out[2].distance == 10 && std::abs(out[1].distance - std::sqrt(3 * 361.0)) < 1e-9);
    assert(w.asked_hostile == 4);  // once each for the factions 3, 4, 5 and 11

    // A short buffer: how many there are is still told, and nothing is written past it.
    KilnNearEnemy one[2]{};
    assert(near_enemies::collect(w, ids, 12, 2, at, 20, one, 1, &n) && n == 3 && one[0].entity == 3 && one[1].entity == 0);
    assert(near_enemies::collect(w, ids, 12, 2, at, 20, nullptr, 0, &n) && n == 3);
    // Another reach.
    assert(near_enemies::collect(w, ids, 12, 2, at, 22, out, 8, &n) && n == 5);
    assert(near_enemies::collect(w, ids, 12, 2, at, 1, out, 8, &n) && n == 0);
    // The game gives no answer about a faction: no list, instead of "nobody".
    w.answers = false;
    assert(!near_enemies::collect(w, ids, 12, 2, at, 20, out, 8, &n));

    // The ball the client asks for covers the box's corners.
    assert(near_enemies::ball(20) >= std::sqrt(3 * 20.0 * 20.0));
}

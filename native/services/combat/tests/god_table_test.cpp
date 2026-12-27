// SPDX-License-Identifier: MIT
// god_table.h: a player who leaves (or a new player in the slot) takes no one's god mode with them or into the slot.
#include "../god_table.h"

#include <algorithm>
#include <cstdio>
#include <unordered_map>
#include <unordered_set>

namespace {
int failures = 0;
void check(bool ok, const char* what) {
    std::printf("%s %s\n", ok ? "PASS" : "FAIL", what);
    failures += !ok;
}
using Owner = uint32_t;
constexpr Owner kGate = ~Owner{0};
}  // namespace

int main() {
    std::unordered_map<uint32_t, std::unordered_set<Owner>> god;
    std::unordered_map<uint32_t, int32_t> floor;
    god[3] = {7, 9};
    floor[3] = 120;
    god[4] = {7};
    floor[4] = 80;
    auto gone = kc::god_player_gone(god, floor, 3u, kGate);
    std::sort(gone.begin(), gone.end());
    check(!god.count(3) && !floor.count(3), "player 3 left: nobody holds god mode on the slot, no floor is kept");
    check((gone == std::vector<Owner>{7, 9}), "both mods that held it are named (their Gate pins end)");
    check(god.count(4) && god[4].count(7) && floor[4] == 80, "another player keeps theirs");

    // the Gate's own holder (a pin keyed by the slot, the Gate decides) stays; the mods' holders go
    god[5] = {7, kGate};
    floor[5] = 50;
    gone = kc::god_player_gone(god, floor, 5u, kGate);
    check(god.count(5) && god[5].size() == 1 && god[5].count(kGate) && floor.count(5), "the Gate's holder and its floor stay");
    check((gone == std::vector<Owner>{7}), "only the mod is named");

    gone = kc::god_player_gone(god, floor, 6u, kGate);
    check(gone.empty() && god.size() == 2, "a player without god mode changes nothing");
    std::printf("god table: %d failure(s)\n", failures);
    return failures ? 1 : 0;
}

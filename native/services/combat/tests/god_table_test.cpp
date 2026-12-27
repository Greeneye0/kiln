// SPDX-License-Identifier: MIT
// Player ids can be reused. Keep the mod's hold, but do not give the previous player's health to the next one.
#include "../god_table.h"
#include "../heal_math.h"
#include "../../play_clock.h"
#include "services/kiln_players.h"

#include <algorithm>
#include <atomic>
#include <cstdio>
#include <mutex>
#include <unordered_map>

namespace {
int failures = 0;
void check(bool ok, const char* what) {
    std::printf("%s %s\n", ok ? "PASS" : "FAIL", what);
    failures += !ok;
}
using Owner = uint32_t;
constexpr Owner kGate = ~Owner{0};

using kc::god_player_gone;
using kc::GodHold;
constexpr KilnOwner kGateGodHolder = ~KilnOwner{0};
std::unordered_map<uint32_t, std::unordered_map<KilnOwner, GodHold>> g_god;
using Floors = std::unordered_map<uint32_t, int32_t>;
Floors g_god_floor, g_creature_floor;
bool g_after_roster = true;
std::atomic<uint32_t> g_god_count{0};
std::mutex g_mu;
bool g_health_ok = true;
bool on_tick() { return true; }
bool is_player_id(uint32_t e) { return e >= 1 && e <= 1023; }
int world() { return 1; }
int registry() { return 1; }
int current = 80;
bool read_health(int, int, KilnEntity, int32_t* cur, int32_t* max) { return *cur = current, *max = INT32_MAX, true; }
constexpr int kHealthHash = 1;
uint8_t health{};
uint8_t* component(int, int, KilnEntity) { return &health; }
bool health_slots(int, uint8_t*, int32_t**, int32_t**) { return true; }
bool add_health_noted(KilnEntity, uint8_t*, int32_t amount) {
    current = int32_t(std::clamp<int64_t>(int64_t{current} + amount, 0, INT32_MAX));
    return true;
}
std::unordered_map<KilnEntity, uint64_t> g_dying;
std::unordered_map<KilnEntity, bool> g_god_off;
std::atomic<bool> g_vg_armed{false};
std::atomic<int> c_vg_floors{0}, c_god_restored{0};
bool god_has(KilnEntity e) { return g_god.count(e); }
bool villager_body(KilnEntity) { return false; }
namespace vguard { int32_t set_floor(int32_t v, int32_t) { return v; } }
uint64_t seq = 0;
KilnPlayersApi players{};
const KilnPlayersApi* g_god_players = &players;
}  // namespace
namespace kiln::retire { bool gone(KilnOwner) { return false; } }
namespace kc::gatebind {
std::vector<KilnOwner> released;
void god_hold(KilnOwner o, uint32_t, bool) { released.push_back(o); }
}
namespace {
unsigned warnings = 0;
#define LOGI(...) ((void)0)
#define LOGW(...) (++warnings)
#include "god_under_test.h"
}  // namespace

int main() {
    std::unordered_map<uint32_t, std::unordered_map<Owner, GodHold>> god;
    std::unordered_map<uint32_t, int32_t> floor;
    god[3] = {{7, {}}, {9, {}}};
    floor[3] = 120;
    god[4] = {{7, {}}};
    floor[4] = 80;
    auto gone = kc::god_player_gone(god, floor, 3u, kGate, 1);
    std::sort(gone.begin(), gone.end());
    check(!god.count(3) && !floor.count(3), "player 3 left: nobody holds god mode on the slot, no floor is kept");
    check((gone == std::vector<Owner>{7, 9}), "both mods that held it are named (their Gate pins end)");
    check(god.count(4) && god[4].count(7) && floor[4] == 80, "another player keeps theirs");

    // the Gate's own holder (a pin keyed by the slot, the Gate decides) stays; the mods' holders go
    god[5] = {{7, {}}, {kGate, {}}};
    floor[5] = 50;
    gone = kc::god_player_gone(god, floor, 5u, kGate, 1);
    check(god.count(5) && god[5].size() == 1 && god[5].count(kGate) && floor.count(5), "the Gate's holder and its floor stay");
    check((gone == std::vector<Owner>{7}), "only the mod is named");

    gone = kc::god_player_gone(god, floor, 6u, kGate, 1);
    check(gone.empty() && god.size() == 2, "a player without god mode changes nothing");
    players.last_seq = []() -> uint64_t { return seq; };
    KilnPlayerEvent ev{};
    ev.player.entity = 3;
    ev.kind = KILN_PLAYER_JOINED;
    ev.seq = ++seq;
    t_set_invulnerable(7, 3, true);  // a mod heard JOINED first
    god_on_player(&ev, nullptr);
    check(g_god.count(3) && g_god_floor[3] == 80, "a hold set in a join callback stays");
    t_set_invulnerable(7, 3, true);
    // Combat's Pre is registered before the players' scan. It cannot restore the old player's floor yet.
    current = 20;
    god_floors();
    check(current == 20, "a replacement does not receive the previous player's health before the scan");
    current = 20;
    // One scan published LEFT and JOINED together. An earlier subscriber already protected the new player.
    seq += 2;
    t_set_invulnerable(8, 3, true);
    ev.kind = KILN_PLAYER_LEFT;
    ev.seq = seq - 1;
    god_on_player(&ev, nullptr);
    ev.kind = KILN_PLAYER_JOINED;
    ev.seq = seq;
    god_on_player(&ev, nullptr);
    check(g_god_count == 1 && g_god[3].count(8) && g_god[3].count(7) && g_god_floor[3] == 20 &&
              kc::gatebind::released.empty() && warnings == 1, "a quick replacement keeps both mod holds and only the new floor, with a warning");
    current = 12;
    after_roster(nullptr, nullptr);
    check(current == 20, "the later Pre restores only the new occupant's floor");
    ev.kind = KILN_PLAYER_LEFT;
    ev.seq = ++seq;
    god_on_player(&ev, nullptr);
    check(g_god_count == 1 && g_god[3].size() == 2, "a leave does not release either mod's hold");
    t_set_invulnerable(8, 3, false);
    current = 6;
    ev.kind = KILN_PLAYER_JOINED;
    ev.seq = ++seq;
    god_on_player(&ev, nullptr);
    after_roster(nullptr, nullptr);
    check(g_god_count == 1 && g_god[3].count(7) && current == 6 && warnings == 2, "a hold survives rejoin without healing to the previous floor");
    current = 4;
    after_roster(nullptr, nullptr);
    check(current == 6, "the rejoined player's own floor is enforced");
    t_set_invulnerable(7, 3, false);
    check(!g_god_count && !g_god_floor.count(3), "the last mod release clears both the hold and floor");
    current = 20;
    t_set_invulnerable(8, 2000, true);
    current = 5;
    god_floors();
    check(current == 20, "creature health is still restored during combat's own Pre");
    t_set_invulnerable(8, 2000, false);
    check(g_creature_floor.empty(), "releasing the creature clears its own floor");
    current = INT32_MIN;
    int32_t applied = 0;
    check(t_set_health(3, INT32_MAX, &applied) == KILN_OK && applied == INT32_MAX,
          "a direct health write spans the signed range without wrapping");
    current = INT32_MIN;
    check(t_heal(3, 1, &applied) == KILN_OK && applied == INT32_MAX && current == 0,
          "the direct heal reports a representable change after the game clamps health at zero");
    std::printf("god table: %d failure(s)\n", failures);
    return failures ? 1 : 0;
}

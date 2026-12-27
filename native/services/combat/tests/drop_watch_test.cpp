// SPDX-License-Identifier: MIT
// Real Pre scan scheduling, delivery decisions and claim against a world with a changing listener.
#include "../drops_core.h"
#include "../../world/entity_changes.h"
#include "../hit_shape_damage.h"
#include "../../play_clock.h"
#include "services/kiln_spawn.h"
#include "services/kiln_world.h"
#include <cstdio>
#include <mutex>

namespace {
using kc::drops::Corpse;
kc::drops::Corpses g_corpses;
kc::drops::LootTracker g_loot_tracker;
std::atomic<uint64_t> g_loot_tracker_gen{}, c_drops{}, c_drops_canceled{};
std::mutex g_mu;
uint64_t g_next_id = 1;
constexpr uint64_t kCorpseMs = 30000;
constexpr uint32_t kDestroyOnLootHash = 1, kInventoryHash = 2;
const KilnWorldChangesInternalApi* g_world_changes = nullptr;
const KilnWorldOriginRowsApi* g_origin_rows = nullptr;
struct { bool transform_ok = true; } E;
KilnWorldApi fake_world{};
const KilnWorldApi* g_world_api = &fake_world;
KilnSpawnApi fake_spawn{};
const KilnSpawnApi* g_spawn_api = &fake_spawn;
std::vector<uint32_t> bags, destroyed;
bool position_of(uint32_t, KilnVec3* p) { *p = {1, 0, 0}; return true; }
bool is_loot_container(uint32_t) { return true; }
bool on_tick() { return true; }
uintptr_t world() { return 1; }
void* component(uintptr_t, uint32_t hash, uint32_t) { return hash == kInventoryHash ? nullptr : &bags; }
KilnCombatEvent blank(uint32_t kind) {
    KilnCombatEvent e{};
    e.size = sizeof e;
    e.kind = kind;
    return e;
}
#define LOGI(...) ((void)0)
#include "drop_watch_under_test.h"

std::vector<KilnCombatEvent> pre(uint64_t step, uint32_t interest) {
    KilnTickInfo info{};
    info.step = step;
    const auto* tick = &info;
    const auto w = world();
    std::vector<KilnCombatEvent> events;
#include "drop_pre_under_test.h"
    return events;
}

void delivered(uint32_t interest, uint32_t next, std::vector<KilnCombatEvent>& events) {
#include "drop_decide_under_test.h"
}
}  // namespace

int main() {
    int failures = 0;
    const auto check = [&](bool ok, const char* why) {
        if (!ok) ++failures, std::printf("FAIL: %s\n", why);
    };
    fake_world.find = [](uint32_t, KilnEntity* out, uint32_t, uint32_t* count) -> KilnResult {
        std::copy(bags.begin(), bags.end(), out);
        *count = static_cast<uint32_t>(bags.size());
        return KILN_OK;
    };
    fake_spawn.destroy = [](KilnEntity e) -> KilnResult { destroyed.push_back(e); return KILN_OK; };
    constexpr auto drops = KILN_COMBAT_MASK(KILN_COMBAT_DROPS);
    constexpr auto died = KILN_COMBAT_MASK(KILN_COMBAT_DIED);
    std::vector<KilnCombatEvent> events;
    delivered(0, drops, events);
    check(g_corpses.empty(), "no retroactive watch without a death event");
    auto death = blank(KILN_COMBAT_DIED);
    death.target = 2000;
    death.attacker = 7;
    events.push_back(death);
    delivered(died, died | drops, events);
    bags = {2100};
    pre(5, drops);
    check(g_corpses.at(2000).before.count(2100), "a death handler can opt in, baseline on the next step");
    bags.push_back(2101);
    pre(12, drops);
    pre(13, 0);  // last mod leaves, another arrives before the next scan
    events = pre(24, drops);
    check(events.size() == 1 && events[0].part == 2101 && events[0].target == 2000 && events[0].attacker == 7,
          "a listener gap preserves the first sighting and its owner");
    if (!events.empty()) events.front().canceled = 1;
    delivered(drops, drops, events);
    check(destroyed == std::vector<uint32_t>{2101}, "cancellation destroys the reported container once");
    bags.push_back(2102);
    pre(36, 0);
    KilnCombatEvent claim{};
    claim.size = sizeof claim;
    check(t_drop_claim(2102, &claim) == KILN_OK && claim.part == 2102 && claim.target == 2000 &&
          t_drop_claim(2102, &claim) == KILN_ERR_NOT_FOUND, "the returning listener can claim before the second scan");
    bags.push_back(2103);
    pre(48, 0);
    check(pre(60, 0).empty() && pre(72, drops).empty() && c_drops == 3,
          "reports during a gap are consumed silently and never replayed");
    // Real LootPorts and Pre, including the private batch callback. A death with two drops in the same
    // step delivers in slot order even if the map was rehashed between sightings.
    static kw::entity_changes::Log log;
    log.start();
    const KilnWorldChangesInternalApi feed{{sizeof(feed), 1},
        [](uint64_t* epoch, uint64_t* cursor, KilnWorldEntityChange* out, uint32_t cap, uint32_t* n) {
            return log.read(epoch, cursor, out, cap, n);
        }};
    static int batches = 0;
    const KilnWorldOriginRowsApi rows{{{sizeof(rows), 1}, nullptr},
        [](uint32_t component, KilnWorldOriginRow* out, uint32_t cap, uint32_t* n) -> KilnResult {
            ++batches;
            if (component != kDestroyOnLootHash || bags.size() > cap) return KILN_ERR_UNAVAILABLE;
            *n = 0;
            for (uint32_t e : bags) out[(*n)++] = {e, {1, 0, 0}};
            return KILN_OK;
        }};
    g_world_changes = &feed;
    g_origin_rows = &rows;
    bags.push_back(2200);
    bags.push_back(2201);
    pre(84, drops);
    std::reverse(bags.begin(), bags.end());
    events = pre(96, drops);
    check(batches == 2 && events.size() == 2 && events[0].part == 2201 && events[1].part == 2200,
          "a pair of drops follows current map order through the real scan and delivery path");
    std::printf("drop_watch_test: %d failure(s)\n", failures);
    return failures != 0;
}

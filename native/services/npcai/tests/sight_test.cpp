// SPDX-License-Identifier: MIT
// How far foes see one entity (0.2.0-dev.33.28, FoeSight): what the tap makes of the distance the game worked out, for whom,
// and how long. Real service and the real kiln.gate.functions core; the game's registers and its frame are made up.
#include <cmath>
#include <iostream>
#include <limits>

#include "fake_gf.h"
#include "../npcai.cpp"

namespace {
int failures = 0;
void check(bool ok, const char* what) {
    if (ok) return;
    ++failures;
    std::cerr << "FAILED: " << what << "\n";
}

// A server world whose storage lies kStorage behind it, with its kind byte; a client world beside it.
constexpr int64_t kStorage = 0x40, kKind = 8, kContext = 0x108;
struct WorldMemory {
    alignas(16) uint8_t bytes[0x80]{};
    uintptr_t storage() const { return reinterpret_cast<uintptr_t>(bytes) + kStorage; }
};
WorldMemory server_memory, client_memory;

constexpr KilnEntity kPlayer = 12, kHorse = 70001, kOther = 13;
bool exists[3] = {true, true, true};
int index_of(KilnEntity e) { return e == kPlayer ? 0 : e == kHorse ? 1 : e == kOther ? 2 : -1; }
uint8_t faction = 7;
thread_local bool test_tick = true;
int warnings = 0;

void tick() { on_pre(nullptr, nullptr); }
void died(KilnEntity e) {
    gf::spawn::destroyEntity::invoke_for_test(reinterpret_cast<void*>(server_memory.storage()), e, 0, 0);
}

const kiln_npcai_test::GfHost* as_the_game = nullptr;  // set: through what was put into the game's code, not the test's own way in

// One look of a foe at `seen` in `world`: the game's distance in, the distance it goes on with out.
float look(KilnEntity seen, float distance, bool alarmed = false, const WorldMemory& world = server_memory) {
    uintptr_t job[1] = {world.storage()};
    uintptr_t context[1] = {reinterpret_cast<uintptr_t>(job)};
    uint8_t frame[0x200]{};
    const auto at = reinterpret_cast<uintptr_t>(context);
    std::memcpy(frame + kContext, &at, sizeof at);
    KilnRegisters regs{};
    regs.rbx = 0xabcd000000000000ull | seen;       // the game compares ebx only
    regs.r12 = 0x5500 | (alarmed ? 1u : 0u);       // r12b is the flag, the rest of the register is left over
    regs.rbp = reinterpret_cast<uintptr_t>(frame);
    std::memcpy(&regs.xmm2, &distance, sizeof distance);
    if (as_the_game) as_the_game->tap(regs);
    else SightTap::trigger_for_test(regs);
    std::memcpy(&distance, &regs.xmm2, sizeof distance);
    return distance;
}

KilnNpcAiSight get(uint32_t owner, KilnEntity e) {
    KilnNpcAiSight out{};
    out.size = sizeof out;
    check(sight_get(owner, e, &out) == KILN_OK, "sight_get answers");
    return out;
}
bool near_to(float a, float b) { return std::fabs(a - b) < 1e-3f; }
}  // namespace

int main() {
    server_memory.bytes[kStorage + kKind] = 0;
    client_memory.bytes[kStorage + kKind] = 1;
    static KilnApi api{};
    api.on_tick_thread = [] { return test_tick; };
    api.server_world = [] { return reinterpret_cast<uintptr_t>(server_memory.bytes); };
    api.log = [](KilnOwner, int32_t level, KilnStr) { warnings += level == KILN_LOG_WARN; };
    api.service = [](KilnStr, uint32_t) -> const void* { return nullptr; };
    g_api = &api;
    static KilnWorldApi world{};
    world.exists = [](KilnEntity e) { return index_of(e) >= 0 && exists[index_of(e)]; };
    world.component = [](KilnEntity, uint32_t, uint32_t* n) -> const void* { return *n = 1, &faction; };
    g_world = &world;
    g_faction_hash = 1, g_storage_offset = kStorage, g_lifecycle = true;
    static uint8_t destroy_site[32] = {};
    kiln_npcai_test::GfHost host;
    host.symbols["spawn/DestroyEntity"] = reinterpret_cast<uintptr_t>(destroy_site);
    host.symbols["npcai/SightRange"] = 0x3001000;
    host.rebuild();
    auto fake_destroy = gf::spawn::destroyEntity::set_fake([](void*, uint32_t, uint8_t, uint8_t) -> uint8_t { return 1; });
    g_destroy_at = gf::spawn::destroyEntity::address();

    // Without the frame's offset or the world's layout nothing is offered.
    check(sight_set(1, kPlayer, 0.6f, 0) == KILN_ERR_UNAVAILABLE && !get(1, kPlayer).available, "unknown layout: refused");
    g_sight_context = kContext;
    g_sight_gate.set_layout(kStorage, kKind);
    check(get(1, kPlayer).available == 1, "available");

    // Nobody uses it: nothing hooked, the game's distance stays.
    tick();
    check(host.tap_installs == 0 && !g_sight_sub, "nothing is hooked while nobody uses it");
    check(look(kPlayer, 32) == 32, "the game's distance without a setting");

    // The maths.
    check(sight_set(1, kPlayer, 0.6f, 0) == KILN_OK, "set");
    check(near_to(get(1, kPlayer).factor, 0.6f), "the get answers at once");
    tick();
    check(host.tap_installs == 1 && g_sight_sub, "hooked with the first setting");
    check(near_to(look(kPlayer, 32), 19.2f), "60 % of the distance");
    check(near_to(look(kPlayer, 16), 9.6f), "and of a sneaking player's half");
    as_the_game = &host;
    check(near_to(look(kPlayer, 32), 19.2f) && look(kOther, 32) == 32 && host.caller_lookups == 0, "who called is not looked up for each foe and candidate");
    as_the_game = nullptr;
    const auto index = g_life_index.load();
    check(sight_set(1, kPlayer, 0.6f, 0) == KILN_OK && g_life_index.load() == index, "set again each step: the list of all lives isn't copied again");
    check(look(kPlayer, 32, true) == 32, "a foe that is alarmed already sees as before");
    check(look(kHorse, 32) == 32 && look(kOther, 32) == 32, "others are seen as before");
    check(look(kPlayer, 32, false, client_memory) == 32, "another world's programs in this process are left alone");
    check(sight_set(1, kPlayer, 0.0f, 0) == KILN_OK, "0 is allowed");
    tick();
    check(look(kPlayer, 32) == 0, "0: never seen");
    check(sight_set(1, kPlayer, 1.5f, 0) == KILN_OK, "above 1 is allowed");
    tick();
    check(near_to(look(kPlayer, 32), 48), "above 1: from farther");
    check(sight_set(1, kPlayer, std::numeric_limits<float>::max(), 0) == KILN_OK &&
              sight_set(2, kPlayer, std::numeric_limits<float>::max(), 0) == KILN_OK, "huge factors");
    tick();
    check(look(kPlayer, 0) == 0 && std::isfinite(get(1, kPlayer).factor), "no distance stays none, never no number");

    // Two mods multiply; each keeps and gives back its own.
    check(sight_set(1, kPlayer, 0.5f, 0) == KILN_OK && sight_set(2, kPlayer, 0.8f, 10) == KILN_OK, "two mods");
    tick();
    check(near_to(look(kPlayer, 32), 12.8f), "two mods multiply");
    auto got = get(1, kPlayer);
    check(near_to(got.factor, 0.4f) && near_to(got.own_factor, 0.5f) && got.own_seconds < 0 && near_to(got.seconds, 10),
          "the get: all, mine, and when it changes by itself");
    got = get(2, kPlayer);
    check(near_to(got.own_factor, 0.8f) && near_to(got.own_seconds, 10), "the other mod's own");
    got = get(3, kPlayer);
    check(near_to(got.factor, 0.4f) && got.own_factor == 1 && got.own_seconds < 0, "a mod that set nothing");
    test_now += 4000;
    check(near_to(get(2, kPlayer).own_seconds, 6), "time runs");
    test_now += 6000;
    check(near_to(get(1, kPlayer).factor, 0.5f), "run out: the get says so before the step");
    tick();
    check(near_to(look(kPlayer, 32), 16), "run out: the other mod's stays");
    check(sight_set(2, kPlayer, 1, 5) == KILN_OK && get(1, kPlayer).factor == 0.5f, "a mod can't give back another's");
    check(sight_set(1, kPlayer, 1, 0) == KILN_OK, "1 gives it back");
    tick();
    check(look(kPlayer, 32) == 32 && !g_sight_sub && !g_seen.any(), "given back, and nothing listens any more");

    // Refusals (and long durations above 1 day accepted up to the uint64 ms safety bound).
    const float nan = std::numeric_limits<float>::quiet_NaN(), inf = std::numeric_limits<float>::infinity();
    for (float bad : {-0.1f, nan, inf}) check(sight_set(1, kPlayer, bad, 0) == KILN_ERR_INVALID_ARGUMENT, "no such factor");
    for (float bad : {-1.0f, nan, inf, 1.0e13f}) check(sight_set(1, kPlayer, 0.5f, bad) == KILN_ERR_INVALID_ARGUMENT, "no such time");
    check(sight_set(1, kPlayer, 0.5f, 86401.0f) == KILN_OK && near_to(get(1, kPlayer).own_seconds, 86401.0f), "above 1 day is allowed");
    check(sight_set(1, kPlayer, 1, 0) == KILN_OK, "reset after long duration");
    check(sight_set(0, kPlayer, 0.5f, 0) == KILN_ERR_INVALID_ARGUMENT && sight_set(1, 0, 0.5f, 0) == KILN_ERR_INVALID_ARGUMENT, "nobody");
    check(sight_set(1, 999, 0.5f, 0) == KILN_ERR_NOT_FOUND, "an entity that isn't there");
    check(sight_set(1, 999, 1, 0) == KILN_OK && get(1, 999).factor == 1 && get(1, 0).factor == 1, "nothing to give back, nothing set");
    KilnNpcAiSight small_one{};
    small_one.size = sizeof small_one - 4;
    check(sight_get(1, kPlayer, &small_one) == KILN_ERR_INVALID_ARGUMENT, "a record too small");
    test_tick = false;
    check(sight_set(1, kPlayer, 0.5f, 0) == KILN_ERR_WRONG_THREAD, "tick thread only");
    test_tick = true;

    // The entity goes: at once, also when its id comes back in the same step.
    check(sight_set(1, kHorse, 0.5f, 0) == KILN_OK && sight_set(1, kPlayer, 0.5f, 0) == KILN_OK, "rider and horse");
    tick();
    check(look(kHorse, 40) == 20 && look(kPlayer, 40) == 20, "both count");
    died(kHorse);
    check(look(kHorse, 40) == 40 && look(kPlayer, 40) == 20, "destroyed: whoever has that id now is seen as the game says");
    check(get(1, kHorse).factor == 1, "and the get says so");
    tick();
    check(look(kHorse, 40) == 40 && look(kPlayer, 40) == 20, "after the step too");
    exists[index_of(kPlayer)] = false;
    tick();
    check(g_sight.empty() && look(kPlayer, 40) == 40, "gone without a destroy: dropped at the step");
    exists[index_of(kPlayer)] = true;

    // The mod goes, with all it set; another mod's stays.
    check(sight_set(1, kPlayer, 0.5f, 0) == KILN_OK && sight_set(1, kHorse, 0.5f, 0) == KILN_OK && sight_set(2, kHorse, 0.25f, 0) == KILN_OK,
          "two mods, two entities");
    tick();
    owner_release(1);
    tick();
    check(look(kPlayer, 40) == 40 && look(kHorse, 40) == 10, "a mod that unloads takes its own with it");

    // The world stops.
    KilnWorldEvent stop{};
    stop.kind = KILN_WORLD_SERVER, stop.event = KILN_WORLD_STOPPING;
    on_world(&stop, nullptr);
    check(look(kHorse, 40) == 40 && g_sight.empty() && !g_sight_sub, "the world's end takes all");

    // Many at once: a table that grows, and none is lost.
    npcai_sight::Published many;
    std::vector<std::pair<uint32_t, float>> list;
    for (uint32_t e = 1; e <= 3000; ++e) list.emplace_back(e * 4096, static_cast<float>(e) / 4096);
    many.publish(list);
    bool all = true;
    for (const auto& [e, f] : list) all = all && many.factor(e) == f && many.factor(e + 1) == 1;
    check(all, "three thousand entities, each with its own");
    many.forget(4096);
    all = many.factor(4096) == 1;
    for (size_t i = 1; i < list.size(); ++i) all = all && many.factor(list[i].first) == list[i].second;
    check(all, "one forgotten, the rest found");
    many.publish({});
    check(!many.any() && many.factor(8192) == 1, "none left");

    // A hook that doesn't go in: said once, then refused, and the game goes on alone.
    host.tap_fail = true;
    host.rebuild();
    g_destroy_h = 0;
    warnings = 0;
    check(sight_set(1, kPlayer, 0.5f, 0) == KILN_OK, "set before the hook is tried");
    tick(), tick(), tick();
    check(warnings == 1 && look(kPlayer, 40) == 40, "one warning, the game's distance");
    check(get(1, kPlayer).factor == 1 && get(1, kPlayer).own_factor == 1 && g_sight.empty() && !g_seen.any(), "and the get says that nothing counts");
    check(sight_set(1, kPlayer, 0.5f, 0) == KILN_ERR_UNAVAILABLE && !get(1, kPlayer).available, "then refused");

    on_unload(nullptr);
    if (failures) return std::cerr << failures << " failed\n", 1;
    std::cout << "npcai sight tests passed\n";
}

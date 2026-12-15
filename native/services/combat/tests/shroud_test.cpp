// SPDX-License-Identifier: MIT
// The checked entry point with the game's components, session reader and server clock replaced by host fakes.
#include "../combat_internal.h"
#include "../shroud_time.h"
#include <atomic>
#include <cassert>
#include <cstdio>

namespace {
struct Timer {
    uint32_t root = 101;
    uint16_t storage = 8;
    uint8_t flags = 1, count = 6;
    int32_t slots[6] = {45, 300, 0, 10, 320, 30};
} timer;
static_assert(sizeof(Timer) == 32);
uint8_t sensor[2] = {2, 0};
const KilnPlayerInputSession collector{22, 10, 1, 64, 18, 0};
auto connection = collector;
uint64_t state = 1u << 13;
bool present = true, supported = true, on_thread = true, layer = true, revoke = false, after_fault = false;
int32_t health = 1;
unsigned writes = 0, notices = 0;
uint32_t phase = KILN_WINDOW_POST;
uintptr_t authority = 22;
}  // namespace

namespace kiln::retire {
bool gone(KilnOwner) { return revoke; }
}
namespace kc {
void* component(uintptr_t, uint32_t hash, uint32_t e, uint64_t* size) {
    assert(e == collector.entity);
    if (hash == fnv1a("keen::ecs::EnvironmentSensor")) { *size = sizeof sensor; return sensor; }
    assert(hash == fnv1a("keen::ecs::FogResistance"));
    *size = sizeof timer;
    return &timer;
}
bool actor_states(uintptr_t, uint32_t, ActorStates* actor, bool* found) {
    actor->state = state;
    actor->layer_known = layer;
    *found = true;
    return true;
}
bool read_health(uintptr_t, const void*, uint32_t, int32_t* cur, int32_t* max) { *cur = health; *max = 100; return true; }
bool read_u8(const void* p, uint8_t* out) { *out = *static_cast<const uint8_t*>(p); return true; }
bool read_i32(const int32_t* p, int32_t* out) { *out = *p; return !(after_fault && writes && p == timer.slots + 5); }
bool attr_values(const uint8_t*, uint64_t, uint32_t root, int32_t** values, uint8_t* count) {
    *count = timer.count;
    *values = timer.slots;
    return timer.flags && timer.root == root;
}
bool attr_add_id(const void*, uint8_t* p, int32_t delta, uint32_t id) {
    assert(p == reinterpret_cast<uint8_t*>(&timer) && delta > 0 && id == 101);
    ++writes;
    timer.slots[0] += delta;
    return true;
}
namespace gatebind {
void note_shroud(KilnOwner owner, uint32_t e, const KilnShroudTimeGain& r) {
    if (r.outcome != KILN_SHROUD_APPLIED) return;
    assert(owner == 77 && e == collector.entity && r.after == timer.slots[0]);
    ++notices;
}
}
}  // namespace kc

namespace {
using namespace kc;
KilnApi api{}, *g_api = &api;
KilnPlayerStateApi players{}, *g_shroud_players = &players;
KilnWindowClockApiV1 clock_api{}, *g_shroud_clock = &clock_api;
std::atomic<int> g_attr_state{1};
uint32_t g_env_fog_size = 2, g_env_fog_at = 0;
bool on_tick() { return on_thread; }
uint32_t GetCurrentThreadId() { return 11; }
uintptr_t world() { return 22; }
const void* registry() { return &timer; }
bool shroud_mapping(uint32_t id, uint32_t root, size_t index) { return root == 101 && id == root + index; }
#include "shroud_under_test.h"
AttrPair& pair_for_test() { return g_shroud; }

void attempt(uint32_t outcome) {
    const auto before = timer.slots[0];
    const auto called = writes;
    KilnShroudTimeGain result{};
    assert(t_restore_shroud_time_by(77, &collector, 10, KILN_SHROUD_DANGEROUS, &result) == KILN_OK);
    assert(result.outcome == outcome && result.size == sizeof result);
    if (outcome == KILN_SHROUD_APPLIED) assert(result.applied_seconds == 10 && result.before == before && result.after == before + 10);
    else if (outcome != KILN_SHROUD_INDETERMINATE) assert(writes == called && timer.slots[0] == before && !result.applied_seconds);
}
}  // namespace

int main() {
    auto& ap = pair_for_test();
    ap.comp_hash = kc::fnv1a("keen::ecs::FogResistance");
    ap.comp_size = sizeof timer;
    ap.p.root_id = ap.p.cur_id = 101;
    for (uint32_t i = 0; i < 6; ++i) ap.p.attrs.push_back({"", 101 + i});
    api.server_world = [](){ return authority; };
    players.input_fields = []() -> uint32_t { return supported; };
    players.input_session = [](KilnEntity, KilnPlayerInputSession* out) -> KilnResult {
        *out = connection;
        return present ? KILN_OK : KILN_ERR_NOT_FOUND;
    };
    clock_api.get = [](KilnWindowStateV1* out) -> KilnResult {
        out->size = sizeof *out; out->world_thread = 11; out->phase = phase;
        return KILN_OK;
    };
    supported = false; attempt(KILN_SHROUD_UNAVAILABLE); supported = true;
    authority = 33; attempt(KILN_SHROUD_WRONG_PHASE); authority = 22;
    on_thread = false; attempt(KILN_SHROUD_WRONG_PHASE); on_thread = true;
    phase = KILN_WINDOW_PRE; attempt(KILN_SHROUD_WRONG_PHASE);
    phase = KILN_WINDOW_SIM; attempt(KILN_SHROUD_WRONG_PHASE);
    phase = KILN_WINDOW_POST;
    timer.slots[0] = 0; attempt(KILN_SHROUD_EXPIRED); timer.slots[0] = 45;
    sensor[0] = 3; attempt(KILN_SHROUD_DEATH_FOG); sensor[0] = 2;
    layer = false; attempt(KILN_SHROUD_UNAVAILABLE); layer = true;
    health = 0; attempt(KILN_SHROUD_DEAD); health = 1;
    state |= 1u << 7; attempt(KILN_SHROUD_DEAD); state = 1u << 13;
    present = false; attempt(KILN_SHROUD_SESSION_CHANGED); present = true;
    ++connection.joined_step; attempt(KILN_SHROUD_SESSION_CHANGED); connection = collector;
    timer.count = 5; attempt(KILN_SHROUD_UNAVAILABLE); timer.count = 6;
    revoke = true;
    KilnShroudTimeGain result{};
    assert(t_restore_shroud_time_by(77, &collector, 10, 1, &result) == KILN_ERR_REVOKED);
    revoke = false;
    assert(!writes && !notices);
    after_fault = true;
    attempt(KILN_SHROUD_INDETERMINATE);
    assert(writes == 1 && !notices && timer.slots[0] == 55);
    after_fault = false;
    timer.slots[0] = 45;
    attempt(KILN_SHROUD_APPLIED);
    assert(writes == 2 && notices == 1 && timer.slots[0] == 55);
    std::puts("shroud_test: PASS");
}

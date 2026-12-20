// SPDX-License-Identifier: MIT
// The checked and ordinary Attributes entry points with the game's components, session reader and server clock replaced by host fakes.
#include "../combat_internal.h"
#include "../shroud_time.h"
#include "services/kiln_gate.h"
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
bool present = true, session_error = false, supported = true, on_thread = true, layer = true, revoke = false, after_fault = false;
bool bad_clock = false, program = false, before_fault = false, drift = false, lost_write = false, mapping = true;
int32_t health = 1;
unsigned writes = 0, notices = 0;
uint32_t phase = KILN_WINDOW_POST;
uintptr_t authority = 22;
}  // namespace

namespace kiln::retire {
bool gone(KilnOwner) { return revoke; }
}
namespace kc {
Engine E;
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
bool read_i32(const int32_t* p, int32_t* out) { *out = *p; return !((before_fault || (after_fault && writes)) && p == timer.slots + 5); }
bool attr_values(const uint8_t*, uint64_t, uint32_t root, int32_t** values, uint8_t* count) {
    *count = timer.count;
    *values = timer.slots;
    return timer.flags && timer.root == root;
}
bool attr_add_id(const void*, uint8_t* p, int32_t delta, uint32_t id) {
    assert(p == reinterpret_cast<uint8_t*>(&timer) && delta != 0 && id == 101);
    ++writes;
    if (!lost_write) timer.slots[0] += delta;
    if (drift) { ++timer.slots[3]; ++timer.slots[5]; }
    return true;
}
namespace gatebind {
void note_shroud_change(KilnOwner owner, uint32_t e, int32_t before, int32_t after, const char* source) {
    assert(owner == 77 && e == collector.entity && after == timer.slots[0] && after != before);
    assert(std::string_view(source) == "Attributes.Add" || std::string_view(source) == "Attributes.Set");
    ++notices;
}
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
bool shroud_mapping(uint32_t id, uint32_t root, size_t index) { return mapping && root == 101 && id == root + index; }
bool g_health_ok = true;
bool mh_in_program() { return program; }
struct NotedWrite {
    NotedWrite(uint32_t, uint32_t, uint32_t) {}
    void done() const {}
};
KilnResult t_set_health(KilnEntity, int32_t, int32_t*) { std::abort(); }
const char* attr_field(uint32_t) { std::abort(); }
KilnResult value_note(KilnOwner, KilnEntity, const char*, KilnGateKey*, KilnContentValue*) { std::abort(); }
void value_noted(KilnOwner, KilnEntity, const char*, const KilnGateKey&, const KilnContentValue&, const char*) { std::abort(); }
#include "shroud_under_test.h"
AttrPair test_pair;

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
    E.attr_min = offsetof(Timer, slots);
    auto& ap = test_pair;
    g_shroud = &ap;
    g_shroud_env = {0, 1, 2, 3, 7, 12, 13, 14, 44};
    ap.p.kind = KILN_ATTR_SHROUD_TIME;
    ap.p.max_id = 102; ap.p.min_id = 103;
    ap.p.max_slot = 1; ap.p.min_slot = 2;
    ap.p.game_clamp = true;
    ap.comp_hash = kc::fnv1a("keen::ecs::FogResistance");
    ap.comp_size = sizeof timer;
    ap.p.root_id = ap.p.cur_id = 101;
    for (uint32_t i = 0; i < 6; ++i) ap.p.attrs.push_back({"", 101 + i});
    api.server_world = [](){ return authority; };
    players.input_fields = []() -> uint32_t { return supported; };
    players.input_session = [](KilnEntity, KilnPlayerInputSession* out) -> KilnResult {
        if (session_error) return KILN_ERR_UNAVAILABLE;
        *out = connection;
        return present ? KILN_OK : KILN_ERR_NOT_FOUND;
    };
    clock_api.get = [](KilnWindowStateV1* out) -> KilnResult {
        if (bad_clock) return KILN_ERR_UNAVAILABLE;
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
    session_error = true; attempt(KILN_SHROUD_UNAVAILABLE); session_error = false;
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
    // The regular pair does not depend on the checked helper's player session, fog policy or health.
    supported = false;
    sensor[0] = 3;
    health = 0;
    writes = notices = 0;
    const auto e = collector.entity;
    KilnAttributeIds ids{};
    ids.size = sizeof ids;
    assert(t_attribute_ids(KILN_ATTR_SHROUD_TIME, &ids) == KILN_ERR_UNAVAILABLE);
    // what creatureState[...].attributes.shroudTime reads through: the current seconds, or the same refusal as the pair's
    auto gate_read = [&](KilnResult want, int32_t seconds = -1) {
        int32_t got = -1;
        assert(combat_side_attr_get(e, KILN_ATTR_SHROUD_TIME, &got) == want && got == seconds);
    };
    gate_read(KILN_ERR_UNAVAILABLE);  // the pair is not qualified on this build
    g_attr_pairs.push_back(ap);
    assert(t_attribute_ids(KILN_ATTR_SHROUD_TIME, &ids) == KILN_OK && ids.current_id == 101 &&
           ids.max_id == 102 && ids.min_id == 103 && ids.game_clamp);
    KilnAttributeValue v{};
    v.size = sizeof v;
    assert(t_attribute_get(e, 102, &v) == KILN_OK && !v.is_current && v.value == 300 && v.current == 55);
    assert(t_attribute_get(e, 106, &v) == KILN_OK && v.value == 30 && v.max == 300 && v.has_max);
    assert(t_attribute_add(e, 102, 10, nullptr) == KILN_ERR_INVALID_ARGUMENT);
    assert(t_attribute_set_by(0, e, 101, 10, nullptr) == KILN_ERR_INVALID_ARGUMENT);
    revoke = true;
    assert(t_attribute_add_by(77, e, 101, 10, &v) == KILN_ERR_REVOKED);
    revoke = false;
    v.size = 1;
    assert(t_attribute_add_by(77, e, 101, 10, &v) == KILN_ERR_INVALID_ARGUMENT);
    v.size = sizeof v;
    auto refuse = [&](KilnResult reason = KILN_ERR_UNAVAILABLE) {
        const auto before = timer.slots[0];
        assert(t_attribute_add_by(77, e, 101, 10, &v) == reason);
        gate_read(reason);
        assert(!writes && !notices && timer.slots[0] == before);
    };
    on_thread = false; refuse(KILN_ERR_WRONG_THREAD); on_thread = true;
    for (auto unsafe : {KILN_WINDOW_NONE, KILN_WINDOW_PREPARING, KILN_WINDOW_SIM, KILN_WINDOW_AFTER_JOBS, KILN_WINDOW_STOPPING}) {
        phase = unsafe;
        refuse(KILN_ERR_WRONG_THREAD);
    }
    phase = KILN_WINDOW_PRE;
    program = true; refuse(KILN_ERR_WRONG_THREAD); program = false;
    bad_clock = true; refuse(); bad_clock = false;
    authority = 33; refuse(); authority = 22;
    mapping = false; refuse(); mapping = true;
    timer.count = 5; refuse(KILN_ERR_NOT_FOUND); timer.count = 6;
    timer.flags = 0; refuse(KILN_ERR_NOT_FOUND); timer.flags = 1;
    timer.slots[1] = 330; refuse(); timer.slots[1] = 300; // stale cap
    timer.slots[2] = 80; refuse(); timer.slots[2] = 0;    // would grant more than requested
    timer.slots[0] = INT32_MIN; refuse();
    timer.slots[0] = 45;
    before_fault = true;
    assert(t_attribute_add(e, 101, 10, &v) == KILN_ERR_UNAVAILABLE && !writes);
    assert(t_attribute_get(e, 101, &v) == KILN_ERR_UNAVAILABLE);
    before_fault = false;
    auto grant = [&](int32_t before, int32_t cap, int32_t expected, int32_t delta = 10) {
        const auto count = writes;
        timer.slots[0] = before;
        assert(t_attribute_add_by(77, e, 101, delta, &v) == KILN_OK);
        assert(v.current == expected && v.value == expected && v.max == cap && v.min == 0 && v.is_current && v.has_max);
        assert(timer.slots[0] == expected && writes == count + (expected != before) && notices == writes);
        gate_read(KILN_OK, expected);
        assert(notices == writes);  // a read adds nothing and journals nothing
    };
    grant(45, 300, 55);
    phase = KILN_WINDOW_POST;
    grant(296, 300, 300);
    grant(300, 300, 300);
    grant(310, 300, 310);
    grant(310, 300, 310, 0);
    timer.slots[3] = 30; timer.slots[4] = 510; timer.slots[5] = 240; // gear and Shroud Fatigue
    grant(296, 300, 300);
    timer.slots[3] -= 30;
    timer.slots[1] = 270;
    grant(296, 270, 296);
    grant(265, 270, 270, INT32_MAX);
    grant(270, 270, 0, INT32_MIN);
    assert(t_attribute_set_by(77, e, 101, INT32_MAX, nullptr) == KILN_OK && timer.slots[0] == 270 && notices == writes);
    assert(t_attribute_set(e, 101, 45, &v) == KILN_OK && v.current == 45);
    assert(t_attribute_add(e, 101, 10, &v) == KILN_OK && v.current == 55);
    // A write was attempted. Never report a confirmed refusal or success, retry it or journal a guessed gain.
    writes = 0; // arm the readback fault only after the next engine call
    for (auto* fault : {&after_fault, &lost_write, &drift}) {
        const auto calls = writes, noted = notices;
        *fault = true;
        assert(t_attribute_add_by(77, e, 101, 10, &v) == KILN_ERR_INTERNAL);
        assert(writes == calls + 1 && notices == noted);
        *fault = false;
    }
    // The five original pairs still use the original clamp, even for a positive add above max.
    auto legacy = ap;
    legacy.p.kind = KILN_ATTR_OXYGEN;
    g_attr_pairs = {legacy};
    g_shroud = nullptr;
    timer.slots[0] = 310;
    timer.slots[1] = 300;
    assert(t_attribute_add(e, 101, 10, &v) == KILN_OK && v.kind == KILN_ATTR_OXYGEN && v.current == 300);
    v.value = -1;
    before_fault = true;
    assert(t_attribute_get(e, 106, &v) == KILN_ERR_INTERNAL && v.value == -1);
    std::puts("shroud_test: PASS");
}

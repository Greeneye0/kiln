// SPDX-License-Identifier: MIT
// 33.25 (runtime-3325, card 1): an observed native's ImpactRef.Root (ImpactDamageEvent, ImpactBuffEvent, ImpactSpawnEvent)
// is read at the call, in dispatch_wrapped's observe branch, through the ECS bridge, as a signal's is since 33.24. The next
// Pre read it before: a one-shot program (an area's explosion dealing damage) has no ImpactHierarchy left by then, so the
// root was None. The production code (abilities.cpp: resolve .. dispatch_wrapped, the event queue, the slots, the bridge)
// over a fake game: an ImpactHierarchy per entity and a fake applyDamage.
// With -DOBSERVE_BENCH (observe_root_test.sh builds it once more, -O2, no sanitizer) it prints what the read adds to one
// observed call; it fails only on a wrong answer.
#include <algorithm>
#include <array>
#include <atomic>
#include <chrono>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <unordered_map>
#include <unordered_set>
#include <vector>
#include "natives_core.h"
#include "services/kiln_world.h"
using namespace kab;
#include "observe_slot_under_test.h"

namespace kab {
Engine E;
}
// ---- the fake game ----
std::atomic<uintptr_t> g_system{1};
std::unordered_map<uint32_t, std::array<uint8_t, 16>> g_inst;  // impact id -> instance (its entity at E.inst_entity)
uint8_t* kab::instance(uintptr_t, uint32_t id) {
    auto it = g_inst.find(id);
    return it == g_inst.end() ? nullptr : it->second.data();
}
bool kab::read_bytes(const void* p, void* o, size_t n) { std::memcpy(o, p, n); return true; }
bool kab::write_bytes(void* p, const void* v, size_t n) { std::memcpy(p, v, n); return true; }
void logw(const char*, ...) {}
void logi(const char*, ...) {}
int64_t qpc() { return 1; }
// keen::ecs::ImpactHierarchy (24 bytes): +0 parent, +4 root
std::unordered_map<uint32_t, std::array<uint8_t, 24>> g_hierarchy;
void set_root(uint32_t entity, uint32_t root) {
    std::array<uint8_t, 24> h{};
    std::memcpy(h.data() + 4, &root, 4);
    g_hierarchy[entity] = h;
}
int g_reads = 0, g_orig_calls = 0, g_reads_before_call = 0;
const void* KILN_CALL fake_read(const KilnForeignLayout*, const uint64_t*, KilnStr component, uint32_t entity, uint32_t* size,
                                KilnResult* rc) {
    ++g_reads;
    if (!g_orig_calls) ++g_reads_before_call;
    *size = 0;
    *rc = KILN_OK;
    if (std::string_view(component.ptr, component.len) != "ImpactHierarchy") return *rc = KILN_ERR_NOT_FOUND, nullptr;
    auto it = g_hierarchy.find(entity);
    if (it == g_hierarchy.end()) return nullptr;  // an entity without one: null, no error (kiln.world's foreign_read)
    *size = 24;
    return it->second.data();
}
void* KILN_CALL fake_write(const KilnForeignLayout*, const uint64_t*, KilnStr, uint32_t, uint32_t* size, KilnResult* rc) {
    *size = 0;
    *rc = KILN_ERR_NOT_FOUND;
    return nullptr;
}
KilnResult KILN_CALL fake_attr(const KilnForeignLayout*, const uint64_t*, void*) { return KILN_OK; }
// the game's applyDamage: answers 1 (not blocked)
NativeResult* fake_apply_damage(NativeResult* out, ArgSlice*, NativeCtx*) {
    ++g_orig_calls;
    out->error = 0;
    out->value = 1;
    return out;
}

// ---- abilities.cpp's state the extracted code uses ----
std::atomic<uint64_t> c_native_calls{0}, c_wrap{0}, c_attach_entered{0}, c_attach_skipped{0}, c_observed{0}, c_dropped{0};
std::atomic<uint64_t> g_step{7};
std::atomic<uint32_t> g_interest{0};
std::mutex g_ev_mu;
std::vector<KilnAbilityEvent> g_events;
constexpr size_t kMaxEvents = 4096;
bool bounded_lock(std::mutex& mu) { mu.lock(); return true; }
KilnNativeWrapFn g_wrap_fn = nullptr;
void* g_wrap_user = nullptr;
struct EcsView { KilnForeignLayout l{}; int32_t system_slot = -1; };
std::atomic<const EcsView*> g_ecs{nullptr}, g_ecs_checked{nullptr};
std::atomic<uint32_t> g_ecs_state{KILN_NATIVE_ECS_ON}, g_ecs_reason{0};
const KilnWorldApi* g_world_api = nullptr;
// ecs_serial_now as production has it: the server world's pin byte and whether this is the world's thread (two calls into
// the core and a guarded one-byte read); the test decides the answer
uintptr_t (*volatile g_server_world)() = [] { return static_cast<uintptr_t>(1); };
bool (*volatile g_on_tick)() = [] { return true; };
uint8_t g_pin = 1;
bool g_pin_known = true;
uint32_t ecs_serial_now() {
    const uintptr_t w = g_server_world();
    uint8_t pin = 0;
    const bool known = g_pin_known && w && kab::read_bytes(&g_pin, &pin, 1);
    return ecs_serial(known, pin, g_on_tick());
}
const char* ecs_reason_text(uint32_t) { return ""; }
#include "observe_events_under_test.h"
#include "observe_under_test.h"
#include "observe_ecs_under_test.h"

int failed = 0;
#define CHECK(c) do { if (!(c)) { ++failed; std::printf("FAIL line %d: %s\n", __LINE__, #c); } } while (0)

namespace {
EcsView g_view;
KilnWorldApi g_api_table{};
uint64_t g_iterator[1]{};
uint32_t g_argv[25]{};

// The world: the bridge checked and on, impact_simulation's iterator in the frame
void world() {
    g_ecs = &g_view;
    g_ecs_checked = &g_view;
    g_ecs_state = KILN_NATIVE_ECS_ON;
    g_ecs_reason = 0;
    g_api_table.foreign_read = &fake_read;
    g_api_table.foreign_write = &fake_write;
    g_api_table.foreign_attr_changed = &fake_attr;
    g_world_api = &g_api_table;
    g_pin = 1;
    g_pin_known = true;
    E.inst_entity = 8;
}
// an instance `impact` of `program` running on `self`
NativeCtx frame(uint32_t impact, uint32_t program, uint32_t self) {
    std::array<uint8_t, 16> inst{};
    std::memcpy(inst.data() + 8, &self, 4);
    g_inst[impact] = inst;
    NativeCtx ctx{};
    ctx.iter_ctx = reinterpret_cast<uintptr_t>(g_iterator);
    ctx.impact_id = impact;
    ctx.program_id = program;
    ctx.site = 3;
    return ctx;
}
Slot& damage_slot() {
    Slot& s = g_slots[7];
    s.hash = KILN_NATIVE_APPLY_DAMAGE;
    std::snprintf(s.name, sizeof s.name, "applyDamage");
    s.original.store(reinterpret_cast<NativeFn>(&fake_apply_damage));
    s.observe.store(true);
    s.kind.store(SLOT_WRAPPED);
    return s;
}
// The thunk's frame (thunk<I>: t_slot, t_ctx, the answer's defaults), then the slot's dispatch; `thunk_ctx` and `slot`
// stand for a frame the bridge must refuse
NativeResult call(Slot& s, NativeCtx& ctx, NativeCtx* thunk_ctx = nullptr, int slot = 7) {
    t_slot = slot;
    t_ctx = thunk_ctx ? thunk_ctx : &ctx;
    NativeResult out{};
    out.value = 1;
    ArgSlice args{g_argv, 25};
    dispatch_wrapped(s, &out, &args, &ctx);
    t_slot = -1;
    t_ctx = nullptr;
    return out;
}
const KilnAbilityEvent* last() { return g_events.empty() ? nullptr : &g_events.back(); }
}  // namespace

#ifdef OBSERVE_BENCH
// What the read adds to one observed applyDamage call: the production observe branch with the bridge on (the root read)
// and off (no read: the next Pre reads it), the queue drained as a Pre drains it. The fake game's ImpactHierarchy read
// is a hash-map find; kiln.world's foreign_read adds its own checks (REPORT.md bounds them).
int observe_bench() {
    world();
    Slot& s = damage_slot();
    g_interest = 1u << KILN_ABILITY_EV_NATIVE;
    for (uint32_t e = 1; e < 4096; ++e) set_root(e, e + 100000);
    NativeCtx ctx = frame(600, 0x7a120ee8u, 2050);
    constexpr int kCalls = 2'000'000;
    auto run = [&](uint32_t state, bool observe) {
        g_ecs_state = state;
        s.observe.store(observe);
        g_events.clear();
        g_events.reserve(kMaxEvents);
        const auto t0 = std::chrono::steady_clock::now();
        for (int i = 0; i < kCalls; ++i) {
            call(s, ctx);
            if (g_events.size() == kMaxEvents) g_events.clear();
        }
        const auto t1 = std::chrono::steady_clock::now();
        return std::chrono::duration<double, std::nano>(t1 - t0).count() / kCalls;
    };
    double off[5], on[5], none[5];
    for (int r = 0; r < 5; ++r) {  // interleaved, so a busy runner slows all three alike
        none[r] = run(KILN_NATIVE_ECS_ON, false);
        off[r] = run(KILN_NATIVE_ECS_OFF, true);
        on[r] = run(KILN_NATIVE_ECS_ON, true);
    }
    auto median = [](double* v) { std::sort(v, v + 5); return v[2]; };
    const double n = median(none), a = median(off), b = median(on);
    std::printf("observe_bench: applyDamage through dispatch_wrapped (host, -O2, median of 5 x %d calls): not observed %.1f ns, "
                "observed with the root read in the next Pre (bridge off) %.1f ns, observed with the root read at the call "
                "%.1f ns: +%.1f ns per observed call\n", kCalls, n, a, b, b - a);
    g_events.clear();
    g_ecs_state = KILN_NATIVE_ECS_ON;
    s.observe.store(true);
    call(s, ctx);
    if (!last() || last()->root != 2050 + 100000) {
        std::printf("observe_bench: FAIL the root read at the call is the entity's hierarchy root\n");
        return 1;
    }
    return 0;
}
#endif

int main() {
#ifdef OBSERVE_BENCH
    return observe_bench();
#endif
    world();
    Slot& s = damage_slot();
    g_interest = 1u << KILN_ABILITY_EV_NATIVE;
    const uint32_t caster = 5;

    // 1. A one-shot program (an area's explosion, 2050) deals damage and ends its entity in the same step: the root is read
    //    at the call, after the game's native ran, while the entity still has its ImpactHierarchy (the next Pre finds none)
    set_root(2050, caster);
    NativeCtx area = frame(600, 0x7a120ee8u, 2050);
    g_events.clear();
    g_reads = g_orig_calls = g_reads_before_call = 0;
    NativeResult out = call(s, area);
    g_hierarchy.erase(2050);  // the program ends its entity in this step
    CHECK(g_orig_calls == 1 && out.error == 0 && out.value == 1);  // the game's answer stands
    CHECK(g_events.size() == 1);
    CHECK(last() && last()->kind == KILN_ABILITY_EV_NATIVE && last()->native_hash == KILN_NATIVE_APPLY_DAMAGE &&
          last()->self == 2050 && last()->impact_id == 600 && last()->site == 3 && last()->result == 1);
    CHECK(last() && last()->root == caster);  // ImpactDamageEvent.Impact.Root: the caster
    CHECK(g_reads == 1 && g_reads_before_call == 0);  // one read, after the game's native ran
    CHECK(g_ecs_state == KILN_NATIVE_ECS_ON);

    // 2. A program that keeps running (a projectile, 2060): the root at the call is its hierarchy root, the value the next
    //    Pre read before (the Pre keeps a root its event has: events_test)
    set_root(2060, 6);
    NativeCtx projectile = frame(610, 0x1d4402efu, 2060);
    g_events.clear();
    call(s, projectile);
    CHECK(last() && last()->self == 2060 && last()->root == 6);

    // 3. The bridge off in this world (impact_simulation not serial here, a build without the pin): no read, root 0, and
    //    the next Pre reads it as before
    g_ecs_state = KILN_NATIVE_ECS_OFF;
    g_events.clear();
    g_reads = 0;
    call(s, projectile);
    CHECK(last() && last()->root == 0 && g_reads == 0 && g_ecs_state == KILN_NATIVE_ECS_OFF);
    g_ecs_state = KILN_NATIVE_ECS_ON;

    // 4. An entity without an ImpactHierarchy (an actor's own program, an unowned TNT): root 0 (the Pre reads it, as
    //    before), and the bridge stays on
    NativeCtx actor = frame(620, 0x2222u, 2070);
    g_events.clear();
    call(s, actor);
    CHECK(last() && last()->self == 2070 && last()->root == 0 && g_ecs_state == KILN_NATIVE_ECS_ON);

    // 5. Nothing observes: no event and no read (the interest bit is clear: no listener wants native events)
    g_interest = 0;
    g_events.clear();
    g_reads = 0;
    call(s, projectile);
    CHECK(g_events.empty() && g_reads == 0);
    g_interest = 1u << KILN_ABILITY_EV_NATIVE;
    // ... or the native is not observed (wrapped for an attachment only)
    s.observe.store(false);
    call(s, projectile);
    CHECK(g_events.empty() && g_reads == 0);
    s.observe.store(true);

    // 6. The bridge's own checks stay: the active frame (ctx == t_ctx), a native's thunk, and the serial condition
    NativeCtx other = projectile;
    g_events.clear();
    g_reads = 0;
    call(s, projectile, &other);  // not the frame the thunk runs
    CHECK(last() && last()->root == 0 && g_reads == 0);
    g_events.clear();
    call(s, projectile, nullptr, -1);  // outside a native's thunk
    CHECK(last() && last()->root == 0 && g_reads == 0 && g_ecs_state == KILN_NATIVE_ECS_ON);
    g_on_tick = [] { return false; };  // a call off the world's thread: off for the world, with its reason, and no read
    g_events.clear();
    g_reads = 0;
    call(s, projectile);
    CHECK(last() && last()->root == 0 && g_reads == 0 && g_ecs_state == KILN_NATIVE_ECS_OFF &&
          g_ecs_reason == KILN_NATIVE_ECS_REASON_NOT_SERIAL);
    g_on_tick = [] { return true; };

    std::printf("observe_root_test: %d failures\n", failed);
    return failed ? 1 : 0;
}

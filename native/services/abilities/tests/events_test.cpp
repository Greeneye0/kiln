// SPDX-License-Identifier: MIT
// Production event queue/stop/delivery on the host; no engine or Windows hooks.
#include <atomic>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <thread>
#include <unordered_map>
#include <unordered_set>
#include <vector>
#include "kiln_api.h"
#include "services/kiln_abilities.h"

std::mutex g_mu, g_ev_mu;
std::vector<KilnAbilityEvent> g_events, g_batch;
constexpr size_t kMaxEvents = 4096;
std::atomic<uint64_t> g_step{1}, c_dropped{0}, c_delivered{0};
std::atomic<uint32_t> g_interest{0}, g_inflight{0}, g_ecs_state{0}, g_ecs_reason{0};
std::atomic<uintptr_t> g_system{0}, g_prog_registry{0}, g_native_registry{0};
std::atomic<void*> g_ecs{nullptr};
std::atomic<bool> g_programs_ready{false};
uintptr_t g_cap_registry = 0, g_setup_world = 0, g_setup_registry = 0;
struct Slot { uintptr_t registered_in = 0; };
std::vector<Slot> g_slots;
struct KProgram { uintptr_t inserted_in = 0; };
std::vector<KProgram> g_programs;
std::unordered_set<uint32_t> g_held;
std::unordered_map<uint32_t, uint64_t> g_canceled;
std::unordered_map<uint32_t, int> g_impact_ovr, g_entity_ovr;
struct Tracked { uint32_t program, self; };
std::unordered_map<uint32_t, Tracked> g_tracked;
struct Call { int state = 0, error = 0, value = 0; };
std::unordered_map<uint64_t, Call> g_calls;
std::unordered_map<uint64_t, uint64_t> g_call_key;
struct { int inst_program = 0; } E;
KilnAbilityListenerFn g_listener = nullptr;
void* g_listener_user = nullptr;
std::vector<uint32_t> destroyed;
struct Spawn { void (*destroy)(uint32_t); } spawn{[](uint32_t e) { destroyed.push_back(e); }};
Spawn* g_spawn = &spawn;
constexpr int64_t kRetireWaitNs = 2'000'000;
int64_t now_ns() { return 0; }
void SwitchToThread() { std::this_thread::yield(); }
void logw(const char*, ...) {}
void logi(const char*, ...) {}
void holds_clear() {}
int tag_stops = 0;  // kiln#339: a used item's entity-tag caches go at the next call after a server world's stop
void programs_world_stopped() {}  // since 0.2.0-dev.33.40 (programs_test checks it)
void tags_world_stopped() { ++tag_stops; }
void recount_pending() {}
bool bounded_lock(std::mutex& mu) { mu.lock(); return true; }
uint8_t* instance(uintptr_t, uint32_t) { return nullptr; }
bool read_bytes(const void* p, void* out, size_t n) { std::memcpy(out, p, n); return true; }
// the Pre's read of an entity's root: the entity's id, or what a test put here (0: the entity is gone by the Pre)
std::unordered_map<uint32_t, uint32_t> pre_roots;
uint32_t root_of(uintptr_t, uint32_t e) { auto it = pre_roots.find(e); return it == pre_roots.end() ? e : it->second; }
KilnAbilityEvent new_event(uint32_t kind) { KilnAbilityEvent ev{}; ev.kind = kind; return ev; }
uint32_t seh_listener(KilnAbilityListenerFn fn, KilnAbilityEvent* ev, uint32_t n, void* user, bool*) {
    return fn(ev, n, user);
}
// G10: delivery runs inside the Gate's event dispatch (core/src/gate_events.h); a stand-in that does nothing (INT3: the
// suite did not compile since G10 put the dispatch into the delivery it extracts)
namespace kiln::gate::events {
struct Kind {};
struct Dispatch {
    Dispatch(Kind&, const void*, size_t) {}
};
}  // namespace kiln::gate::events
kiln::gate::events::Kind g_gate_starting;
#include "events_under_test.h"

int failed = 0;
#define CHECK(c) do { if (!(c)) { ++failed; std::printf("FAIL line %d: %s\n", __LINE__, #c); } } while (0)
int received = 0;
uint32_t KILN_CALL cancel(KilnAbilityEvent* events, uint32_t count, void*) {
    received += count;
    for (uint32_t i = 0; i < count; ++i) events[i].canceled = 1;
    return KILN_ABILITY_INTEREST_HOLD;
}

int main() {
    g_listener = &cancel;  // resident plugin, intentionally retained between worlds
    g_interest = KILN_ABILITY_INTEREST_HOLD;
    KilnAbilityEvent ev{};
    ev.kind = KILN_ABILITY_EV_IMPACT_STARTED;
    ev.impact_id = 27;
    ev.self = 2048;
    ev.held = 1;
    // A worker's final step queues this; no further Pre in A.
    std::thread worker([&] { push_event(ev); });
    worker.join();
    g_batch.push_back(ev);  // previous Pre's scratch must also retire
    KilnWorldEvent world{};
    world.kind = KILN_WORLD_CLIENT;
    world.event = KILN_WORLD_STOPPING;
    on_world(&world, nullptr);
    CHECK(g_events.size() == 1 && g_batch.size() == 1);
    CHECK(tag_stops == 0);  // a client world's stop keeps the server's item-tag caches
    world.kind = KILN_WORLD_SERVER;
    on_world(&world, nullptr);  // engine jobs have drained
    CHECK(g_events.empty() && g_batch.empty());
    CHECK(tag_stops == 1);
    CHECK(g_listener == &cancel);
    deliver(0xB);  // B reused entity 2048
    CHECK(received == 0);
    CHECK(destroyed.empty());
    CHECK(g_canceled.empty());
    // Current-world events still deliver and cancel normally.
    push_event(ev);
    deliver(0xB);
    CHECK(received == 1);
    CHECK(destroyed == std::vector<uint32_t>{2048});
    CHECK(g_canceled.count(27) == 1);
    // #108: a server world that starts while the last one's state is here (its stop was not seen) clears it as a stop
    // does; a start after a stop clears nothing (events of the new world stay)
    g_setup_world = 0xB;
    g_prog_registry = 0x300;
    g_programs.push_back(KProgram{0x300});
    push_event(ev);
    world.event = KILN_WORLD_STARTED;
    world.session = 2;
    on_world(&world, nullptr);
    CHECK(g_events.empty() && g_setup_world == 0 && g_prog_registry == 0 && g_programs[0].inserted_in == 0);
    CHECK(tag_stops == 2);  // as a stop
    push_event(ev);
    on_world(&world, nullptr);
    CHECK(g_events.size() == 1);
    CHECK(tag_stops == 2);  // a start after a stop: nothing
    // 33.24: a signal's root read at the signal (dispatch_signal, through the bridge) stays at the Pre, whose read finds no
    // entity when the program ended it in the step it signalled (around, cone, self, target, point, projectile, on-hit); a
    // signal without one (the bridge off) still gets the Pre's read, as before
    static std::vector<std::pair<uint32_t, uint32_t>> seen;  // (self, root) delivered
    g_listener = [](KilnAbilityEvent* events, uint32_t count, void*) -> uint32_t {
        for (uint32_t i = 0; i < count; ++i) seen.emplace_back(events[i].self, events[i].root);
        return KILN_ABILITY_INTEREST_HOLD;
    };
    g_events.clear();
    KilnAbilityEvent signal{};
    signal.kind = KILN_ABILITY_EV_SIGNAL;
    signal.impact_id = 40;
    signal.self = 4096;
    signal.root = 15;           // the caster, read at the signal
    pre_roots[4096] = 0;        // the program destroyed its entity in that step: gone at the Pre
    push_event(signal);
    KilnAbilityEvent late = signal;
    late.impact_id = 41;
    late.self = 4097;
    late.root = 0;              // the bridge was off: the Pre reads it
    pre_roots[4097] = 25;
    push_event(late);
    deliver(0xB);
    CHECK(seen.size() == 2);
    CHECK(seen.size() == 2 && seen[0] == std::make_pair(4096u, 15u));
    CHECK(seen.size() == 2 && seen[1] == std::make_pair(4097u, 25u));
    // 33.25: an observed native's root is read at the call too (dispatch_wrapped, observe_root_test): an area's damage keeps
    // its caster though the program ended its entity in that step; one without (the bridge off) gets the Pre's read
    seen.clear();
    KilnAbilityEvent damage{};
    damage.kind = KILN_ABILITY_EV_NATIVE;
    damage.native_hash = KILN_NATIVE_APPLY_DAMAGE;
    damage.impact_id = 50;
    damage.self = 4100;
    damage.root = 15;           // the caster, read at the call
    pre_roots[4100] = 0;        // gone at the Pre
    push_event(damage);
    KilnAbilityEvent buff = damage;
    buff.native_hash = KILN_NATIVE_APPLY_BUFF;
    buff.impact_id = 51;
    buff.self = 4101;
    buff.root = 0;              // the bridge was off: the Pre reads it
    pre_roots[4101] = 26;
    push_event(buff);
    deliver(0xB);
    CHECK(seen.size() == 2 && seen[0] == std::make_pair(4100u, 15u));
    CHECK(seen.size() == 2 && seen[1] == std::make_pair(4101u, 26u));
    std::printf("events_test: %d failures\n", failed);
    return failed ? 1 : 0;
}

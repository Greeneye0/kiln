// SPDX-License-Identifier: MIT
// Actual slot and add_kiln_native code, against a fake engine registry. Since 0.2.0-dev.32.37 (native-pool) also the
// routers: Kiln's natives take no key, programs reach them through kiln.Route<argc> (run.sh builds it with ASan/UBSan
// and with TSan).
#include <algorithm>
#include <array>
#include <atomic>
#include <chrono>
#include <map>
#include <thread>
#include <string>
#include <cstdio>
#include <cassert>
#include <cstdarg>
#include <mutex>
#include <unordered_map>
#include <unordered_set>
#include <vector>
#include "natives_core.h"
#include "../../owner_retire.h"  // bugs-1206: add_kiln_native's revoked check (registration_under_test.h)
using namespace kab;
#include "slot_under_test.h"
std::mutex g_mu;
std::unordered_map<uint32_t, int> g_slot_of;
std::unordered_map<uint32_t, uint32_t> g_vanilla_argc, g_declared;
std::unordered_set<uint32_t> g_refused_vanilla;  // since 0.2.0-dev.32.37 (review): refuse_vanilla_shadows
std::unordered_map<uint32_t, std::vector<KilnNativeArg>> g_typed;
std::vector<const std::vector<KilnNativeArg>*> g_retired_typed;
struct Captured { uint32_t hash; };
std::vector<Captured> g_captured;
uintptr_t g_setup_registry = 1;
uint32_t engine_argc = 0;
#include "alloc_under_test.h"
// the game's registry: keys Kiln added (only routers now), and whether it has room for one more
std::atomic<int> engine_keys{0};
bool engine_room = true;
bool registry_room(uintptr_t) { return engine_room; }
// the map's keys and capacity as kiln.abilities reads them (registry + natives_map 0x20: capacity +0x10, count +0x54)
bool registry_keys(uintptr_t r, uint32_t* count, uint64_t* cap) {
    if (r < 0x1000) return false;  // the older rows' token registry (1): unreadable
    std::memcpy(cap, reinterpret_cast<const uint8_t*>(r) + 0x30, 8);
    std::memcpy(count, reinterpret_cast<const uint8_t*>(r) + 0x74, 4);
    return true;
}
bool register_slot_in(int i, uintptr_t r) {
    if (i < 0 || i >= kThunkSlots) return false;  // the production guard: only wraps and routers have thunks
    engine_argc = g_slots[i].argc;
    g_slots[i].registered_in = r;
    ++engine_keys;
    return true;
}
// kiln.log's warnings, kept (the routers' refusals and the setup's say which native)
std::mutex g_logw_mu;
std::vector<std::string> g_logw;
void logw(const char* f, ...) {
    char b[512];
    va_list a;
    va_start(a, f);
    std::vsnprintf(b, sizeof b, f, a);
    va_end(a);
    std::lock_guard lock(g_logw_mu);
    g_logw.emplace_back(b);
}
bool logged(const char* part) {
    std::lock_guard lock(g_logw_mu);
    for (const auto& l : g_logw)
        if (l.find(part) != std::string::npos) return true;
    return false;
}
std::atomic<bool> g_programs_ready{false};
bool g_have_programs = true, g_have_natives = false;
std::atomic<uintptr_t> g_prog_registry{1};
std::unordered_set<uint32_t> g_vanilla_programs{1};
uint32_t g_last_count = 0, registry_count = 1;
uint64_t g_count_stable_since = 0;
std::atomic<uint64_t> g_step{1};
bool kab::program_map(uintptr_t, MapView* m) { m->count = &registry_count; return true; }
bool kab::read_bytes(const void* p, void* out, size_t n) { std::memcpy(out, p, n); return true; }
void selftest_programs(uintptr_t) {}
bool program_present = false, attachment_active = true;
void check_attachments(uintptr_t) { attachment_active = program_present; }
uint32_t refresh_programs() { program_present = true; return 1; }
void logi(const char*, ...) {}
struct ManagedCall { uint64_t id; int slot; uint8_t state, error, value; uint64_t step; bool delivered; };
std::unordered_map<uint64_t, ManagedCall> g_calls;
std::unordered_map<uint64_t, uint64_t> g_call_key;
uint64_t g_call_seq = 0;
std::atomic<uint64_t> c_managed_calls{0}, c_managed_suspends{0};
bool refused_typed(Slot&, NativeResult*, ArgSlice*, NativeCtx*) { return false; }
bool bounded_lock(std::mutex& m) { return m.try_lock(); }
uint32_t self_of(uint32_t) { return 0; }
KilnAbilityEvent new_event(uint32_t kind) { KilnAbilityEvent e{}; e.kind = kind; return e; }
void capture_args(KilnAbilityEvent&, ArgSlice*, NativeCtx*) {}
bool event_room = false;
bool push_event(const KilnAbilityEvent&) { return event_room; }
std::atomic<uint32_t> g_inflight{0};
std::vector<const AttachSet*> g_retired;
void log_native_usage(const char*);  // check_programs_ready's line (routing_under_test.h, below)
#include "registration_under_test.h"
// bugs-1206: the core revokes an owner (retire_under_test.h: register_sync, take_off, release_owner, the observer)
bool on_tick() { return true; }
thread_local int t_slot = -1;
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 1;
int64_t now_ns() { return 0; }
constexpr int64_t kRetireWaitNs = 0;
void SwitchToThread() {}
std::atomic<uint64_t> c_retire_deferred{0};
std::vector<Attachment> g_attachments;
void publish_set(uint32_t) {}
void start_watchdog() {}
void retry_waiting() {}
// since 0.2.0-dev.32.37 (kiln#116): release_owner drops the owner's impact tracks (impact_watch.cpp)
std::vector<KilnOwner> g_tracks_dropped;
namespace iw {
void drop_owner(KilnOwner owner) { g_tracks_dropped.push_back(owner); }
}  // namespace iw
#include "retire_under_test.h"

// ---- since 0.2.0-dev.32.37 (native-pool): the routers (routing_under_test.h: dispatch_native, dispatch_routed,
// argc_of, router_slot, ensure_routers, route_program, native_usage) ----
namespace kab {
Engine E;
}
std::atomic<uint64_t> c_dead_calls{0};
thread_local NativeCtx* t_route_ctx = nullptr;
thread_local uint32_t t_route_site = 0;
// what the routed native saw (this thread's last call): its slot's hash, the site in its call, its argument count
thread_local uint32_t t_seen_hash = 0, t_seen_site = 0;
thread_local uint64_t t_seen_argc = 0;
void dispatch_log(NativeResult* out, ArgSlice*, NativeCtx* ctx) {
    t_seen_hash = fnv1a("kiln.Log");
    t_seen_site = ctx->site;
    out->error = 0;
    out->value = 7;
}
void dispatch_signal(NativeResult* out, ArgSlice*, NativeCtx* ctx) {
    t_seen_hash = fnv1a("kiln.Signal");
    t_seen_site = ctx->site;
    out->error = 0;
    out->value = 8;
}
void dispatch_sync(Slot& s, NativeResult* out, ArgSlice* args, NativeCtx* ctx) {
    t_seen_hash = s.hash;
    t_seen_site = ctx->site;
    t_seen_argc = args->count;
    out->error = 0;
    out->value = static_cast<uint8_t>(s.hash);
}
#include "routing_under_test.h"

namespace routing {
// the game's native map as kiln.abilities reads it (registry + natives_map 0x20: capacity +0x10, count +0x54)
alignas(8) uint8_t g_registry[0x100];
void set_keys(uint32_t count) { std::memcpy(g_registry + 0x20 + 0x54, &count, 4); }

std::vector<uint8_t> program_of(const std::vector<uint32_t>& code) {
    std::vector<uint8_t> b(64 + code.size() * 4);
    auto* h = reinterpret_cast<ProgramHeader*>(b.data());
    h->code.offset = static_cast<int32_t>(64 - offsetof(ProgramHeader, code));
    h->code.count = static_cast<uint32_t>(code.size());
    std::memcpy(b.data() + 64, code.data(), code.size() * 4);
    return b;
}
uint32_t* code_of(std::vector<uint8_t>& b) { return reinterpret_cast<uint32_t*>(b.data() + 64); }
uint32_t words(const std::vector<uint8_t>& b) { return static_cast<uint32_t>((b.size() - 64) / 4); }

struct Call {
    uint32_t hash, site, argc;
};
// A program calling each native in turn (its argc pushes of variable 0, the ECALL, a POP), then HALT.
std::vector<uint32_t> calls_code(const std::vector<Call>& calls) {
    std::vector<uint32_t> code;
    for (const Call& c : calls) {
        for (uint32_t a = 0; a < c.argc; ++a) code.insert(code.end(), {11, 0xFFFF0000u});
        code.insert(code.end(), {19, c.site, c.hash, 27});
    }
    code.push_back(30);
    return code;
}
// What add_program does with a verified program: its routers, then the rewrite of Kiln's copy under g_mu.
std::string route(std::vector<uint8_t>& b, uint32_t* routed = nullptr) {
    if (std::string why = ensure_routers(b.data(), b.size(), true); !why.empty()) return why;
    std::lock_guard lock(g_mu);
    return route_program(b.data(), routed);
}
// The ECALL at pc of a routed program, as the interpreter makes it: the router's thunk with the router's argc popped and
// the site in the code; then what the thunk does after the call (the site Kiln numbered back, t_slot back).
NativeResult call_at(const uint32_t* code, uint32_t pc, uint32_t* site_after = nullptr) {
    const int argc = router_argc(code[pc + 2]);
    assert(argc >= 0 && g_router_slot[argc] >= 0);
    static thread_local uint32_t argv[32] = {};
    ArgSlice args{argv, static_cast<uint64_t>(argc)};
    NativeCtx ctx{};
    ctx.site = code[pc + 1];
    NativeResult out{};
    out.value = 1;
    t_seen_hash = t_seen_site = 0;
    t_slot = g_router_slot[argc];
    dispatch_routed(g_router_slot[argc], &out, &args, &ctx);
    if (t_route_ctx) {
        assert(t_route_ctx == &ctx && t_route_site == code[pc + 1]);
        t_route_ctx->site = t_route_site;
        t_route_ctx = nullptr;
    }
    t_slot = -1;
    if (site_after) *site_after = ctx.site;
    return out;
}
const KilnNativeWrapFn kFn = [](KilnNativeCall*, void*) {};
std::string name_of(int mod, int k) { return "pool" + std::to_string(mod) + ".Fn" + std::to_string(k); }
uint32_t reg_sync(KilnOwner owner, const std::string& name, uint32_t argc) {
    uint32_t hash = 0, refusal = 0;
    const KilnResult rc = t_native_register_sync(owner, KilnStr{name.data(), name.size()}, argc, kFn, nullptr, &hash, &refusal);
    return rc == KILN_OK ? hash : 0;
}
}  // namespace routing

void routing_test() {
    using namespace routing;
    static KilnApi api{};
    api.on_tick_thread = [] { return true; };
    g_api = &api;
    g_have_natives = true;
    std::memset(g_registry, 0, sizeof g_registry);
    const uint64_t cap = 256;
    std::memcpy(g_registry + 0x20 + 0x10, &cap, 8);
    set_keys(107);
    g_setup_registry = reinterpret_cast<uintptr_t>(g_registry);
    const uint32_t kApplyBuff = 0x91f30b26u;
    g_vanilla_argc[kApplyBuff] = 5;
    engine_keys = 0;
    std::string why;

    // 120 natives from four mods (30 each, argc 0..5), and Kiln's kiln.Log and kiln.Signal: no key for any of them
    std::vector<Call> all;
    for (int m = 0; m < 4; ++m)
        for (int k = 0; k < 30; ++k) {
            const uint32_t argc = static_cast<uint32_t>(k % 6);
            const uint32_t h = reg_sync(40 + m, name_of(m, k), argc);
            assert(h && g_slot_of.at(h) >= kThunkSlots);
            uint32_t st = 0;
            assert(t_native_state(h, &st) == KILN_OK && st == KILN_NATIVE_STATE_LIVE);
            all.push_back({h, 0x7e570000u + static_cast<uint32_t>(m * 100 + k), argc});
        }
    uint32_t hlog = 0, hsig = 0;
    assert(add_kiln_native(5, "kiln.Log", 1, SLOT_LOG, &hlog, why) >= kThunkSlots);
    assert(add_kiln_native(5, "kiln.Signal", 2, SLOT_SIGNAL, &hsig, why) >= kThunkSlots);
    all.push_back({hlog, 0x10, 1});
    all.push_back({hsig, 0x11, 2});
    assert(engine_keys == 0);

    // a program calling all 122 and a game native goes in routed: six routers (argc 0..5) are its only keys
    auto calls = all;
    calls.push_back({kApplyBuff, 0x99, 5});
    auto p1 = program_of(calls_code(calls));
    const auto orig = p1;
    uint32_t routed = 0;
    assert(route(p1, &routed).empty() && routed == 122);
    assert(engine_keys == 6);
    for (uint32_t a = 0; a <= 5; ++a) {
        const int r = g_router_slot[a];
        assert(r >= 0 && r < kThunkSlots && g_slots[r].kind.load() == SLOT_ROUTER && g_slots[r].argc == a);
        assert(g_slots[r].hash == router_hash(a) && std::string(g_slots[r].name) == "kiln.Route" + std::to_string(a));
        assert(g_slots[r].registered_in == g_setup_registry);
    }
    assert(g_router_slot[6] == -1);
    const uint32_t* code = code_of(p1);
    const auto pcs = ecall_pcs(code, words(p1));
    assert(pcs.size() == calls.size());
    const uint64_t routed0 = routed_calls();
    for (size_t i = 0; i < calls.size(); ++i) {
        const uint32_t pc = pcs[i];
        if (calls[i].hash == kApplyBuff) {  // the game's native keeps its call and its key
            assert(code[pc + 2] == kApplyBuff && code[pc + 1] == 0x99);
            continue;
        }
        assert(code[pc + 2] == router_hash(calls[i].argc) && (code[pc + 1] & 0xFF000000u) == RouteTable::kTag);
        uint32_t after = 0;
        const NativeResult out = call_at(code, pc, &after);
        // the native ran with the program's own site and its own argument count; the program's site came back after
        assert(out.error == 0 && t_seen_hash == calls[i].hash && t_seen_site == calls[i].site && after == code[pc + 1]);
        if (calls[i].hash != hlog && calls[i].hash != hsig) assert(t_seen_argc == calls[i].argc && out.value == static_cast<uint8_t>(calls[i].hash));
    }
    assert(std::memcmp(orig.data(), p1.data(), 64) == 0);  // the header as given; only ECALL operands change
    assert(routed_calls() == routed0 + 122);  // the per-thread shards add up (native_counters' routed_calls)

    // the same call sites in another program share their routes; new sites get new ones
    const uint32_t routes = g_routes.size();
    assert(routes == 122);
    {
        std::vector<Call> again(all.begin(), all.begin() + 10);
        again.push_back({all[0].hash, 0x5150, all[0].argc});
        auto p2 = program_of(calls_code(again));
        assert(route(p2).empty() && g_routes.size() == routes + 1 && engine_keys == 6);
        assert(code_of(p2)[ecall_pcs(code_of(p2), words(p2))[0] + 1] == code[pcs[0] + 1]);
    }

    // a mod unloads: its 30 natives answer 0x1F (their routes stay); the other mods' are untouched
    const uint64_t dead0 = c_dead_calls.load();
    assert(release_owner(41, 0) == KILN_OK);
    for (size_t i = 0; i < 120; ++i) {
        const NativeResult out = call_at(code, pcs[i]);
        uint32_t st = 0;
        assert(t_native_state(all[i].hash, &st) == KILN_OK);
        if (i / 30 == 1) assert(out.error == kErrUnknownNative && st == KILN_NATIVE_STATE_DEAD);
        else assert(out.error == 0 && t_seen_hash == all[i].hash);
    }
    assert(c_dead_calls.load() == dead0 + 30);
    // ... and loads again (owner 44): the same slots, the same routes, no new key; one native now takes 3 arguments
    for (int k = 0; k < 30; ++k) {
        const uint32_t argc = k == 7 ? 3u : static_cast<uint32_t>(k % 6);
        const uint32_t h = reg_sync(44, name_of(1, k), argc);
        assert(h == all[30 + k].hash && g_slots[g_slot_of.at(h)].argc == argc);
    }
    const uint64_t argc0 = c_route_argc.load();
    for (int k = 0; k < 30; ++k) {
        const NativeResult out = call_at(code, pcs[30 + k]);
        if (k == 7) assert(out.error == kErrTypeMismatch);  // its program was checked for 1 argument: refused, not misread
        else assert(out.error == 0 && t_seen_hash == all[30 + k].hash);
    }
    assert(c_route_argc.load() == argc0 + 1 && engine_keys == 6 && g_routes.size() == routes + 1);
    // (review) kiln.log names the native, its site and both counts
    assert(logged("pool1.Fn7") && logged("with 1 argument(s), but the native is registered with 3 now: answered 0x2C"));
    {  // a program registered now gets the new count (the router of 3)
        auto p3 = program_of(calls_code({{all[37].hash, 0x37, 3}}));
        assert(route(p3).empty());
        const uint32_t pc = ecall_pcs(code_of(p3), words(p3))[0];
        assert(code_of(p3)[pc + 2] == router_hash(3) && call_at(code_of(p3), pc).error == 0 && t_seen_argc == 3);
    }

    // declared, not registered yet: the program goes in, its calls answer 0x1F until the native registers
    {
        const uint32_t later = fnv1a("pool9.Later");
        assert(t_native_declare(later, 2) == KILN_OK);
        auto p4 = program_of(calls_code({{later, 0x44, 2}}));
        assert(route(p4).empty());
        const uint32_t pc = ecall_pcs(code_of(p4), words(p4))[0];
        const uint64_t miss0 = c_route_misses.load(), dead1 = c_dead_calls.load();
        assert(call_at(code_of(p4), pc).error == kErrUnknownNative && c_route_misses.load() == miss0 + 1);
        // (review) a miss is no dead call (dead_calls: natives taken off); kiln.log names the native and its site
        assert(c_dead_calls.load() == dead1 && logged("which is not registered (only declared, or no route): answered 0x1F"));
        assert(reg_sync(49, "pool9.Later", 2) == later);
        const NativeResult out = call_at(code_of(p4), pc);
        assert(out.error == 0 && t_seen_hash == later && t_seen_site == 0x44);
    }

    // a program that calls a router itself is refused; so is a site no route names (0x1F), and a router as a native
    {
        auto direct = program_of(calls_code({{router_hash(2), 0x45, 2}}));
        why = route(direct);
        assert(why.find("kiln.Route2") != std::string::npos);
        const uint32_t beyond[] = {19, RouteTable::site_of(g_routes.size() + 10), router_hash(2), 27, 30};  // no route yet
        const uint32_t untagged[] = {19, 0x12345678u, router_hash(2), 27, 30};                           // not Kiln's
        assert(call_at(beyond, 0).error == kErrUnknownNative && call_at(untagged, 0).error == kErrUnknownNative);
        assert(reg_sync(50, "pool9.Route2", 2) != 0);  // a name is fine; only a router's hash is not
        static_assert(fnv1a("spoof.dFmadsX") == router_hash(1));  // an FNV-1a collision with kiln.Route1: refused
        uint32_t refusal = 0, hc = 0;
        assert(t_native_register_sync(50, KilnStr{"spoof.dFmadsX", 13}, 1, kFn, nullptr, &hc, &refusal) == KILN_ERR_INVALID_ARGUMENT);
        assert(refusal == KILN_NATIVE_REFUSED_TAKEN && hc == router_hash(1) && !g_slot_of.count(hc));
        uint32_t h = 0;
        assert(add_kiln_native(0, "kiln.Route2", 2, SLOT_MANAGED_SYNC, &h, why) < 0 && h == router_hash(2));
        assert(t_native_declare(router_hash(4), 4) == KILN_ERR_INVALID_ARGUMENT);
        const KilnNativeArg any{};
        assert(t_native_declare_typed(router_hash(4), 1, &any) == KILN_ERR_INVALID_ARGUMENT);
    }

    // a router a program needs and the registry has no room for: the program is refused with why; later, with room, in
    {
        const uint32_t nine = reg_sync(51, "pool9.Nine", 9);
        auto p5 = program_of(calls_code({{nine, 0x90, 9}}));
        engine_room = false;
        set_keys(128);
        why = route(p5);
        assert(why.find("no room for kiln.Route9") != std::string::npos && why.find("128 of the 128") != std::string::npos);
        assert(engine_keys == 6);
        engine_room = true;
        set_keys(113);
        assert(route(p5).empty() && engine_keys == 7);
    }

    // the numbers: per mod, no key each; the routers and routes
    {
        const NativeUsage u = native_usage(true);
        assert(u.routers == 7 && u.router_argc.size() == 7 && u.router_argc.back() == 9);
        assert(u.registry_keys == 113 && u.registry_key_limit == 128 && u.game_keys == 1);
        assert(u.routes == g_routes.size() && u.natives >= 124);
        std::map<std::string, uint32_t> by(u.by_mod.begin(), u.by_mod.end());
        assert(by["pool0"] == 30 && by["pool1"] == 30 && by["pool2"] == 30 && by["pool3"] == 30 && by["kiln"] >= 2);
        assert(u.by_mod.front().second >= u.by_mod.back().second);
    }

    // TSan: routers' calls on three job threads while the tick thread registers 50 more natives, routes their program
    // and takes a mod's natives off
    {
        std::atomic<bool> stop{false};
        std::atomic<uint64_t> answered{0}, dead{0}, wrong{0};
        std::vector<std::thread> jobs;
        for (int j = 0; j < 3; ++j)
            jobs.emplace_back([&, j] {
                uint32_t n = static_cast<uint32_t>(j);
                while (!stop.load(std::memory_order_acquire)) {
                    n = (n * 1103515245u + 12345u) % 120;
                    if (n / 30 == 1) continue;  // the revived mod: one native of it answers 0x2C
                    const NativeResult out = call_at(code, pcs[n]);
                    if (out.error == 0 && t_seen_hash == all[n].hash && t_seen_site == all[n].site) answered.fetch_add(1);
                    else if (out.error == kErrUnknownNative && n / 30 == 3) dead.fetch_add(1);
                    else wrong.fetch_add(1);
                }
            });
        // (review) a fourth job thread calls the native whose argument count changes (pool1.Fn7: its program was routed
        // for 1) while the tick thread takes it off and registers it again with 1 or 3, over and over: it answers, 0x2C or
        // 0x1F, never anything else (Slot::argc is read and written atomically)
        std::atomic<uint64_t> revived_calls{0};
        jobs.emplace_back([&] {
            while (!stop.load(std::memory_order_acquire)) {
                const NativeResult out = call_at(code, pcs[37]);
                if (out.error == 0 ? t_seen_hash != all[37].hash
                                   : out.error != kErrTypeMismatch && out.error != kErrUnknownNative)
                    wrong.fetch_add(1);
                revived_calls.fetch_add(1, std::memory_order_relaxed);
            }
        });
        std::vector<Call> more;
        for (int k = 0; k < 50; ++k) {
            const uint32_t argc = static_cast<uint32_t>(k % 6);
            more.push_back({reg_sync(60, name_of(6, k), argc), 0x6000u + static_cast<uint32_t>(k), argc});
            assert(more.back().hash);
        }
        auto p6 = program_of(calls_code(more));
        uint32_t n6 = 0;
        assert(route(p6, &n6).empty() && n6 == 50);
        assert(release_owner(43, 0) == KILN_OK);
        for (int i = 0; i < 200; ++i) {
            assert(t_native_unregister(all[37].hash) == KILN_OK);
            assert(reg_sync(44, name_of(1, 7), i % 2 ? 3u : 1u) == all[37].hash);
        }
        while (answered.load() < 3000 || revived_calls.load() < 1000) std::this_thread::yield();
        stop.store(true, std::memory_order_release);
        for (auto& t : jobs) t.join();
        assert(wrong.load() == 0 && routed_calls() >= answered.load());  // every thread's shard counted
        const auto p6pcs = ecall_pcs(code_of(p6), words(p6));
        for (size_t k = 0; k < more.size(); ++k) assert(call_at(code_of(p6), p6pcs[k]).error == 0 && t_seen_hash == more[k].hash);
        std::printf("registration_test: routers: %llu routed calls on 3 threads (%llu of a mod taken off meanwhile: 0x1F), "
                    "0 wrong\n", static_cast<unsigned long long>(answered.load()), static_cast<unsigned long long>(dead.load()));
    }
    assert(engine_keys == 7);

    // (review) a native registered before the world whose hash turns out to be one of the game's natives (a mod's FNV-1a
    // collision): the world's setup refuses it (refuse_vanilla_shadows); the game's native keeps its calls
    {
        const uintptr_t world = g_setup_registry;
        g_setup_registry = 0;
        const uint32_t h = reg_sync(52, "shadow.Fn", 2);
        uint32_t st = 0;
        assert(h && t_native_state(h, &st) == KILN_OK && st == KILN_NATIVE_STATE_WAITING);
        g_setup_registry = world;
        auto p7 = program_of(calls_code({{h, 0x70, 2}}));  // routed while it passed for a Kiln native (before the setup)
        assert(route(p7).empty());
        const uint32_t pc = ecall_pcs(code_of(p7), words(p7))[0];
        assert(call_at(code_of(p7), pc).error == 0 && t_seen_hash == h);
        const int slot = g_slot_of.at(h);
        {
            std::lock_guard lock(g_mu);
            g_vanilla_argc[h] = 2;  // the world's setup: the game has a native with this hash
            refuse_vanilla_shadows();
        }
        assert(!g_slot_of.count(h) && g_slots[slot].kind.load() == SLOT_DEAD && g_slots[slot].owner == 0);
        assert(t_native_state(h, &st) == KILN_OK && st == KILN_NATIVE_STATE_REFUSED);
        assert(logged("native shadow.Fn") && logged("its hash is one of the game's natives"));
        assert(call_at(code_of(p7), pc).error == kErrUnknownNative);  // Kiln's copy routed before: 0x1F, never the game's
        uint32_t refusal = 0, h2 = 0;  // registered again: refused as the game's at once
        assert(t_native_register_sync(53, KilnStr{"shadow.Fn", 9}, 2, kFn, nullptr, &h2, &refusal) == KILN_ERR_INVALID_ARGUMENT);
        assert(refusal == KILN_NATIVE_REFUSED_VANILLA && h2 == h && !g_slot_of.count(h));
        auto p8 = program_of(calls_code({{h, 0x71, 2}}));  // a program now: the game's native, not routed
        uint32_t n8 = 9;
        assert(route(p8, &n8).empty() && n8 == 0 && code_of(p8)[ecall_pcs(code_of(p8), words(p8))[0] + 2] == h);
        std::lock_guard lock(g_mu);
        g_vanilla_argc.erase(h);
    }
    free_retired();  // what the unloads retired goes in a quiet Pre (nothing inside now)
    assert(g_retired_bindings.empty() && g_deferred_owners.empty());
    std::printf("registration_test: routers: 174 natives of 6 mods and Kiln through 7 router keys, %u routes\n", g_routes.size());
}

#ifdef ROUTE_BENCH
// ---- (review) what a router adds per call: run.sh builds this file once more with -O2, no sanitizer, and
// -DROUTE_BENCH. The production thunk (thunk_under_test.h) and dispatch_inner (dispatch_inner_under_test.h) answer a sync
// native two ways: through a thunk of its own (the slot below 160, as every Kiln native had one until 0.2.0-dev.32.36)
// and through its router (a slot above 160, the program's ECALL rewritten), on 1 and 4 threads. The native's handler is
// the test's stub, the same both ways: the difference is the routers' own work.
thread_local int32_t t_stage = 0;
thread_local OwnerGate* t_gate = nullptr;
thread_local int t_inside = -1;
thread_local NativeCtx* t_ctx = nullptr;
thread_local bool t_orig_ran = false, t_in_game = false;
std::atomic<const void*> g_ecs_view{nullptr}, g_ecs_checked{nullptr};
void ecs_first(const NativeCtx*) {  // production: one load and a compare once the world's view was checked
    const void* v = g_ecs_view.load(std::memory_order_acquire);
    if (!v || g_ecs_checked.load(std::memory_order_acquire) == v) return;
}
void dispatch_wrapped(Slot&, NativeResult*, ArgSlice*, NativeCtx*) {}
#include "dispatch_inner_under_test.h"
int seh_dispatch(int slot, NativeResult* out, ArgSlice* args, NativeCtx* ctx) {
    dispatch_inner(slot, out, args, ctx);
    return 0;
}
void on_fault(int, NativeResult*, ArgSlice*, NativeCtx*) {}
#include "thunk_under_test.h"
template <int... I>
constexpr std::array<NativeFn, sizeof...(I)> bench_thunks(std::integer_sequence<int, I...>) {
    return {&thunk<I>...};
}
const auto kBenchThunks = bench_thunks(std::make_integer_sequence<int, kThunkSlots>{});

int route_bench() {
    using namespace routing;
    static KilnApi api{};
    api.on_tick_thread = [] { return true; };
    g_api = &api;
    g_have_natives = true;
    const uint64_t cap = 256;
    std::memcpy(g_registry + 0x20 + 0x10, &cap, 8);
    set_keys(107);
    g_setup_registry = reinterpret_cast<uintptr_t>(g_registry);
    // the native, registered as now (a slot above the thunks) and routed in a program
    const uint32_t h = reg_sync(70, "bench.Fn", 2);
    auto prog = program_of(calls_code({{h, 0x55, 2}}));
    if (!route(prog).empty()) return 1;
    const uint32_t pc = ecall_pcs(code_of(prog), words(prog))[0];
    const uint32_t routed_site = code_of(prog)[pc + 1];
    const int router = g_router_slot[2];
    // the same native with a thunk of its own, as before (a slot below 160 of the same kind, hash and argc)
    const int own = kThunkSlots - 1;
    Slot& o = g_slots[own];
    o.hash = h;
    o.argc = 2;
    o.kind.store(SLOT_MANAGED_SYNC, std::memory_order_release);
    constexpr uint64_t kCalls = 20'000'000;
    auto run = [&](NativeFn fn, uint32_t site, int threads) {
        std::atomic<uint64_t> bad{0};
        std::vector<std::thread> ts;
        const auto t0 = std::chrono::steady_clock::now();
        for (int t = 0; t < threads; ++t)
            ts.emplace_back([&] {
                uint32_t argv[2] = {};
                ArgSlice args{argv, 2};
                NativeCtx ctx{};
                NativeResult out{};
                uint64_t wrong = 0;
                for (uint64_t i = 0; i < kCalls; ++i) {
                    ctx.site = site;
                    fn(&out, &args, &ctx);
                    wrong += out.error != 0 || t_seen_hash != h || t_seen_site != 0x55 || ctx.site != site;
                }
                bad.fetch_add(wrong);
            });
        for (auto& t : ts) t.join();
        const double ns = std::chrono::duration<double, std::nano>(std::chrono::steady_clock::now() - t0).count();
        return bad.load() ? -1.0 : ns / static_cast<double>(kCalls);  // per call on each thread
    };
    int rc = 0;
    for (const int threads : {1, 4}) {
        const double direct = run(kBenchThunks[own], 0x55, threads);
        const double routed = run(kBenchThunks[router], routed_site, threads);
        if (direct < 0 || routed < 0) rc = 1;
        std::printf("route_bench: %d thread(s): a native's own thunk %.1f ns/call, through kiln.Route2 %.1f ns/call: the "
                    "router adds %.1f ns per call\n", threads, direct, routed, routed - direct);
    }
    return rc;
}
#endif

void owner_retire_test() {
    static KilnApi api{};
    api.on_tick_thread = [] { return true; };
    g_api = &api;
    g_have_natives = true;
    const KilnNativeWrapFn fn = [](KilnNativeCall*, void*) {};
    uint32_t hash = 0, refusal = 0;
    assert(t_native_register_sync(9, KilnStr{"test.Retired", 12}, 0, fn, nullptr, &hash, &refusal) == KILN_OK);
    Slot& slot = g_slots[g_slot_of.at(hash)];
    OwnerGate* gate = slot.sync.load()->gate;
    Attachment mine, other;
    mine.owner = 9, mine.gate = gate, other.owner = 10, other.gate = g_gates.of(10);
    g_attachments = {mine, other};
    owner_retiring(9, nullptr);
    assert(!gate_enter(*gate));                          // no call enters its natives or attachments any more
    assert(slot.kind.load() == SLOT_DEAD && slot.sync.load() == nullptr);
    assert(g_attachments.size() == 1 && g_attachments[0].owner == 10);
    assert(t_native_register_sync(9, KilnStr{"test.Again", 10}, 0, fn, nullptr, &hash, &refusal) == KILN_ERR_REVOKED);
    assert(g_tracks_dropped.size() == 1 && g_tracks_dropped[0] == 9);  // its impact tracks went with it
    // a call of the owner still inside: nothing waits, the rest finishes in a quiet Pre (free_retired)
    assert(t_native_register_sync(11, KilnStr{"test.Busy", 9}, 0, fn, nullptr, &hash, &refusal) == KILN_OK);
    OwnerGate* busy = g_slots[g_slot_of.at(hash)].sync.load()->gate;
    assert(gate_enter(*busy));
    owner_retiring(11, nullptr);
    assert(g_deferred_owners.size() == 1 && g_slots[g_slot_of.at(hash)].kind.load() == SLOT_DEAD);
    gate_leave(*busy);
    free_retired();
    assert(g_deferred_owners.empty());
}
// since 0.2.0-dev.32.37: "kiln.*" names are owner 0's and only those; a Kiln native's hash is Kiln's before it registers
// ("spoof.XxHpgN7" is an FNV-1a collision with kiln.AimPoint); its declaration and registration stay Kiln's
void kiln_owned_test() {  // owner 12: owner_retire_test revoked 9 and 11
    const KilnNativeWrapFn fn = [](KilnNativeCall*, void*) {};
    uint32_t hash = 0, refusal = 0;
    static_assert(fnv1a("spoof.XxHpgN7") == fnv1a("kiln.AimPoint") && kiln_owned_hash(0x2c49225au));
    assert(t_native_register_sync(12, KilnStr{"kiln.Mine", 9}, 0, fn, nullptr, &hash, &refusal) == KILN_ERR_INVALID_ARGUMENT);
    assert(t_native_register_sync(0, KilnStr{"test.Core", 9}, 0, fn, nullptr, &hash, &refusal) == KILN_ERR_INVALID_ARGUMENT);
    refusal = 0;
    assert(t_native_register_sync(12, KilnStr{"spoof.XxHpgN7", 13}, 4, fn, nullptr, &hash, &refusal) == KILN_ERR_INVALID_ARGUMENT);
    assert(refusal == KILN_NATIVE_REFUSED_TAKEN && hash == 0x2c49225au && !g_slot_of.count(hash));  // refused before Kiln registered
    const KilnNativeArg any{};
    assert(t_native_declare_typed(0x2c49225au, 1, &any) == KILN_OK);  // before Kiln's: Kiln's own declaration replaces it
    assert(t_native_register_sync(0, KilnStr{"kiln.AimPoint", 13}, 4, fn, nullptr, &hash, &refusal) == KILN_OK && hash == 0x2c49225au);
    assert(g_slots[g_slot_of.at(hash)].owner == 0);
    assert(t_native_declare_typed(hash, 1, &any) == KILN_ERR_INVALID_ARGUMENT);  // a mod can't re-type it now
    assert(t_native_declare(hash, 1) == KILN_ERR_INVALID_ARGUMENT);
    assert(t_native_unregister(hash) == KILN_ERR_INVALID_ARGUMENT);              // nor take it off
    assert(g_slots[g_slot_of.at(hash)].kind.load() == SLOT_MANAGED_SYNC);
    assert(t_native_register_sync(12, KilnStr{"spoof.XxHpgN7", 13}, 4, fn, nullptr, &hash, &refusal) == KILN_ERR_INVALID_ARGUMENT);
    // kiln.Summon (a SummonBlock's caster link and cap) is Kiln's too
    static_assert(fnv1a("kiln.Summon") == 0xd7289858u && kiln_owned_hash(0xd7289858u));
    assert(t_native_register_sync(0, KilnStr{"kiln.Summon", 11}, 4, fn, nullptr, &hash, &refusal) == KILN_OK && hash == 0xd7289858u);
    assert(g_slots[g_slot_of.at(hash)].owner == 0 && t_native_unregister(hash) == KILN_ERR_INVALID_ARGUMENT);
    static_assert(fnv1a("kiln.ZoneGround") == 0x7652785eu && kiln_owned_hash(0x7652785eu));
    assert(t_native_register_sync(0, KilnStr{"kiln.ZoneGround", 15}, 4, fn, nullptr, &hash, &refusal) == KILN_OK && hash == 0x7652785eu);
    assert(g_slots[g_slot_of.at(hash)].owner == 0 && t_native_unregister(hash) == KILN_ERR_INVALID_ARGUMENT);
    // since 0.2.0-dev.33.23: kiln.ZoneLine (a zone's level facing, a line on the ground) is Kiln's too
    static_assert(fnv1a("kiln.ZoneLine") == 0xa7da3907u && kiln_owned_hash(0xa7da3907u));
    assert(t_native_register_sync(12, KilnStr{"kiln.ZoneLine", 13}, 5, fn, nullptr, &hash, &refusal) == KILN_ERR_INVALID_ARGUMENT);
    assert(t_native_register_sync(0, KilnStr{"kiln.ZoneLine", 13}, 5, fn, nullptr, &hash, &refusal) == KILN_OK && hash == 0xa7da3907u);
    assert(g_slots[g_slot_of.at(hash)].owner == 0 && t_native_unregister(hash) == KILN_ERR_INVALID_ARGUMENT);
    // since 0.2.0-dev.33.23: kiln.MaxHealthShare (Kiln.Blocks' share of maximum health in a hit) is Kiln's too; "spoof.N20BqY" collides
    static_assert(fnv1a("kiln.MaxHealthShare") == 0x5abbb6ecu && fnv1a("spoof.N20BqY") == 0x5abbb6ecu && kiln_owned_hash(0x5abbb6ecu));
    refusal = 0;
    assert(t_native_register_sync(12, KilnStr{"spoof.N20BqY", 12}, 5, fn, nullptr, &hash, &refusal) == KILN_ERR_INVALID_ARGUMENT);
    assert(refusal == KILN_NATIVE_REFUSED_TAKEN && hash == 0x5abbb6ecu && !g_slot_of.count(hash));
    assert(t_native_register_sync(0, KilnStr{"kiln.MaxHealthShare", 19}, 5, fn, nullptr, &hash, &refusal) == KILN_OK && hash == 0x5abbb6ecu);
    assert(g_slots[g_slot_of.at(hash)].owner == 0 && t_native_unregister(hash) == KILN_ERR_INVALID_ARGUMENT);
}
int main() {
#ifdef ROUTE_BENCH
    return route_bench();
#endif
    owner_retire_test();
    kiln_owned_test();
    routing_test();
    // A thunk has loaded a binding but has not entered its owner's gate yet.
    auto* binding = new SyncBinding{nullptr, nullptr, g_gates.of(77), "test.Native"};
    g_retired_bindings.push_back(binding);
    g_inflight = 1;
    free_retired();
    assert(g_retired_bindings.size() == 1);
    g_inflight = 0;
    free_retired();
    assert(g_retired_bindings.empty());
    std::string why;
    uint32_t hash;
    // since 0.2.0-dev.32.37 a Kiln native takes a slot above the thunks and no key in the game's registry
    const int keys0 = engine_keys.load();  // the routers routing_test registered
    int i = add_kiln_native(1, "test.Native", 1, SLOT_MANAGED, &hash, why);
    assert(i >= kThunkSlots && engine_keys == keys0 && g_slots[i].argc == 1);
    g_slots[i].kind = SLOT_DEAD; // unregister retains its slot and hash (its routes keep naming the slot)
    int next = add_kiln_native(2, "test.Native", 2, SLOT_MANAGED, &hash, why);
    assert(next == i && g_slots[i].argc == 2 && engine_keys == keys0);  // another argc: routed calls check it (0x2C)
    g_slots[i].kind = SLOT_DEAD;
    assert(add_kiln_native(3, "test.Native", 2, SLOT_MANAGED, &hash, why) == i && engine_keys == keys0);
    check_programs_ready();
    assert(attachment_active); // boot attachment must see the cooked program inserted by refresh
    // review P1 item 4: registered before a world (no setup registry) it waits; since 0.2.0-dev.32.37 the world's setup
    // never refuses it (it takes no key): both are live once the world is there, and nothing was registered for them
    {
        const uintptr_t world = g_setup_registry;
        g_setup_registry = 0;
        uint32_t h1 = 0, h2 = 0, st = 99;
        const int a = add_kiln_native(4, "test.EarlyIn", 0, SLOT_MANAGED_SYNC, &h1, why);
        const int b = add_kiln_native(4, "test.EarlyOut", 0, SLOT_MANAGED_SYNC, &h2, why);
        assert(a >= 0 && b >= 0 && g_slots[a].registered_in == 0 && g_slots[b].registered_in == 0);
        assert(t_native_state(h1, &st) == KILN_OK && st == KILN_NATIVE_STATE_WAITING);
        g_setup_registry = world;
        assert(t_native_state(h1, &st) == KILN_OK && st == KILN_NATIVE_STATE_LIVE);
        assert(t_native_state(h2, &st) == KILN_OK && st == KILN_NATIVE_STATE_LIVE && engine_keys == keys0);
        g_slots[a].kind = SLOT_DEAD;
        assert(t_native_state(h1, &st) == KILN_OK && st == KILN_NATIVE_STATE_DEAD);
        assert(t_native_state(0x12345678u, &st) == KILN_OK && st == KILN_NATIVE_STATE_NONE);
        assert(t_native_state(h1, nullptr) == KILN_ERR_INVALID_ARGUMENT);
    }
    NativeResult result{};
    ArgSlice args{};
    NativeCtx ctx{};
    ctx.impact_id = 1;
    ctx.site = 2;
    dispatch_managed(i, &result, &args, &ctx);
    assert(result.error == 1 && g_calls.empty() && g_call_key.empty());
    event_room = true;
    dispatch_managed(i, &result, &args, &ctx);
    assert(g_calls.size() == 1 && g_call_key.size() == 1);
    auto& call = g_calls.begin()->second;
    call.state = 1;
    call.value = 9;
    dispatch_managed(i, &result, &args, &ctx);
    assert(result.error == 0 && result.value == 9 && g_calls.empty());
    puts("registration_test: reload argc, deferred attachment, dropped-call retry and native states passed");
}

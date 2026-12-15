// SPDX-License-Identifier: MIT
// Per-call overhead of the kiln.gate.functions multiplexer (services/game_functions_core.cpp) on hot paths, compared
// with a direct typed-handler call (what a dedicated kiln.hooks typed link costs per call before the multiplexer).
// Host benchmark, no sanitizers:
//   g++ -std=c++20 -O2 -pthread -Inative/core/abi -Inative/core/src -Inative/third_party -o bench
//       native/core/tests/gate_functions_bench.cpp native/core/src/services/game_functions_core.cpp; ./bench 1000000
// Prints ns per call for 1..16 threads, all threads on one function (a job-worker hot function) and each thread on its
// own function (no shared state wanted: any growth with the thread count is contention).
#include <atomic>
#include <chrono>
#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <map>
#include <mutex>
#include <string>
#include <thread>
#include <utility>
#include <vector>

#include "services/game_functions_core.h"
#include "services/hooks_timing.h"

#include <x86intrin.h>

namespace {

using namespace kiln::gate;
using functions_schema::FuncDesc;
using functions_schema::TapDesc;

constexpr uint32_t kFuncs = 16;  // 0..15: hooked; 16..31: hooked, subscriber gone (0 subscribers)
constexpr uint32_t kModes = KILN_GF_MODE_CALL | KILN_GF_MODE_OBSERVE | KILN_GF_MODE_BEFORE | KILN_GF_MODE_AFTER;

struct BenchCatalog {
    std::vector<std::string> ids;
    std::vector<std::string> syms;
    std::vector<std::string> tap_syms;
    std::vector<TapDesc> taps;
    std::vector<FuncDesc> funcs;
};

BenchCatalog make_funcs(const char* capability = "") {
    BenchCatalog cat;
    cat.ids.reserve(2 * kFuncs);
    cat.syms.reserve(2 * kFuncs);
    cat.tap_syms.reserve(2 * kFuncs);
    cat.taps.reserve(2 * kFuncs);
    cat.funcs.reserve(2 * kFuncs);
    for (uint32_t i = 0; i < 2 * kFuncs; ++i) {
        cat.ids.push_back("bench.f" + std::to_string(i));
        cat.syms.push_back("bench/F" + std::to_string(i));
        cat.tap_syms.push_back("bench/T" + std::to_string(i));
        cat.taps.push_back(TapDesc{
            "t0",
            cat.tap_syms.back().c_str(),
            capability,
            KILN_GF_TAP_MODIFY,
            false,
            KILN_GF_REG_RAX | KILN_GF_REG_RCX,
            KILN_GF_REG_RAX,
        });
    }
    for (uint32_t i = 0; i < 2 * kFuncs; ++i) {
        FuncDesc d{};
        d.id = cat.ids[i].c_str();
        d.display_name = cat.ids[i].c_str();
        d.symbol = cat.syms[i].c_str();
        d.capability = capability;
        d.stable_id = 0x00AA0000u + i + 1;
        d.side = KILN_GF_SIDE_BOTH;
        d.thread = KILN_GF_THREAD_ANY;
        d.stability = KILN_GF_STABILITY_SERVICE;
        d.modes = kModes;
        d.param_count = 2;
        d.ret_kind = KILN_SIG_U64;
        d.ret_size = 8;
        d.taps = &cat.taps[i];
        d.tap_count = 1;
        cat.funcs.push_back(d);
    }
    return cat;
}

struct Tramp {
    KilnTypedFn fn = nullptr;
    void* user = nullptr;
};
struct TapTramp {
    KilnMidFn fn = nullptr;
    void* user = nullptr;
};

struct BenchTsc {
    static uint64_t now() { return __rdtsc(); }
};

struct BenchSlot {
    Tramp tramps[2 * kFuncs];
    TapTramp tap_tramps[2 * kFuncs];
    kiln::hooks::timing::Counter accounts[2 * kFuncs];
};

BenchSlot g_plain_slot;
BenchSlot g_timed_slot;
BenchSlot g_ba1_slot;
BenchSlot g_ba2_slot;
BenchSlot g_ba6_slot;
BenchSlot g_tap_obs_raw_slot;
BenchSlot g_tap_obs_iso_slot;
BenchSlot g_tap_mod_raw_slot;
BenchSlot g_tap_mod_iso_slot;

GameFunctionsEnv make_env(BenchSlot* slot, bool timed = false) {
    GameFunctionsEnv e{};
    e.ctx = slot;
    e.side = KILN_SIDE_SERVER;
    e.image_base = 0x140000000ull;
    e.image_size = 0x10000000u;
    e.resolve_symbol = [](void*, std::string_view name, uintptr_t* out) -> bool {
        *out = 0x140100000ull + (std::hash<std::string_view>{}(name) % 0x100000) * 0x40;
        return true;
    };
    e.install_entry_hook = [](void* ctx, uint32_t idx, uintptr_t, uint32_t, uint32_t, bool, KilnTypedFn tramp,
                              void* user, KilnHandle* out) -> KilnResult {
        auto* s = static_cast<BenchSlot*>(ctx);
        if (s && idx < 2 * kFuncs) s->tramps[idx] = Tramp{tramp, user};
        *out = 5000 + idx;
        return KILN_OK;
    };
    e.install_tap_hook = [](void* ctx, uint32_t idx, uint32_t, uintptr_t, bool, KilnMidFn tramp, void* user,
                            KilnHandle* out) -> KilnResult {
        auto* s = static_cast<BenchSlot*>(ctx);
        if (s && idx < 2 * kFuncs) s->tap_tramps[idx] = TapTramp{tramp, user};
        *out = 7000 + idx;
        return KILN_OK;
    };
    e.call_original_frame = [](void*, KilnCallFrame* f) -> KilnResult {
        f->rax = f->gpr[0] + f->gpr[1];
        return KILN_OK;
    };
    e.call_with_frame = [](void*, uintptr_t, KilnCallFrame* f, uint32_t) -> bool {
        f->rax = f->gpr[0] + f->gpr[1];
        return true;
    };
    if (timed) {
        e.subscriber_account = [](void* ctx, KilnHandle link, std::string_view, std::string_view) -> void* {
            auto* s = static_cast<BenchSlot*>(ctx);
            const size_t idx = (link >= 7000 ? link - 7000 : link - 5000) % (2 * kFuncs);
            return &s->accounts[idx];
        };
        e.timed_invoke_sub = [](void*, void* account, KilnGameFuncFn fn, KilnGameFuncCall* call, void* user,
                                volatile const bool*) -> bool {
            kiln::hooks::timing::Scope<BenchTsc> scope(*static_cast<kiln::hooks::timing::Counter*>(account));
            fn(call, user);
            return true;
        };
        e.timed_invoke_tap = [](void*, void* account, KilnGameTapFn fn, KilnRegisters* regs, uintptr_t caller,
                                void* user) -> bool {
            kiln::hooks::timing::Scope<BenchTsc> scope(*static_cast<kiln::hooks::timing::Counter*>(account));
            fn(regs, caller, user);
            return true;
        };
    }
    return e;
}

// Stand-ins for kiln-core's reg:: owner registry (one global mutex + map) with 4 services.
std::mutex g_reg_mu;
std::map<KilnOwner, std::string> g_reg_owners{
    {7, "service:kiln-items.dll"},
    {8, "service:kiln-world.dll"},
    {9, "service:kiln-combat.dll"},
    {10, "service:kiln-loot.dll"},
};
std::atomic<uint64_t> g_reg_version{1};

void wire_owner_registry(GameFunctionsEnv& e) {
    e.owner_alive = [](void*, KilnOwner o) -> bool {
        if (o == 0) return true;
        std::lock_guard l(g_reg_mu);
        return g_reg_owners.count(o) != 0;
    };
    e.owner_is_advanced_mod = [](void*, KilnOwner o) -> bool {
        if (o == 0) return false;
        std::string name;
        {
            std::lock_guard l(g_reg_mu);
            auto it = g_reg_owners.find(o);
            name = it == g_reg_owners.end() ? std::string("(revoked)") : it->second;
        }
        return !name.starts_with("service:");
    };
}

// Old 1-entry TLS cache (thrashes when a worker alternates across services!).
void wire_1entry_owner_cache(GameFunctionsEnv& e) {
    e.owner_alive = [](void*, KilnOwner o) -> bool {
        if (o == 0) return true;
        thread_local KilnOwner last = 0;
        thread_local uint64_t last_version = 0;
        const uint64_t v = g_reg_version.load(std::memory_order_acquire);
        if (last == o && last_version == v) return true;
        std::lock_guard l(g_reg_mu);
        if (g_reg_owners.count(o) == 0) return false;
        last = o;
        last_version = v;
        return true;
    };
    e.owner_is_advanced_mod = [](void*, KilnOwner o) -> bool {
        if (o == 0) return false;
        thread_local KilnOwner last = 0;
        thread_local bool last_adv = false;
        if (last == o) return last_adv;
        std::lock_guard l(g_reg_mu);
        auto it = g_reg_owners.find(o);
        const bool adv = it == g_reg_owners.end() || !it->second.starts_with("service:");
        last = o;
        last_adv = adv;
        return adv;
    };
}

// New 8-entry MRU TLS owner_access cache (matching game_functions_service.cpp).
void wire_8entry_owner_access(GameFunctionsEnv& e) {
    struct Entry {
        KilnOwner owner = 0;
        uint64_t version = 0;
        bool adv = false;
    };
    struct Cache {
        Entry entries[8]{};
        uint32_t next_evict = 0;
    };
    e.owner_access = [](void*, KilnOwner o) -> OwnerAccess {
        if (o == 0) return {true, false};
        thread_local Cache c{};
        const uint64_t v = g_reg_version.load(std::memory_order_acquire);
        if (c.entries[0].owner == o && c.entries[0].version == v) return {true, c.entries[0].adv};
        for (size_t i = 1; i < 8; ++i) {
            if (c.entries[i].owner == o && c.entries[i].version == v) {
                const bool adv = c.entries[i].adv;
                std::swap(c.entries[0], c.entries[i]);
                return {true, adv};
            }
        }
        std::lock_guard l(g_reg_mu);
        auto it = g_reg_owners.find(o);
        if (it == g_reg_owners.end()) return {false, false};
        const bool adv = !it->second.starts_with("service:");
        size_t slot = c.next_evict % 8;
        for (size_t i = 0; i < 8; ++i) {
            if (c.entries[i].owner == 0) {
                slot = i;
                break;
            }
        }
        if (slot == c.next_evict % 8) ++c.next_evict;
        c.entries[slot] = Entry{o, v, adv};
        if (slot != 0) std::swap(c.entries[0], c.entries[slot]);
        return {true, adv};
    };
}

// Simulated sigdb::feature_ok_ (old std::map<std::string, bool> vs new epoch-cached capability).
std::map<std::string, bool> g_cap_map{
    {"combat.hit", true},
    {"world.tick", true},
    {"loot.drop", true},
    {"items.equip", true},
};
std::atomic<uint64_t> g_cap_epoch{2};

void wire_capabilities(GameFunctionsEnv& e, bool epoch_cached) {
    e.feature_on = [](void*, std::string_view cap) -> bool {
        auto it = g_cap_map.find(std::string(cap));  // old allocating map lookup
        return it != g_cap_map.end() && it->second;
    };
    e.feature_version = epoch_cached ? +[](void*) -> uint64_t { return g_cap_epoch.load(std::memory_order_acquire); }
                                     : nullptr;
}

std::atomic<uint64_t> g_sink{0};

void KILN_CALL before_noop(KilnGameFuncCall* c, void*) { c->frame->gpr[1] += 1; }
void KILN_CALL after_noop(KilnGameFuncCall* c, void*) { c->frame->rax += 1; }
void KILN_CALL tap_obs_noop(KilnRegisters* r, uintptr_t, void*) { r->rcx += 1; }
void KILN_CALL tap_mod_noop(KilnRegisters* r, uintptr_t, void*) { r->rax += 1; }

uintptr_t KILN_CALL typed_noop(KilnCallFrame* f, void*) {
    f->gpr[1] += 1;
    f->rax = f->gpr[0] + f->gpr[1];
    return KILN_TYPED_SKIP;
}

__attribute__((noinline)) uint64_t direct_target_fn(uint64_t a, uint64_t b) { return a + b; }

template <class Body>
double run(uint32_t threads, uint64_t iters, Body body) {
    std::atomic<uint32_t> ready{0};
    std::atomic<bool> go{false};
    std::vector<std::thread> ts;
    std::vector<double> ns(threads, 0.0);
    for (uint32_t t = 0; t < threads; ++t) {
        ts.emplace_back([&, t] {
            ready.fetch_add(1);
            while (!go.load(std::memory_order_acquire)) {
            }
            const auto t0 = std::chrono::steady_clock::now();
            uint64_t acc = 0;
            for (uint64_t i = 0; i < iters; ++i) acc += body(t, i);
            const auto t1 = std::chrono::steady_clock::now();
            g_sink.fetch_add(acc, std::memory_order_relaxed);
            ns[t] = std::chrono::duration<double, std::nano>(t1 - t0).count() / static_cast<double>(iters);
        });
    }
    while (ready.load() != threads) {
    }
    go.store(true, std::memory_order_release);
    for (auto& th : ts) th.join();
    double avg = 0;
    for (double v : ns) avg += v;
    return avg / threads;
}

}  // namespace

#if defined(KILN_LIBRARY_MEASURE)
#include "community_bench.inc"
#endif

int main(int argc, char** argv) {
#if defined(KILN_LIBRARY_MEASURE)
    if (argc == 2 && std::string_view(argv[1]) == "--measure") return measure_libraries();
#endif
    const uint64_t iters = argc > 1 ? std::stoull(argv[1]) : 2000000ull;
    const auto plain_cat = make_funcs("");
    const auto cap_cat = make_funcs("combat.hit");
    const auto& funcs = plain_cat.funcs;
    const auto& cap_funcs = cap_cat.funcs;

    // 1. Plain core (1 BEFORE on 0..15, 0 subs on 16..31)
    GameFunctionsEnv env = make_env(&g_plain_slot, false);
    wire_owner_registry(env);
    GameFunctionsCore core(env, funcs.data(), funcs.size());
    for (uint32_t i = 0; i < 2 * kFuncs; ++i) {
        KilnGameFuncSubDesc d{};
        d.size = sizeof(d);
        d.func_id = funcs[i].stable_id;
        d.phase = KILN_GF_PHASE_BEFORE;
        KilnHandle h = 0;
        if (core.subscribe(0, &d, &before_noop, nullptr, &h) != KILN_OK || !g_plain_slot.tramps[i].fn) return 1;
        if (i >= kFuncs) core.unsubscribe(h);
    }

    // 2. Owner-cache cores (1-entry vs 8-entry owner_access)
    GameFunctionsEnv c1_env = make_env(nullptr, false);
    wire_1entry_owner_cache(c1_env);
    GameFunctionsCore c1_core(c1_env, funcs.data(), funcs.size());

    GameFunctionsEnv c8_env = make_env(nullptr, false);
    wire_8entry_owner_access(c8_env);
    GameFunctionsCore c8_core(c8_env, funcs.data(), funcs.size());

    // 3. Timed 1 BEFORE core
    GameFunctionsEnv tenv = make_env(&g_timed_slot, true);
    wire_owner_registry(tenv);
    GameFunctionsCore tcore(tenv, funcs.data(), funcs.size());
    for (uint32_t i = 0; i < kFuncs; ++i) {
        KilnGameFuncSubDesc d{};
        d.size = sizeof(d);
        d.func_id = funcs[i].stable_id;
        d.phase = KILN_GF_PHASE_BEFORE;
        KilnHandle h = 0;
        if (tcore.subscribe(0, &d, &before_noop, nullptr, &h) != KILN_OK || !g_timed_slot.tramps[i].fn) return 1;
    }

    // 4. Multi-subscriber timed cores: 1B+1A, 2B+2A, 6B+6A
    auto setup_ba = [&](BenchSlot& slot, int n_each) {
        GameFunctionsEnv e = make_env(&slot, true);
        auto c = std::make_unique<GameFunctionsCore>(e, funcs.data(), funcs.size());
        for (uint32_t i = 0; i < kFuncs; ++i) {
            for (int k = 0; k < n_each; ++k) {
                KilnGameFuncSubDesc db{};
                db.size = sizeof(db);
                db.func_id = funcs[i].stable_id;
                db.phase = KILN_GF_PHASE_BEFORE;
                db.priority = k;
                KilnHandle hb = 0;
                c->subscribe(0, &db, &before_noop, nullptr, &hb);

                KilnGameFuncSubDesc da{};
                da.size = sizeof(da);
                da.func_id = funcs[i].stable_id;
                da.phase = KILN_GF_PHASE_AFTER;
                da.priority = k;
                KilnHandle ha = 0;
                c->subscribe(0, &da, &after_noop, nullptr, &ha);
            }
        }
        return c;
    };
    auto ba1_core = setup_ba(g_ba1_slot, 1);
    auto ba2_core = setup_ba(g_ba2_slot, 2);
    auto ba6_core = setup_ba(g_ba6_slot, 6);

    // 5. Tap cores: OBSERVE/MODIFY x raw shadow copy vs trusted TYPED_ISOLATED (timed)
    auto setup_tap = [&](BenchSlot& slot, uint32_t mode, uint32_t flags, KilnGameTapFn cb) {
        GameFunctionsEnv e = make_env(&slot, true);
        auto c = std::make_unique<GameFunctionsCore>(e, funcs.data(), funcs.size());
        for (uint32_t i = 0; i < kFuncs; ++i) {
            KilnGameFuncTapDesc td{};
            td.size = sizeof(td);
            td.func_id = funcs[i].stable_id;
            td.tap_index = 0;
            td.mode = mode;
            td.flags = flags;
            KilnHandle h = 0;
            c->subscribe_tap(0, &td, cb, nullptr, &h);
        }
        return c;
    };
    auto tap_obs_raw = setup_tap(g_tap_obs_raw_slot, KILN_GF_TAP_OBSERVE, 0u, &tap_obs_noop);
    auto tap_obs_iso = setup_tap(g_tap_obs_iso_slot, KILN_GF_TAP_OBSERVE, KILN_GF_SUB_TYPED_ISOLATED, &tap_obs_noop);
    auto tap_mod_raw = setup_tap(g_tap_mod_raw_slot, KILN_GF_TAP_MODIFY, 0u, &tap_mod_noop);
    auto tap_mod_iso = setup_tap(g_tap_mod_iso_slot, KILN_GF_TAP_MODIFY, KILN_GF_SUB_TYPED_ISOLATED, &tap_mod_noop);

    // 6. Capability-gated cores: epoch-cached vs uncached std::map
    GameFunctionsEnv cap_cached_env = make_env(nullptr, false);
    wire_capabilities(cap_cached_env, true);
    GameFunctionsCore cap_cached_core(cap_cached_env, cap_funcs.data(), cap_funcs.size());

    GameFunctionsEnv cap_uncached_env = make_env(nullptr, false);
    wire_capabilities(cap_uncached_env, false);
    GameFunctionsCore cap_uncached_core(cap_uncached_env, cap_funcs.data(), cap_funcs.size());

    KilnTypedFn volatile direct = &typed_noop;
    using DirectFn = uint64_t (*)(uint64_t, uint64_t);
    DirectFn volatile direct_fn = &direct_target_fn;

    std::printf("gate-functions-bench: %llu calls per thread, ns per call (avg over threads)\n",
                static_cast<unsigned long long>(iters));
    std::printf("%-58s %8s %8s %8s %8s %8s\n", "case", "1t", "2t", "4t", "8t", "16t");
    const uint32_t tcounts[] = {1, 2, 4, 8, 16};
    auto row = [&](const char* name, auto body) {
        std::printf("%-58s", name);
        for (uint32_t tc : tcounts) std::printf(" %8.1f", run(tc, iters, body));
        std::printf("\n");
        std::fflush(stdout);
    };

    // Original baseline rows (with fair KILN_TYPED_CONTINUE original execution on 1 BEFORE!)
    row("direct typed handler (old dedicated link)", [&](uint32_t, uint64_t i) -> uint64_t {
        KilnCallFrame f{};
        f.gpr[0] = i;
        direct(&f, nullptr);
        return f.rax;
    });
    row("hook, 1 BEFORE, same function", [&](uint32_t, uint64_t i) -> uint64_t {
        KilnCallFrame f{};
        f.gpr[0] = i;
        if (g_plain_slot.tramps[0].fn(&f, g_plain_slot.tramps[0].user) == KILN_TYPED_CONTINUE)
            f.rax = f.gpr[0] + f.gpr[1];
        return f.rax;
    });
    row("hook, 1 BEFORE, own function", [&](uint32_t t, uint64_t i) -> uint64_t {
        KilnCallFrame f{};
        f.gpr[0] = i;
        const Tramp& tr = g_plain_slot.tramps[t % kFuncs];
        if (tr.fn(&f, tr.user) == KILN_TYPED_CONTINUE) f.rax = f.gpr[0] + f.gpr[1];
        return f.rax;
    });
    row("hook, 1 BEFORE, own function, timed (adaptive 1/32)", [&](uint32_t t, uint64_t i) -> uint64_t {
        KilnCallFrame f{};
        f.gpr[0] = i;
        const Tramp& tr = g_timed_slot.tramps[t % kFuncs];
        if (tr.fn(&f, tr.user) == KILN_TYPED_CONTINUE) f.rax = f.gpr[0] + f.gpr[1];
        return f.rax;
    });
    row("hook, 1 BEFORE, same function, timed (adaptive 1/32)", [&](uint32_t, uint64_t i) -> uint64_t {
        KilnCallFrame f{};
        f.gpr[0] = i;
        if (g_timed_slot.tramps[0].fn(&f, g_timed_slot.tramps[0].user) == KILN_TYPED_CONTINUE)
            f.rax = f.gpr[0] + f.gpr[1];
        return f.rax;
    });
    row("hook, 0 subscribers, own function", [&](uint32_t t, uint64_t i) -> uint64_t {
        KilnCallFrame f{};
        f.gpr[0] = i;
        const Tramp& tr = g_plain_slot.tramps[kFuncs + t % kFuncs];
        return tr.fn(&f, tr.user) + f.rax;
    });

    // Multi-subscriber timed chains
    row("hook, 1B+1A, own function, timed", [&](uint32_t t, uint64_t i) -> uint64_t {
        KilnCallFrame f{};
        f.gpr[0] = i;
        const Tramp& tr = g_ba1_slot.tramps[t % kFuncs];
        tr.fn(&f, tr.user);
        return f.rax;
    });
    row("hook, 2B+2A, own function, timed", [&](uint32_t t, uint64_t i) -> uint64_t {
        KilnCallFrame f{};
        f.gpr[0] = i;
        const Tramp& tr = g_ba2_slot.tramps[t % kFuncs];
        tr.fn(&f, tr.user);
        return f.rax;
    });
    row("hook, 6B+6A, own function, timed", [&](uint32_t t, uint64_t i) -> uint64_t {
        KilnCallFrame f{};
        f.gpr[0] = i;
        const Tramp& tr = g_ba6_slot.tramps[t % kFuncs];
        tr.fn(&f, tr.user);
        return f.rax;
    });

    // Taps: raw 408B shadow copy vs trusted TYPED_ISOLATED
    row("tap OBSERVE, raw 408B shadow copy, timed", [&](uint32_t t, uint64_t i) -> uint64_t {
        KilnRegisters r{};
        r.rax = i;
        const TapTramp& tr = g_tap_obs_raw_slot.tap_tramps[t % kFuncs];
        tr.fn(&r, tr.user);
        return r.rax;
    });
    row("tap OBSERVE, trusted TYPED_ISOLATED, timed", [&](uint32_t t, uint64_t i) -> uint64_t {
        KilnRegisters r{};
        r.rax = i;
        const TapTramp& tr = g_tap_obs_iso_slot.tap_tramps[t % kFuncs];
        tr.fn(&r, tr.user);
        return r.rax;
    });
    row("tap MODIFY, raw 408B + write_mask, timed", [&](uint32_t t, uint64_t i) -> uint64_t {
        KilnRegisters r{};
        r.rax = i;
        const TapTramp& tr = g_tap_mod_raw_slot.tap_tramps[t % kFuncs];
        tr.fn(&r, tr.user);
        return r.rax;
    });
    row("tap MODIFY, trusted TYPED_ISOLATED, timed", [&](uint32_t t, uint64_t i) -> uint64_t {
        KilnRegisters r{};
        r.rax = i;
        const TapTramp& tr = g_tap_mod_iso_slot.tap_tramps[t % kFuncs];
        tr.fn(&r, tr.user);
        return r.rax;
    });

    // Direct calls, owner caches, capabilities, prepare_call, state, address
    row("call(owner 0), same function", [&](uint32_t, uint64_t i) -> uint64_t {
        KilnCallFrame f{};
        f.gpr[0] = i;
        core.call(0, funcs[0].stable_id, &f);
        return f.rax;
    });
    row("call(owner 0), own function", [&](uint32_t t, uint64_t i) -> uint64_t {
        KilnCallFrame f{};
        f.gpr[0] = i;
        core.call(0, funcs[t % kFuncs].stable_id, &f);
        return f.rax;
    });
    row("call(owner 0) WITH capability (uncached map)", [&](uint32_t t, uint64_t i) -> uint64_t {
        KilnCallFrame f{};
        f.gpr[0] = i;
        cap_uncached_core.call(0, cap_funcs[t % kFuncs].stable_id, &f);
        return f.rax;
    });
    row("call(owner 0) WITH capability (epoch-cached)", [&](uint32_t t, uint64_t i) -> uint64_t {
        KilnCallFrame f{};
        f.gpr[0] = i;
        cap_cached_core.call(0, cap_funcs[t % kFuncs].stable_id, &f);
        return f.rax;
    });
    row("prepare_call(owner 0) + direct call", [&](uint32_t t, uint64_t i) -> uint64_t {
        uintptr_t tgt = 0;
        if (core.prepare_call(0, funcs[t % kFuncs].stable_id, 0, 0, &tgt) == KILN_OK)
            return direct_fn(i, 1);
        return 0;
    });
    row("prepare_call(owner 0) WITH capability (epoch-cached)", [&](uint32_t t, uint64_t i) -> uint64_t {
        uintptr_t tgt = 0;
        if (cap_cached_core.prepare_call(0, cap_funcs[t % kFuncs].stable_id, 0, 0, &tgt) == KILN_OK)
            return direct_fn(i, 1);
        return 0;
    });
    row("call(service owner), registry locks per call", [&](uint32_t t, uint64_t i) -> uint64_t {
        KilnCallFrame f{};
        f.gpr[0] = i;
        core.call(7, funcs[t % kFuncs].stable_id, &f);
        return f.rax;
    });
    row("call(service owner), 1-entry TLS cache (same owner)", [&](uint32_t t, uint64_t i) -> uint64_t {
        KilnCallFrame f{};
        f.gpr[0] = i;
        c1_core.call(7, funcs[t % kFuncs].stable_id, &f);
        return f.rax;
    });
    row("call(service owner), 8-entry owner_access (same owner)", [&](uint32_t t, uint64_t i) -> uint64_t {
        KilnCallFrame f{};
        f.gpr[0] = i;
        c8_core.call(7, funcs[t % kFuncs].stable_id, &f);
        return f.rax;
    });
    row("call(4 alternating services), 1-entry TLS cache", [&](uint32_t t, uint64_t i) -> uint64_t {
        KilnCallFrame f{};
        f.gpr[0] = i;
        c1_core.call(7 + (i & 3u), funcs[t % kFuncs].stable_id, &f);
        return f.rax;
    });
    row("call(4 alternating services), 8-entry owner_access", [&](uint32_t t, uint64_t i) -> uint64_t {
        KilnCallFrame f{};
        f.gpr[0] = i;
        c8_core.call(7 + (i & 3u), funcs[t % kFuncs].stable_id, &f);
        return f.rax;
    });
    row("info() (old is_resolved), own function", [&](uint32_t t, uint64_t) -> uint64_t {
        KilnGameFuncInfo fi{};
        fi.size = sizeof(fi);
        core.info(funcs[t % kFuncs].stable_id, &fi);
        return fi.state;
    });
    const KilnGateFunctionsApi* tbl = core.table();
    row("state() (no cap), own function", [&](uint32_t t, uint64_t) -> uint64_t {
        return tbl->state(funcs[t % kFuncs].stable_id);
    });
    row("state() WITH capability (uncached map)", [&](uint32_t t, uint64_t) -> uint64_t {
        return cap_uncached_core.state(cap_funcs[t % kFuncs].stable_id);
    });
    row("state() WITH capability (epoch-cached)", [&](uint32_t t, uint64_t) -> uint64_t {
        return cap_cached_core.state(cap_funcs[t % kFuncs].stable_id);
    });
    row("address() WITH capability (epoch-cached)", [&](uint32_t t, uint64_t) -> uint64_t {
        return cap_cached_core.address(cap_funcs[t % kFuncs].stable_id);
    });

    std::printf("(sink %llu)\n", static_cast<unsigned long long>(g_sink.load() & 1));
    return 0;
}

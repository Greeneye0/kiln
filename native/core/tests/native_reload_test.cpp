// SPDX-License-Identifier: MIT
// Host + ThreadSanitizer test suite for native mod hot reload (native/core/src/native_reload.h, hot_reload_core.h,
// abi/kiln_native.h, abi/services/kiln_native_reload.h).
// Run via native/core/tests/test-native-reload.sh (ASan+UBSan and TSan).
#include <atomic>
#include <chrono>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <memory>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

#include "kiln_native.h"
#include "native_reload.h"
#include "services/kiln_native_reload.h"

namespace {

using kiln::native_reload::CallOutcome;
using kiln::native_reload::Engine;
using kiln::native_reload::Env;
using kiln::native_reload::Generation;
using kiln::native_reload::LoadResult;
using kiln::native_reload::ModStatus;

int g_checks = 0;
int g_failures = 0;

void check(bool cond, const char* what) {
    ++g_checks;
    if (!cond) {
        ++g_failures;
        std::fprintf(stderr, "FAIL: %s\n", what);
    }
}

// Simulated hook registry supporting reversible suspend/resume/commit/revoke without waiting for in-flight calls.
struct FakeHook {
    KilnOwner owner = 0;
    uint32_t gen = 0;
    void* token = nullptr;
    bool(KILN_CALL* enter)(void*) = nullptr;
    void(KILN_CALL* leave)(void) = nullptr;
    int target_id = 0;
    int (*fn)(int, const FakeHook*) = nullptr;
    std::atomic<bool> live{true};
    bool suspended = false;
    bool retired = false;
};

struct FakeWorld {
    std::mutex mu;
    std::vector<std::shared_ptr<FakeHook>> hooks;
    std::vector<KilnOwner> timers;
    std::vector<KilnOwner> net_subs;
    std::vector<KilnOwner> suspended_timers;
    std::vector<KilnOwner> suspended_net_subs;
    std::atomic<uint64_t> next_owner{10};
    std::atomic<uint32_t> drain_calls{0};
    std::atomic<uint32_t> state_writes{0};

    std::atomic<bool> world_loading{false};
    std::atomic<bool> player_joining{false};

    // Per-reload scripted behaviors
    std::atomic<bool> fail_next_load{false};
    std::string fail_load_msg = "hot.dll is missing";
    std::atomic<int> next_init_rc{KILN_NATIVE_INIT_OK};
    std::atomic<bool> fault_next_init{false};
    std::atomic<bool> next_init_registers_partial_hook{false};
    std::atomic<bool> next_init_installs_hook2{false};

    std::atomic<int> prepare_rc{0};
    std::atomic<bool> fault_prepare{false};
    std::mutex reason_mu;
    std::string prepare_decline_reason = "mod is busy saving state";
    std::string last_resume_reason;
    std::atomic<uint32_t> prepare_calls{0};
    std::atomic<uint32_t> ready_calls{0};
    std::atomic<uint32_t> resume_calls{0};

    // Optional synchronization hook inside prepare to test concurrent reload rejection
    std::atomic<bool> pause_in_prepare{false};
    std::atomic<bool> inside_prepare{false};
    std::atomic<bool> release_prepare{false};

    // Shared log capture
    std::mutex log_mu;
    std::vector<std::string> logs;

    std::shared_ptr<FakeHook> add_hook(KilnOwner owner, uint32_t gen, const KilnNativeContext* ctx, int target_id,
                                       int (*fn)(int, const FakeHook*)) {
        auto h = std::make_shared<FakeHook>();
        h->owner = owner;
        h->gen = gen;
        h->token = ctx ? ctx->token : nullptr;
        h->enter = ctx ? ctx->enter : nullptr;
        h->leave = ctx ? ctx->leave : nullptr;
        h->target_id = target_id;
        h->fn = fn;
        std::lock_guard lock(mu);
        hooks.push_back(h);
        return h;
    }

    int invoke_target(int target_id, int x) {
        std::vector<std::shared_ptr<FakeHook>> snap;
        {
            std::lock_guard lock(mu);
            snap = hooks;
        }
        int acc = x;
        for (const auto& h : snap) {
            if (h->target_id != target_id || !h->live.load(std::memory_order_acquire)) continue;
            acc = h->fn(acc, h.get());
        }
        return acc;
    }

    size_t live_hooks_for_target(int target_id) {
        std::lock_guard lock(mu);
        size_t n = 0;
        for (const auto& h : hooks)
            if (h->target_id == target_id && h->live.load(std::memory_order_acquire)) ++n;
        return n;
    }

    size_t live_hooks_for_owner(KilnOwner owner) {
        std::lock_guard lock(mu);
        size_t n = 0;
        for (const auto& h : hooks)
            if (h->owner == owner && h->live.load(std::memory_order_acquire)) ++n;
        return n;
    }

    size_t count_timers(KilnOwner owner) {
        std::lock_guard lock(mu);
        size_t n = 0;
        for (KilnOwner o : timers)
            if (o == owner) ++n;
        return n;
    }

    size_t count_net_subs(KilnOwner owner) {
        std::lock_guard lock(mu);
        size_t n = 0;
        for (KilnOwner o : net_subs)
            if (o == owner) ++n;
        return n;
    }
};

FakeWorld* g_world = nullptr;

struct KeptCounter {
    std::atomic<uint64_t> calls{0};
    std::atomic<uint32_t> last_gen{0};
    uint32_t magic = 0;
};

// Mod A's detour: uses enter/leave (nested to test re-entrant lease accounting) and updates kept memory.
int mod_a_detour(int x, const FakeHook* h) {
    int out = x;
    if (h->enter && h->leave) {
        const bool ok1 = h->enter(h->token);
        if (ok1) {
            // Nested lease on same mod: must not re-acquire shared gate.
            const bool ok2 = h->enter(h->token);
            if (ok2) {
                void* p = nullptr;
                size_t sz = 0;
                if (Engine::c_keep("mod_a.counter", sizeof(KeptCounter), &p, &sz) == KILN_OK && p) {
                    auto* c = static_cast<KeptCounter*>(p);
                    c->calls.fetch_add(1, std::memory_order_relaxed);
                    c->last_gen.store(h->gen, std::memory_order_relaxed);
                }
                out += static_cast<int>(h->gen);
            }
            h->leave();
        }
        h->leave();
    }
    return out;
}

// Mod B's detour on the SAME function as Mod A.
std::atomic<uint64_t> g_mod_b_calls{0};
int mod_b_detour(int x, const FakeHook* h) {
    if (h->enter && h->leave) {
        const bool ok = h->enter(h->token);
        if (ok) {
            g_mod_b_calls.fetch_add(1, std::memory_order_relaxed);
            x += 1000;
        }
        h->leave();
    } else {
        g_mod_b_calls.fetch_add(1, std::memory_order_relaxed);
        x += 1000;
    }
    return x;
}

int mod_a_forgotten_detour(int x, const FakeHook* h) {
    if (h->enter && h->leave) {
        const bool ok = h->enter(h->token);
        if (ok) x += 77;
        h->leave();
    }
    return x;
}

int KILN_CALL fake_prepare(char* reason, size_t cap) {
    g_world->prepare_calls.fetch_add(1, std::memory_order_relaxed);
    if (g_world->pause_in_prepare.load(std::memory_order_acquire)) {
        g_world->inside_prepare.store(true, std::memory_order_release);
        while (!g_world->release_prepare.load(std::memory_order_acquire))
            std::this_thread::sleep_for(std::chrono::milliseconds(1));
    }
    const int rc = g_world->prepare_rc.load(std::memory_order_acquire);
    if (rc != 0 && reason && cap > 0) {
        std::lock_guard lock(g_world->reason_mu);
        const size_t n = std::min(cap - 1, g_world->prepare_decline_reason.size());
        std::memcpy(reason, g_world->prepare_decline_reason.data(), n);
        reason[n] = '\0';
    }
    return rc;
}

int KILN_CALL fake_mod_a_init(const KilnNativeContext* ctx) {
    void* p = nullptr;
    size_t sz = 0;
    if (ctx->keep("mod_a.counter", sizeof(KeptCounter), &p, &sz) == KILN_OK && p) {
        auto* c = static_cast<KeptCounter*>(p);
        if (c->magic == 0) c->magic = 0x5A17C0DEu;
    }
    if (g_world->next_init_registers_partial_hook.load(std::memory_order_acquire)) {
        g_world->add_hook(ctx->owner, ctx->generation, ctx, 1, &mod_a_detour);
    }
    const int rc = g_world->next_init_rc.load(std::memory_order_acquire);
    if (rc != KILN_NATIVE_INIT_OK) return rc;

    g_world->add_hook(ctx->owner, ctx->generation, ctx, 1, &mod_a_detour);
    if (g_world->next_init_installs_hook2.load(std::memory_order_acquire)) {
        g_world->add_hook(ctx->owner, ctx->generation, ctx, 2, &mod_a_forgotten_detour);
    }
    {
        std::lock_guard lock(g_world->mu);
        g_world->timers.push_back(ctx->owner);
        g_world->net_subs.push_back(ctx->owner);
    }
    return KILN_NATIVE_INIT_OK;
}

void KILN_CALL fake_ready(const KilnNativeContext*) {
    g_world->ready_calls.fetch_add(1, std::memory_order_relaxed);
}

void KILN_CALL fake_resume(const char* reason) {
    g_world->resume_calls.fetch_add(1, std::memory_order_relaxed);
    std::lock_guard lock(g_world->reason_mu);
    g_world->last_resume_reason = reason ? reason : "";
}

Env make_env(FakeWorld& w) {
    Env e{};
    e.ctx = &w;
    e.is_world_loading = [](void* p, std::string* why) -> bool {
        auto* fw = static_cast<FakeWorld*>(p);
        if (!fw->world_loading.load(std::memory_order_acquire)) return false;
        if (why) *why = "world save is loading";
        return true;
    };
    e.is_player_joining = [](void* p, std::string* why) -> bool {
        auto* fw = static_cast<FakeWorld*>(p);
        if (!fw->player_joining.load(std::memory_order_acquire)) return false;
        if (why) *why = "player 'Alice' is joining";
        return true;
    };
    e.load_generation = [](void* p, std::string_view, uint32_t gen) -> LoadResult {
        auto* fw = static_cast<FakeWorld*>(p);
        LoadResult r;
        if (fw->fail_next_load.load(std::memory_order_acquire)) {
            r.ok = false;
            r.error = fw->fail_load_msg;
            return r;
        }
        r.ok = true;
        r.module_handle = reinterpret_cast<void*>(static_cast<uintptr_t>(0x100000 + gen * 0x10000));
        r.modules_loaded = 1;
        r.image_bytes = 65536;
        r.init_fn = &fake_mod_a_init;
        r.prepare_fn = &fake_prepare;
        r.ready_fn = &fake_ready;
        r.resume_fn = &fake_resume;
        return r;
    };
    e.create_owner = [](void* p, std::string_view) -> KilnOwner {
        return static_cast<FakeWorld*>(p)->next_owner.fetch_add(1, std::memory_order_relaxed);
    };
    e.fill_context = [](void*, std::string_view, const Generation&, KilnNativeContext* out) {
        out->phase = KILN_NATIVE_PHASE_BOOT;
        out->side = KILN_SIDE_SERVER;
        out->hooks_enabled = 1;
    };
    e.call_prepare = [](void* p, KilnNativePrepareFn fn, char* reason, size_t cap) -> CallOutcome {
        auto* fw = static_cast<FakeWorld*>(p);
        if (fw->fault_prepare.load(std::memory_order_acquire)) return {false, 0, 0xC0000005ul};
        return {true, fn(reason, cap), 0};
    };
    e.call_init = [](void* p, KilnNativeInitFn fn, const KilnNativeContext* ctx) -> CallOutcome {
        auto* fw = static_cast<FakeWorld*>(p);
        if (fw->fault_next_init.load(std::memory_order_acquire)) {
            if (fw->next_init_registers_partial_hook.load(std::memory_order_acquire))
                fw->add_hook(ctx->owner, ctx->generation, ctx, 1, &mod_a_detour);
            return {false, 0, 0xC0000005ul};
        }
        return {true, fn(ctx), 0};
    };
    e.call_ready = [](void*, KilnNativeReadyFn fn, const KilnNativeContext* ctx, unsigned long*) -> bool {
        fn(ctx);
        return true;
    };
    e.call_resume = [](void*, KilnNativeResumeFn fn, const char* reason, unsigned long*) -> bool {
        fn(reason);
        return true;
    };
    e.suspend_owner = [](void* p, KilnOwner owner) {
        auto* fw = static_cast<FakeWorld*>(p);
        std::lock_guard lock(fw->mu);
        for (auto& h : fw->hooks) {
            if (h->owner == owner && h->live.load(std::memory_order_acquire)) {
                h->suspended = true;
                h->live.store(false, std::memory_order_release);
            }
        }
        for (auto it = fw->timers.begin(); it != fw->timers.end();) {
            if (*it == owner) {
                fw->suspended_timers.push_back(owner);
                it = fw->timers.erase(it);
            } else {
                ++it;
            }
        }
        for (auto it = fw->net_subs.begin(); it != fw->net_subs.end();) {
            if (*it == owner) {
                fw->suspended_net_subs.push_back(owner);
                it = fw->net_subs.erase(it);
            } else {
                ++it;
            }
        }
    };
    e.resume_owner = [](void* p, KilnOwner owner) {
        auto* fw = static_cast<FakeWorld*>(p);
        std::lock_guard lock(fw->mu);
        for (auto& h : fw->hooks) {
            if (h->owner == owner && h->suspended && !h->retired) {
                h->suspended = false;
                h->live.store(true, std::memory_order_release);
            }
        }
        for (auto it = fw->suspended_timers.begin(); it != fw->suspended_timers.end();) {
            if (*it == owner) {
                fw->timers.push_back(owner);
                it = fw->suspended_timers.erase(it);
            } else {
                ++it;
            }
        }
        for (auto it = fw->suspended_net_subs.begin(); it != fw->suspended_net_subs.end();) {
            if (*it == owner) {
                fw->net_subs.push_back(owner);
                it = fw->suspended_net_subs.erase(it);
            } else {
                ++it;
            }
        }
    };
    e.commit_suspended_owner = [](void* p, KilnOwner owner) {
        auto* fw = static_cast<FakeWorld*>(p);
        std::lock_guard lock(fw->mu);
        for (auto& h : fw->hooks) {
            if (h->owner == owner && h->suspended) {
                h->suspended = false;
                h->retired = true;
            }
        }
        std::erase(fw->suspended_timers, owner);
        std::erase(fw->suspended_net_subs, owner);
    };
    e.retire_owner = [](void* p, KilnOwner owner) {
        auto* fw = static_cast<FakeWorld*>(p);
        std::lock_guard lock(fw->mu);
        for (auto& h : fw->hooks) {
            if (h->owner == owner) {
                h->live.store(false, std::memory_order_release);
                h->suspended = false;
                h->retired = true;
            }
        }
        std::erase(fw->timers, owner);
        std::erase(fw->net_subs, owner);
        std::erase(fw->suspended_timers, owner);
        std::erase(fw->suspended_net_subs, owner);
    };
    e.drain_deferred_retires = [](void* p) {
        static_cast<FakeWorld*>(p)->drain_calls.fetch_add(1, std::memory_order_relaxed);
    };
    e.on_state_changed = [](void* p, std::string_view) {
        static_cast<FakeWorld*>(p)->state_writes.fetch_add(1, std::memory_order_relaxed);
    };
    e.log = [](void* p, int, std::string_view msg) {
        auto* fw = static_cast<FakeWorld*>(p);
        std::lock_guard lock(fw->log_mu);
        fw->logs.emplace_back(msg);
    };
    return e;
}

Generation* start_mod_a(Engine& eng, FakeWorld& w, bool with_forgotten_hook2) {
    w.next_init_rc = KILN_NATIVE_INIT_OK;
    w.fault_next_init = false;
    w.next_init_installs_hook2 = with_forgotten_hook2;
    const KilnOwner o1 = w.next_owner.fetch_add(1);
    KilnNativeContext base{};
    base.size = sizeof(KilnNativeContext);
    base.abi_version = KILN_NATIVE_ABI_VERSION;
    base.owner = o1;
    base.hooks_enabled = 1;
    Generation* g1 = eng.begin_initial_generation(
        "mod-a", o1, reinterpret_cast<void*>(0x100000), 1, 65536, base, &fake_mod_a_init, &fake_prepare, &fake_ready,
        &fake_resume);
    const int rc = fake_mod_a_init(&g1->ctx);
    check(rc == KILN_NATIVE_INIT_OK, "mod-a gen 1 init ok");
    eng.commit_initial_generation(g1);
    return g1;
}

// 1. Zero-cost non-reloadable mod + old 128-byte KilnNativeContext compatibility.
void test_non_reloadable_and_v1_compat() {
    FakeWorld w;
    g_world = &w;
    Engine eng(make_env(w));
    eng.register_mod("static-mod", false);
    eng.register_mod("static-mod", true);  // ignored duplicate from a drop-in folder
    ModStatus winner;
    check(eng.find_status("static-mod", &winner) && !winner.reload_enabled, "a duplicate cannot opt another mod in");
    eng.note_non_reloadable_loaded("static-mod", 99, 1, 32768);

    KilnNativeContext ctx{};
    Engine::stamp_non_reloadable_tail(ctx);
    check(ctx.reload_enabled == 0, "non-reloadable ctx has reload_enabled == 0");
    check(ctx.generation == 1, "non-reloadable ctx has generation == 1");
    check(ctx.token == nullptr && ctx.enter == nullptr && ctx.leave == nullptr && ctx.safe_point == nullptr,
          "non-reloadable ctx has NULL token/enter/leave/safe_point (zero hook overhead)");
    check(ctx.keep != nullptr, "non-reloadable ctx still provides keep()");
    ModStatus long_id;
    long_id.id.assign(64, 'a');
    KilnNativeReloadInfo info{};
    info.size = sizeof info;
    check(eng.fill_info(long_id, &info) && info.id == long_id.id, "every legal 64-byte id fits with its terminator");
    {
        kiln::NativeLease lease(&ctx);
        check(static_cast<bool>(lease), "NativeLease on non-reloadable ctx is active with zero locks");
    }

    // Old mod built against v1 128-byte KilnNativeContext
    KilnNativeContext v1{};
    v1.size = KILN_NATIVE_CONTEXT_V1_SIZE;
    check(KILN_NATIVE_CONTEXT_V1_SIZE == 128, "v1 KilnNativeContext size is 128 bytes");
    check(!KILN_NATIVE_CONTEXT_HAS(&v1, generation), "v1 context does not advertise generation");
    check(!KILN_NATIVE_CONTEXT_HAS(&v1, enter), "v1 context does not advertise enter");
    check(KILN_NATIVE_CONTEXT_HAS(&ctx, keep), "1.0 context advertises keep");
    {
        kiln::NativeLease lease(&v1);
        check(static_cast<bool>(lease), "NativeLease on v1 128-byte ctx is active with zero locks");
    }

    std::string ans;
    const int32_t rc = eng.reload("static-mod", &ans);
    check(rc == KILN_NATIVE_RELOAD_NOT_RELOADABLE, "non-reloadable reload returns NOT_RELOADABLE");
    check(ans.rfind("RestartRequired: static-mod is a native mod", 0) == 0,
          "non-reloadable reload keeps RestartRequired wording");
}

// 2. keep(key, size): zeroed, survives reloads, size mismatch explicit error + winning size, concurrent TSan safety.
void test_keep_memory() {
    FakeWorld w;
    g_world = &w;
    Engine eng(make_env(w));

    void* ptr = reinterpret_cast<void*>(0x1);
    size_t sz = 999;
    check(Engine::c_keep(nullptr, 16, &ptr, &sz) == KILN_ERR_INVALID_ARGUMENT && ptr == nullptr, "keep rejects NULL key");
    check(Engine::c_keep("", 16, &ptr, &sz) == KILN_ERR_INVALID_ARGUMENT, "keep rejects empty key");
    check(Engine::c_keep("missing", 0, &ptr, &sz) == KILN_ERR_NOT_FOUND && ptr == nullptr && sz == 0,
          "keep size=0 on absent key returns NOT_FOUND");

    check(Engine::c_keep("shared.blob", 64, &ptr, &sz) == KILN_OK && ptr != nullptr && sz == 64,
          "keep first call allocates 64 bytes");
    bool all_zero = true;
    auto* bytes = static_cast<uint8_t*>(ptr);
    for (size_t i = 0; i < 64; ++i) all_zero &= (bytes[i] == 0);
    check(all_zero, "keep first allocation is zeroed");
    bytes[0] = 0xAB;
    bytes[63] = 0xCD;

    // Matching size returns same block with preserved contents
    void* ptr2 = nullptr;
    size_t sz2 = 0;
    check(Engine::c_keep("shared.blob", 64, &ptr2, &sz2) == KILN_OK && ptr2 == ptr && sz2 == 64,
          "keep matching size returns same block");
    check(static_cast<uint8_t*>(ptr2)[0] == 0xAB && static_cast<uint8_t*>(ptr2)[63] == 0xCD,
          "keep preserves written bytes");

    // Query size == 0 returns existing block and winning size
    void* ptrq = nullptr;
    size_t szq = 0;
    check(Engine::c_keep("shared.blob", 0, &ptrq, &szq) == KILN_OK && ptrq == ptr && szq == 64,
          "keep size=0 queries existing block");

    // Mismatched sizes (smaller AND larger): first size wins, explicit error, *out_ptr = NULL, *out_size = winning size
    void* p_small = reinterpret_cast<void*>(0x1);
    size_t s_small = 0;
    check(Engine::c_keep("shared.blob", 32, &p_small, &s_small) == KILN_NATIVE_ERR_SIZE_MISMATCH &&
              p_small == nullptr && s_small == 64,
          "keep smaller size returns KILN_NATIVE_ERR_SIZE_MISMATCH with winning size 64");

    void* p_big = reinterpret_cast<void*>(0x1);
    size_t s_big = 0;
    check(Engine::c_keep("shared.blob", 128, &p_big, &s_big) == KILN_NATIVE_ERR_SIZE_MISMATCH &&
              p_big == nullptr && s_big == 64,
          "keep larger size returns KILN_NATIVE_ERR_SIZE_MISMATCH with winning size 64");

    // Concurrent TSan stress on keep()
    std::vector<std::thread> threads;
    std::atomic<int> race_errors{0};
    for (int t = 0; t < 6; ++t) {
        threads.emplace_back([t, &race_errors] {
            for (int i = 0; i < 200; ++i) {
                void* p = nullptr;
                size_t s = 0;
                const KilnResult r1 = Engine::c_keep("concurrent.key", 48, &p, &s);
                if (r1 != KILN_OK || !p || s != 48) race_errors.fetch_add(1);
                void* pm = nullptr;
                size_t sm = 0;
                const KilnResult r2 = Engine::c_keep("concurrent.key", 96, &pm, &sm);
                if (r2 != KILN_NATIVE_ERR_SIZE_MISMATCH || pm != nullptr || sm != 48) race_errors.fetch_add(1);
                const std::string k = "thread." + std::to_string(t) + "." + std::to_string(i % 10);
                if (Engine::c_keep(k.c_str(), 16, &p, &s) != KILN_OK || !p || s != 16) race_errors.fetch_add(1);
            }
        });
    }
    for (auto& th : threads) th.join();
    check(race_errors.load() == 0, "keep() concurrent access passes cleanly");
}

// 3. Decline, load failure, init failure/fault + rollback/resume, and forgotten hooks/timers/net handlers.
void test_decline_failures_rollback_and_forgotten() {
    FakeWorld w;
    g_world = &w;
    Engine eng(make_env(w));
    Generation* g1 = start_mod_a(eng, w, /*with_forgotten_hook2=*/true);
    const KilnOwner o1 = g1->owner;
    check(w.invoke_target(1, 0) == 1, "gen 1 hook on target 1 runs");
    check(w.invoke_target(2, 0) == 77, "gen 1 forgotten hook on target 2 runs");
    check(w.count_timers(o1) == 1 && w.count_net_subs(o1) == 1, "gen 1 timer and net sub registered");

    // (a) New file fails to load: refused before prepare, gen 1 untouched
    w.fail_next_load = true;
    w.fail_load_msg = "mod-a.dll is missing";
    std::string ans;
    int32_t rc = eng.reload("mod-a", &ans);
    check(rc == KILN_NATIVE_RELOAD_LOAD_FAILED, "missing DLL returns LOAD_FAILED");
    check(ans.find("mod-a.dll is missing") != std::string::npos, "LOAD_FAILED answer names the file error");
    check(w.prepare_calls.load() == 0, "prepare is not called when new DLL fails to load");
    check(w.invoke_target(1, 0) == 1 && w.invoke_target(2, 0) == 77, "gen 1 hooks stayed active after LOAD_FAILED");
    w.fail_next_load = false;

    // (b) kiln_mod_prepare declines with custom reason
    w.prepare_rc = 1;
    {
        std::lock_guard lock(w.reason_mu);
        w.prepare_decline_reason = "mid-transaction, try again";
    }
    rc = eng.reload("mod-a", &ans);
    check(rc == KILN_NATIVE_RELOAD_DECLINED, "prepare non-zero returns DECLINED");
    check(ans.find("mid-transaction, try again") != std::string::npos, "DECLINED answer includes mod reason");
    check(w.resume_calls.load() == 0, "resume is NOT called on decline (hooks were never removed)");
    check(w.invoke_target(1, 0) == 1 && w.invoke_target(2, 0) == 77, "gen 1 hooks untouched after decline");
    ModStatus st;
    check(eng.find_status("mod-a", &st) && st.last_result == KILN_NATIVE_RELOAD_DECLINED &&
              st.last_answer.find("mid-transaction, try again") != std::string::npos,
          "live status records declined result and answer");
    w.prepare_rc = 0;

    // (c) New generation init fails (returns 1) after registering a partial hook -> rollback + kiln_mod_resume
    w.next_init_rc = KILN_NATIVE_INIT_FAILED;
    w.next_init_registers_partial_hook = true;
    rc = eng.reload("mod-a", &ans);
    check(rc == KILN_NATIVE_RELOAD_INIT_FAILED, "failed init returns INIT_FAILED");
    check(w.resume_calls.load() == 1, "kiln_mod_resume called on gen 1 after init failure");
    {
        std::lock_guard lock(w.reason_mu);
        check(w.last_resume_reason.find("returned 1") != std::string::npos, "resume reason names init return code");
    }
    check(w.live_hooks_for_target(1) == 1 && w.invoke_target(1, 0) == 1,
          "gen 2 partial hook gone and gen 1 hook came back");
    check(w.live_hooks_for_target(2) == 1 && w.invoke_target(2, 0) == 77, "gen 1 second hook came back");
    check(w.count_timers(o1) == 1 && w.count_net_subs(o1) == 1, "gen 1 timer and net sub came back");

    // (d) New generation init faults (SEH) -> rollback + kiln_mod_resume
    w.next_init_rc = KILN_NATIVE_INIT_OK;
    w.fault_next_init = true;
    rc = eng.reload("mod-a", &ans);
    check(rc == KILN_NATIVE_RELOAD_INIT_FAILED, "faulting init returns INIT_FAILED");
    check(w.resume_calls.load() == 2, "kiln_mod_resume called on gen 1 after init fault");
    {
        std::lock_guard lock(w.reason_mu);
        check(w.last_resume_reason.find("0xc0000005") != std::string::npos, "resume reason includes fault code");
    }
    check(w.live_hooks_for_target(1) == 1 && w.invoke_target(1, 0) == 1, "gen 1 hook restored after init fault");
    w.fault_next_init = false;
    w.next_init_registers_partial_hook = false;

    // (e) Happy reload where gen 2 does NOT re-install hook2 (gen 1 forgot to remove it)
    w.next_init_installs_hook2 = false;
    const uint32_t ready_before = w.ready_calls.load();
    rc = eng.reload("mod-a", &ans);
    check(rc == KILN_NATIVE_RELOAD_OK, "clean reload succeeds");
    check(w.ready_calls.load() == ready_before + 1, "kiln_mod_ready called on new generation");
    check(w.live_hooks_for_owner(o1) == 0, "all hooks of gen 1 retired");
    check(w.live_hooks_for_target(2) == 0 && w.invoke_target(2, 0) == 0,
          "forgotten hook on target 2 is gone after reload");
    check(w.count_timers(o1) == 0 && w.count_net_subs(o1) == 0, "gen 1 forgotten timer and net handler are gone");
    check(eng.find_status("mod-a", &st) && st.reload_count == 1 && st.generation > 1 && st.retained_modules >= 4 &&
              st.retained_image_bytes == uint64_t{st.retained_modules} * 65536,
          "live status reports generation, reload count and retained DLL memory");
    check(w.invoke_target(1, 0) == static_cast<int>(st.generation), "new generation hook is active");
}

// 4. World loading, player joining, concurrent reload, active lease, safe_point, and nested lease overflow (>64).
void test_refusals_and_leases() {
    FakeWorld w;
    g_world = &w;
    Engine eng(make_env(w));
    Generation* g1 = start_mod_a(eng, w, false);
    std::string ans;

    // World loading refusal
    w.world_loading = true;
    check(eng.reload("mod-a", &ans) == KILN_NATIVE_RELOAD_WORLD_LOADING &&
              ans.find("world is loading") != std::string::npos,
          "refused immediately while world is loading");
    w.world_loading = false;

    // Player joining refusal
    w.player_joining = true;
    check(eng.reload("mod-a", &ans) == KILN_NATIVE_RELOAD_PLAYER_JOINING &&
              ans.find("player is joining") != std::string::npos,
          "refused immediately while a player is joining");
    w.player_joining = false;

    // Reload on thread holding a lease -> BUSY immediately (never deadlocks)
    check(Engine::c_enter(g1), "enter(g1) returns true");
    const uint32_t drains_before = w.drain_calls.load();
    Engine::c_safe_point();
    check(w.drain_calls.load() == drains_before, "safe_point() does nothing while thread holds a lease");
    check(eng.reload("mod-a", &ans) == KILN_NATIVE_RELOAD_BUSY, "reload on thread holding lease returns BUSY");
    Engine::c_leave();
    Engine::c_safe_point();
    check(w.drain_calls.load() == drains_before + 1, "safe_point() runs deferred retires when lock-free");

    // Nested leases up to and past kMaxNest = 64
    int ok_count = 0, overflow_count = 0;
    for (int i = 0; i < 70; ++i) {
        if (Engine::c_enter(g1)) ++ok_count;
        else ++overflow_count;
    }
    check(ok_count == 64 && overflow_count == 6, "nested leases succeed up to 64 and cleanly overflow past 64");
    for (int i = 0; i < 70; ++i) Engine::c_leave();

    // Concurrent reload: thread 1 paused inside prepare, thread 2 attempts reload -> immediate BUSY (never queued)
    w.pause_in_prepare = true;
    std::string ans1, ans2;
    int32_t rc1 = 0, rc2 = 0;
    std::thread t1([&] { rc1 = eng.reload("mod-a", &ans1); });
    while (!w.inside_prepare.load(std::memory_order_acquire))
        std::this_thread::sleep_for(std::chrono::milliseconds(1));
    rc2 = eng.reload("mod-a", &ans2);
    w.release_prepare = true;
    t1.join();
    w.pause_in_prepare = false;
    w.inside_prepare = false;
    w.release_prepare = false;
    check(rc2 == KILN_NATIVE_RELOAD_BUSY && ans2.find("already in progress") != std::string::npos,
          "concurrent reload returns BUSY immediately without queueing");
    check(rc1 == KILN_NATIVE_RELOAD_OK, "first reload completes cleanly after concurrent caller refused");
    ModStatus st;
    check(eng.find_status("mod-a", &st) && st.attempt_count == 5,
          "the read counts both attempts even when the second requested the same mod");
}

void test_nested_ready_and_late_forwarder() {
    FakeWorld w;
    g_world = &w;
    Env env = make_env(w);
    static Engine* engine;
    static int nested;
    env.call_ready = [](void*, KilnNativeReadyFn, const KilnNativeContext* ctx, unsigned long*) {
        if (ctx->generation == 1) {
            std::string answer;
            nested = engine->reload("mod-a", &answer);
        }
        return true;
    };
    Engine eng(env);
    engine = &eng;
    auto* first = start_mod_a(eng, w, false);
    check(nested == KILN_NATIVE_RELOAD_BUSY, "initial ready cannot retire its own generation mid-call");
    std::string answer;
    check(eng.reload("mod-a", &answer) == KILN_NATIVE_RELOAD_OK, "a later reload still succeeds");
    std::atomic<bool> entered{}, release{};
    std::thread late([&] {
        kiln::NativeLease stale(&first->ctx);
        entered = true;
        while (!release) std::this_thread::yield();  // forwarding to another mod, no old state in use
    });
    while (!entered) std::this_thread::yield();
    auto result = eng.reload("mod-a", &answer);
    release = true;
    late.join();
    check(result == KILN_NATIVE_RELOAD_OK, "a rejected late call holds no gate while forwarding");
}

void test_nested_during_close() {
    // Stop the reloader at its first failed try_lock, while our outer lease
    // still protects the generation. No race against a wall-clock timeout.
    struct World : FakeWorld {
        Generation* first = nullptr;
        std::atomic<bool> closed{}, checked{}, done{};
    } w;
    g_world = &w;
    Env env = make_env(w);
    env.quiescence_timeout_ms = 0;
    env.now_ms = [](void* p) {
        auto& w = *static_cast<World*>(static_cast<FakeWorld*>(p));
        if (w.first && !w.first->mod->active.load()) {
            w.closed = true;
            while (!w.checked) std::this_thread::yield();
        }
        return 0.0;
    };
    Engine eng(env);
    w.first = start_mod_a(eng, w, false);
    const auto& ctx = w.first->ctx;
    {
        kiln::NativeLease outer(&ctx);
        check(bool(outer), "the outer call is admitted");
        int result = 0;
        std::thread reload([&] {
            std::string answer;
            result = eng.reload("mod-a", &answer);
            w.done = true;
        });
        while (!w.closed && !w.done) std::this_thread::yield();
        Generation stale{};
        stale.mod = w.first->mod;
        check(!ctx.enter(&stale), "a different token for the same mod cannot borrow this lease");
        {
            kiln::NativeLease nested(&ctx);
            check(w.closed && bool(nested), "same-token nesting survives admission closing under an outer call");
        }
        ctx.leave();
        bool borrowed = false;
        std::thread job([&] { borrowed = ctx.enter(ctx.token); ctx.leave(); });
        job.join();
        check(!borrowed, "a worker cannot borrow its caller's thread-local lease");
        w.checked = true;
        reload.join();
        check(result == KILN_NATIVE_RELOAD_BUSY && !w.prepare_calls, "outer lease still prevents prepare");
    }
    std::string answer;
    check(!Engine::thread_leases().any_held() && eng.reload("mod-a", &answer) == KILN_NATIVE_RELOAD_OK,
          "all nested leaves balance and a later attempt succeeds");
}

void test_closed_admission() {
    FakeWorld w;
    g_world = &w;
    Engine eng(make_env(w));
    Generation* old = start_mod_a(eng, w, false);
    auto& mod = *old->mod;
    mod.active.store(nullptr);
    // Hold the exclusive barrier open. An arriving detour that is already known to be
    // inactive must forward without competing for the gate with the retiring generation.
    if (!mod.gate.try_lock()) {
        check(false, "an idle mod has no leases");
        return;
    }
    std::atomic<bool> finished{};
    bool refused = false;
    std::thread arrival([&] {
        {
            kiln::NativeLease lease(&old->ctx);
            refused = !lease;
        }
        finished = !Engine::thread_leases().any_held();
    });
    const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(1);
    while (!finished && std::chrono::steady_clock::now() < deadline) std::this_thread::yield();
    const bool forwarded = finished.load();
    mod.gate.unlock();
    arrival.join();
    mod.active.store(old);
    check(forwarded && refused, "closed admission forwards immediately without acquiring the gate");
}

void test_preempted_reader() {
    // A worker is descheduled for one time slice just before leaving a very short lease.
    struct ClockWorld : FakeWorld {
        std::atomic<bool> entered{}, release{}, done{};
        Generation* old = nullptr;
        int samples = 0;
    } w;
    g_world = &w;
    Env env = make_env(w);
    env.now_ms = [](void* p) {
        auto& clock = *static_cast<ClockWorld*>(static_cast<FakeWorld*>(p));
        if (clock.old && !clock.old->mod->active.load() && ++clock.samples == 2) {
            clock.release = true;
            while (!clock.done) std::this_thread::yield();
        }
        return clock.done ? 16.0 : 0.0;
    };
    Engine eng(env);
    w.old = start_mod_a(eng, w, false);
    std::thread reader([&] {
        {
            kiln::NativeLease lease(&w.old->ctx);
            w.entered = static_cast<bool>(lease);
            while (!w.release) std::this_thread::yield();
        }
        w.done = true;
    });
    while (!w.entered) std::this_thread::yield();
    std::string answer;
    const auto result = eng.reload("mod-a", &answer);
    w.release = true;
    reader.join();
    check(result == KILN_NATIVE_RELOAD_OK && w.prepare_calls == 1,
          "a lease ending after a single scheduling gap does not spuriously refuse the reload");
}

void test_safe_handover() {
    FakeWorld w;
    g_world = &w;
    Env env = make_env(w);
    env.quiescence_timeout_ms = 5;
    Engine eng(env);
    Generation* old = start_mod_a(eng, w, false);
    std::string answer;

    // A worker is still touching the mod's state. Prepare may destroy that state or join the worker.
    std::atomic<bool> entered{}, release{};
    std::thread worker([&] {
        kiln::NativeLease lease(&old->ctx);
        entered = static_cast<bool>(lease);
        while (!release) std::this_thread::yield();
    });
    while (!entered) std::this_thread::yield();
    const auto rc = eng.reload("mod-a", &answer);
    release = true;
    worker.join();
    check(rc == KILN_NATIVE_RELOAD_BUSY && !w.prepare_calls && !w.resume_calls && w.invoke_target(1, 0) == 1,
          "a busy lease refuses before prepare can destroy state under a running call");

    env.create_owner = [](void*, std::string_view) -> KilnOwner { return 0; };
    eng.set_env(env);
    check(eng.reload("mod-a", &answer) == KILN_NATIVE_RELOAD_INIT_FAILED &&
              w.live_hooks_for_owner(0) == 0 && w.invoke_target(1, 0) == 1 && w.resume_calls == 1,
          "a missing replacement owner never gives the mod core ownership and restores the old mod");

    env = make_env(w);
    env.call_init = [](void* p, KilnNativeInitFn, const KilnNativeContext* ctx) -> CallOutcome {
        static_cast<FakeWorld*>(p)->add_hook(ctx->owner, ctx->generation, ctx, 1, &mod_a_detour);
        throw 123;
    };
    eng.set_env(env);
    int result = 0;
    try { result = eng.reload("mod-a", &answer); } catch (...) {}
    check(result == KILN_NATIVE_RELOAD_INIT_FAILED && w.invoke_target(1, 0) == 1 && w.live_hooks_for_target(1) == 1,
          "an exception partway through init revokes the failed owner and resumes the old one");
}

// 5. Two mods on one function + 100 reloads under heavy multithreaded load (TSan stress!).
void test_100_reloads_and_two_mods_under_load() {
    FakeWorld w;
    g_world = &w;
    g_mod_b_calls = 0;
    Engine eng(make_env(w));
    start_mod_a(eng, w, false);

    // Install Mod B on the SAME target 1 (non-reloading companion mod)
    const KilnOwner mod_b_owner = w.next_owner.fetch_add(1);
    eng.register_mod("mod-b", false);
    eng.note_non_reloadable_loaded("mod-b", mod_b_owner, 1, 32768);
    w.add_hook(mod_b_owner, 1, nullptr, 1, &mod_b_detour);

    std::atomic<bool> stop{false};
    std::atomic<uint64_t> total_calls{0};
    std::atomic<uint64_t> mod_b_misses{0};
    std::atomic<uint64_t> bad_reads{0};

    // 4 worker threads continuously hammering target 1 (shared by Mod A and Mod B)
    std::vector<std::thread> workers;
    for (int i = 0; i < 4; ++i) {
        workers.emplace_back([&] {
            while (!stop.load(std::memory_order_acquire)) {
                const int r = w.invoke_target(1, 0);
                // Mod B adds 1000 on every single call, even mid-reload of Mod A!
                if (r < 1000) mod_b_misses.fetch_add(1, std::memory_order_relaxed);
                total_calls.fetch_add(1, std::memory_order_relaxed);
            }
        });
    }

    // Concurrent status reader thread polling kiln.native.reload read snapshots continuously
    std::thread reader([&] {
        uint32_t prev_gen = 1;
        while (!stop.load(std::memory_order_acquire)) {
            ModStatus st;
            KilnNativeReloadInfo info{};
            info.size = sizeof(info);
            if (!eng.find_status("mod-a", &st) || !eng.fill_info(st, &info)) {
                bad_reads.fetch_add(1, std::memory_order_relaxed);
                continue;
            }
            if (info.generation < prev_gen || info.retained_modules < info.generation)
                bad_reads.fetch_add(1, std::memory_order_relaxed);
            prev_gen = info.generation;
        }
    });

    // 100 reloads under live load (plus 5 injected rollbacks interleaved!)
    int ok_reloads = 0;
    int rollbacks = 0;
    for (int i = 0; i < 105; ++i) {
        std::string ans;
        if (i == 20 || i == 40 || i == 60 || i == 80 || i == 100) {
            w.next_init_rc = KILN_NATIVE_INIT_FAILED;
            w.next_init_registers_partial_hook = true;
            const int32_t rc = eng.reload("mod-a", &ans);
            if (rc == KILN_NATIVE_RELOAD_INIT_FAILED) ++rollbacks;
            w.next_init_rc = KILN_NATIVE_INIT_OK;
            w.next_init_registers_partial_hook = false;
        } else {
            const int32_t rc = eng.reload("mod-a", &ans);
            if (rc == KILN_NATIVE_RELOAD_OK) ++ok_reloads;
        }
    }

    stop.store(true, std::memory_order_release);
    for (auto& th : workers) th.join();
    reader.join();

    check(ok_reloads == 100, "all 100 reloads under multithreaded load succeeded");
    check(rollbacks == 5, "all 5 interleaved rollbacks under load succeeded cleanly");
    check(mod_b_misses.load() == 0, "second mod on the same function ran on every single call during Mod A reloads");
    check(bad_reads.load() == 0, "concurrent live reads stayed consistent and monotonic");
    check(total_calls.load() > 1000 && g_mod_b_calls.load() == total_calls.load(),
          "high call volume completed cleanly across all worker threads");

    void* kp = nullptr;
    size_t ksz = 0;
    check(Engine::c_keep("mod_a.counter", sizeof(KeptCounter), &kp, &ksz) == KILN_OK && kp != nullptr,
          "kept counter still intact after 100 reloads");
    auto* counter = static_cast<KeptCounter*>(kp);
    check(counter->magic == 0x5A17C0DEu && counter->calls.load() > 0, "kept memory survived all 100 reloads");

    ModStatus st;
    check(eng.find_status("mod-a", &st) && st.reload_count == 100 && st.attempt_count == 105 &&
              st.retained_modules == 106 && st.retained_image_bytes == 106ull * 65536,
          "final live status accounts all 100 reloads, 5 failed gens, and retained image bytes");
}

}  // namespace

int main() {
    test_non_reloadable_and_v1_compat();
    test_keep_memory();
    test_decline_failures_rollback_and_forgotten();
    test_refusals_and_leases();
    test_safe_handover();
    test_nested_ready_and_late_forwarder();
    test_closed_admission();
    test_nested_during_close();
    test_preempted_reader();
    test_100_reloads_and_two_mods_under_load();
    std::printf("native_reload_test: %d/%d checks passed\n", g_checks - g_failures, g_checks);
    return g_failures ? 1 : 0;
}

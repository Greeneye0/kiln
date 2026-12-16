// SPDX-License-Identifier: MIT
// Controlled Linux test fixture linking the production GameFunctionsCore and dynamic_host::Bridge
// into a portable shared library for mixed native C++ + managed C# registry unification tests.
// Never linked into shipping binaries; requires no game executable or hook engine.
#include "services/game_functions_core.h"
#include "services/game_functions_dynamic_host.h"

#include <atomic>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <limits>
#include <memory>
#include <mutex>
#include <set>
#include <string>
#include <string_view>
#include <unordered_map>
#include <vector>

using namespace kiln::gate;
using namespace kiln::gate::dynamic_host;

namespace {

constexpr functions_schema::FuncDesc kUnifiedBuiltins[] = {
    {
        "combat.applyDamage",
        "Apply Damage",
        "combat/ApplyDamage",
        "combat.damage",
        0x00360001u,
        KILN_GF_SIDE_SERVER,
        KILN_GF_THREAD_SERVER_TICK,
        KILN_GF_STABILITY_ADVANCED,
        KILN_GF_MODE_CALL | KILN_GF_MODE_BEFORE | KILN_GF_MODE_AFTER | KILN_GF_MODE_OVERRIDE | KILN_GF_MODE_OBSERVE,
        2,
        0,
        KILN_SIG_S32,
        4,
        false,
        nullptr,
        0,
    },
};

struct OwnerRec {
    std::string name;
    bool alive = true;
    bool advanced = true;
    bool managed_host = false;
};

struct UnifiedHost {
    std::mutex mu;
    std::unordered_map<KilnOwner, OwnerRec> owners;
    std::string col_id_a;
    std::string col_id_b;
    uint32_t col_sid = 0;
    std::atomic<bool> on_tick{true};
    std::atomic<uint32_t> fault_reports{0};
    std::atomic<uint32_t> notify_count{0};
    std::atomic<uint32_t> builtin_originals{0};
    uint32_t dummy_cell = 0x12345678u;
    KilnTypedFn builtin_trampoline = nullptr;
    void* builtin_trampoline_user = nullptr;
    uint64_t next_hook_handle = 1;

    // Heap-allocated native subscriber payloads, cleaned up via destroy_user.
    std::unique_ptr<GameFunctionsCore> core;
    std::unique_ptr<Bridge> bridge;

    static std::string env_owner_name(void* ctx, KilnOwner o) {
        auto& h = *static_cast<UnifiedHost*>(ctx);
        std::lock_guard l(h.mu);
        auto it = h.owners.find(o);
        return it != h.owners.end() ? it->second.name : ("owner:" + std::to_string(o));
    }

    static bool env_owner_alive(void* ctx, KilnOwner o) {
        if (o == 0) return true;
        auto& h = *static_cast<UnifiedHost*>(ctx);
        std::lock_guard l(h.mu);
        auto it = h.owners.find(o);
        return it != h.owners.end() && it->second.alive;
    }

    static bool env_owner_adv(void* ctx, KilnOwner o) {
        if (o == 0) return false;
        auto& h = *static_cast<UnifiedHost*>(ctx);
        std::lock_guard l(h.mu);
        auto it = h.owners.find(o);
        return it != h.owners.end() && it->second.advanced;
    }

    static bool env_owner_managed(void* ctx, KilnOwner o) {
        auto& h = *static_cast<UnifiedHost*>(ctx);
        std::lock_guard l(h.mu);
        auto it = h.owners.find(o);
        return it != h.owners.end() && it->second.alive && it->second.managed_host;
    }

    static bool env_resolve_symbol(void* ctx, std::string_view sym, uintptr_t* out) {
        auto& h = *static_cast<UnifiedHost*>(ctx);
        if (sym == "combat/ApplyDamage") {
            *out = reinterpret_cast<uintptr_t>(&h.dummy_cell);
            return true;
        }
        return false;
    }

    static bool env_feature_on(void*, std::string_view cap) {
        return cap.empty() || cap == "combat.damage";
    }

    static bool env_on_thread(void* ctx, uint32_t kind) {
        auto& h = *static_cast<UnifiedHost*>(ctx);
        if (kind == KILN_GF_THREAD_SERVER_TICK || kind == KILN_GF_THREAD_CLIENT_MAIN)
            return h.on_tick.load(std::memory_order_acquire);
        return true;
    }

    static KilnResult env_install_entry(void* ctx, uint32_t, uintptr_t, uint32_t, uint32_t, bool,
                                        KilnTypedFn trampoline, void* trampoline_user, KilnHandle* out) {
        auto& h = *static_cast<UnifiedHost*>(ctx);
        h.builtin_trampoline = trampoline;
        h.builtin_trampoline_user = trampoline_user;
        *out = h.next_hook_handle++;
        return KILN_OK;
    }

    static KilnResult env_call_original_frame(void* ctx, KilnCallFrame* frame) {
        auto& h = *static_cast<UnifiedHost*>(ctx);
        h.builtin_originals.fetch_add(1, std::memory_order_relaxed);
        if (frame) frame->rax = frame->gpr[0] * 2u;
        return KILN_OK;
    }

    static bool env_call_with_frame(void* ctx, uintptr_t, KilnCallFrame* frame, uint32_t) {
        auto& h = *static_cast<UnifiedHost*>(ctx);
        h.builtin_originals.fetch_add(1, std::memory_order_relaxed);
        if (frame) frame->rax = frame->gpr[0] * 2u;
        return true;
    }

    static bool env_guarded_sub(void*, KilnGameFuncFn fn, KilnGameFuncCall* call, void* user, volatile const bool*) {
        try {
            fn(call, user);
            return true;
        } catch (...) {
            return false;
        }
    }

    static void env_notify(void* ctx) {
        static_cast<UnifiedHost*>(ctx)->notify_count.fetch_add(1, std::memory_order_relaxed);
    }

    static void env_report_fault(void* ctx, const GameFunctionFault&) {
        static_cast<UnifiedHost*>(ctx)->fault_reports.fetch_add(1, std::memory_order_relaxed);
    }

    static uint32_t env_derive(void* ctx, std::string_view id) {
        auto& h = *static_cast<UnifiedHost*>(ctx);
        {
            std::lock_guard l(h.mu);
            if (h.col_sid != 0 && (id == h.col_id_a || id == h.col_id_b))
                return h.col_sid;
        }
        return GameFunctionsCore::derive_dynamic_stable_id(id);
    }

    static UnifiedHost* g_active_for_bridge;

    static bool bridge_is_managed(KilnOwner o) noexcept {
        if (!g_active_for_bridge) return false;
        return env_owner_managed(g_active_for_bridge, o);
    }

    explicit UnifiedHost(uint32_t side) {
        GameFunctionsEnv env{};
        env.side = side;
        env.resolve_symbol = &env_resolve_symbol;
        env.feature_on = &env_feature_on;
        env.on_thread = &env_on_thread;
        env.owner_name = &env_owner_name;
        env.owner_alive = &env_owner_alive;
        env.owner_is_advanced_mod = &env_owner_adv;
        env.owner_is_managed_host = &env_owner_managed;
        env.install_entry_hook = &env_install_entry;
        env.call_original_frame = &env_call_original_frame;
        env.call_with_frame = &env_call_with_frame;
        env.guarded_invoke_sub = &env_guarded_sub;
        env.notify_changed = &env_notify;
        env.report_fault = &env_report_fault;
        env.derive_dynamic_id_for_test = &env_derive;
        env.ctx = this;

        g_active_for_bridge = this;
        core = std::make_unique<GameFunctionsCore>(env, kUnifiedBuiltins, std::size(kUnifiedBuiltins));
        bridge = std::make_unique<Bridge>(*core, &bridge_is_managed);
    }

    ~UnifiedHost() {
        bridge.reset();
        core.reset();
        if (g_active_for_bridge == this) g_active_for_bridge = nullptr;
    }
};

UnifiedHost* UnifiedHost::g_active_for_bridge = nullptr;

using NativeHookCallback = void(KILN_CALL*)(void* ctx);

struct BeforeState {
    UnifiedHost* host = nullptr;
    int64_t add_arg0 = 0;
    int64_t add_stack4 = 0;
    int32_t do_cancel = 0;
    uint64_t cancel_ret = 0;
    int32_t throw_cpp = 0;
    int32_t set_nan_f32_arg1 = 0;
    float add_f32_arg1 = 0.0f;
    uint32_t reenter_func_id = 0;
    KilnOwner owner = 0;
    int32_t* out_calls = nullptr;
    int32_t* out_disabled = nullptr;
    int32_t* out_nested_rc = nullptr;
    NativeHookCallback callback = nullptr;
    void* callback_ctx = nullptr;
};

static void KILN_CALL native_before_fn(KilnGameFuncCall* call, void* user) {
    auto* st = static_cast<BeforeState*>(user);
    if (!st || !call || !call->frame) return;
    if (st->out_calls) ++(*st->out_calls);
    if (st->callback) st->callback(st->callback_ctx);
    if (st->throw_cpp) throw std::runtime_error("cpp-before-fault");
    if (st->reenter_func_id != 0 && st->host && st->host->core) {
        KilnCallFrame nested{};
        nested.gpr[0] = 1;
        KilnResult rc = st->host->core->table()->call(st->owner, st->reenter_func_id, &nested);
        if (st->out_nested_rc) *st->out_nested_rc = static_cast<int32_t>(rc);
    }
    if (st->add_arg0 != 0)
        call->frame->gpr[0] = static_cast<uint64_t>(static_cast<int64_t>(call->frame->gpr[0]) + st->add_arg0);
    if (st->add_stack4 != 0 && call->frame->stack)
        call->frame->stack[0] = static_cast<uint64_t>(static_cast<int64_t>(call->frame->stack[0]) + st->add_stack4);
    if (st->set_nan_f32_arg1) {
        float nan_val = std::numeric_limits<float>::quiet_NaN();
        std::memcpy(call->frame->xmm[1], &nan_val, sizeof(float));
    } else if (st->add_f32_arg1 != 0.0f) {
        float cur = 0.0f;
        std::memcpy(&cur, call->frame->xmm[1], sizeof(float));
        cur += st->add_f32_arg1;
        std::memcpy(call->frame->xmm[1], &cur, sizeof(float));
    }
    if (st->do_cancel) {
        call->flags |= KILN_GF_CALL_CANCELLED;
        call->frame->rax = st->cancel_ret;
    }
}

static void KILN_CALL native_before_disabled(KilnHandle, void* user) {
    auto* st = static_cast<BeforeState*>(user);
    if (st && st->out_disabled) ++(*st->out_disabled);
}

static void KILN_CALL native_before_destroy(void* user) {
    delete static_cast<BeforeState*>(user);
}

struct OverrideState {
    UnifiedHost* host = nullptr;
    int64_t arg0_add = 0;
    int64_t ret_add = 0;
    int32_t call_orig_times = 1;
    int32_t use_custom_ret = 0;
    uint64_t custom_ret = 0;
    int32_t throw_before_orig = 0;
    int32_t throw_after_orig = 0;
    int32_t* out_calls = nullptr;
    int32_t* out_orig_rc1 = nullptr;
    int32_t* out_orig_rc2 = nullptr;
    int32_t* out_disabled = nullptr;
    NativeHookCallback callback = nullptr;
    void* callback_ctx = nullptr;
};

static void KILN_CALL native_override_fn(KilnGameFuncCall* call, void* user) {
    auto* st = static_cast<OverrideState*>(user);
    if (!st || !call || !call->frame || !st->host || !st->host->core) return;
    if (st->out_calls) ++(*st->out_calls);
    if (st->callback) st->callback(st->callback_ctx);
    if (st->throw_before_orig) throw std::runtime_error("cpp-override-before");
    if (st->arg0_add != 0)
        call->frame->gpr[0] = static_cast<uint64_t>(static_cast<int64_t>(call->frame->gpr[0]) + st->arg0_add);
    if (st->call_orig_times >= 1) {
        KilnResult rc1 = st->host->core->table()->call_original(call);
        if (st->out_orig_rc1) *st->out_orig_rc1 = static_cast<int32_t>(rc1);
    }
    if (st->call_orig_times >= 2) {
        KilnResult rc2 = st->host->core->table()->call_original(call);
        if (st->out_orig_rc2) *st->out_orig_rc2 = static_cast<int32_t>(rc2);
    }
    if (st->throw_after_orig) {
        call->frame->rax = 0xDEADBEEFu;
        throw std::runtime_error("cpp-override-after");
    }
    if (st->use_custom_ret)
        call->frame->rax = st->custom_ret;
    else if (st->ret_add != 0)
        call->frame->rax = static_cast<uint64_t>(static_cast<int64_t>(call->frame->rax) + st->ret_add);
}

static void KILN_CALL native_override_disabled(KilnHandle, void* user) {
    auto* st = static_cast<OverrideState*>(user);
    if (st && st->out_disabled) ++(*st->out_disabled);
}

static void KILN_CALL native_override_destroy(void* user) {
    delete static_cast<OverrideState*>(user);
}

struct AfterState {
    int32_t try_mutate_ret = 0;
    uint64_t mutate_ret_val = 0;
    int32_t* out_calls = nullptr;
    uint32_t* out_last_flags = nullptr;
    uint64_t* out_last_ret = nullptr;
    int32_t* out_disabled = nullptr;
    NativeHookCallback callback = nullptr;
    void* callback_ctx = nullptr;
};

static void KILN_CALL native_after_fn(KilnGameFuncCall* call, void* user) {
    auto* st = static_cast<AfterState*>(user);
    if (!st || !call || !call->frame) return;
    if (st->out_calls) ++(*st->out_calls);
    if (st->out_last_flags) *st->out_last_flags = call->flags;
    if (st->out_last_ret) *st->out_last_ret = call->frame->rax;
    if (st->callback) st->callback(st->callback_ctx);
    if (st->try_mutate_ret) call->frame->rax = st->mutate_ret_val;
}

static void KILN_CALL native_after_disabled(KilnHandle, void* user) {
    auto* st = static_cast<AfterState*>(user);
    if (st && st->out_disabled) ++(*st->out_disabled);
}

static void KILN_CALL native_after_destroy(void* user) {
    delete static_cast<AfterState*>(user);
}

struct ObserveState {
    UnifiedHost* host = nullptr;
    KilnOwner owner = 0;
    uint32_t nested_call_func_id = 0;
    int32_t* out_calls = nullptr;
    uint32_t* out_last_flags = nullptr;
    uint64_t* out_last_ret = nullptr;
    int32_t* out_nested_rc = nullptr;
    NativeHookCallback callback = nullptr;
    void* callback_ctx = nullptr;
};

static void KILN_CALL native_observe_fn(KilnGameFuncCall* call, void* user) {
    auto* st = static_cast<ObserveState*>(user);
    if (!st || !call || !call->frame) return;
    if (st->out_calls) ++(*st->out_calls);
    if (st->out_last_flags) *st->out_last_flags = call->flags;
    if (st->out_last_ret) *st->out_last_ret = call->frame->rax;
    if (st->callback) st->callback(st->callback_ctx);
    if (st->nested_call_func_id != 0 && st->host && st->host->core) {
        KilnCallFrame nested{};
        nested.gpr[0] = 7;
        KilnResult rc = st->host->core->table()->call(st->owner, st->nested_call_func_id, &nested);
        if (st->out_nested_rc) *st->out_nested_rc = static_cast<int32_t>(rc);
    }
}

static void KILN_CALL native_observe_destroy(void* user) {
    delete static_cast<ObserveState*>(user);
}

static KilnResult KILN_CALL dummy_fake_fn(KilnCallFrame*, void*) { return KILN_OK; }

}  // namespace

extern "C" {

UnifiedHost* unified_make(uint32_t side) { return new UnifiedHost(side); }

void unified_drop(UnifiedHost* h) { delete h; }

const KilnGateFunctionsApi* unified_gf_table(UnifiedHost* h) {
    return h && h->core ? h->core->table() : nullptr;
}

const KilnGameFunctionsHostApi* unified_host_table(UnifiedHost* h) {
    return h && h->bridge ? &h->bridge->table : nullptr;
}

void unified_set_owner(UnifiedHost* h, uint64_t owner, const char* name, int32_t alive,
                       int32_t advanced, int32_t managed_host) {
    if (!h) return;
    std::lock_guard l(h->mu);
    h->owners[owner] = OwnerRec{name ? std::string(name) : ("owner:" + std::to_string(owner)),
                                alive != 0, advanced != 0, managed_host != 0};
}

uint32_t unified_revoke_owner(UnifiedHost* h, uint64_t owner) {
    if (!h || !h->core) return 0;
    {
        std::lock_guard l(h->mu);
        auto it = h->owners.find(owner);
        if (it != h->owners.end()) it->second.alive = false;
    }
    return h->core->table()->revoke_owner(owner);
}

void unified_set_on_thread(UnifiedHost* h, int32_t on_tick) {
    if (h) h->on_tick.store(on_tick != 0, std::memory_order_release);
}

void unified_set_collision(UnifiedHost* h, const char* id_a, const char* id_b, uint32_t forced_sid) {
    if (!h) return;
    std::lock_guard l(h->mu);
    h->col_id_a = id_a ? id_a : "";
    h->col_id_b = id_b ? id_b : "";
    h->col_sid = forced_sid;
}

uint32_t unified_fault_reports(UnifiedHost* h) {
    return h ? h->fault_reports.load(std::memory_order_acquire) : 0;
}

uint32_t unified_builtin_originals(UnifiedHost* h) {
    return h ? h->builtin_originals.load(std::memory_order_acquire) : 0;
}

uint32_t unified_derive_id(const char* id) {
    return id ? GameFunctionsCore::derive_dynamic_stable_id(id) : 0u;
}

int32_t unified_native_sub_before(UnifiedHost* h, uint64_t owner, uint32_t func_id, int32_t prio,
                                  const char* label, int64_t add_arg0, int64_t add_stack4,
                                  int32_t do_cancel, uint64_t cancel_ret, int32_t throw_cpp,
                                  int32_t set_nan_f32_arg1, float add_f32_arg1,
                                  uint32_t reenter_func_id, int32_t* out_calls,
                                  int32_t* out_disabled, int32_t* out_nested_rc,
                                  NativeHookCallback cb, void* cb_ctx, uint64_t* out_handle) {
    if (!h || !h->core || !out_handle) return KILN_ERR_INVALID_ARGUMENT;
    auto* st = new BeforeState{};
    st->host = h;
    st->add_arg0 = add_arg0;
    st->add_stack4 = add_stack4;
    st->do_cancel = do_cancel;
    st->cancel_ret = cancel_ret;
    st->throw_cpp = throw_cpp;
    st->set_nan_f32_arg1 = set_nan_f32_arg1;
    st->add_f32_arg1 = add_f32_arg1;
    st->reenter_func_id = reenter_func_id;
    st->owner = owner;
    st->out_calls = out_calls;
    st->out_disabled = out_disabled;
    st->out_nested_rc = out_nested_rc;
    st->callback = cb;
    st->callback_ctx = cb_ctx;

    std::string_view lbl = label ? std::string_view(label) : std::string_view("cpp-before");
    KilnGameFuncSubDesc desc{};
    desc.size = sizeof(desc);
    desc.func_id = func_id;
    desc.phase = KILN_GF_PHASE_BEFORE;
    desc.priority = prio;
    desc.flags = KILN_GF_SUB_ADVANCED_MOD;
    desc.label = KilnStr{lbl.data(), lbl.size()};
    desc.destroy_user = &native_before_destroy;
    desc.on_disabled = &native_before_disabled;

    KilnResult rc = h->core->table()->subscribe(owner, &desc, &native_before_fn, st, out_handle);
    if (rc != KILN_OK) delete st;
    return static_cast<int32_t>(rc);
}

int32_t unified_native_sub_override(UnifiedHost* h, uint64_t owner, uint32_t func_id, int32_t prio,
                                    const char* label, int64_t arg0_add, int64_t ret_add,
                                    int32_t call_orig_times, int32_t use_custom_ret, uint64_t custom_ret,
                                    int32_t throw_before_orig, int32_t throw_after_orig,
                                    int32_t* out_calls, int32_t* out_orig_rc1, int32_t* out_orig_rc2,
                                    int32_t* out_disabled, NativeHookCallback cb, void* cb_ctx,
                                    uint64_t* out_handle) {
    if (!h || !h->core || !out_handle) return KILN_ERR_INVALID_ARGUMENT;
    auto* st = new OverrideState{};
    st->host = h;
    st->arg0_add = arg0_add;
    st->ret_add = ret_add;
    st->call_orig_times = call_orig_times;
    st->use_custom_ret = use_custom_ret;
    st->custom_ret = custom_ret;
    st->throw_before_orig = throw_before_orig;
    st->throw_after_orig = throw_after_orig;
    st->out_calls = out_calls;
    st->out_orig_rc1 = out_orig_rc1;
    st->out_orig_rc2 = out_orig_rc2;
    st->out_disabled = out_disabled;
    st->callback = cb;
    st->callback_ctx = cb_ctx;

    std::string_view lbl = label ? std::string_view(label) : std::string_view("cpp-override");
    KilnGameFuncSubDesc desc{};
    desc.size = sizeof(desc);
    desc.func_id = func_id;
    desc.phase = KILN_GF_PHASE_OVERRIDE;
    desc.priority = prio;
    desc.flags = KILN_GF_SUB_ADVANCED_MOD;
    desc.label = KilnStr{lbl.data(), lbl.size()};
    desc.destroy_user = &native_override_destroy;
    desc.on_disabled = &native_override_disabled;

    KilnResult rc = h->core->table()->subscribe(owner, &desc, &native_override_fn, st, out_handle);
    if (rc != KILN_OK) delete st;
    return static_cast<int32_t>(rc);
}

int32_t unified_native_sub_after(UnifiedHost* h, uint64_t owner, uint32_t func_id, int32_t prio,
                                 const char* label, int32_t try_mutate_ret, uint64_t mutate_ret_val,
                                 int32_t* out_calls, uint32_t* out_last_flags, uint64_t* out_last_ret,
                                 int32_t* out_disabled, NativeHookCallback cb, void* cb_ctx,
                                 uint64_t* out_handle) {
    if (!h || !h->core || !out_handle) return KILN_ERR_INVALID_ARGUMENT;
    auto* st = new AfterState{};
    st->try_mutate_ret = try_mutate_ret;
    st->mutate_ret_val = mutate_ret_val;
    st->out_calls = out_calls;
    st->out_last_flags = out_last_flags;
    st->out_last_ret = out_last_ret;
    st->out_disabled = out_disabled;
    st->callback = cb;
    st->callback_ctx = cb_ctx;

    std::string_view lbl = label ? std::string_view(label) : std::string_view("cpp-after");
    KilnGameFuncSubDesc desc{};
    desc.size = sizeof(desc);
    desc.func_id = func_id;
    desc.phase = KILN_GF_PHASE_AFTER;
    desc.priority = prio;
    desc.flags = KILN_GF_SUB_ADVANCED_MOD;
    desc.label = KilnStr{lbl.data(), lbl.size()};
    desc.destroy_user = &native_after_destroy;
    desc.on_disabled = &native_after_disabled;

    KilnResult rc = h->core->table()->subscribe(owner, &desc, &native_after_fn, st, out_handle);
    if (rc != KILN_OK) delete st;
    return static_cast<int32_t>(rc);
}

int32_t unified_native_sub_observe(UnifiedHost* h, uint64_t owner, uint32_t func_id, int32_t prio,
                                   const char* label, uint32_t nested_call_func_id,
                                   int32_t* out_calls, uint32_t* out_last_flags, uint64_t* out_last_ret,
                                   int32_t* out_nested_rc, NativeHookCallback cb, void* cb_ctx,
                                   uint64_t* out_handle) {
    if (!h || !h->core || !out_handle) return KILN_ERR_INVALID_ARGUMENT;
    auto* st = new ObserveState{};
    st->host = h;
    st->owner = owner;
    st->nested_call_func_id = nested_call_func_id;
    st->out_calls = out_calls;
    st->out_last_flags = out_last_flags;
    st->out_last_ret = out_last_ret;
    st->out_nested_rc = out_nested_rc;
    st->callback = cb;
    st->callback_ctx = cb_ctx;

    std::string_view lbl = label ? std::string_view(label) : std::string_view("cpp-observe");
    KilnGameFuncSubDesc desc{};
    desc.size = sizeof(desc);
    desc.func_id = func_id;
    desc.phase = KILN_GF_PHASE_OBSERVE;
    desc.priority = prio;
    desc.flags = KILN_GF_SUB_ADVANCED_MOD;
    desc.label = KilnStr{lbl.data(), lbl.size()};
    desc.destroy_user = &native_observe_destroy;

    KilnResult rc = h->core->table()->subscribe(owner, &desc, &native_observe_fn, st, out_handle);
    if (rc != KILN_OK) delete st;
    return static_cast<int32_t>(rc);
}

int32_t unified_native_unsubscribe(UnifiedHost* h, uint64_t handle) {
    if (!h || !h->core) return KILN_ERR_INVALID_ARGUMENT;
    return static_cast<int32_t>(h->core->table()->unsubscribe(handle));
}

int32_t unified_native_call(UnifiedHost* h, uint64_t caller_owner, uint32_t func_id,
                            uint64_t gpr0, uint64_t gpr1, uint64_t gpr2, uint64_t gpr3,
                            float f0, float f1, double d2,
                            uint64_t s4, uint64_t s5, uint64_t s6, int32_t has_stack,
                            uint64_t* out_rax, float* out_f0r, double* out_d0r) {
    if (!h || !h->core) return KILN_ERR_INVALID_ARGUMENT;
    KilnCallFrame frame{};
    uint64_t stack[3] = {s4, s5, s6};
    frame.gpr[0] = gpr0;
    frame.gpr[1] = gpr1;
    frame.gpr[2] = gpr2;
    frame.gpr[3] = gpr3;
    std::memcpy(frame.xmm[0], &f0, sizeof(float));
    std::memcpy(frame.xmm[1], &f1, sizeof(float));
    std::memcpy(frame.xmm[2], &d2, sizeof(double));
    if (has_stack) frame.stack = stack;

    KilnResult rc = h->core->table()->call(caller_owner, func_id, &frame);
    if (out_rax) *out_rax = frame.rax;
    if (out_f0r) std::memcpy(out_f0r, frame.xmm0r, sizeof(float));
    if (out_d0r) std::memcpy(out_d0r, frame.xmm0r, sizeof(double));
    return static_cast<int32_t>(rc);
}

int32_t unified_native_call_ex(UnifiedHost* h, uint64_t caller_owner, uint32_t func_id,
                               uint64_t gpr0, uint32_t flags, uint64_t* out_rax) {
    if (!h || !h->core) return KILN_ERR_INVALID_ARGUMENT;
    KilnCallFrame frame{};
    frame.gpr[0] = gpr0;
    KilnResult rc = h->core->table()->call_ex(caller_owner, func_id, &frame, 0, flags);
    if (out_rax) *out_rax = frame.rax;
    return static_cast<int32_t>(rc);
}

int32_t unified_native_prepare_call(UnifiedHost* h, uint64_t caller_owner, uint32_t func_id,
                                    uint32_t flags, uintptr_t* out_target) {
    if (!h || !h->core) return KILN_ERR_INVALID_ARGUMENT;
    uintptr_t t = 0x1234u;
    KilnResult rc = h->core->table()->prepare_call(caller_owner, func_id, 0, flags, &t);
    if (out_target) *out_target = t;
    return static_cast<int32_t>(rc);
}

uintptr_t unified_native_address(UnifiedHost* h, uint32_t func_id) {
    return h && h->core ? h->core->table()->address(func_id) : 0u;
}

int32_t unified_native_set_fake(UnifiedHost* h, uint32_t func_id) {
    if (!h || !h->core) return KILN_ERR_INVALID_ARGUMENT;
    KilnHandle fh = 0;
    return static_cast<int32_t>(h->core->table()->set_fake(func_id, &dummy_fake_fn, nullptr, &fh));
}

int32_t unified_native_invoke_hook_for_test(UnifiedHost* h, uint32_t func_id) {
    if (!h || !h->core) return KILN_ERR_INVALID_ARGUMENT;
    KilnCallFrame frame{};
    return static_cast<int32_t>(h->core->table()->invoke_hook_for_test(func_id, &frame, 0));
}

}  // extern "C"

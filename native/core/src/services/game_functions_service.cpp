// SPDX-License-Identifier: MIT
// gate: binder raw (kiln.gate.functions: canonical game-function registry and single-hook multiplexer)
// In-core service publishing kiln.gate.functions v1 (abi/services/kiln_gate_functions.h): wires the portable
// GameFunctionsCore engine (game_functions_core.cpp) to live sigdb, tick thread checks, owner registry,
// kiln.hooks v2 typed/mid chains, SEH wrappers (hooks_seh.cpp), and state/hooks.json map extensions.
#include <algorithm>
#include <atomic>
#include <cstdlib>
#include <cstring>
#include <mutex>
#include <string>
#include <string_view>
#include <vector>

#include "../api.h"
#include "../common.h"
#include "../gates.h"
#include "../image.h"
#include "../log.h"
#include "../registry.h"
#include "../sigdb.h"
#include "../tick.h"
#include "../worldinfo.h"
#include "game_functions_core.h"
#include "game_functions_dynamic_host.h"
#include "game_functions_host.h"
#include "game_functions_link.h"
#include "game_functions_use_log.h"
#include "library_observations.h"
#include "hooks_chain.h"
#include "hooks_code.h"
#include "hooks_internal.h"
#include "hooks_patch_policy.h"
#include "nlohmann/json.hpp"
#include "service.h"

namespace kiln::gate::game_functions {
namespace {

GameFunctionsCore* g_core = nullptr;
KilnOwner g_owner = 0;
KilnHandle g_retiring = 0;
DWORD g_main_tid = 0;

template <class R, class F>
R guarded(const char* what, std::atomic<bool>& once, R fallback, F&& f) noexcept {
    try {
        return f();
    } catch (const std::exception& e) {
        if (!once.exchange(true)) {
            try {
                KLOG_E("game_functions: %s failed: %s", what, e.what());
            } catch (...) {
            }
        }
    } catch (...) {
        if (!once.exchange(true)) {
            try {
                KLOG_E("game_functions: %s failed: unknown exception", what);
            } catch (...) {
            }
        }
    }
    return fallback;
}

#define GF_GUARD(what, fallback, ...)                                                                                  \
    do {                                                                                                               \
        static std::atomic<bool> once_{false};                                                                         \
        return guarded(what, once_, (fallback), [&] { __VA_ARGS__ });                                                  \
    } while (0)

// ---- Env wiring to kiln-core ----------------------------------------------------------------------------------------

bool env_resolve_symbol(void*, std::string_view name, uintptr_t* out) {
    return sigdb::symbol(name, out);
}

bool env_feature_on(void*, std::string_view capability) {
    return sigdb::feature(capability) && !gates::is_held(capability);
}

uint64_t env_feature_version(void*) noexcept {
    return sigdb::feature_version() + gates::version();
}

DWORD current_tid() noexcept {
    thread_local DWORD tid = 0;
    if (tid == 0) tid = GetCurrentThreadId();
    return tid;
}

bool env_on_thread(void*, uint32_t thread_kind) {
    switch (thread_kind) {
        case KILN_GF_THREAD_ANY: return true;
        // The thread mods tick on: the server world's; in a process with no server world (a joined client), the
        // client world's, as kiln.hooks' typed "tick" Invoke allows. A "both" entry stays callable on a joined client.
        case KILN_GF_THREAD_SERVER_TICK:
            return tick::on_tick_thread() ||
                   (worldinfo::world(KILN_WORLD_SERVER) == 0 && tick::on_world_thread(KILN_WORLD_CLIENT));
        case KILN_GF_THREAD_CLIENT_MAIN:
            return tick::on_world_thread(KILN_WORLD_CLIENT) || tick::on_world_thread(KILN_WORLD_PREDICTION) ||
                   (g_main_tid != 0 && current_tid() == g_main_tid);
        case KILN_GF_THREAD_RENDER: return true;
        case KILN_GF_THREAD_JOB_WORKER: return true;
        default: return true;
    }
}

std::string env_owner_name(void*, KilnOwner owner) {
    return reg::owner_name(owner);
}

// call(), call_ex(), and prepare_call() check owner_alive and owner_is_advanced_mod on every call with a non-zero
// owner from any thread: keep an 8-entry per-thread MRU cache keyed by reg::version() so multi-service worker threads
// never thrash or take the registry/loader mutexes on the hot path.
// A "yes" stays valid while reg::version() is unchanged. owner_revoke bumps it under the registry lock before erasing
// the owner. A lookup for that revision takes the same lock and observes the removal even if cleanup is still running.
// A "no" is never cached because owner_create does not bump reg::version().
// Advanced-mod status is fixed for an owner's lifetime (owner numbers are never reused).
struct OwnerCacheEntry {
    KilnOwner owner = 0;
    uint64_t version = 0;
    bool advanced = false;
};

struct OwnerCache {
    static constexpr size_t kCap = 8;
    OwnerCacheEntry entries[kCap]{};
    uint32_t next_evict = 0;
};

__declspec(noinline) OwnerAccess env_owner_access_miss(OwnerCache& cache, KilnOwner owner, uint64_t version) noexcept {
    if (!reg::owner_alive(owner)) return {false, false};
    // If this owner was already seen at an older reg::version(), its advanced_mod flag is still valid.
    for (size_t i = 0; i < OwnerCache::kCap; ++i) {
        if (cache.entries[i].owner == owner) {
            cache.entries[i].version = version;
            const bool adv = cache.entries[i].advanced;
            if (i != 0) std::swap(cache.entries[0], cache.entries[i]);
            return {true, adv};
        }
    }
    bool advanced = true;
    try {
        if (kiln::service_owner(owner) || kiln::trusted_plugin_owner(owner)) {
            advanced = false;
        } else if (!reg::owner_external(owner) && reg::owner_name(owner).starts_with("kiln.")) {
            advanced = false;
        }
    } catch (...) {
        advanced = true;
    }
    size_t slot = cache.next_evict % OwnerCache::kCap;
    for (size_t i = 0; i < OwnerCache::kCap; ++i) {
        if (cache.entries[i].owner == 0) {
            slot = i;
            break;
        }
    }
    if (slot == cache.next_evict % OwnerCache::kCap) ++cache.next_evict;
    cache.entries[slot] = OwnerCacheEntry{owner, version, advanced};
    if (slot != 0) std::swap(cache.entries[0], cache.entries[slot]);
    return {true, advanced};
}

OwnerAccess env_owner_access(void*, KilnOwner owner) noexcept {
    if (owner == 0) return {true, false};
    thread_local OwnerCache cache{};
    const uint64_t version = reg::version();  // read before lookup: a revoke in between bumps it again
    if (cache.entries[0].owner == owner && cache.entries[0].version == version) {
        return {true, cache.entries[0].advanced};
    }
    for (size_t i = 1; i < OwnerCache::kCap; ++i) {
        if (cache.entries[i].owner == owner && cache.entries[i].version == version) {
            const bool adv = cache.entries[i].advanced;
            std::swap(cache.entries[0], cache.entries[i]);
            return {true, adv};
        }
    }
    return env_owner_access_miss(cache, owner, version);
}

bool env_owner_alive(void* ctx, KilnOwner owner) {
    return env_owner_access(ctx, owner).alive;
}

bool env_owner_is_advanced_mod(void* ctx, KilnOwner owner) {
    if (owner == 0) return false;
    const OwnerAccess acc = env_owner_access(ctx, owner);
    if (acc.alive) return acc.advanced_mod;
    bool advanced = true;
    if (kiln::service_owner(owner) || kiln::trusted_plugin_owner(owner)) {
        advanced = false;
    } else if (!reg::owner_external(owner) && reg::owner_name(owner).starts_with("kiln.")) {
        advanced = false;
    }
    return advanced;
}

KilnResult env_install_entry_hook(void*, uint32_t func_idx, uintptr_t target, uint32_t nstack, uint32_t sret_size,
                                  bool checked, KilnTypedFn trampoline, void* trampoline_user, KilnHandle* out) {
    if (!hooks::ensure_ready()) return KILN_ERR_UNAVAILABLE;
    // the catalog's order (game_functions_link.h): the pins Kiln's services had on their own links before gameFunctions
    hooks::chain::Order order;
    if (func_idx < functions_schema::kFunctionCount) order = entry_link_order(functions_schema::kFunctions[func_idx]);
    if (checked) {
        uint32_t unchecked = 0;
        const KilnResult rc = hooks::chain::install_typed(0, target, order, nstack, trampoline, trampoline_user, out,
                                                          sret_size, &unchecked, /*multiplexed=*/true);
        return hooks::chain::checked_install_result(rc, unchecked);
    }
    return hooks::chain::install_typed(0, target, order, nstack, trampoline, trampoline_user, out, sret_size, nullptr,
                                       /*multiplexed=*/true);
}

KilnResult env_install_tap_hook(void*, uint32_t func_idx, uint32_t tap_idx, uintptr_t target, bool checked,
                                KilnMidFn trampoline, void* trampoline_user, KilnHandle* out) {
    if (!hooks::ensure_ready()) return KILN_ERR_UNAVAILABLE;
    hooks::chain::Order order;
    bool gpr_only = false;
    if (func_idx < functions_schema::kFunctionCount) {
        const auto& fd = functions_schema::kFunctions[func_idx];
        order = tap_link_order(fd, tap_idx);
        if (tap_idx < fd.tap_count) {
            const auto& td = fd.taps[tap_idx];
            // Callee-saved XMM registers are xmm6..xmm15 (bits 6..15 of KILN_GF_REG_*).
            gpr_only = ((td.read_mask | td.write_mask) & 0xFFC0ull) == 0;
        }
    }
    if (checked) {
        uint32_t unchecked = 0;
        const KilnResult rc = hooks::chain::install_mid(0, target, order, trampoline, trampoline_user, out, &unchecked,
                                                        /*multiplexed=*/true, gpr_only);
        return hooks::chain::checked_install_result(rc, unchecked);
    }
    return hooks::chain::install_mid(0, target, order, trampoline, trampoline_user, out, nullptr,
                                     /*multiplexed=*/true, gpr_only);
}

// wrap(): the raw link a mod would place with kiln.hooks raw_detour, on the function's address.
KilnResult env_install_wrap(void*, KilnOwner owner, uintptr_t target, const KilnHookOrder* order, void* fn,
                            void** original, KilnHandle* out) {
    if (!hooks::ensure_ready()) return KILN_ERR_UNAVAILABLE;
    return hooks::chain::install_raw(owner, target, wrap_link_order(*order), fn, original, out);
}

KilnResult env_remove_wrap(void*, KilnHandle link) { return hooks::chain::revoke(link); }

bool env_chain_order(void*, uintptr_t target, std::vector<KilnHandle>* out) {
    if (!hooks::chain::ready()) return false;
    *out = hooks::chain::chain_of(target);
    return true;
}

// wrap_call(): the engine's chain on one call of the game (hooks_chain.h install_call).
KilnResult env_install_call(void*, KilnOwner owner, uintptr_t site, uintptr_t callee, const KilnHookOrder* order,
                            void* fn, void** original, KilnHandle* out, std::string* why) {
    if (!hooks::ensure_ready()) {
        *why = "kiln.hooks is not available";
        return KILN_ERR_UNAVAILABLE;
    }
    return hooks::chain::install_call(owner, site, callee, wrap_link_order(*order), fn, original, out, why);
}

std::string env_call_blocker(void*, uintptr_t site, uintptr_t callee) {
    if (!hooks::ensure_ready()) return "kiln.hooks is not available";
    return hooks::chain::call_blocker(site, callee);
}

bool env_call_order(void*, uintptr_t site, std::vector<KilnHandle>* out) {
    if (!hooks::chain::ready()) return false;
    *out = hooks::chain::call_chain_of(site);
    return true;
}

bool env_same_function(void*, uintptr_t a, uintptr_t b) { return sigdb::same_function(a, b); }

void env_log_call_refused(void*, std::string_view call, std::string_view mod, std::string_view why) {
    KLOG_W("game_functions: wrapping the call %.*s by %.*s refused, nothing written: %.*s", static_cast<int>(call.size()),
           call.data(), static_cast<int>(mod.size()), mod.data(), static_cast<int>(why.size()), why.data());
}

// A Kiln service subscribed through `link` (the function's or tap's multiplexer link): the link answers to its name in
// other links' before/after, as that service's own link did before gameFunctions (game_functions_link.h).
void env_add_link_alias(void*, KilnHandle link, std::string_view owner_name) {
    hooks::chain::add_alias(link, owner_name);
}

// Review-Z F1: an owner from the public KilnApi's owner_create (a plugin's or native mod's, reg::owner_external) never
// counts as Kiln-side or claims a link alias, whatever its name. Service and trusted plugin owners are the loader's
// (reg::owner_create), never external.
bool env_owner_may_alias(void*, KilnOwner owner) { return owner == 0 || !reg::owner_external(owner); }

bool env_owner_managed_host(void*, KilnOwner owner) { return owner != 0 && reg::owner_managed_host(owner); }

KilnResult env_call_original_frame(void*, KilnCallFrame* frame) {
    return hooks::chain::call_original_frame(frame);
}

uintptr_t env_caller_of(void*, KilnHandle link) {
    return hooks::chain::caller_of(link);
}

uint32_t env_link_slot(void*, KilnHandle link) {
    return hooks::chain::target_slot_of(link);
}

uintptr_t env_caller_at_slot(void*, uint32_t slot) {
    return hooks::chain::caller_at_slot(slot);
}

uintptr_t env_exchange_caller(void*, KilnHandle link, uintptr_t caller) {
    return hooks::chain::exchange_caller(link, caller);
}

uintptr_t env_entry_continuation(void*, KilnHandle entry_hook) {
    return hooks::chain::continuation_of(entry_hook);
}

bool env_continuation_has_links(void*, KilnHandle entry_hook) {
    return hooks::chain::continuation_has_links(entry_hook);
}

size_t env_patch_len(void*, uintptr_t addr) {
    auto& reg = hooks::code::registry();
    const auto lock = reg.lock();
    return reg.installed_len_at_locked(addr);
}

// A direct call into the game that faulted comes back as KILN_GF_ERR_FAULTED, which carries no code: the first fault per
// function address is logged here with it (a caller's own diagnostic line points at this one).
void log_call_fault_once(uintptr_t target, unsigned long code) noexcept {
    try {
        static std::mutex mu;
        static std::vector<uintptr_t> logged;
        {
            std::lock_guard lock(mu);
            if (std::find(logged.begin(), logged.end(), target) != logged.end() || logged.size() >= 256) return;
            logged.push_back(target);
        }
        const ImageInfo& img = image();
        const bool in_game = target >= img.base && target - img.base < img.size;
        KLOG_W("game_functions: a call into the game at %s0x%llx faulted (0x%08lx); the caller got KILN_GF_ERR_FAULTED "
               "(logged once per function)",
               in_game ? "rva " : "", static_cast<unsigned long long>(in_game ? rva_of(target) : target), code);
    } catch (...) {
    }
}

void env_log_call_fault(void*, uintptr_t target, unsigned long code) {
    log_call_fault_once(target, code);
}

bool env_call_with_frame(void*, uintptr_t target, KilnCallFrame* frame, uint32_t nstack) {
    if (hooks::seh::call_gf_frame(reinterpret_cast<void*>(target), frame, nstack)) return true;
    log_call_fault_once(target, hooks::seh::last_gf_fault_code());
    return false;
}

bool env_guarded_invoke_sub(void*, KilnGameFuncFn fn, KilnGameFuncCall* call, void* user,
                            volatile const bool* in_original) {
    return hooks::seh::call_gf_sub(fn, call, user, in_original);
}

bool env_guarded_invoke_tap(void*, KilnGameTapFn fn, KilnRegisters* regs, uintptr_t caller, void* user) {
    return hooks::seh::call_gf_tap(fn, regs, caller, user);
}

// Each subscription's handler time on its own account (kiln.hooks' per-minute totals and slowHooks name the owner):
// the timer nests under the multiplexer link's, pauses it meanwhile, and is paused itself while call_original runs.
void* env_subscriber_account(void*, KilnHandle link, std::string_view owner_name, std::string_view label) {
    return hooks::chain::subscriber_account(link, owner_name, label);
}

bool env_timed_invoke_sub(void*, void* account, KilnGameFuncFn fn, KilnGameFuncCall* call, void* user,
                          volatile const bool* in_original) {
    hooks::chain::SubscriberTimer timer(static_cast<hooks::timing::Counter*>(account));
    return hooks::seh::call_gf_sub(fn, call, user, in_original);
}

bool env_timed_invoke_tap(void*, void* account, KilnGameTapFn fn, KilnRegisters* regs, uintptr_t caller, void* user) {
    hooks::chain::SubscriberTimer timer(static_cast<hooks::timing::Counter*>(account));
    return hooks::seh::call_gf_tap(fn, regs, caller, user);
}

void env_notify_changed(void*) {
    hooks::mark_map_dirty();
}

// As loud as a kiln.hooks link that faulted ("... faulted (0x...) and was disabled"): one error line per fault (a
// subscription faults once: it is gone after), plus the function's fault count in hooks.json.
void env_report_fault(void*, const GameFunctionFault& f) {
    std::string also;
    if (f.also_disabled > 0)
        also = ", with its owner's " + std::to_string(f.also_disabled) + " other subscription(s) on that function";
    KLOG_E("game_functions: %.*s subscriber \"%.*s\" (handle %llu, owner %.*s) on %.*s faulted (0x%08lx) and was "
           "disabled%s",
           static_cast<int>(f.where.size()), f.where.data(), static_cast<int>(f.label.size()), f.label.data(),
           static_cast<unsigned long long>(f.handle), static_cast<int>(f.owner_name.size()), f.owner_name.data(),
           static_cast<int>(f.func_id.size()), f.func_id.data(), hooks::seh::last_gf_fault_code(), also.c_str());
}

void env_report_non_advanced_use(void*, KilnOwner, std::string_view owner_name, std::string_view func_id,
                                 uint32_t stability) {
    const char* tier = stability == KILN_GF_STABILITY_INTERNAL ? "internal" : "service";
    KLOG_I("game_functions: %.*s uses %.*s, which is %s: it may change in any Kiln release.",
           static_cast<int>(owner_name.size()), owner_name.data(), static_cast<int>(func_id.size()), func_id.data(),
           tier);
}

void KILN_CALL on_retiring(KilnOwner retiring, void*) {
    if (!g_core) return;
    static std::atomic<bool> once{false};
    (void)guarded("on_retiring", once, uint32_t{0}, [retiring] {
        const uint32_t removed = g_core->revoke_owner(retiring);
        if (removed > 0) {
            KLOG_I("game_functions: revoked %u subscription(s) of retiring owner %llu", removed,
                   static_cast<unsigned long long>(retiring));
        }
        return removed;
    });
}

// ---- hooks.json map extensions --------------------------------------------------------------------------------------

bool parse_hex_rva(const nlohmann::ordered_json& v, uintptr_t* out) {
    if (!v.is_string()) return false;
    const std::string s = v.get<std::string>();
    if (s.empty()) return false;
    char* end = nullptr;
    const unsigned long long parsed = std::strtoull(s.c_str(), &end, 16);
    if (!end || *end != '\0') return false;
    *out = static_cast<uintptr_t>(parsed);
    return true;
}

void map_extension(void* json_ptr, const char* phase) {
    if (!g_core || !json_ptr) return;
    try {
        annotate_map_targets(json_ptr, phase);
        auto& doc = *static_cast<nlohmann::ordered_json*>(json_ptr);
        const uintptr_t base = image().base;
        if (doc.contains("codePatches") && doc["codePatches"].is_object() &&
            doc["codePatches"].contains("rows") && doc["codePatches"]["rows"].is_array()) {
            for (auto& row : doc["codePatches"]["rows"]) {
                if (!row.is_object() || row.contains("gameFunction")) continue;
                std::string label;
                uintptr_t rva = 0;
                if (base != 0 && row.contains("rva") && parse_hex_rva(row["rva"], &rva)) {
                    label = g_core->resolve_address_string(base + rva);
                }
                if (label.empty() && row.contains("symbol") && row["symbol"].is_string()) {
                    label = g_core->resolve_symbol_label(row["symbol"].get<std::string>());
                }
                if (!label.empty()) row["gameFunction"] = label;
            }
        }
        std::vector<NonAdvancedUseSummary> summaries;
        const std::string text = g_core->report_json_string(phase_writes_hooks_map(phase) ? &summaries : nullptr);
        auto parsed = nlohmann::ordered_json::parse(text, nullptr, false);
        if (parsed.is_object()) doc["gameFunctions"] = std::move(parsed);
        for (const auto& s : summaries) {
            KLOG_I("%s", format_non_advanced_summary(s.owner_name, s.count).c_str());
        }
    } catch (const std::exception& e) {
        static std::atomic<bool> once{false};
        if (!once.exchange(true)) KLOG_W("game_functions: hooks.json section skipped: %s", e.what());
    } catch (...) {
        static std::atomic<bool> once{false};
        if (!once.exchange(true)) KLOG_W("game_functions: hooks.json section skipped");
    }
}

// ---- C ABI Table ----------------------------------------------------------------------------------------------------

KilnResult KILN_CALL t_find(KilnStr id, KilnGameFuncInfo* out) {
    if (!g_core) return KILN_ERR_UNAVAILABLE;
    GF_GUARD("find", static_cast<KilnResult>(KILN_ERR_INTERNAL), return g_core->find(id, out););
}
KilnResult KILN_CALL t_find_by_symbol(KilnStr sym, KilnGameFuncInfo* out) {
    if (!g_core) return KILN_ERR_UNAVAILABLE;
    GF_GUARD("find_by_symbol", static_cast<KilnResult>(KILN_ERR_INTERNAL), return g_core->find_by_symbol(sym, out););
}
KilnResult KILN_CALL t_info(uint32_t sid, KilnGameFuncInfo* out) {
    if (!g_core) return KILN_ERR_UNAVAILABLE;
    GF_GUARD("info", static_cast<KilnResult>(KILN_ERR_INTERNAL), return g_core->info(sid, out););
}
uint32_t KILN_CALL t_count(void) {
    return g_core ? g_core->count() : 0u;
}
KilnResult KILN_CALL t_at(uint32_t index, KilnGameFuncInfo* out) {
    if (!g_core) return KILN_ERR_UNAVAILABLE;
    GF_GUARD("at", static_cast<KilnResult>(KILN_ERR_INTERNAL), return g_core->at(index, out););
}
KilnResult KILN_CALL t_tap_info(uint32_t sid, uint32_t ti, KilnGameFuncTapInfo* out) {
    if (!g_core) return KILN_ERR_UNAVAILABLE;
    GF_GUARD("tap_info", static_cast<KilnResult>(KILN_ERR_INTERNAL), return g_core->tap_info(sid, ti, out););
}
KilnResult KILN_CALL t_subscribe(KilnOwner o, const KilnGameFuncSubDesc* d, KilnGameFuncFn fn, void* u,
                                 KilnHandle* out) {
    if (!g_core) return KILN_ERR_UNAVAILABLE;
    GF_GUARD("subscribe", static_cast<KilnResult>(KILN_ERR_INTERNAL), return g_core->subscribe(o, d, fn, u, out););
}
KilnResult KILN_CALL t_subscribe_tap(KilnOwner o, const KilnGameFuncTapDesc* d, KilnGameTapFn fn, void* u,
                                     KilnHandle* out) {
    if (!g_core) return KILN_ERR_UNAVAILABLE;
    GF_GUARD("subscribe_tap", static_cast<KilnResult>(KILN_ERR_INTERNAL),
             return g_core->subscribe_tap(o, d, fn, u, out););
}
KilnResult KILN_CALL t_unsubscribe(KilnHandle h) {
    if (!g_core) return KILN_ERR_UNAVAILABLE;
    GF_GUARD("unsubscribe", static_cast<KilnResult>(KILN_ERR_INTERNAL), return g_core->unsubscribe(h););
}
uint32_t KILN_CALL t_revoke_owner(KilnOwner o) {
    if (!g_core) return 0u;
    GF_GUARD("revoke_owner", uint32_t{0}, return g_core->revoke_owner(o););
}
// GF_GUARD as before the perf pass: a C++ throw or (under /EHa) a structured exception from Kiln's own code on this
// path is KILN_ERR_INTERNAL, never an exception crossing the C ABI into a noexcept service or managed caller. On x64
// the try is table-driven (no per-call frame setup); the target's own faults are caught by call_with_frame.
KilnResult KILN_CALL t_call(KilnOwner o, uint32_t sid, KilnCallFrame* f) {
    if (!g_core) return KILN_ERR_UNAVAILABLE;
    GF_GUARD("call", static_cast<KilnResult>(KILN_ERR_INTERNAL), return g_core->call(o, sid, f););
}
// Not GF_GUARD: under /EHa its catch (...) also catches structured exceptions, and a fault inside the rest of the chain
// or the real function (the override called its original) is not the override's: it must travel on to the game's own
// handlers, as kiln.hooks' in_original filters let it (hooks_seh.cpp). call_original itself neither allocates nor throws.
KilnResult KILN_CALL t_call_original(KilnGameFuncCall* call) {
    if (!g_core) return KILN_ERR_UNAVAILABLE;
    return g_core->call_original(call);
}
KilnResult KILN_CALL t_set_fake(uint32_t sid, KilnGameFuncFakeFn fn, void* u, KilnHandle* out) {
    if (!g_core) return KILN_ERR_UNAVAILABLE;
    GF_GUARD("set_fake", static_cast<KilnResult>(KILN_ERR_INTERNAL), return g_core->set_fake(sid, fn, u, out););
}
KilnResult KILN_CALL t_clear_fake(KilnHandle h) {
    if (!g_core) return KILN_ERR_UNAVAILABLE;
    GF_GUARD("clear_fake", static_cast<KilnResult>(KILN_ERR_INTERNAL), return g_core->clear_fake(h););
}
KilnResult KILN_CALL t_invoke_hook_for_test(uint32_t sid, KilnCallFrame* f, uintptr_t caller) {
    if (!g_core) return KILN_ERR_UNAVAILABLE;
    GF_GUARD("invoke_hook_for_test", static_cast<KilnResult>(KILN_ERR_INTERNAL),
             return g_core->invoke_hook_for_test(sid, f, caller););
}
KilnResult KILN_CALL t_trigger_tap_for_test(uint32_t sid, uint32_t ti, KilnRegisters* r, uintptr_t caller) {
    if (!g_core) return KILN_ERR_UNAVAILABLE;
    GF_GUARD("trigger_tap_for_test", static_cast<KilnResult>(KILN_ERR_INTERNAL),
             return g_core->trigger_tap_for_test(sid, ti, r, caller););
}
KilnResult KILN_CALL t_resolve_address(uintptr_t addr, char* buf, size_t cap, size_t* out_len) {
    if (!g_core) return KILN_ERR_UNAVAILABLE;
    GF_GUARD("resolve_address", static_cast<KilnResult>(KILN_ERR_INTERNAL),
             return g_core->resolve_address(addr, buf, cap, out_len););
}
KilnResult KILN_CALL t_report_json(char* buf, size_t cap, size_t* out_len) {
    if (!g_core) return KILN_ERR_UNAVAILABLE;
    GF_GUARD("report_json", static_cast<KilnResult>(KILN_ERR_INTERNAL),
             return g_core->report_json(buf, cap, out_len););
}
KilnResult KILN_CALL t_call_ex(KilnOwner o, uint32_t sid, KilnCallFrame* f, int32_t below_priority, uint32_t flags) {
    if (!g_core) return KILN_ERR_UNAVAILABLE;
    GF_GUARD("call_ex", static_cast<KilnResult>(KILN_ERR_INTERNAL),
             return g_core->call_ex(o, sid, f, below_priority, flags););
}
// Lock-free and noexcept (the generated is_resolved() asks on every call): no GF_GUARD needed.
uint32_t KILN_CALL t_state(uint32_t sid) {
    return g_core ? g_core->state(sid) : KILN_GF_STATE_UNRESOLVED;
}
uint32_t KILN_CALL t_tap_state(uint32_t sid, uint32_t ti) {
    return g_core ? g_core->tap_state(sid, ti) : KILN_GF_STATE_UNRESOLVED;
}
uintptr_t KILN_CALL t_address(uint32_t sid) {
    return g_core ? g_core->address(sid) : 0u;
}
uintptr_t KILN_CALL t_tap_address(uint32_t sid, uint32_t ti) {
    return g_core ? g_core->tap_address(sid, ti) : 0u;
}
// GF_GUARD as call / call_ex: the generated typed bindings call prepare_call in place of call_ex, so a throw (or, under
// /EHa, a structured exception) from Kiln's own checks here is KILN_ERR_INTERNAL and the caller makes no call. The
// target's own faults are not seen here: the caller's direct_call_seh catches them and reports via note_call_fault.
KilnResult KILN_CALL t_prepare_call(KilnOwner o, uint32_t sid, int32_t below_priority, uint32_t flags,
                                    uintptr_t* out_target) {
    if (!g_core) return KILN_ERR_UNAVAILABLE;
    GF_GUARD("prepare_call", static_cast<KilnResult>(KILN_ERR_INTERNAL),
             return g_core->prepare_call(o, sid, below_priority, flags, out_target););
}
void KILN_CALL t_note_call_fault(uint32_t sid, uintptr_t target, unsigned long code) {
    if (g_core) g_core->note_call_fault(sid, target, code);
}
KilnResult KILN_CALL t_wrap(KilnOwner o, uint32_t sid, const KilnHookOrder* order, void* fn, void** original,
                            KilnHandle* out) {
    if (!g_core) return KILN_ERR_UNAVAILABLE;
    GF_GUARD("wrap", static_cast<KilnResult>(KILN_ERR_INTERNAL),
             return g_core->wrap(o, sid, order, fn, original, out););
}

KilnResult KILN_CALL t_wrap_call(KilnOwner o, KilnStr name, const KilnHookOrder* order, void* fn, void** original,
                                 KilnHandle* out) {
    if (!g_core) return KILN_ERR_UNAVAILABLE;
    GF_GUARD("wrap_call", static_cast<KilnResult>(KILN_ERR_INTERNAL),
             return g_core->wrap_call(o, name, order, fn, original, out););
}
KilnResult KILN_CALL t_find_call(KilnStr name, KilnGameCallPointInfo* out) {
    if (!g_core) return KILN_ERR_UNAVAILABLE;
    GF_GUARD("find_call", static_cast<KilnResult>(KILN_ERR_INTERNAL), return g_core->find_call(name, out););
}
KilnResult KILN_CALL t_call_at(uint32_t sid, uint32_t index, KilnGameCallPointInfo* out) {
    if (!g_core) return KILN_ERR_UNAVAILABLE;
    GF_GUARD("call_at", static_cast<KilnResult>(KILN_ERR_INTERNAL), return g_core->call_at(sid, index, out););
}
KilnResult KILN_CALL t_call_link(KilnStr name, uint32_t index, KilnGameCallPointLink* out) {
    if (!g_core) return KILN_ERR_UNAVAILABLE;
    GF_GUARD("call_link", static_cast<KilnResult>(KILN_ERR_INTERNAL), return g_core->call_link(name, index, out););
}

const KilnGateFunctionsApi kTable = {
    {sizeof(KilnGateFunctionsApi), KILN_GATE_FUNCTIONS_VERSION},
    &t_find,
    &t_find_by_symbol,
    &t_info,
    &t_count,
    &t_at,
    &t_tap_info,
    &t_subscribe,
    &t_subscribe_tap,
    &t_unsubscribe,
    &t_revoke_owner,
    &t_call,
    &t_call_original,
    &t_set_fake,
    &t_clear_fake,
    &t_invoke_hook_for_test,
    &t_trigger_tap_for_test,
    &t_resolve_address,
    &t_report_json,
    &t_call_ex,
    &t_state,
    &t_tap_state,
    &t_address,
    &t_tap_address,
    &t_prepare_call,
    &t_note_call_fault,
    &t_wrap,
    &t_wrap_call,
    &t_find_call,
    &t_call_at,
    &t_call_link,
};

bool init() {
    if (g_core) return true;
    g_main_tid = GetCurrentThreadId();
    GameFunctionsEnv env{};
    env.side = image().side;
    env.image_base = image().base;
    env.image_size = image().size;
    env.resolve_symbol = &env_resolve_symbol;
    env.feature_on = &env_feature_on;
    env.feature_version = &env_feature_version;
    env.on_thread = &env_on_thread;
    env.checked_thread_mask = (1u << KILN_GF_THREAD_SERVER_TICK) | (1u << KILN_GF_THREAD_CLIENT_MAIN);
    env.owner_name = &env_owner_name;
    env.owner_alive = &env_owner_alive;
    env.owner_is_advanced_mod = &env_owner_is_advanced_mod;
    env.owner_access = &env_owner_access;
    env.install_entry_hook = &env_install_entry_hook;
    env.install_tap_hook = &env_install_tap_hook;
    env.add_link_alias = &env_add_link_alias;
    env.install_wrap = &env_install_wrap;
    env.remove_wrap = &env_remove_wrap;
    env.chain_order = &env_chain_order;
    env.install_call = &env_install_call;
    env.call_blocker = &env_call_blocker;
    env.call_order = &env_call_order;
    env.same_function = &env_same_function;
    env.log_call_refused = &env_log_call_refused;
    env.owner_may_alias = &env_owner_may_alias;
    env.call_original_frame = &env_call_original_frame;
    env.caller_of = &env_caller_of;
    env.link_slot = &env_link_slot;
    env.caller_at_slot = &env_caller_at_slot;
    env.exchange_caller = &env_exchange_caller;
    env.entry_continuation = &env_entry_continuation;
    env.continuation_has_links = &env_continuation_has_links;
    env.patch_len = &env_patch_len;
    env.call_with_frame = &env_call_with_frame;
    env.log_call_fault = &env_log_call_fault;
    env.guarded_invoke_sub = &env_guarded_invoke_sub;
    env.guarded_invoke_tap = &env_guarded_invoke_tap;
    env.subscriber_account = &env_subscriber_account;
    env.timed_invoke_sub = &env_timed_invoke_sub;
    env.timed_invoke_tap = &env_timed_invoke_tap;
    env.account_is_timing_counter = true;
    env.notify_changed = &env_notify_changed;
    env.report_fault = &env_report_fault;
    env.report_non_advanced_use = &env_report_non_advanced_use;
    env.owner_is_managed_host = &env_owner_managed_host;
    env.ctx = nullptr;

    g_core = new GameFunctionsCore(env);  // process lifetime: consumers hold the table until exit
    g_owner = reg::owner_create(KILN_GATE_FUNCTIONS_SERVICE);
    if (reg::add_owner_retiring(g_owner, &on_retiring, nullptr, &g_retiring) != KILN_OK) {
        KLOG_W("game_functions: no owner-retiring observer: removed owners' subscriptions are not auto-revoked");
    }
    hooks::add_map_extension(&map_extension);
    KLOG_I("game_functions: ready (%u cataloged functions)", g_core->count());
    return true;
}

}  // namespace

// ---- game_functions_host.h ------------------------------------------------------------------------------------------

const KilnGateFunctionsApi* table() { return g_core ? &kTable : nullptr; }

const void* observation_table() {
    if (!g_core || image().side != KILN_SIDE_SERVER) return nullptr;
    static library_observations::Bridge bridge(*g_core, &reg::owner_managed_host, [] {
        return tick::on_tick_thread() && tick::on_world_thread(KILN_WORLD_SERVER);
    });
    return &bridge.table;
}

const void* dynamic_host_table() {
    if (!g_core) return nullptr;
    static dynamic_host::Bridge bridge(*g_core, &reg::owner_managed_host);
    return &bridge.table;
}

std::string resolve_address_label(uintptr_t addr) {
    return g_core ? g_core->resolve_address_string(addr) : std::string();
}

std::string report_json_text() {
    return g_core ? g_core->report_json_string() : std::string();
}

uint32_t suspend_owner(KilnOwner owner) {
    if (!g_core) return 0;
    GF_GUARD("suspend_owner", uint32_t{0}, return g_core->suspend_owner(owner););
}

uint32_t resume_owner(KilnOwner owner) {
    if (!g_core) return 0;
    GF_GUARD("resume_owner", uint32_t{0}, return g_core->resume_owner(owner););
}

void annotate_map_targets(void* json_ptr, const char*) {
    if (!g_core || !json_ptr) return;
    try {
        auto& doc = *static_cast<nlohmann::ordered_json*>(json_ptr);
        if (!doc.contains("targets") || !doc["targets"].is_array()) return;
        const uintptr_t base = image().base;
        for (auto& t : doc["targets"]) {
            if (!t.is_object() || t.contains("gameFunction")) continue;
            if (t.contains("module") && t["module"].is_string()) continue;
            std::string label;
            uintptr_t rva = 0;
            if (base != 0 && t.contains("rva") && parse_hex_rva(t["rva"], &rva)) {
                label = g_core->resolve_address_string(base + rva);
            }
            if (label.empty() && t.contains("symbol") && t["symbol"].is_string()) {
                label = g_core->resolve_symbol_label(t["symbol"].get<std::string>());
            }
            if (!label.empty()) t["gameFunction"] = label;
        }
    } catch (...) {
    }
}

KILN_SERVICE(game_functions, KILN_GATE_FUNCTIONS_SERVICE, KILN_GATE_FUNCTIONS_VERSION, &kTable, &init);

}  // namespace kiln::gate::game_functions

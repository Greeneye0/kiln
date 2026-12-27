// SPDX-License-Identifier: MIT
// gate: binder raw (kiln.gate.functions portable core multiplexer; no game memory access directly)
// Portable C++20 core multiplexer engine for kiln.gate.functions v1 (abi/services/kiln_gate_functions.h).
// Zero Win32 dependencies: compiles into kiln-core.dll (wired by game_functions_service.cpp) and runs directly on Linux
// under ASan+UBSan and TSan (tests/gate_functions_test.cpp).
//
// Locking order: install_mu_ < mu_.
//  - install_mu_: serializes physical hook installation and wrap() (never taken by dispatch_entry / dispatch_tap /
//    unsubscribe / revoke, so removing a subscription or a wrapper never waits for one).
//  - mu_: short leaf mutex protecting subscriptions, plans, handles, fakes, and resolved addresses; never held across
//    user callbacks, destroy_user, install_*_hook, or notify_changed.
#pragma once

#include <cstddef>
#include <cstdint>
#include <memory>
#include <string>
#include <string_view>
#include <vector>

#include "../gate_functions_schema.g.h"
#include "game_functions_use_log.h"
#include "services/kiln_gate_functions.h"
#include "services/kiln_hooks.h"

namespace kiln::gate {

namespace dynamic_host {
struct KilnDynamicGameFuncDesc;
struct KilnDynamicPublishOut;
struct KilnDynamicSyncDesc;
struct KilnDynamicInvokeOut;
using DynamicOrigFn = KilnResult(KILN_CALL*)(void* orig_ctx, KilnCallFrame* frame);
}  // namespace dynamic_host

// Copies only the register fields enabled in `mask` (KILN_GF_REG_*) from `src` into `dst`.
void apply_reg_write_mask(KilnRegisters* dst, const KilnRegisters& src, uint64_t mask) noexcept;

// A subscriber's callback faulted (SEH fault or C++ exception): what GameFunctionsCore switched off for it.
struct GameFunctionFault {
    std::string_view func_id;     // "combat.applyHit"
    std::string_view where;       // "before" | "override" | "after" | "after, while unwinding" | "observe" | "tap <id> ..."
    KilnOwner owner = 0;
    std::string_view owner_name;
    std::string_view label;
    KilnHandle handle = 0;
    uint32_t also_disabled = 0;  // the owner's other subscriptions on this function, switched off with it
};

// Combined owner access result returned by Env::owner_access (single lookup per call).
struct OwnerAccess {
    bool alive = true;
    bool advanced_mod = false;
};

struct GameFunctionsEnv {
    uint32_t side = KILN_SIDE_SERVER;  // KILN_SIDE_SERVER | KILN_SIDE_CLIENT
    uintptr_t image_base = 0;
    size_t image_size = 0;
    bool (*resolve_symbol)(void* ctx, std::string_view name, uintptr_t* out) = nullptr;
    bool (*feature_on)(void* ctx, std::string_view capability) = nullptr;
    // Optional monotonic non-zero epoch bumped whenever feature_on() answers can change (sigdb + gates).
    // When non-null and returning non-zero, HotFunc / HotTap cache capability_enabled() per epoch.
    // When null (or returning 0), capability_enabled() calls feature_on() directly without caching.
    uint64_t (*feature_version)(void* ctx) = nullptr;
    bool (*on_thread)(void* ctx, uint32_t thread_kind) = nullptr;
    // Bitmask of KILN_GF_THREAD_* kinds (1u << kind) that require invoking on_thread().
    // Default ~1u checks every non-ANY kind; hosts where RENDER/JOB_WORKER always pass clear those bits.
    uint32_t checked_thread_mask = ~1u;
    std::string (*owner_name)(void* ctx, KilnOwner owner) = nullptr;
    bool (*owner_alive)(void* ctx, KilnOwner owner) = nullptr;
    bool (*owner_is_advanced_mod)(void* ctx, KilnOwner owner) = nullptr;
    // Optional combined owner_alive + owner_is_advanced_mod in one call (falls back to the pair above when null).
    OwnerAccess (*owner_access)(void* ctx, KilnOwner owner) = nullptr;
    KilnResult (*install_entry_hook)(void* ctx, uint32_t func_idx, uintptr_t target, uint32_t nstack,
                                     uint32_t sret_size, bool checked, KilnTypedFn trampoline, void* trampoline_user,
                                     KilnHandle* out) = nullptr;
    KilnResult (*install_tap_hook)(void* ctx, uint32_t func_idx, uint32_t tap_idx, uintptr_t target, bool checked,
                                   KilnMidFn trampoline, void* trampoline_user, KilnHandle* out) = nullptr;
    // A Kiln-side owner (not an advanced mod, not owner 0) subscribed through `link`, the function's or tap's physical
    // link from install_*_hook: the host lets that link answer to the owner's name in other links' before/after
    // (kiln.hooks add_alias; game_functions_link.h). After every such subscription (also on a link already installed),
    // outside every lock of the core. Optional.
    void (*add_link_alias)(void* ctx, KilnHandle link, std::string_view owner_name) = nullptr;
    // Whether that Kiln-side owner's name may be claimed as an alias (review-Z F1): the host refuses a "kiln."-named owner
    // a plugin or native mod made through the public KilnApi, so no mod's owner can pose as a Kiln service in other
    // links' ordering or fill the link's kMaxAliases. Optional: without it every Kiln-side owner may.
    bool (*owner_may_alias)(void* ctx, KilnOwner owner) = nullptr;
    KilnResult (*call_original_frame)(void* ctx, KilnCallFrame* frame) = nullptr;
    uintptr_t (*caller_of)(void* ctx, KilnHandle link) = nullptr;
    // Optional fast target-slot caller path: link_slot resolves a physical link handle once at install time
    // (UINT32_MAX if unknown), and caller_at_slot reads the current thread's caller directly without handle lookup.
    uint32_t (*link_slot)(void* ctx, KilnHandle link) = nullptr;
    uintptr_t (*caller_at_slot)(void* ctx, uint32_t slot) = nullptr;
    // Sets the game caller the links on `link`'s target read on this thread (caller_of) and returns the one it replaced.
    // Kiln calls the entry continuation directly (call_ex, DOWNSTREAM's original) without the entry stub that records it,
    // so it sets 0 ("unknown", what its own subscribers get for such a call) around that call and puts the old one back.
    uintptr_t (*exchange_caller)(void* ctx, KilnHandle link, uintptr_t caller) = nullptr;
    uintptr_t (*entry_continuation)(void* ctx, KilnHandle entry_hook) = nullptr;
    // True when `entry_hook`'s continuation runs further links (other owners' kiln.hooks links) before the original.
    // prepare_call hands its caller the continuation to call directly, where Kiln cannot set caller 0 around the call
    // (exchange_caller, as call_ex does): with links downstream it answers KILN_GF_ERR_USE_SLOW_CALL instead, so they
    // never read a stale caller. Null: no links are assumed downstream.
    bool (*continuation_has_links)(void* ctx, KilnHandle entry_hook) = nullptr;
    // Bytes Kiln's physical patch at `addr` overwrites (0: none recorded). The overlap refusal uses it for hooks already
    // installed; a new one counts as kMinPatchBytes until it is written.
    size_t (*patch_len)(void* ctx, uintptr_t addr) = nullptr;
    bool (*call_with_frame)(void* ctx, uintptr_t target, KilnCallFrame* frame, uint32_t nstack) = nullptr;
    // Optional once-per-address fault logger for note_call_fault() (matches call_with_frame's fault log).
    void (*log_call_fault)(void* ctx, uintptr_t target, unsigned long code) = nullptr;
    bool (*guarded_invoke_sub)(void* ctx, KilnGameFuncFn fn, KilnGameFuncCall* call, void* user,
                               volatile const bool* in_original) = nullptr;
    bool (*guarded_invoke_tap)(void* ctx, KilnGameTapFn fn, KilnRegisters* regs, uintptr_t caller,
                               void* user) = nullptr;
    // Per-subscription handler time for kiln.hooks' per-minute totals and slowHooks (the physical link is owner 0, so it
    // would carry every subscriber's time). subscriber_account: the account of `owner_name`'s subscriptions on the target
    // of `link` (null: none), asked once per subscription under install_mu, outside mu. timed_invoke_*: guarded_invoke_*
    // timed on that account, nested under the link's timer. All optional: without them the time stays on the link.
    void* (*subscriber_account)(void* ctx, KilnHandle link, std::string_view owner_name, std::string_view label) = nullptr;
    bool (*timed_invoke_sub)(void* ctx, void* account, KilnGameFuncFn fn, KilnGameFuncCall* call, void* user,
                             volatile const bool* in_original) = nullptr;
    bool (*timed_invoke_tap)(void* ctx, void* account, KilnGameTapFn fn, KilnRegisters* regs, uintptr_t caller,
                             void* user) = nullptr;
    // True when `subscriber_account` returns a `kiln::hooks::timing::Counter*` (as game_functions_service.cpp does):
    // lets hot dispatch credit 31-in-32 sampled micro-handler calls directly on the thread's Counter::Slot and invoke
    // `guarded_invoke_*` (preserving full SEH fault isolation while skipping SubscriberTimer's cross-TU ctor/dtor).
    // False by default so offline tests using custom opaque account pointers route every call through timed_invoke_*.
    bool account_is_timing_counter = false;
    // wrap(): a kiln.hooks raw link (raw_detour) of `owner` on `target`. It writes the caller's `original` before `fn`
    // can be reached and replaces a live raw link of the same `fn` there; *out is the link handle. Null (either of the
    // two): wrap() answers KILN_ERR_UNAVAILABLE.
    KilnResult (*install_wrap)(void* ctx, KilnOwner owner, uintptr_t target, const KilnHookOrder* order, void* fn,
                               void** original, KilnHandle* out) = nullptr;
    // Takes that link out again, without waiting for a call inside it. Called outside every lock of the core.
    KilnResult (*remove_wrap)(void* ctx, KilnHandle link) = nullptr;
    // The live links on `target` in the order they run, for the report: a wrapper whose link is not among them is
    // gone (replaced, or taken out through kiln.hooks). False: unknown. Called outside every lock of the core.
    bool (*chain_order)(void* ctx, uintptr_t target, std::vector<KilnHandle>* out) = nullptr;
    // wrap_call(): a kiln.hooks chain on the game's call at `site` that ends at `callee` (chain::install_call). Like
    // install_wrap, with the reason of a refusal in *why; remove_wrap takes its link out again. Null: wrap_call()
    // answers KILN_ERR_UNAVAILABLE and no call is available.
    KilnResult (*install_call)(void* ctx, KilnOwner owner, uintptr_t site, uintptr_t callee, const KilnHookOrder* order,
                               void* fn, void** original, KilnHandle* out, std::string* why) = nullptr;
    // Why install_call on that place would be refused now ("" = it would not). Changes nothing; outside every lock of
    // the core. Null: nothing is known against it.
    std::string (*call_blocker)(void* ctx, uintptr_t site, uintptr_t callee) = nullptr;
    // chain_order for a wrapped call.
    bool (*call_order)(void* ctx, uintptr_t site, std::vector<KilnHandle>* out) = nullptr;
    // Whether two addresses are in one function of the exe: a named call must be inside the function its name says.
    // Null: not checked.
    bool (*same_function)(void* ctx, uintptr_t a, uintptr_t b) = nullptr;
    // wrap_call() refused `mod` before kiln.hooks was asked (which logs its own refusals). Once per mod, call and reason.
    void (*log_call_refused)(void* ctx, std::string_view call, std::string_view mod, std::string_view why) = nullptr;
    void (*notify_changed)(void* ctx) = nullptr;
    // Called once per fault, after the subscriptions were removed, outside every lock, on the faulting thread (so a
    // host can still read the fault code its guarded_invoke_* recorded).
    void (*report_fault)(void* ctx, const GameFunctionFault& fault) = nullptr;
    // Called outside every lock for the first eight distinct non-ADVANCED functions per loaded mod.
    void (*report_non_advanced_use)(void* ctx, KilnOwner owner, std::string_view owner_name,
                                    std::string_view func_id, uint32_t stability) = nullptr;
    // Checks whether `owner` was created by the managed host (reg::owner_managed_host). Required to admit dynamic entries.
    bool (*owner_is_managed_host)(void* ctx, KilnOwner owner) = nullptr;
    // Optional test seam overriding deterministic dynamic stable_id derivation (e.g. to force hash collisions in tests).
    uint32_t (*derive_dynamic_id_for_test)(void* ctx, std::string_view id) = nullptr;
    void* ctx = nullptr;
};

class GameFunctionsCore {
public:
    using Env = GameFunctionsEnv;

    explicit GameFunctionsCore(const Env& env);
    GameFunctionsCore(const Env& env, const functions_schema::FuncDesc* funcs, size_t count,
                      const KilnSig* sigs = nullptr);
    ~GameFunctionsCore();

    GameFunctionsCore(const GameFunctionsCore&) = delete;
    GameFunctionsCore& operator=(const GameFunctionsCore&) = delete;

    // Re-runs symbol resolution for unresolved functions and taps (e.g. after sigdb fragment load).
    void refresh_resolution();

    // ---- kiln.gate.functions v1 ----
    KilnResult find(KilnStr id, KilnGameFuncInfo* out);
    KilnResult find_by_symbol(KilnStr symbol, KilnGameFuncInfo* out);
    KilnResult info(uint32_t stable_id, KilnGameFuncInfo* out);
    uint32_t count() const noexcept;
    KilnResult at(uint32_t index, KilnGameFuncInfo* out);
    KilnResult tap_info(uint32_t stable_id, uint32_t tap_index, KilnGameFuncTapInfo* out);

    KilnResult subscribe(KilnOwner owner, const KilnGameFuncSubDesc* desc, KilnGameFuncFn fn, void* user,
                         KilnHandle* out);
    KilnResult subscribe_tap(KilnOwner owner, const KilnGameFuncTapDesc* desc, KilnGameTapFn fn, void* user,
                             KilnHandle* out);
    // A raw link of `owner` on the function's address that the service knows about (kiln_gate_functions.h, Wrappers).
    // Takes install_mu_ (as a subscription), never held while the wrapper or an original runs.
    KilnResult wrap(KilnOwner owner, uint32_t stable_id, const KilnHookOrder* order, void* fn, void** original,
                    KilnHandle* out);
    // A link of `owner` on one named call ("<function id>#<call>"; kiln_gate_functions.h, Named calls). As wrap.
    KilnResult wrap_call(KilnOwner owner, KilnStr name, const KilnHookOrder* order, void* fn, void** original,
                         KilnHandle* out);
    KilnResult find_call(KilnStr name, KilnGameCallPointInfo* out);
    KilnResult call_at(uint32_t stable_id, uint32_t index, KilnGameCallPointInfo* out);
    KilnResult call_link(KilnStr name, uint32_t index, KilnGameCallPointLink* out);
    KilnResult unsubscribe(KilnHandle h);
    uint32_t revoke_owner(KilnOwner owner);
    // Reversible pause for hot-reloading native mods (entry/tap subscriptions; wraps pause with kiln.hooks).
    uint32_t suspend_owner(KilnOwner owner);
    uint32_t resume_owner(KilnOwner owner);

    // Private host-only catalog observations. A hooked function alone says
    // nothing about the installation or ownership of a particular ticket.
    bool observer_available(uint32_t id) const noexcept;
    KilnResult subscribe_observer(KilnOwner owner, const KilnGameFuncSubDesc* desc,
                                  KilnGameFuncFn fn, void* user, KilnHandle* out);
    bool observer_ready(uint32_t id, KilnOwner owner, KilnHandle ticket, KilnGameFuncFn fn) const noexcept;
    void close_observer(uint32_t id, KilnOwner owner, KilnHandle ticket, KilnGameFuncFn fn) noexcept;
    void observer_fault(uint32_t id, KilnOwner owner, KilnHandle ticket, KilnGameFuncFn fn) noexcept;

    // Private host-only dynamic community game-function publication and dispatch (kiln.internal.game_functions.host).
    static uint32_t derive_dynamic_stable_id(std::string_view id) noexcept;
    uint32_t derive_dynamic_id(std::string_view id) const noexcept;
    KilnResult publish_dynamic(const dynamic_host::KilnDynamicGameFuncDesc* desc,
                               dynamic_host::KilnDynamicPublishOut* out);
    KilnResult sync_dynamic(uint32_t stable_id, uint64_t generation, const dynamic_host::KilnDynamicSyncDesc* sync);
    void record_dynamic_call(uint32_t stable_id, uint64_t generation, bool faulted) noexcept;
    KilnResult freeze_dynamic(uint32_t stable_id, uint64_t generation, uint32_t state);
    KilnResult retire_dynamic(uint32_t stable_id, uint64_t generation);
    KilnResult invoke_dynamic_sub(uint32_t stable_id, uint64_t generation, KilnHandle sub_handle,
                                  KilnGameFuncCall* call, dynamic_host::DynamicOrigFn orig_fn, void* orig_ctx,
                                  dynamic_host::KilnDynamicInvokeOut* out);
    KilnResult disable_dynamic_sub(uint32_t stable_id, uint64_t generation, KilnHandle sub_handle, uint32_t phase);
    KilnResult read_entry_text(uint32_t stable_id, uint32_t field, char* buf, size_t cap, size_t* out_len);

    KilnResult call(KilnOwner owner, uint32_t stable_id, KilnCallFrame* frame);
    KilnResult call_ex(KilnOwner owner, uint32_t stable_id, KilnCallFrame* frame, int32_t below_priority,
                       uint32_t flags);
    KilnResult call_original(KilnGameFuncCall* call);
    uint32_t state(uint32_t stable_id) const noexcept;
    uint32_t tap_state(uint32_t stable_id, uint32_t tap_index) const noexcept;
    uintptr_t address(uint32_t stable_id) const noexcept;
    uintptr_t tap_address(uint32_t stable_id, uint32_t tap_index) const noexcept;
    // Not noexcept: the generated direct call path reaches Kiln through this instead of call_ex, so a throw from the
    // host callbacks it runs (owner, thread and capability checks, the chain lookup) must reach the service's GF_GUARD
    // (KILN_ERR_INTERNAL, as call_ex), not std::terminate.
    KilnResult prepare_call(KilnOwner owner, uint32_t stable_id, int32_t below_priority, uint32_t flags,
                            uintptr_t* out_target);
    void note_call_fault(uint32_t stable_id, uintptr_t target, unsigned long code) noexcept;

    KilnResult set_fake(uint32_t stable_id, KilnGameFuncFakeFn fn, void* user, KilnHandle* out);
    KilnResult clear_fake(KilnHandle h);
    KilnResult invoke_hook_for_test(uint32_t stable_id, KilnCallFrame* frame, uintptr_t caller);
    KilnResult trigger_tap_for_test(uint32_t stable_id, uint32_t tap_index, KilnRegisters* regs, uintptr_t caller);

    KilnResult resolve_address(uintptr_t addr, char* buf, size_t cap, size_t* out_len);
    KilnResult report_json(char* buf, size_t cap, size_t* out_len);

    // ---- host helpers ----
    std::string resolve_address_string(uintptr_t addr);
    std::string resolve_symbol_label(std::string_view symbol);
    // File writes also take the pending summaries. Queries leave them for the next write.
    std::string report_json_string(std::vector<game_functions::NonAdvancedUseSummary>* summaries = nullptr);

    // Direct dispatch entry points (used by physical trampolines and offline tests).
    KilnResult dispatch_entry(uint32_t func_idx, KilnCallFrame* frame, uintptr_t caller);
    void dispatch_tap(uint32_t func_idx, uint32_t tap_idx, KilnRegisters* regs, uintptr_t caller);

    // Returns a C ABI table bound to this instance (intended for portable tests and single-instance hosts).
    const KilnGateFunctionsApi* table() noexcept;

    // Dispatch's epoch-based reclamation (process-wide): true when it uses the asymmetric barrier (Windows outside
    // Wine/Proton, Linux with membarrier), false on the seq_cst path (Wine/Proton, TSan, no membarrier).
    static bool ebr_asymmetric() noexcept;
    // Test seam: switches to the seq_cst path for the rest of the process. Only while no dispatch is in flight.
    static void ebr_force_symmetric_for_test() noexcept;

    struct Impl;

private:
    friend class CommunitySite;
    KilnResult subscribe_impl(KilnOwner owner, const KilnGameFuncSubDesc* desc, KilnGameFuncFn fn,
                              void* user, KilnHandle* out, bool catalog);
    bool has_observer(uint32_t id, KilnOwner owner, KilnHandle ticket, KilnGameFuncFn fn) const noexcept;
    std::unique_ptr<Impl> impl_;
};

}  // namespace kiln::gate

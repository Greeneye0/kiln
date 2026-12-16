/* SPDX-License-Identifier: MIT
 * kiln.gate.functions v1: the Gate's canonical registry of game functions and mid-function taps.
 *
 * Every Kiln service, plugin, or advanced native mod that calls or hooks a cataloged game function goes through this
 * service (or the generated C++20 typed bindings in native/core/abi/game_functions.g.h) instead of duplicating raw
 * sigdb lookups, function-pointer casts, and physical hooks.
 *
 * Functions and taps:
 *  - Each built-in function has a permanent stable_id ((registry_id << 16) | entry_id from schema/registry/ids.lock.json),
 *    canonical id ("<area>.<name>"), sigdb symbol, side (server, client, or both), expected thread, stability tier
 *    (internal, service, or advanced), allowed entry modes (call, observe, before, after, cancel, override), and zero
 *    or more mid-function taps (observe or modify, with explicit register read_mask and write_mask).
 *  - Community functions use a provider-qualified id and a derived stable_id in the dynamic range below. Check
 *    KILN_GF_INFO_NATIVE_CALLABLE before calling or subscribing. Community entries require the provider's edit
 *    permission for argument changes. AFTER receives a copy of the final result and cannot change the reply.
 *  - Entry subscriptions run in phase order: BEFORE (priority DESC; may mutate args or cancel when allowed) ->
 *    OVERRIDE (later-wins; may call call_original at most once) / ORIGINAL (real function or active fake) ->
 *    AFTER (priority ASC, LIFO nesting) -> OBSERVE (priority DESC on a read-only snapshot copy of the call frame).
 *    Chain order is priority DESC, then subscription order (seq ASC): a BEFORE runs on the way in, an AFTER on the way
 *    out in exactly the reverse order, as the before- and after-parts of nested kiln.hooks links do.
 *  - Engine boundary: INT32_MIN, the innermost position, is reserved for Kiln's own observers (the entity lifetime
 *    ledger's, for one), so they see the arguments the game function actually receives and the result it actually
 *    returned. At INT32_MIN a subscription of a Kiln service or trusted plugin sits below every other one, whatever
 *    the subscription order: its BEFORE runs after every editor's BEFORE, its AFTER before every other AFTER. An
 *    advanced mod's, or one from an owner made through KilnApi.owner_create, may still subscribe at INT32_MIN, but
 *    runs above Kiln's there. Kiln subscribes at INT32_MIN only to observe; among its own subscriptions there the
 *    usual subscription order holds.
 *  - Cancel (KILN_GF_CALL_CANCELLED set by a BEFORE on a function with KILN_GF_MODE_CANCEL): the BEFOREs after the
 *    cancelling one, every OVERRIDE and the original do not run. AFTER runs only for the subscribers the call reached,
 *    as only the links above a link that skipped the call ran their after-parts in a kiln.hooks chain:
 *      - an owner (not 0) that has a BEFORE on this function was reached when one of its BEFOREs ran in this call (the
 *        cancelling one included): then all its AFTERs run, else none of them (a pair never runs half);
 *      - any other AFTER (an owner with no BEFORE here, and every owner-0 subscription: owner 0 is shared) was reached
 *        when it sits above the cancelling BEFORE in chain order: a higher priority, or the same priority and
 *        subscribed earlier (at INT32_MIN: or not Kiln's own when the cancelling one is, see engine boundary).
 *    The AFTERs that run see KILN_GF_CALL_CANCELLED. OBSERVE runs for every call, cancelled or not. call_ex
 *    DOWNSTREAM applies the same rules to the subscribers below its priority.
 *  - Unwind: when the original, a fake or an override's call_original unwinds (a C++ exception, or a structured
 *    exception under /EHa that the game handles further up), the AFTERs still run, with KILN_GF_CALL_UNWINDING set and
 *    an indeterminate return value, so a paired BEFORE/AFTER can undo its state (as a link's __finally / destructor
 *    did in a kiln.hooks chain); an AFTER that only works on the result returns at once when the flag is set. OBSERVE
 *    does not run on unwind.
 *  - Tap subscriptions receive the mid-hook register snapshot (KilnRegisters*). For KILN_GF_TAP_OBSERVE or
 *    KILN_GF_TAP_MODIFY, the runtime enforces write_mask: any register outside write_mask is restored to its pre-tap
 *    value after the callback returns.
 *  - Every subscription is owner-scoped. revoke_owner(owner) removes every entry and tap subscription of that owner.
 *    If destroy_user is provided in KilnGameFuncSubDesc / KilnGameFuncTapDesc, Kiln invokes destroy_user(user) only
 *    after the subscription is removed and all in-flight invocations referencing it have completed.
 *  - Faults: a subscriber whose callback faults (structured exception or C++ exception) is switched off for good, with
 *    every other entry and tap subscription its owner holds on the same function (not for owner 0), and kiln.log names
 *    it. If on_disabled is provided (descriptor tail), Kiln calls on_disabled(handle, user) once for each subscription
 *    switched off that way, on the faulting thread, outside Kiln's locks, before destroy_user(user). Never for an
 *    unsubscribe or revoke. An exception it raises is caught and ignored.
 *  - state(stable_id) / tap_state(stable_id, tap_index) (v1 tail): the KILN_GF_STATE_* info() / tap_info() would
 *    report, read lock-free without copying the record (the generated is_resolved() helpers use them).
 *
 * Testing:
 *  - set_fake / clear_fake replace the underlying call target with a test fake without installing live hooks.
 *  - invoke_hook_for_test / trigger_tap_for_test drive the full subscription dispatch chain offline in host tests.
 *
 * Text out (resolve_address, report_json): copied into buf, NUL-terminated, truncated to cap - 1 bytes; *out_len
 * (may be NULL) receives the full length without the NUL; returns KILN_ERR_BUFFER_TOO_SMALL when cap <= *out_len.
 * buf may be NULL only when cap is 0.
 *
 * This table is append-only from v1 on: check header.size before calling a member added later than your build.
 * gate: binder raw (kiln.gate.functions v1 ABI; comments mention example sigdb names, no game access)
 */
#ifndef KILN_GATE_FUNCTIONS_H
#define KILN_GATE_FUNCTIONS_H

#include "../kiln_api.h"
#include "kiln_hooks.h"

#ifdef __cplusplus
extern "C" {
#endif

#define KILN_GATE_FUNCTIONS_SERVICE "kiln.gate.functions"
#define KILN_GATE_FUNCTIONS_VERSION 1u

/* Process side where a function exists (KilnGameFuncInfo.side). */
#define KILN_GF_SIDE_SERVER 1u
#define KILN_GF_SIDE_CLIENT 2u
#define KILN_GF_SIDE_BOTH 3u

/* Expected execution thread (KilnGameFuncInfo.thread). */
#define KILN_GF_THREAD_ANY 0u
#define KILN_GF_THREAD_SERVER_TICK 1u /* the server world's thread; with no server world (joined client), the client world's */
#define KILN_GF_THREAD_CLIENT_MAIN 2u
#define KILN_GF_THREAD_RENDER 3u
#define KILN_GF_THREAD_JOB_WORKER 4u

/* Stability / access tier (KilnGameFuncInfo.stability). */
#define KILN_GF_STABILITY_INTERNAL 1u
#define KILN_GF_STABILITY_SERVICE 2u
#define KILN_GF_STABILITY_ADVANCED 3u

/* Allowed entry hook / call modes bitmask (KilnGameFuncInfo.modes). */
#define KILN_GF_MODE_CALL (1u << 0)
#define KILN_GF_MODE_OBSERVE (1u << 1)
#define KILN_GF_MODE_BEFORE (1u << 2)
#define KILN_GF_MODE_AFTER (1u << 3)
#define KILN_GF_MODE_CANCEL (1u << 4)
#define KILN_GF_MODE_OVERRIDE (1u << 5)

/* Entry hook subscription phase (KilnGameFuncSubDesc.phase). */
#define KILN_GF_PHASE_OBSERVE 1u
#define KILN_GF_PHASE_BEFORE 2u
#define KILN_GF_PHASE_AFTER 3u
#define KILN_GF_PHASE_OVERRIDE 4u

/* Mid-function tap mode (KilnGameFuncTapInfo.mode, KilnGameFuncTapDesc.mode). */
#define KILN_GF_TAP_OBSERVE 1u
#define KILN_GF_TAP_MODIFY 2u

/* Runtime state of a function or tap (KilnGameFuncInfo.state, KilnGameFuncTapInfo.state). */
#define KILN_GF_STATE_UNRESOLVED 0u
#define KILN_GF_STATE_RESOLVED 1u
#define KILN_GF_STATE_HOOKED 2u
#define KILN_GF_STATE_FAULTED 3u
#define KILN_GF_STATE_UNAVAILABLE 4u

/* Function-specific KilnResult error codes (distinct from kiln_hooks.h 100..102). */
#define KILN_GF_ERR_FAULTED 200
#define KILN_GF_ERR_MODE_DENIED 201
#define KILN_GF_ERR_WRONG_SIDE 202
#define KILN_GF_ERR_STABILITY_DENIED 203
#define KILN_GF_ERR_USE_SLOW_CALL 204          /* prepare_call: fake, downstream subs or links behind; use call/call_ex */
#define KILN_GF_ERR_INCOMPATIBLE_SIGNATURE 205 /* call/subscribe: dynamic entry shape is not native-callable */

/* Deterministic stable_id range reserved for host-admitted dynamic community functions (disjoint from built-ins). */
#define KILN_GF_DYNAMIC_ID_MIN 0x80000000u
#define KILN_GF_DYNAMIC_ID_MAX 0xFFFFFFFEu

/* KilnGameFuncInfo.flags (0 for built-in catalog functions). */
#define KILN_GF_INFO_DYNAMIC (1u << 0)         /* host-admitted dynamic community function */
#define KILN_GF_INFO_ID_OMITTED (1u << 1)      /* canonical id > 95 UTF-8 bytes; id[0] is '\0' (never truncated) */
#define KILN_GF_INFO_NATIVE_CALLABLE (1u << 2) /* dynamic entry supports raw KilnCallFrame call and subscribe */

/* Register bitmask covering KilnRegisters (read_mask / write_mask enforcement). */
#define KILN_GF_REG_XMM0 ((uint64_t)1u << 0)
#define KILN_GF_REG_XMM1 ((uint64_t)1u << 1)
#define KILN_GF_REG_XMM2 ((uint64_t)1u << 2)
#define KILN_GF_REG_XMM3 ((uint64_t)1u << 3)
#define KILN_GF_REG_XMM4 ((uint64_t)1u << 4)
#define KILN_GF_REG_XMM5 ((uint64_t)1u << 5)
#define KILN_GF_REG_XMM6 ((uint64_t)1u << 6)
#define KILN_GF_REG_XMM7 ((uint64_t)1u << 7)
#define KILN_GF_REG_XMM8 ((uint64_t)1u << 8)
#define KILN_GF_REG_XMM9 ((uint64_t)1u << 9)
#define KILN_GF_REG_XMM10 ((uint64_t)1u << 10)
#define KILN_GF_REG_XMM11 ((uint64_t)1u << 11)
#define KILN_GF_REG_XMM12 ((uint64_t)1u << 12)
#define KILN_GF_REG_XMM13 ((uint64_t)1u << 13)
#define KILN_GF_REG_XMM14 ((uint64_t)1u << 14)
#define KILN_GF_REG_XMM15 ((uint64_t)1u << 15)
#define KILN_GF_REG_RAX ((uint64_t)1u << 16)
#define KILN_GF_REG_RBX ((uint64_t)1u << 17)
#define KILN_GF_REG_RCX ((uint64_t)1u << 18)
#define KILN_GF_REG_RDX ((uint64_t)1u << 19)
#define KILN_GF_REG_RSI ((uint64_t)1u << 20)
#define KILN_GF_REG_RDI ((uint64_t)1u << 21)
#define KILN_GF_REG_RBP ((uint64_t)1u << 22)
#define KILN_GF_REG_RSP ((uint64_t)1u << 23)
#define KILN_GF_REG_R8 ((uint64_t)1u << 24)
#define KILN_GF_REG_R9 ((uint64_t)1u << 25)
#define KILN_GF_REG_R10 ((uint64_t)1u << 26)
#define KILN_GF_REG_R11 ((uint64_t)1u << 27)
#define KILN_GF_REG_R12 ((uint64_t)1u << 28)
#define KILN_GF_REG_R13 ((uint64_t)1u << 29)
#define KILN_GF_REG_R14 ((uint64_t)1u << 30)
#define KILN_GF_REG_R15 ((uint64_t)1u << 31)
#define KILN_GF_REG_RFLAGS ((uint64_t)1u << 32)
#define KILN_GF_REG_TRAMPOLINE_RSP ((uint64_t)1u << 33)
#define KILN_GF_REG_RIP ((uint64_t)1u << 34)

/* KilnGameFuncCall.flags */
#define KILN_GF_CALL_CANCELLED (1u << 0)
#define KILN_GF_CALL_OVERRIDDEN (1u << 1)
#define KILN_GF_CALL_ORIG_CALLED (1u << 2)
#define KILN_GF_CALL_UNWINDING (1u << 3) /* AFTER runs while the call unwinds: no return value (see Unwind above) */

/* KilnGateFunctionsApi.call_ex flags */
#define KILN_GF_CALL_EX_BYPASS_ALL (1u << 0)
#define KILN_GF_CALL_EX_DOWNSTREAM (1u << 1)

/* KilnGameFuncSubDesc.flags and KilnGameFuncTapDesc.flags */
#define KILN_GF_SUB_CHECKED (1u << 0)      /* require checked hook installation */
#define KILN_GF_SUB_ADVANCED_MOD (1u << 1) /* caller is an external advanced mod (requires stability == ADVANCED) */
#define KILN_GF_SUB_TYPED_ISOLATED (1u << 2) /* tap only, trusted Kiln owner: direct regs without 408B shadow copy */
#define KILN_GF_SUB_NO_CALLER (1u << 3)    /* subscriber never inspects call->caller / caller arg (skip caller lookup) */

/* Optional user-data destructor invoked once the subscription is removed and no invocations remain in flight. */
typedef void(KILN_CALL* KilnGameFuncDestroyFn)(void* user);

/* Optional: called once when Kiln switches the subscription `h` off after a fault (see Faults above). */
typedef void(KILN_CALL* KilnGameFuncDisabledFn)(KilnHandle h, void* user);

/* Active call context passed to entry hook callbacks. */
typedef struct KilnGameFuncCall {
    uint32_t size;        /* sizeof(KilnGameFuncCall) (48) */
    uint32_t flags;       /* KILN_GF_CALL_* */
    uint32_t func_id;     /* stable_id of the function */
    uint32_t pad;         /* 0 */
    KilnCallFrame* frame; /* call arguments and return storage */
    uintptr_t caller;     /* return address of the game caller (0 if unknown) */
    uint64_t handle;      /* KilnHandle of the running subscription */
    void* reserved;       /* opaque dispatch cursor; pass unchanged to call_original */
} KilnGameFuncCall;

/* Runtime metadata and state of one cataloged game function. */
typedef struct KilnGameFuncInfo {
    uint32_t size;             /* in: sizeof(KilnGameFuncInfo) (416); out: bytes filled */
    uint32_t stable_id;        /* permanent (registry_id << 16) | entry_id */
    uint32_t side;             /* KILN_GF_SIDE_* */
    uint32_t thread;           /* KILN_GF_THREAD_* */
    uint32_t stability;        /* KILN_GF_STABILITY_* */
    uint32_t modes;            /* bitmask of KILN_GF_MODE_* */
    uint32_t tap_count;        /* number of declared mid-function taps */
    uint32_t state;            /* KILN_GF_STATE_* */
    uint32_t subscriber_count; /* active entry hook subscribers */
    uint32_t override_count;   /* active override subscribers */
    uint32_t conflict_count;   /* recorded conflict count (e.g. multiple overrides) */
    uint32_t flags;            /* KILN_GF_INFO_* (0 for built-in catalog functions) */
    uintptr_t address;         /* resolved live address (0 if unresolved or dynamic) */
    uintptr_t rva;             /* resolved image RVA (0 if unresolved or dynamic) */
    char id[96];               /* canonical id (<= 95 UTF-8 bytes), NUL-terminated; empty when KILN_GF_INFO_ID_OMITTED */
    char symbol[96];           /* sigdb symbol ("ui/GameUiFrame"), NUL-terminated; empty for dynamic entries */
    char capability[64];       /* capability row ("ui.screens"), NUL-terminated; empty for dynamic entries */
    char display_name[96];     /* human-readable display name, NUL-terminated (full text via length-aware host route) */
} KilnGameFuncInfo;

/* Runtime metadata and state of one mid-function tap. */
typedef struct KilnGameFuncTapInfo {
    uint32_t size;             /* in: sizeof(KilnGameFuncTapInfo) (288); out: bytes filled */
    uint32_t func_id;          /* parent function's stable_id */
    uint32_t tap_index;        /* 0-based tap index within parent function */
    uint32_t mode;             /* KILN_GF_TAP_OBSERVE or KILN_GF_TAP_MODIFY */
    uint32_t checked;          /* 1 if checked mid-hook installation is required */
    uint32_t state;            /* KILN_GF_STATE_* */
    uint32_t subscriber_count; /* active tap subscribers */
    uint32_t pad;              /* 0 */
    uint64_t read_mask;        /* KILN_GF_REG_* registers declared as read */
    uint64_t write_mask;       /* KILN_GF_REG_* registers declared as writable */
    uintptr_t address;         /* resolved live address (0 if unresolved) */
    uintptr_t rva;             /* resolved image RVA (0 if unresolved) */
    char name[64];             /* tap name ("damageFinal"), NUL-terminated */
    char symbol[96];           /* sigdb symbol ("combat/DamageFinal"), NUL-terminated */
    char capability[64];       /* effective capability row ("combat.damage_calc"), NUL-terminated */
} KilnGameFuncTapInfo;

/* Entry hook subscription descriptor. size is at least 48 (no on_disabled); 56 reads on_disabled. */
typedef struct KilnGameFuncSubDesc {
    uint32_t size;                      /* sizeof(KilnGameFuncSubDesc) (56; 48 before on_disabled) */
    uint32_t func_id;                   /* stable_id of target function */
    uint32_t phase;                     /* KILN_GF_PHASE_* */
    int32_t priority;                   /* higher runs first; INT32_MIN is the engine boundary (above) */
    uint32_t flags;                     /* KILN_GF_SUB_* */
    uint32_t pad;                       /* 0 */
    KilnStr label;                      /* diagnostic label (copied by Kiln; may be empty) */
    KilnGameFuncDestroyFn destroy_user; /* optional destructor for user data; NULL if caller-managed */
    KilnGameFuncDisabledFn on_disabled; /* optional (tail, read when size >= 56): switched off after a fault; may be NULL */
} KilnGameFuncSubDesc;

/* Mid-function tap subscription descriptor. size is at least 48 (no on_disabled); 56 reads on_disabled. */
typedef struct KilnGameFuncTapDesc {
    uint32_t size;                      /* sizeof(KilnGameFuncTapDesc) (56; 48 before on_disabled) */
    uint32_t func_id;                   /* parent function's stable_id */
    uint32_t tap_index;                 /* 0-based tap index */
    uint32_t mode;                      /* KILN_GF_TAP_OBSERVE or KILN_GF_TAP_MODIFY */
    int32_t priority;                   /* higher runs first */
    uint32_t flags;                     /* KILN_GF_SUB_* */
    KilnStr label;                      /* diagnostic label (copied by Kiln; may be empty) */
    KilnGameFuncDestroyFn destroy_user; /* optional destructor for user data; NULL if caller-managed */
    KilnGameFuncDisabledFn on_disabled; /* optional (tail, read when size >= 56): switched off after a fault; may be NULL */
} KilnGameFuncTapDesc;

/* Callback signatures. */
typedef void(KILN_CALL* KilnGameFuncFn)(KilnGameFuncCall* call, void* user);
typedef void(KILN_CALL* KilnGameTapFn)(KilnRegisters* regs, uintptr_t caller, void* user);
typedef KilnResult(KILN_CALL* KilnGameFuncFakeFn)(KilnCallFrame* frame, void* user);

typedef struct KilnGateFunctionsApi {
    KilnServiceHeader header; /* { sizeof(KilnGateFunctionsApi), KILN_GATE_FUNCTIONS_VERSION } */

    /* Lookup and enumeration (any thread). */
    KilnResult(KILN_CALL* find)(KilnStr id, KilnGameFuncInfo* out);
    KilnResult(KILN_CALL* find_by_symbol)(KilnStr symbol, KilnGameFuncInfo* out);
    KilnResult(KILN_CALL* info)(uint32_t stable_id, KilnGameFuncInfo* out);
    uint32_t(KILN_CALL* count)(void);
    KilnResult(KILN_CALL* at)(uint32_t index, KilnGameFuncInfo* out);
    KilnResult(KILN_CALL* tap_info)(uint32_t stable_id, uint32_t tap_index, KilnGameFuncTapInfo* out);

    /* Owner-scoped entry and tap subscriptions. */
    KilnResult(KILN_CALL* subscribe)(KilnOwner owner, const KilnGameFuncSubDesc* desc, KilnGameFuncFn fn, void* user,
                                     KilnHandle* out);
    KilnResult(KILN_CALL* subscribe_tap)(KilnOwner owner, const KilnGameFuncTapDesc* desc, KilnGameTapFn fn,
                                         void* user, KilnHandle* out);
    KilnResult(KILN_CALL* unsubscribe)(KilnHandle h);
    uint32_t(KILN_CALL* revoke_owner)(KilnOwner owner);

    /* Invocation through the registry (runs through the active fake or real target). */
    KilnResult(KILN_CALL* call)(KilnOwner owner, uint32_t stable_id, KilnCallFrame* frame);
    KilnResult(KILN_CALL* call_original)(KilnGameFuncCall* call);

    /* Offline / host testing seams. */
    KilnResult(KILN_CALL* set_fake)(uint32_t stable_id, KilnGameFuncFakeFn fn, void* user, KilnHandle* out);
    KilnResult(KILN_CALL* clear_fake)(KilnHandle h);
    KilnResult(KILN_CALL* invoke_hook_for_test)(uint32_t stable_id, KilnCallFrame* frame, uintptr_t caller);
    KilnResult(KILN_CALL* trigger_tap_for_test)(uint32_t stable_id, uint32_t tap_index, KilnRegisters* regs,
                                                uintptr_t caller);

    /* Diagnostics and reporting (any thread). */
    KilnResult(KILN_CALL* resolve_address)(uintptr_t addr, char* buf, size_t cap, size_t* out_len);
    KilnResult(KILN_CALL* report_json)(char* buf, size_t cap, size_t* out_len);

    /* Extended invocation (v1 tail append; check header.size >= offsetof(call_ex) + sizeof(call_ex)):
     *  - flags == 0: identical to call().
     *  - KILN_GF_CALL_EX_BYPASS_ALL: invokes the active fake or entry continuation (or target if unhooked),
     *    bypassing all gameFunctions subscribers and upstream raw hooks.
     *  - KILN_GF_CALL_EX_DOWNSTREAM: runs only gameFunctions subscribers with priority < below_priority and
     *    invokes the active fake or entry continuation (or target if unhooked) without re-entering upstream hooks. */
    KilnResult(KILN_CALL* call_ex)(KilnOwner owner, uint32_t stable_id, KilnCallFrame* frame, int32_t below_priority,
                                   uint32_t flags);

    /* Runtime state (v1 tail append; check header.size >= offsetof(state) + sizeof(state), resp. tap_state):
     *  - state: the function's KILN_GF_STATE_* (the value info() reports in KilnGameFuncInfo.state); 0
     *    (KILN_GF_STATE_UNRESOLVED) for an unknown stable_id.
     *  - tap_state: the tap's KILN_GF_STATE_* (KilnGameFuncTapInfo.state); 0 for an unknown function or tap index.
     * Any thread, lock-free (no record copy, no lock): RESOLVED or HOOKED means the address is known. */
    uint32_t(KILN_CALL* state)(uint32_t stable_id);
    uint32_t(KILN_CALL* tap_state)(uint32_t stable_id, uint32_t tap_index);

    /* Fast address and direct-call preparation (v1 tail append; check header.size >= offsetof(member) + sizeof(member)):
     *  - address / tap_address: lock-free live address lookup; the address whenever state() / tap_state() is RESOLVED or
     *    HOOKED (as is_resolved() + address_of()), else 0 (unresolved, wrong side, or capability-disabled and not hooked).
     *  - prepare_call: validates owner, stable_id, KILN_GF_MODE_CALL, side, stability, thread, and capability. Returns
     *    KILN_GF_ERR_USE_SLOW_CALL when a fake is active, KILN_GF_CALL_EX_DOWNSTREAM has live downstream subscribers, or
     *    (BYPASS_ALL / empty DOWNSTREAM) other links run behind the entry continuation (call_ex sets their caller to 0).
     *    Otherwise writes the direct target (or entry continuation for BYPASS_ALL / empty DOWNSTREAM) to *out_target,
     *    increments the function's call count, and returns KILN_OK.
     *    KILN_ERR_INTERNAL when Kiln's own checks throw (no call made).
     *  - note_call_fault: records a direct-call fault against stable_id and logs once per target address like call(). */
    uintptr_t(KILN_CALL* address)(uint32_t stable_id);
    uintptr_t(KILN_CALL* tap_address)(uint32_t stable_id, uint32_t tap_index);
    KilnResult(KILN_CALL* prepare_call)(KilnOwner owner, uint32_t stable_id, int32_t below_priority, uint32_t flags,
                                        uintptr_t* out_target);
    void(KILN_CALL* note_call_fault)(uint32_t stable_id, uintptr_t target, unsigned long code);
} KilnGateFunctionsApi;

#ifdef __cplusplus
}
#define KILN_GF_ASSERT static_assert
#else
#define KILN_GF_ASSERT _Static_assert
#endif

KILN_GF_ASSERT(sizeof(KilnGameFuncCall) == 48 && offsetof(KilnGameFuncCall, flags) == 4 &&
               offsetof(KilnGameFuncCall, func_id) == 8 && offsetof(KilnGameFuncCall, pad) == 12 &&
               offsetof(KilnGameFuncCall, frame) == 16 && offsetof(KilnGameFuncCall, caller) == 24 &&
               offsetof(KilnGameFuncCall, handle) == 32 && offsetof(KilnGameFuncCall, reserved) == 40,
               "KilnGameFuncCall v1");

KILN_GF_ASSERT(sizeof(KilnGameFuncInfo) == 416 && offsetof(KilnGameFuncInfo, stable_id) == 4 &&
               offsetof(KilnGameFuncInfo, side) == 8 && offsetof(KilnGameFuncInfo, thread) == 12 &&
               offsetof(KilnGameFuncInfo, stability) == 16 && offsetof(KilnGameFuncInfo, modes) == 20 &&
               offsetof(KilnGameFuncInfo, tap_count) == 24 && offsetof(KilnGameFuncInfo, state) == 28 &&
               offsetof(KilnGameFuncInfo, subscriber_count) == 32 && offsetof(KilnGameFuncInfo, override_count) == 36 &&
               offsetof(KilnGameFuncInfo, conflict_count) == 40 && offsetof(KilnGameFuncInfo, flags) == 44 &&
               offsetof(KilnGameFuncInfo, address) == 48 && offsetof(KilnGameFuncInfo, rva) == 56 &&
               offsetof(KilnGameFuncInfo, id) == 64 && offsetof(KilnGameFuncInfo, symbol) == 160 &&
               offsetof(KilnGameFuncInfo, capability) == 256 && offsetof(KilnGameFuncInfo, display_name) == 320,
               "KilnGameFuncInfo v1");

KILN_GF_ASSERT(sizeof(KilnGameFuncTapInfo) == 288 && offsetof(KilnGameFuncTapInfo, func_id) == 4 &&
               offsetof(KilnGameFuncTapInfo, tap_index) == 8 && offsetof(KilnGameFuncTapInfo, mode) == 12 &&
               offsetof(KilnGameFuncTapInfo, checked) == 16 && offsetof(KilnGameFuncTapInfo, state) == 20 &&
               offsetof(KilnGameFuncTapInfo, subscriber_count) == 24 && offsetof(KilnGameFuncTapInfo, pad) == 28 &&
               offsetof(KilnGameFuncTapInfo, read_mask) == 32 && offsetof(KilnGameFuncTapInfo, write_mask) == 40 &&
               offsetof(KilnGameFuncTapInfo, address) == 48 && offsetof(KilnGameFuncTapInfo, rva) == 56 &&
               offsetof(KilnGameFuncTapInfo, name) == 64 && offsetof(KilnGameFuncTapInfo, symbol) == 128 &&
               offsetof(KilnGameFuncTapInfo, capability) == 224,
               "KilnGameFuncTapInfo v1");

KILN_GF_ASSERT(sizeof(KilnGameFuncSubDesc) == 56 && offsetof(KilnGameFuncSubDesc, func_id) == 4 &&
               offsetof(KilnGameFuncSubDesc, phase) == 8 && offsetof(KilnGameFuncSubDesc, priority) == 12 &&
               offsetof(KilnGameFuncSubDesc, flags) == 16 && offsetof(KilnGameFuncSubDesc, pad) == 20 &&
               offsetof(KilnGameFuncSubDesc, label) == 24 && offsetof(KilnGameFuncSubDesc, destroy_user) == 40 &&
               offsetof(KilnGameFuncSubDesc, on_disabled) == 48,
               "KilnGameFuncSubDesc v1 (+ on_disabled tail)");

KILN_GF_ASSERT(sizeof(KilnGameFuncTapDesc) == 56 && offsetof(KilnGameFuncTapDesc, func_id) == 4 &&
               offsetof(KilnGameFuncTapDesc, tap_index) == 8 && offsetof(KilnGameFuncTapDesc, mode) == 12 &&
               offsetof(KilnGameFuncTapDesc, priority) == 16 && offsetof(KilnGameFuncTapDesc, flags) == 20 &&
               offsetof(KilnGameFuncTapDesc, label) == 24 && offsetof(KilnGameFuncTapDesc, destroy_user) == 40 &&
               offsetof(KilnGameFuncTapDesc, on_disabled) == 48,
               "KilnGameFuncTapDesc v1 (+ on_disabled tail)");

KILN_GF_ASSERT(sizeof(KilnGateFunctionsApi) == 208 && offsetof(KilnGateFunctionsApi, find) == 8 &&
               offsetof(KilnGateFunctionsApi, find_by_symbol) == 16 && offsetof(KilnGateFunctionsApi, info) == 24 &&
               offsetof(KilnGateFunctionsApi, count) == 32 && offsetof(KilnGateFunctionsApi, at) == 40 &&
               offsetof(KilnGateFunctionsApi, tap_info) == 48 && offsetof(KilnGateFunctionsApi, subscribe) == 56 &&
               offsetof(KilnGateFunctionsApi, subscribe_tap) == 64 && offsetof(KilnGateFunctionsApi, unsubscribe) == 72 &&
               offsetof(KilnGateFunctionsApi, revoke_owner) == 80 && offsetof(KilnGateFunctionsApi, call) == 88 &&
               offsetof(KilnGateFunctionsApi, call_original) == 96 && offsetof(KilnGateFunctionsApi, set_fake) == 104 &&
               offsetof(KilnGateFunctionsApi, clear_fake) == 112 &&
               offsetof(KilnGateFunctionsApi, invoke_hook_for_test) == 120 &&
               offsetof(KilnGateFunctionsApi, trigger_tap_for_test) == 128 &&
               offsetof(KilnGateFunctionsApi, resolve_address) == 136 &&
               offsetof(KilnGateFunctionsApi, report_json) == 144 &&
               offsetof(KilnGateFunctionsApi, call_ex) == 152 && offsetof(KilnGateFunctionsApi, state) == 160 &&
               offsetof(KilnGateFunctionsApi, tap_state) == 168 && offsetof(KilnGateFunctionsApi, address) == 176 &&
               offsetof(KilnGateFunctionsApi, tap_address) == 184 &&
               offsetof(KilnGateFunctionsApi, prepare_call) == 192 &&
               offsetof(KilnGateFunctionsApi, note_call_fault) == 200,
               "KilnGateFunctionsApi v1");

#undef KILN_GF_ASSERT
#endif /* KILN_GATE_FUNCTIONS_H */

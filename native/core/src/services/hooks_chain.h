// SPDX-License-Identifier: MIT
// kiln.hooks v2 registry engine: one physical detour per target for every kind of Kiln handler.
//
// This header is internal to kiln-core (the service in hooks.cpp is its only client). hooks_chain.cpp holds the engine,
// hooks_chain_asm.cpp the static machine code it jumps through; the test native/core/tests/hooks_v2_test.cpp builds
// both with a few stubs and runs them under Wine.
//
// Shape of a target (see docs/kiln/services/hooks.md for the user-facing description):
//
//   game call -> [inline hook at the target] -> entry stub -> head cell -> link 1 entry -> ... -> real function
//
//  - The entry stub records the game's return address in a per-thread table (caller()), preserving every register
//    and the flags, then jumps through the head cell.
//  - Every link owns a "next cell" holding the entry of the link after it (or the safetyhook trampoline of the real
//    function when it is the last live one). A raw link's continuation is a 6-byte `jmp [next cell]`; a structured
//    link reaches its continuation from C++; a mid link captures a register context (safetyhook's Context64 layout and
//    trampoline_rsp rules) and continues through the cell.
//  - Adding, ordering and revoking links only rewrites 8-byte cells (atomic on x64). Links, stubs and cells are never
//    freed: a revoked link's continuation keeps forwarding to the next live link, so stale callers stay safe. A
//    revoked link leaves the chain order (map, stats and lookups walk live links only); installing the same handler
//    again on the same target (same kind, user data, owner and label) revives it in its old slot.
//  - A target holds at most one live raw link per handler function: installing it again replaces the earlier link.
#pragma once
#include <atomic>
#include <cstddef>
#include <cstdint>
#include <string>
#include <string_view>
#include <vector>

#include "services/kiln_hooks.h"
#include "hooks_foreign.h"
#include "hooks_timing.h"

namespace kiln::hooks::chain {

enum class Kind : uint8_t { Raw, Structured, V1, Mid, Typed };
const char* kind_name(Kind k);  // "raw" | "structured" | "v1" | "mid" | "typed"

constexpr size_t kMaxTargets = 512;      // distinct hooked addresses (one caller-table slot each)
constexpr size_t kMaxLinks = 1u << 16;   // link slots ever taken (stubs are never freed; revivals reuse a slot)
constexpr size_t kMaxAliases = 32;       // add_alias keys per link
constexpr size_t kMaxSubscriberAccounts = 1u << 14;  // gameFunctions subscriber accounts (subscriber_account) ever made

struct Order {
    int32_t priority = 0;
    bool newest_first = false;  // KILN_HOOK_NEWEST_FIRST: before the other links of this priority, the newest first
    std::string label, before, after;
};

// Dest (where a foreign hook goes) and the analysis behind it: hooks_foreign.h.

// Everything the engine takes from its host. Production wires these to sigdb and the owner registry; the test fakes
// them. All may be null (the feature just reports nothing).
struct Env {
    // Copies n bytes of the exe *file's* code (relocated like the live image) at live address `a`. False when the file
    // view is unusable or `a` is outside .text.
    bool (*file_bytes)(uintptr_t a, uint8_t* out, size_t n) = nullptr;
    std::string (*symbol_at)(uintptr_t a) = nullptr;     // sigdb symbol name of an address ("" = none)
    std::string (*owner_name)(KilnOwner o) = nullptr;     // registry name of an owner
    // False when the owner was revoked (bugs-1206): its installs are refused with KILN_ERR_REVOKED. Asked under the
    // registry mutex, which revoke_owner takes too, so an install racing its owner's revoke either lands before the
    // revoke_owner that follows the revoke (and goes with it) or is refused. Null: every owner counts as alive.
    bool (*owner_alive)(KilnOwner o) = nullptr;
    // True while no world runs in the process (the start, a menu): a checked installation that a thread refuses may wait
    // longer then (hooks_patch_policy.h). Asked before the registry mutex. Null: as if one ran.
    bool (*no_world)() = nullptr;
    uintptr_t image_lo = 0, image_hi = 0;                 // the exe's range: jumps ending outside it are "foreign"
    std::string game_dir;                                 // the game folder (UTF-8): Dest::path is relative to it
    // Who a Kiln patch over [a, a + n) belongs to ("a patch of orchard"), "" when none is. For the reason a wrapped call
    // is refused. Asked before the registry mutex and outside code::registry()'s lock: the host takes its patch mutex.
    std::string (*holder_at)(uintptr_t a, size_t n) = nullptr;
    void (*changed)() = nullptr;                          // links changed (mutex held: only arm a timer)
};

bool init(const Env& env);   // false: no thread-local slot (the engine stays unavailable)
bool ready();

// Entry detours land where a function starts (since 0.2.0-dev.32.15; docs/kiln/services/hooks.md). The host's check is
// asked before an entry link (raw, structured, v1 or typed; never a mid link) on a target inside the exe
// ([Env::image_lo, image_hi)) is written. False = refused: the install returns KILN_ERR_UNAVAILABLE, nothing is
// written, `why` is this thread's entry_refusal() and is logged once per address. `owner` is the link's. Production
// (boot.cpp, after the resolve): sigdb's exception-table check, which also holds the features of the symbol there that
// belong to the owner's definitions (Kiln's, or the fragments a mod loaded). Null (the default): no check. Any thread;
// the check runs outside the registry mutex and may take other locks.
using EntryCheck = bool (*)(KilnOwner owner, uintptr_t target, std::string* why);
void set_entry_check(EntryCheck check);
// Mid-link site contracts (since 0.2.0-dev.32.15; docs/kiln/services/hooks.md): the host's check asked before a mid link
// on a target inside the exe is written, with the same refusal rules as the entry check. Production (boot.cpp): the
// site contracts of the owner's own definitions (sigdb::site_check), which also hold its features of the symbol there.
// Null (the default): no check.
void set_site_check(EntryCheck check);
// Which owners are Kiln's own services; every other one but 0 is a mod or a plugin, whose new mid link is checked once for
// jumps of the game into the bytes it replaces (one warning in kiln.log, never a refusal). Null (the default): not checked.
using OwnOwner = bool (*)(KilnOwner owner);
void set_own_owner(OwnOwner own);
// Why this thread's last install was refused by the entry check, or because its detour would have needed 14 bytes that the
// game jumps into (no free memory near the target); empty when it was not (cleared by every install).
const std::string& entry_refusal();

KilnResult install_raw(KilnOwner owner, uintptr_t target, const Order& order, void* fn, void** original,
                       KilnHandle* out);

// What raw_detour_ex brings (kiln_hooks.h): the mod's own instructions for the call-on path, and how many bytes of the
// target they stand for. `prologue` is a copy, so the caller's memory is never read after the call started.
struct Brought {
    std::vector<uint8_t> prologue;
    size_t replaced = 0;
};
// install_raw with the mod's own first instructions. The replaced bytes must be the exe file's, and the write is always a
// checked one (KILN_HOOKS_ERR_UNCHECKED when a thread stands in them or cannot be checked). A target with a Kiln detour
// already keeps it: nothing is compared or written and the brought bytes are not used. When the last link leaves a target
// with brought bytes, the game's own go back over it. `why` (may be null) gets the reason of a refusal.
KilnResult install_raw_ex(KilnOwner owner, uintptr_t target, const Order& order, void* fn, const Brought& brought,
                          void** original, KilnHandle* out, std::string* why);
KilnResult install_structured(KilnOwner owner, uintptr_t target, const Order& order, uint32_t arg_count,
                              KilnDetourFn2 fn, void* user, KilnHandle* out);
KilnResult install_v1(KilnOwner owner, uintptr_t target, int32_t priority, KilnDetourFn fn, void* user,
                      KilnHandle* out);
KilnResult install_mid(KilnOwner owner, uintptr_t target, const Order& order, KilnMidFn fn, void* user,
                       KilnHandle* out, uint32_t* unchecked = nullptr, bool multiplexed = false,
                       bool gpr_only = false);

// A typed link (dev.28): `fn` gets the call as a KilnCallFrame; `nstack` stack arguments are forwarded to the rest of
// the chain (the caller derived it from the KilnSig and checked the fingerprint).
// `unchecked` (detour_typed_checked): the first detour on the target is written only when every thread could be checked
// and none stands in the bytes, as for install_mid's; *unchecked counts those that could not (0: refused for another
// reason, or installed).
KilnResult install_typed(KilnOwner owner, uintptr_t target, const Order& order, uint32_t nstack, KilnTypedFn fn,
                         void* user, KilnHandle* out, uint32_t sret_size = 0, uint32_t* unchecked = nullptr,
                         bool multiplexed = false);
// Inside a typed handler: runs the rest of the chain once. KILN_ERR_INVALID_ARGUMENT when `frame` is not a handler's.
KilnResult call_original_frame(KilnCallFrame* frame);

uintptr_t call_original2(KilnHookCall2* call);
uintptr_t call_original_v1(KilnHookCall* call);
uintptr_t caller_of(KilnHandle h);
// Fast caller lookup using a pre-resolved target slot (UINT32_MAX if unknown link): avoids per-call handle lookup.
uint32_t target_slot_of(KilnHandle link);
uintptr_t caller_at_slot(uint32_t slot);
// Sets what caller_of reads for `h`'s target on this thread and returns the value it replaced (0 when `h` is no link or
// this thread has no caller table yet: nothing to change then). For a call made straight into a link's continuation,
// past the entry stub that records it (kiln.gate.functions' call_ex); the caller puts the old value back after.
uintptr_t exchange_caller(KilnHandle h, uintptr_t caller);
// Returns a live link's continuation trampoline address (jmp [next cell]), or 0 if invalid, not found, revoked, or a mid link.
// Lock-free and thread-safe (links and stubs are never freed).
uintptr_t continuation_of(KilnHandle link);
// True when a live link's continuation reaches another live link before the original (its next cell is not the
// target's trampoline). Lock-free; a link installed or revoked meanwhile may be seen either way.
bool continuation_has_links(KilnHandle link);

// ---- calls of the game wrapped by name (kiln.gate.functions wrap_call) ----
// One `call rel32` of the exe is led to a chain of raw links that ends at the function the game's call goes to, entered
// at its normal start: its hooks run, and the wrapper called last sees what the game would have got. The chain is
// ordered and revoked as any raw chain is (revoke, revoke_owner, one live link per fn); *original is written before fn
// can be called. The five bytes change once, with every other thread stopped, and come back when the last link
// goes. No register and no stack change between the call and the first link, whose return address is site + 5.
// A Kiln detour on the same five bytes (a tap) and a wrapped call both work, whichever comes first.
//
// KILN_ERR_UNAVAILABLE and `why`: the file has no such call, something else changed it, or it could not be written.
KilnResult install_call(KilnOwner owner, uintptr_t site, uintptr_t callee, const Order& order, void* fn,
                        void** original, KilnHandle* out, std::string* why);
// Why install_call on this place would be refused now; "" when it would not. Changes nothing.
std::string call_blocker(uintptr_t site, uintptr_t callee);
// The live links of a wrapped call in chain order.
std::vector<KilnHandle> call_chain_of(uintptr_t site);

// ---- several places written together (patch groups; the groups themselves are hooks.cpp's) ----
struct CodeSpan {
    uintptr_t address = 0;
    const uint8_t* bytes = nullptr;
    size_t size = 0;
};
struct SpanWrite {
    bool written = false;         // every span, or none
    bool protect_failed = false;  // a span's page could not be made writable (nothing written)
    uint32_t inside = 0;          // threads standing strictly inside a span
    uint32_t unchecked = 0;       // threads that could not be stopped or read (a list that failed counts as one)
    double stopped_ms = 0;
};
// Writes every span with all other threads stopped, or none: not while a thread stands strictly inside one (a span's
// first byte is fine), nor while a thread cannot be checked (`even_unchecked`: written then). The caller holds its own
// writer lock and code::registry()'s, merges spans that touch, and logs; nothing is logged here.
SpanWrite write_spans_stopped(const CodeSpan* spans, size_t count, bool even_unchecked);
// Clears [address, address + size) of the detours no link uses any more: the exe file's bytes go back (one stop of the
// other threads for each), and the next hook there writes its detour again. Returns the detour that stays, as
// "rva 0x... (<owners of its links>)"; "" when none does. Takes the chain mutex and code::registry()'s lock: call it with
// neither held, and before the patch mutex.
std::string take_off_idle(uintptr_t address, size_t size);

// True when `h` is a link handle (revoke() of a patch handle is the caller's business).
bool is_link_handle(KilnHandle h);
KilnResult revoke(KilnHandle h);
size_t revoke_owner(KilnOwner owner);  // returns the number of links removed
// Reversible pause for hot-reloading native mods: moves `owner`'s links out of chain order without waiting for in-flight
// calls or taking detours off; resume_owner restores them on rollback; commit_suspended_owner permanently retires them.
size_t suspend_owner(KilnOwner owner);
size_t resume_owner(KilnOwner owner);
size_t commit_suspended_owner(KilnOwner owner);

// Another owner name the link answers to in other links' (and its own) before/after, besides its owner's: matched like
// an owner name (the kind prefix and ".dll" optional, '-' = '.'). kiln.gate.functions gives its multiplexer link (owner
// 0, one per cataloged function or tap) the names of the Kiln services subscribed there, so a link that orders itself
// after "kiln.chat" still runs after kiln.chat's handlers. An alias stays for the link's life; the chain is re-sorted
// (cells rewritten, as an install does) only when the new name changes the order. A link is still never ordered against
// itself or another link of its owner. KILN_OK (also when it already answers to the name),
// KILN_ERR_NOT_FOUND (no such live link), KILN_ERR_INVALID_ARGUMENT (empty name), KILN_ERR_UNAVAILABLE (kMaxAliases).
KilnResult add_alias(KilnHandle link, std::string_view owner_name);

struct Stats {
    uint32_t targets = 0, detour_targets = 0, mid_targets = 0, links = 0, raw_links = 0;
    uint32_t foreign_before = 0, foreign_over = 0;   // another module's hook (not Kiln's own kiln-*.dll)
    uint32_t own_before = 0, own_over = 0;           // a Kiln module's own safetyhook hook on a registry target
    uint64_t detour_calls = 0, mid_calls = 0;        // summed from the per-thread tables
    uint32_t links_used = 0, links_cap = 0;          // link slots taken / kMaxLinks
    uint32_t targets_cap = 0;                        // kMaxTargets
};
Stats stats();

// Per-step numeric snapshot (no registry lock); only a slow worst step (> 25 ms) or the once-a-minute window line
// resolves target/mod names under the registry mutex. Global counters include concurrent handlers on worker/world
// threads during the wall-time interval.
void timing_snapshot(timing::Snapshot& out);
std::vector<timing::SlowHook> slow_handlers(const timing::Snapshot& before, float step_ms);
timing::WindowHooks window_handlers(timing::Snapshot& before);
// A gameFunctions subscriber's own account on the target of `link` (the multiplexer's entry or tap link). That link is
// owner 0 ("kiln"), so without these the per-minute totals and slowHooks blamed every subscriber's time on Kiln. Keyed
// by (target, owner name) as a link's account is by (target, owner), named by the target's symbol (else `label`) and
// the owner, kept for the process. Null for an unknown link or a full account table: that time stays on the link.
timing::Counter* subscriber_account(KilnHandle link, std::string_view owner_name, std::string_view label);
// Times one subscriber call on `account` (null: not timed). Nested under the multiplexer link's timer, which is paused
// meanwhile; paused in turn while the subscriber's call_original runs the rest of the chain and the game's function.
class SubscriberTimer {
public:
    struct alignas(8) Storage {
        unsigned char bytes[64];
    };
    explicit SubscriberTimer(timing::Counter* account);
    ~SubscriberTimer();
    SubscriberTimer(const SubscriberTimer&) = delete;
    SubscriberTimer& operator=(const SubscriberTimer&) = delete;
private:
    Storage storage_;
    void* scope_ = nullptr;
};

// ---- foreign hooks ----
// Follows a jump written over `at`: `bytes` are the 16 bytes found there. Pure analysis; reads memory it follows
// through guarded copies.
Dest analyze(uintptr_t at, const uint8_t* bytes);
// Takes the links that faulted and were disabled out of their chains (they already forward; this saves the hop), and gives
// back the wrapped calls without a wrapper whose bytes could not go back when the last one left.
void sweep();
// The first-world check has run: hooks.json says so ("worldChecked").
void note_world_checked();
// Re-reads every target's first bytes; records (and logs) the ones another module hooked over. Never unhooks.
// Returns the number of targets currently hooked over.
size_t check_foreign();

// A sigdb symbol whose live bytes differed from the exe file's before Kiln hooked (hooks.json "foreign").
struct ForeignSym {
    std::string symbol;
    uintptr_t rva = 0;
    Dest dest;
};

// ---- what is hooked ----
// A copy of one target's state for the map writer and for core code that reasons about overlaps (WP-G1).
struct TargetInfo {
    struct LinkRow {
        std::string owner, label;
        Kind kind = Kind::Raw;
        int32_t priority = 0;
        std::vector<std::string> aliases;  // add_alias (hooks.json "aliases")
        std::string own_prologue;          // raw_detour_ex: "used" | "unused"; "" when it brought none
    };
    uintptr_t address = 0, rva = 0;   // rva: 0 for a target in another module
    std::string module;               // a target inside another module (open_module): its file name; "" in the exe
    uintptr_t offset = 0;             // ... and the target's offset from that module's base
    std::string path;                 // ... and its file (module_place.h), as foreign-hook records give it
    std::string symbol;               // sigdb name of the address ("" = none)
    std::string label;                // symbol, else the first link's label, else "rva 0x..."
    std::vector<LinkRow> links;       // live links in chain order (the first one runs first)
    bool has_before = false, has_over = false;
    // the detour runs instructions a mod brought (raw_detour_ex): whose, how many, and how many bytes they stand for
    std::string prologue_owner;
    size_t prologue_len = 0, replaced_len = 0;
    Dest before;                      // a foreign hook was on the function when Kiln hooked it
    Dest over;                        // a foreign hook was found on top of Kiln's detour at the last check
};
std::vector<TargetInfo> targets();

// The wrapped calls (install_call) that are wrapped now, or whose bytes are still changed.
struct CallRow {
    uintptr_t address = 0, rva = 0, callee_rva = 0;
    std::string symbol;                     // sigdb name of the call's place ("" = none)
    std::vector<TargetInfo::LinkRow> links; // live links in chain order
    bool changed = false;                   // the call's bytes are Kiln's (under a later hook's jump, too)
    bool through_hook = false;              // a Kiln detour sits on the call
    bool has_over = false;
    Dest over;                              // another module's change on top, found at the last check
};
std::vector<CallRow> wrapped_calls();

// ---- the hook map ----
// Extensions append sections to the document (WP-G1: "overlaps", "rules"). Called with the registry mutex NOT held,
// in registration order, after the base sections are built.
using MapExtension = void (*)(void* json /* nlohmann::json* */, const char* phase);
void add_map_extension(MapExtension fn);
std::string map_text(const std::vector<ForeignSym>& foreign, const char* phase);

// sigdb's names may have changed (core resolve, a fragment loaded or unloaded): targets look their symbol up again.
void refresh_symbols();

// For tests: number of link slots taken, per-thread caller tables allocated, and a link's continuation / entry
// addresses.
size_t link_count();
size_t code_bytes_used();  // stub memory taken from the arena
size_t thread_tables();
struct LinkInfo {
    bool live = false;
    Kind kind = Kind::Raw;
    uintptr_t entry = 0, cont = 0;
    uintptr_t target = 0;
    std::string owner, label;
    int32_t priority = 0;
};
bool link_info(KilnHandle h, LinkInfo* out);
// The live links of a target in chain order (handles), for tests and the map.
std::vector<KilnHandle> chain_of(uintptr_t target);

}  // namespace kiln::hooks::chain

// Called from the static machine code (hooks_chain_asm.cpp); defined in hooks_chain.cpp.
extern "C" {
void* kiln_hk_alloc_block(void);
uintptr_t kiln_hk_structured_dispatch(const uintptr_t* regs, const uintptr_t* stack, void* link);
void kiln_hk_mid_dispatch(void* regs, void* link);
void kiln_hk_typed_dispatch(KilnCallFrame* frame, void* link);
// The machine code itself (hooks_chain_asm.cpp).
void kiln_hk_slow(void);
void kiln_hk_structured(void);
void kiln_hk_mid(void);
void kiln_hk_mid_gpr(void);
void kiln_hk_typed(void);
// Calls fn with the frame's argument registers and nstack stack arguments; stores rax and xmm0 in the frame.
void kiln_hk_call_frame(void* fn, KilnCallFrame* frame, uint64_t nstack);
void kiln_hk_call_frame0(void* fn, KilnCallFrame* frame);
}

// SPDX-License-Identifier: MIT
// gate: binder raw (the Native tier's seam: kiln.hooks' memory members' bodies, hooks_gate.cpp's back-end)
// kiln.hooks as seen from the rest of kiln-core (boot.cpp, other core services). Plugins use the C table instead
// (abi/services/kiln_hooks.h).
#pragma once
#include <cstddef>
#include <cstdint>
#include <string>
#include <string_view>
#include <vector>

#include "../hooks_protect_internal.h"
#include "hooks_chain.h"
#include "services/kiln_gate_functions.h"

namespace kiln::hooks {

// A snapshot of every hooked address with its links and the foreign hooks found on it (what hooks.json lists).
inline std::vector<chain::TargetInfo> hooked_targets() { return chain::targets(); }

// Reversible pause for hot-reloading native mods: detours, wrapped calls, byte patches and patch groups of `owner`.
// suspend_owner never waits for in-flight hook calls; resume_owner restores on rollback; commit_suspended_owner finalises.
size_t suspend_owner(KilnOwner owner);
// Lend paused patch bytes to this candidate only, once all the old groups are off.
bool allow_replacement(KilnOwner owner, KilnOwner candidate);
size_t resume_owner(KilnOwner owner);
size_t commit_suspended_owner(KilnOwner owner);


// Makes the registry usable now (idempotent). The service's init() calls it; core code that hooks before services start
// (tick.cpp) calls it first, then places links with chain::install_raw / install_mid / install_structured (owner 0 is
// "kiln"). False when the image is unusable or no thread-local slot is left: hook with safetyhook then, or not at all.
bool ensure_ready();

// Early plugins (kiln_plugin_early) run before the services start. serve_early() makes kiln.hooks answer api->service() for
// them already (the registry only; init() still runs at svc::init_all). withdraw_early() undoes that when the start turns
// out to be safe idle. Links early plugins placed stay either way.
bool serve_early();
void withdraw_early();

// Boot end, after every plugin and native mod started: checks nothing hooked over Kiln's detours, writes
// <kiln>/state/hooks.json (phase "boot") and logs the summary. No-op when the registry never started (safe idle;
// a safe idle start where early plugins placed links still writes the map).
void boot_complete();

// Writes hooks.json now (phase is recorded in the file). The first world and link changes write it on their own.
void write_map(const char* phase);

// Asks for a debounced rewrite (at most once per second) after boot_complete.
void mark_map_dirty();

// Appends sections to hooks.json ("overlaps", "rules"). `json` is a nlohmann::ordered_json*; the callback runs without
// the registry lock, after the base sections are built. Register once, before boot_complete() writes the first file
// (core boot code, service init); call write_map("...") yourself if you register later.
void add_map_extension(void (*fn)(void* json, const char* phase));

// kiln.internal.hooks v1 (hooks_protect_internal.h; hooks_protect.cpp): the code ranges Kiln's own services protect for
// their engine calls. api.cpp serves it through the services' KilnApi only.
const KilnHooksInternalApi* internal_table();

// ---- the Native tier (dev.32 round 3, the Gate: DESIGN 5.1, owner decision D7) ----
// kiln.hooks' memory members answer through the Native tier, hooks_gate.cpp in kiln-core: a write or patch lands when it
// is made (as before the Gate) and becomes its owner's raw entry in kiln.gate, a read is a Gate raw view. hooks_gate.cpp
// sets it when it starts; a build that links kiln.hooks without it (host tests, a plugin's test exe) keeps the members'
// behaviour from before the Gate. Every member is set.
struct NativeTier {
    // read / write: `caller` is the return address of an old member's caller (it names the module: the old read and
    // write take no owner), nullptr for read_owned / write_owned (`owner` set)
    KilnResult (*read)(const void* caller, KilnOwner owner, uintptr_t addr, void* dst, size_t n);
    KilnResult (*write)(const void* caller, KilnOwner owner, uintptr_t addr, const void* src, size_t n);
    // a patch landed (the patch member): the owner's raw entry
    void (*patched)(KilnOwner owner, uintptr_t addr, const uint8_t* original, const uint8_t* installed, size_t n, KilnHandle h);
    // a patch was restored ("unpatched": unpatch or revoke; "restored": revoke_owner, or its owner retired)
    void (*restored)(KilnHandle h, const char* outcome);
    // kiln.hooks' init and boot end: registers the back-end with kiln.gate once it runs (false: not yet)
    bool (*start)();
    // note_owned (G5b): bytes the caller already wrote, the owner's raw entry (nothing is written); before/after are the
    // caller's buffers (copied guarded), n 1..4096, removal checked by the caller
    KilnResult (*noted)(KilnOwner owner, uintptr_t addr, const void* before, const void* after, size_t n, uint32_t removal,
                        KilnStr source);
    // G14 (D13): a module outside Kiln hooks a game function Kiln hooks (the hook check after boot and at the first world):
    // another loader or a DLL mod installed beside Kiln, which kiln.gate's report lists under loaders[] as an outside,
    // best-effort row. module: its file name; detail: one sentence. Null: nothing is told (a build of kiln.hooks alone).
    void (*outside)(const char* module, const char* detail);
};
void set_native_tier(const NativeTier* tier);

// The memory members' bodies, before the Gate (the Native tier's back-end calls them):
//  - copy_bytes: an SEH-guarded copy of game memory;
//  - write_bytes: write's (the code lock, a protected range refused with KILN_ERR_UNAVAILABLE, the page unprotected for
//    the copy; KILN_ERR_NOT_FOUND when it faulted). requester: the owner refusals are counted for (0: none);
//    before, if provided, receives the bytes under the same code lock (empty if unreadable);
//  - patch_bytes: patch's (its handle in *out, the bytes it replaced in *original); via_gate: made by kiln.gate's raw tier,
//    restored by restore_gate_patches when its owner retires;
//  - unpatch_bytes: unpatch's; outcome ("unpatched", "restored") is told to the Native tier (nullptr: nothing told);
//  - restore_gate_patches: restores every via_gate patch of the owner (its retire), tells the Native tier; how many;
//  - code_changes_generation, code_changes: Kiln's own changes to the exe's code (every detour and patch recorded in
//    hooks_code.h's registry) for a hosted runtime that compares the code with the exe file (hosted ShroudForge, through
//    compat's OriginalCodeApi v3; the list format and the generation's rule: Registry::code_changes, changes). The
//    generation takes no lock; the list takes the code lock and may throw std::bad_alloc.
bool copy_bytes(void* dst, uintptr_t src, size_t n);
KilnResult write_bytes(uintptr_t addr, const void* src, size_t n, KilnOwner requester, std::string* before = nullptr);
KilnResult patch_bytes(KilnOwner owner, uintptr_t addr, const void* bytes, size_t n, KilnHandle* out, bool via_gate,
                       std::vector<uint8_t>* original);
KilnResult unpatch_bytes(KilnHandle h, const char* outcome);
size_t restore_gate_patches(KilnOwner owner);
uint64_t code_changes_generation();
size_t code_changes(uint8_t* out, size_t capacity, uint64_t* generation);

// The Native tier's back-end pieces (hooks_gate.cpp): the class of [a, a + n) (KILN_GATE_RAW_*, the most restrictive class
// of the regions it spans), and a "sym:<name>[+|-<offset>]:<bytes>" ref's address and length (false: no such symbol or a
// malformed ref)
uint32_t raw_classify(uintptr_t a, size_t n);
bool raw_symbol_ref(std::string_view ref, uintptr_t* address, size_t* n);
// the module table's live tombstones (module-unload: a module unloaded, no module loaded over its range since); for
// hooks_gate_test's benchmark
size_t module_tombstones();
// KilnApi's advanced members (api.cpp) answered by the Native tier: the same answers as before the Gate, counted per
// calling module (`caller`: the member's return address) in hooks.json "nativeTier"
KilnResult native_symbol(const void* caller, std::string_view name, uintptr_t* out);
KilnResult native_constant(const void* caller, std::string_view name, int64_t* out);
uintptr_t native_singleton(const void* caller, uintptr_t world, std::string_view name);
uintptr_t native_server_world(const void* caller);
uintptr_t native_world(const void* caller, uint32_t kind);  // KilnApi.world, kiln.client client_world
// api.cpp's loader: a kiln/services DLL of this build (internal access granted) is Kiln's own binder code: its kiln.hooks
// reads and writes keep the plain bodies (no raw entry, no view)
void native_own_module(uintptr_t module_base);

// SEH-guarded leaf wrappers for kiln.gate.functions (hooks_seh.cpp).
namespace seh {
bool call_gf_sub(KilnGameFuncFn fn, KilnGameFuncCall* call, void* user, volatile const bool* in_original = nullptr);
bool call_gf_tap(KilnGameTapFn fn, KilnRegisters* regs, uintptr_t caller, void* user);
unsigned long last_gf_fault_code();  // of the last fault call_gf_sub / call_gf_tap / call_gf_frame caught on this thread
bool call_gf_frame(void* fn, KilnCallFrame* frame, uint64_t nstack);
}  // namespace seh

}  // namespace kiln::hooks

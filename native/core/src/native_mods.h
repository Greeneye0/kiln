// SPDX-License-Identifier: MIT
// Native mods (abi/kiln_native.h, schema/native.schema.json, docs/kiln/native-mods.md): DLL mods described by a
// native.json, loaded with LoadLibrary at their phase. Sources: the profile's "native" entries, then the drop-in
// folder kiln/native/<folder>/ (LEGACY or dropins incl. native). The player's switches: <configDir>/native.json.
//   dllmain  the proxy loaded them after the build decision (kiln/chain.ini [profile]); the core only reports KilnBootInfo.chain
//   early    first in kiln_boot, after paths, log, kiln.json and the profile; runs in safe idle too
//   boot     after Kiln's service DLLs and plugins; runs without hooks too
//   world    at the first world start (server world on a server, client world on a client); needs hooks
// Within a phase: requires + after/before edges, the managed resolver's rules (cycles fail together), ties by id.
// A drop-in whose id the profile also lists is skipped (the profile wins). kiln.json native.policy (always | verified-only | never) gates every load. Never FreeLibrary.
// State: <kiln>/state/native.json, rewritten after each phase.
#pragma once
#include <string>
#include <vector>

#include "common.h"
#include "services/kiln_native_reload.h"

namespace kiln::native_mods {

// Reads every native.json and the user state, resolves, reports dllmain results. `verified`: the build record says
// verified (the actual build record); before sigdb, after the build policy decision.
void discover(bool verified);
void run_early();
// Start first-pass waits on a separate worker.
void start_deferred();
// After every plugin on_ready returns, release absent/failed/idle hosts.
void plugins_ready();
void run_boot();
// Hooks on: subscribes to the first world start (phase world). Hooks off: world mods become "skipped".
void arm_world(bool hooks);

// chain.ini [late] (dev.21): the chain entries the proxy checked but left to the core (KILN_CHAIN_LATE). run_late() loads them
// in the proxy's list order after Kiln's plugins, native boot mods and the managed host started (also in safe idle: they
// are the player's own chain DLLs). A dllmain native mod whose DLL is late finishes loading here; a DLL whose native mod
// is disabled, on the wrong side or refused by the policy is not loaded, and one that another loader started first is
// reported as such ([late] had no effect). Reported in state/native.json "chain.late" and boot.json chain[] (the final
// status, "late": true). Once; a no-op without late entries. Its name is in kiln.log and progress.json before a DLL starts.
void run_late();
// `fn(user)` once at run_late()'s end (kiln.internal.boot after_late, boot_internal.h). False, and never called, when no late
// entry waits for run_late().
bool after_late(void (*fn)(void*), void* user);

struct LateRow {
    size_t chain_index = 0;       // position in the proxy's chain list (kiln::boot_info().chain)
    std::string path;             // the proxy's canonical path, UTF-8
    std::string source;           // chain | emf | profile
    // pending | loaded | failed | missing | duplicate | skipped (its native mod is not loadable) | already-loaded
    // (chain_status.h kLateAlreadyLoaded: the DLL was in the process before the late phase, [late] had no effect)
    std::string status = "pending";
    std::string note;             // why, for skipped and already-loaded
    int32_t error = 0;
    double ms = -1;
    int order = 0;                // 1-based load order
};
std::vector<LateRow> late_rows();

// The id of the dllmain native mod one of whose DLLs is chain entry `index` (kiln::boot_info().chain, a chain.ini
// [profile] entry), matched as when the proxy's results are read; empty for none. For the compat report (dev.29 `before`
// rules); reads no more than the mods' paths. Valid after discover().
std::string dllmain_mod_of(size_t index);

// A dllmain native mod whose DLL the proxy loaded before kiln-core started (chain.ini [profile], not deferred). Switching
// such a mod off in the profile (a compat rule, native.json, a profile entry) cannot stop it any more. Valid after discover().
bool loaded_by_proxy(const std::string& mod_id);

struct Summary {
    int loaded = 0, failed = 0, pending = 0;
};
Summary summary();

// Answers KilnApi.engine_host: whether a qualifying native mod hosts `engine` this start (decided in discover(),
// before plugins' on_ready). Strings written into `out` stay valid for the life of the process.
KilnResult engine_host(std::string_view engine, KilnEngineHostInfo* out);

// kiln.native.reload v1 (abi/services/kiln_native_reload.h): live reads, safe-point hot reload and trigger polling.
const KilnNativeReloadApi* reload_table();

}  // namespace kiln::native_mods

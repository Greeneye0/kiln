// SPDX-License-Identifier: MIT
// gate: binder hooks (behaviour, D7: where a hook sits in kiln.hooks' chain; no game data)
// gate: raw-function dynamic Greeneye mod detour chain placement wired into kiln.gate.functions overlap map
// Greeneye's hooks at a function's start are raw links in kiln.hooks' chain (hot.cpp ChainHook; docs/kiln/engines/greeneye.md
// "Kiln's hook chain"): whether a link may take a new target slot, and the link itself. Header-only: the host tests run it.
#pragma once

#include <cstddef>
#include <cstdint>
#include <string>

#include "../../compat/game_functions_compat.h"
#include "kiln_hook.hpp"

namespace kgreeneye {

// Target slots (of kiln.hooks' 512) kept for Kiln's own hooks, which are placed as the game runs: once fewer than this many
// are free, a Greeneye hook on a function no Kiln detour is on yet keeps Greeneye's own jump.
constexpr uint32_t kChainReserve = 128;

// May a link on `target` take a target slot? A function Kiln already hooks takes none (code_state: MANAGED). When the
// registry does not say how many are used, it decides itself.
inline bool ChainRoom(const KilnHooksApi* h, uintptr_t target, const char** why) {
    KilnHooksStats st{};
    st.size = sizeof st;
    if (!h->stats || h->stats(&st) != KILN_OK || !st.targets_cap || st.targets + kChainReserve < st.targets_cap) return true;
    uint32_t state = 0;
    uint64_t generation = 0;
    if (h->header.size >= offsetof(KilnHooksApi, code_state) + sizeof(h->code_state) && h->code_state &&
        h->code_state(target, 16, &state, &generation) == KILN_OK && state == KILN_CODE_MANAGED)
        return true;
    *why = st.targets >= st.targets_cap ? "kiln.hooks has no free target slot"
                                        : "the last target slots of kiln.hooks are kept for Kiln's own hooks";
    return false;
}

// A raw link of `owner` on `target`, `fn` its entry: priority 1 and newest first, as every hosted engine's mod links (kiln-emf,
// kiln-shroudtopia), so a mod's detour runs before Kiln's own links (priority 0) and the newest first. *original is written
// before the link can be reached (raw_detour). Not KILN_OK: *why says why Greeneye's own jump is used instead.
inline KilnResult PlaceLink(const KilnHooksApi* h, KilnOwner owner, const std::string& mod_id, uintptr_t target, void* fn,
                            void** original, KilnHandle* link, const char** why, const KilnApi* api = nullptr,
                            const KilnGateFunctionsApi* gf = nullptr) {
    *why = "kiln.hooks v2 is not available";
    if (!h || !h->raw_detour || !ChainRoom(h, target, why)) return KILN_ERR_UNAVAILABLE;
    const std::string label = "greeneye:" + (mod_id.empty() ? std::string("loader") : mod_id);
    KilnHookOrder order{};
    order.size = sizeof order;
    order.priority = 1;
    order.label = KilnStr{label.data(), label.size()};
    order.flags = KILN_HOOK_NEWEST_FIRST;
    const KilnResult rc = h->raw_detour(owner, target, &order, fn, original, link);
    if (rc == KILN_OK && gf) kcompat::gf::log_overlap_if_registered(api, owner, gf, "greeneye", target, label.c_str());
    *why = rc == KILN_OK ? "" : rc == KILN_ERR_REVOKED ? "the mod's owner was revoked"
                                : "kiln.hooks refused it (protected code, no free link slot, or its entry check)";
    return rc;
}

// redirectCall where a Kiln hook holds the call's bytes (hot.cpp HeldCall; kiln.hooks redirect_call). A core without the
// member has no way to do it: the call is the plugin's own to patch or refuse, as before.
inline KilnResult RedirectHeld(const KilnHooksApi* h, KilnOwner owner, uintptr_t site, uintptr_t from, uintptr_t to,
                               uintptr_t* now) {
    if (now) *now = 0;
    if (!h || h->header.size < offsetof(KilnHooksApi, redirect_call) + sizeof(h->redirect_call) || !h->redirect_call)
        return KILN_ERR_NOT_FOUND;
    return h->redirect_call(owner, site, from, to, now);
}

}  // namespace kgreeneye

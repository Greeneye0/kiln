// SPDX-License-Identifier: MIT
// gate: binder hooks (behaviour, D7: where a hook sits in kiln.hooks' chain; no game data)
// gate: raw-function Greeneye raw entry links and exact site lookup of call_at's sigdb symbols for wrap_call
// Greeneye's hooks at a function's start are raw links in kiln.hooks' chain (hot.cpp ChainHook; docs/kiln/engines/greeneye.md
// "Kiln's hook chain"): whether a link may take a new target slot, and the link itself. Header-only: the host tests run it.
#pragma once

#include <cstddef>
#include <cstdint>
#include <cstring>
#include <map>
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

// Both kinds of link run outside Kiln's services (priority 0), newest mod first.
inline KilnHookOrder LinkOrder(const std::string& label) {
    KilnHookOrder order{};
    order.size = sizeof order;
    order.priority = 1;
    order.label = KilnStr{label.data(), label.size()};
    order.flags = KILN_HOOK_NEWEST_FIRST;
    return order;
}

// A raw link of `owner` on `target`. *original is written before the link can be reached (raw_detour).
inline KilnResult PlaceLink(const KilnHooksApi* h, KilnOwner owner, const std::string& mod_id, uintptr_t target, void* fn,
                            void** original, KilnHandle* link, const char** why, const KilnApi* api = nullptr,
                            const KilnGateFunctionsApi* gf = nullptr) {
    *why = "kiln.hooks v2 is not available";
    if (!h || !h->raw_detour || !h->revoke || !ChainRoom(h, target, why)) return KILN_ERR_UNAVAILABLE;
    const std::string label = "greeneye:" + (mod_id.empty() ? std::string("loader") : mod_id);
    const auto order = LinkOrder(label);
    const KilnResult rc = h->raw_detour(owner, target, &order, fn, original, link);
    if (rc == KILN_OK && gf) kcompat::gf::log_overlap_if_registered(api, owner, gf, "greeneye", target, label.c_str());
    *why = rc == KILN_OK ? "" : rc == KILN_ERR_REVOKED ? "the mod's owner was revoked"
                                : "kiln.hooks refused it (protected code, no free link slot, or its entry check)";
    return rc;
}

// resolve_address describes function entries, taps and nearby offsets. Only the call's own symbol
// identifies the instruction, including when Kiln has already moved it for a tap. Index names once,
// on the first redirect. Availability can change and is checked again by wrap_call at installation.
inline std::map<uintptr_t, std::string> CallNames(const KilnApi* api, const KilnGateFunctionsApi* gf) {
    std::map<uintptr_t, std::string> names;
    if (!api || !api->symbol || !gf->count || !gf->at || !gf->call_at) return names;
    const uint32_t count = gf->count();
    for (uint32_t i = 0; i < count; ++i) {
        KilnGameFuncInfo fn{};
        fn.size = sizeof fn;
        if (gf->at(i, &fn) != KILN_OK) continue;
        for (uint32_t j = 0;; ++j) {
            KilnGameCallPointInfo call{};
            call.size = sizeof call;
            if (gf->call_at(fn.stable_id, j, &call) != KILN_OK) break;
            if (call.size < sizeof call || !call.symbol[0] || !call.name[0]) continue;
            uintptr_t site = 0;
            if (api->symbol({call.symbol, std::strlen(call.symbol)}, &site) == KILN_OK && site) {
                if (call.available) names[site] = call.name;
                else names.try_emplace(site, call.name);
            }
        }
    }
    return names;
}

inline KilnResult PlaceCall(const KilnGateFunctionsApi* gf, KilnOwner owner, const std::string& id,
                            const std::string& name, void* fn, void** original, KilnHandle* link, std::string& why) {
    const KilnStr call{name.data(), name.size()};
    const std::string label = "greeneye:" + id + " " + name;
    const auto order = LinkOrder(label);
    const KilnResult rc = gf->wrap_call(owner, call, &order, fn, original, link);
    if (rc != KILN_OK && rc != KILN_ERR_REVOKED) {
        KilnGameCallPointInfo info{};
        info.size = sizeof info;
        why = "wrap_call refused (result " + std::to_string(rc) + ")";
        if (gf->find_call && gf->find_call(call, &info) == KILN_OK && info.reason[0])
            why += ": " + std::string(info.reason);
    }
    return rc;
}

}  // namespace kgreeneye

// SPDX-License-Identifier: MIT
// localUi's Gate actions of v1-gate-local (schema/registry/localUi.json), header only so the host tests run them on the
// real Gate core:
//  - gemForge: the calling mod's Gem Forge sockets (kiln.ui.values gemforge_sockets, as Kiln.Abilities' Gems.AllowSockets):
//    its mask of item categories replaces its last one, 0 takes it back; the receipt has the effective extra mask. Sources,
//    payers and linked stock stay code (a server's offer, never a Gate request);
//  - provider: the calling mod's own live provider removed by its registration handle, through Kiln.Ui's Dispose
//    (ui_values_gate.h; Kiln.Ui binds its disposer through kiln.internal.ui.values.host). The handle is decimal text: a
//    UiValueRegistration.Handle is 64 bits, more than a JSON number keeps.
// Every refusal comes before anything changed.
#pragma once

#include <cstdint>
#include <string>
#include <string_view>

#include "../gate_actions.h"
#include "ui_values_gate.h"

namespace kiln::uivalues::gateact {

namespace act = kiln::gate::actions;

// the service behind the handlers (production: kiln.ui.values' own functions; the tests: fakes)
struct Service {
    KilnResult (*sockets_set)(KilnOwner owner, uint32_t mask) = nullptr;
    uint32_t (*sockets_effective)() = nullptr;
    GateRemove (*remove)(KilnOwner requester, KilnHandle handle) = nullptr;
};

// "18446744073709551615": decimal digits only, nothing else, never 0, no overflow
inline bool handle_from_text(std::string_view s, KilnHandle* out) {
    if (s.empty() || s.size() > 20) return false;
    uint64_t v = 0;
    for (const char ch : s) {
        if (ch < '0' || ch > '9') return false;
        const uint64_t d = static_cast<uint64_t>(ch - '0');
        if (v > (UINT64_MAX - d) / 10) return false;
        v = v * 10 + d;
    }
    if (!v) return false;
    *out = v;
    return true;
}

inline void gem_forge(void* user, act::Call& c) {
    const auto* s = static_cast<const Service*>(user);
    if (!c.args.has("categories"))
        return c.refuse("gate:range: gemForge: \"categories\" is needed (bit 1 << Kiln.ItemCategory for each, 0..13; 0 takes the "
                        "calling mod's back)");
    const uint32_t mask = static_cast<uint32_t>(c.args.integer("categories"));
    const KilnResult rc = s && s->sockets_set ? s->sockets_set(c.w.owner, mask) : KILN_ERR_UNAVAILABLE;
    switch (rc) {
        case KILN_OK: break;
        case KILN_ERR_REVOKED: return c.drop("gate:revoked: its owner was revoked");
        case KILN_ERR_INVALID_ARGUMENT: return c.refuse("gate:range: gemForge: \"categories\" takes bits 0..13 only");
        case KILN_ERR_UNAVAILABLE:
            return c.refuse("gate:unavailable: gemForge: the Gem Forge's sockets are off here (row gems.sockets: a server, this "
                            "game build, or its hooks)");
        default: return c.refuse("gate:refused: gemForge: kiln.ui.values answered " + std::to_string(rc));
    }
    const uint32_t effective = s->sockets_effective ? s->sockets_effective() : 0;
    c.applied("{\"categories\":" + std::to_string(mask) + ",\"effective\":" + std::to_string(effective) + "}");
}

inline void remove_provider(void* user, act::Call& c) {
    const auto* s = static_cast<const Service*>(user);
    const std::string text = c.args.text("handle");
    if (!c.args.has("handle"))
        return c.refuse("gate:range: provider: \"handle\" is needed (UiValueRegistration.Handle as decimal text)");
    KilnHandle h = 0;
    if (!handle_from_text(text, &h))
        return c.refuse("gate:range: provider: \"handle\" is UiValueRegistration.Handle as decimal text (digits only, not 0)");
    switch (s && s->remove ? s->remove(c.w.owner, h) : GateRemove::NoDisposer) {
        case GateRemove::Removed: return c.applied("{\"removed\":true}");
        case GateRemove::NotFound:
            return c.refuse("gate:refused: provider: no live UI provider has that handle (removed already, or not a kiln.ui.values "
                            "registration)");
        case GateRemove::NotOwn: return c.refuse("gate:refused: provider: that UI provider is another mod's");
        case GateRemove::NoDisposer:
            return c.refuse("gate:refused: provider: Kiln.Ui registered no provider in this game, so none of its registrations has "
                            "that handle (a native plugin's own registration is disposed where it was made): nothing changed");
        case GateRemove::Unbridged:
            return c.refuse("gate:refused: provider: Kiln.Ui keeps no registration of that handle it disposes here (only Ui.Values' "
                            "and Ui.Tooltip's providers; a slot or Gem Forge observer, a tint, a chest button or a native plugin's "
                            "own registration is disposed where it was made): nothing changed");
        case GateRemove::Faulted: return c.refuse("gate:refused: provider: Kiln.Ui's disposal faulted (kiln.log has why)");
        case GateRemove::Kept:
            return c.refuse("gate:refused: provider: Kiln.Ui disposed the registration but kiln.ui.values still has its provider");
        case GateRemove::Raced:
            return c.refuse("gate:refused: provider: it was removed meanwhile (its Dispose, its mod's unload or its faults)");
    }
    c.refuse("gate:refused: provider: not removed");
}

}  // namespace kiln::uivalues::gateact

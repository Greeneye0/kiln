// SPDX-License-Identifier: MIT
// The far lights share a VfxResource. Route the pair through the same stack as a request by id.
#pragma once
#include "../../core/src/services/client_gate.h"
#include "services/kiln_vfx.h"

namespace kui {
inline constexpr uint8_t kFarLights[16] = {
    // kiln-game-value: kept: a content GUID: asset identity (the VfxResource both far lights share), looked up in the running game
    0xd6, 0xa0, 0x6e, 0x82, 0x81, 0x21, 0xea, 0x4f, 0x8a, 0xba, 0x34, 0x91, 0xcd, 0x40, 0xc3, 0x9d
};

inline bool light_table(const KilnVfxApi* v) {
    return v && v->header.size >= offsetof(KilnVfxApi, clear_culling) + sizeof(v->clear_culling);
}
inline KilnResult gate_light_read(const KilnVfxApi* v, uint32_t field, KilnContentValue* out) {
    if (!light_table(v) || !v->get_culling) return KILN_ERR_UNAVAILABLE;
    KilnVfxCullingInfo s{};
    s.size = sizeof s;
    const auto rc = v->get_culling(0, kFarLights, &s);
    if (rc != KILN_OK) return rc;
    *out = kiln::clientgate::vflt(field == 2 ? s.shown.min_m : s.shown.max_m);
    return KILN_OK;
}
inline void gate_set_light(void* context, kiln::gate::actions::Call& c) {
    const auto* v = static_cast<const KilnVfxApi*>(context);
    const auto lo = c.args.number("min"), hi = c.args.number("max");
    if (lo > hi) return c.refuse("gate:range: the start of the light fade must not exceed the end");
    if (!light_table(v) || !v->set_culling ||
        v->set_culling(c.w.owner, kFarLights, static_cast<float>(lo), static_cast<float>(hi)) != KILN_OK)
        return c.refuse("gate:unavailable: the renderer cannot set the distance for far lights");
    c.applied(kiln::clientgate::receipt("queued", true));
}
inline void gate_clear_light(void* context, kiln::gate::actions::Call& c) {
    const auto* v = static_cast<const KilnVfxApi*>(context);
    if (!light_table(v) || !v->clear_culling)
        return c.refuse("gate:unavailable: this version of kiln.vfx has no draw distance control");
    const auto rc = v->clear_culling(c.w.owner, kFarLights);
    if (rc != KILN_OK && rc != KILN_ERR_NOT_FOUND) return c.refuse("gate:refused: cannot release light reach");
    c.applied(kiln::clientgate::receipt("cleared", rc == KILN_OK));
}
}  // namespace kui

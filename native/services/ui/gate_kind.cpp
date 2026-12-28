// SPDX-License-Identifier: MIT
// kiln.ui's client-owned kind on the Gate (lane G15; DESIGN 2.6, owner decision 12): localRender
// (schema/registry/localRender.json), what Kiln draws over or into this client's frames. Its views: the outlines drawn,
// whether Kiln's overlay has the input, and the second views of the world. Its actions for Kiln.Gate, under the calling mod's
// owner at the client turn: outline (kiln.render's outline of an entity in the game's own highlight) and clearOutlines. The
// old kiln.render outline members keep their immediate behaviour and record each call with the Gate under its caller (a
// removal under the outline's owner);
// Kiln's own lines in the game's menus and popups (the menu footer, the Kiln page, the popups, the scrolling pause menu)
// are recorded once each, under kiln.ui, when they go in (gameUi; a request for them is refused in plain words,
// gate_game_ui.h). No game memory here: outline.cpp and game.cpp touch it.
#include <windows.h>

#include <mutex>
#include <string>
#include <unordered_map>

#include "../../core/src/gate_schema.g.h"
#include "../../core/src/services/client_gate.h"
#include "gate_game_ui.h"
#include "gate_light_reach.h"
#include "second_view.h"
#include "ui.h"
#include "view_room.h"

namespace kui {
namespace {

namespace cg = kiln::clientgate;
namespace gs = kiln::gate::schema;

std::mutex g_owners_mu;  // a leaf
std::unordered_map<KilnHandle, KilnOwner> g_owner_of;  // outlines made through the table: whose (bounded by live requests)

const KilnApi* g_light_api = nullptr;
// kiln.vfx can register after kiln.ui. Resolve it only on a read or a request.
const KilnVfxApi* light_api() {
    return static_cast<const KilnVfxApi*>(g_light_api->service(cg::str(KILN_VFX_SERVICE), KILN_VFX_VERSION));
}

KilnResult KILN_CALL gate_read(void*, uint32_t field, const KilnGateKey&, KilnContentValue* out) {
    if (field == 2 || field == 3) return gate_light_read(light_api(), field, out);
    if (field == 1) return *out = cg::vbool(capturing()), KILN_OK;  // overlayOpen
    if (field == 4 || field == 5) {  // views.requested, views.room (view_room.h)
        KilnRenderViews v{};
        v.size = sizeof v;
        if (wview::query(&v) != KILN_OK) return KILN_ERR_UNAVAILABLE;
        return *out = cg::vint(field == 4 ? v.requested : v.room), KILN_OK;
    }
    if (field >= 6 && field <= 9) {  // views.open, views.live, views.objects and views.actors
        uint32_t counts[4]{};
        wview::views_count(counts, counts + 1, counts + 2, counts + 3);
        return *out = cg::vint(counts[field - 6]), KILN_OK;
    }
    if (field != 0) return KILN_ERR_INVALID_ARGUMENT;
    KilnRenderOutlineStatus st{};
    st.size = sizeof st;
    if (outline_status(&st) != KILN_OK) return KILN_ERR_UNAVAILABLE;
    *out = cg::vint(st.requests);  // outlines
    return KILN_OK;
}

cg::Kind& kind() {
    static cg::Kind k = [] {
        cg::Callbacks cb;
        cb.read = &gate_read;
        return cg::Kind(gs::kLocalRenderRegistry, gs::kLocalRenderFields, gs::kLocalRenderFieldCount, gs::kLocalRenderActions,
                        gs::kLocalRenderActionCount, gs::kLocalRenderKey, KILN_WORLD_CLIENT, gs::kLocalRenderSide, cb,
                        KILN_GATE_KIND_NO_SAVE | KILN_GATE_KIND_READ_ANY_THREAD);
    }();
    return k;
}

void remember(KilnHandle h, KilnOwner owner) {
    std::lock_guard l(g_owners_mu);
    if (g_owner_of.size() >= 65536) g_owner_of.clear();  // bounded: removals of forgotten ones go under kiln.ui
    g_owner_of[h] = owner;
}
KilnOwner forget(KilnHandle h) {
    std::lock_guard l(g_owners_mu);
    auto it = g_owner_of.find(h);
    if (it == g_owner_of.end()) return 0;
    const KilnOwner o = it->second;
    g_owner_of.erase(it);
    return o;
}

void gate_outline(void*, kiln::gate::actions::Call& c) {
    KilnRenderOutline o{};
    o.size = sizeof o;
    o.rgba = static_cast<uint32_t>(c.args.integer("rgba", 0));
    if ((o.rgba & 0xffu) == 0) return c.refuse("gate:range: outline: \"rgba\"'s alpha (its low byte) is 0");
    o.priority = static_cast<int32_t>(c.args.integer("priority", 0));
    o.duration_ms = static_cast<uint32_t>(c.args.integer("durationMs", 0));
    KilnHandle h = 0;
    const KilnResult rc = outline_add(c.w.owner, static_cast<KilnEntity>(c.args.integer("entity", 0)), &o, &h);
    if (rc != KILN_OK) return c.refuse(rc == KILN_ERR_UNAVAILABLE ? "gate:unavailable: outlines are off on this build or by the player's setting"
                                                                  : "gate:range: kiln.render refused the outline (" + std::to_string(rc) + ")");
    remember(h, c.w.owner);
    c.after = cg::vint(static_cast<int64_t>(h));
    c.applied(cg::receipt("outline", static_cast<int64_t>(h)));
}
void gate_clear(void*, kiln::gate::actions::Call& c) {
    const KilnResult rc = outline_clear(c.w.owner);
    if (rc != KILN_OK) return c.refuse("gate:unavailable: kiln.render took no clear (" + std::to_string(rc) + ")");
    c.applied(cg::receipt("cleared", true));
}

}  // namespace

void gate_attach(const KilnApi* api, KilnOwner owner) {
    cg::Kind& k = kind();
    k.table().on(gs::kLocalRenderActOutline, &gate_outline, nullptr);
    k.table().on(gs::kLocalRenderActClearOutlines, &gate_clear, nullptr);
    k.table().on(gs::kLocalRenderActGameUi, &gate_game_ui_request, nullptr);
    g_light_api = api;
    k.table().on(gs::kLocalRenderActSetLightReach, [](void*, kiln::gate::actions::Call& c) {
        gate_set_light(const_cast<KilnVfxApi*>(light_api()), c);
    }, nullptr);
    k.table().on(gs::kLocalRenderActClearLightReach, [](void*, kiln::gate::actions::Call& c) {
        gate_clear_light(const_cast<KilnVfxApi*>(light_api()), c);
    }, nullptr);
    const auto* gate = static_cast<const KilnGateInternalApi*>(api->service(cg::str(KILN_GATE_INTERNAL_SERVICE), KILN_GATE_INTERNAL_VERSION));
    const auto* acts = static_cast<const KilnGateActionsInternalApi*>(
        api->service(cg::str(KILN_GATE_ACTIONS_INTERNAL_SERVICE), KILN_GATE_ACTIONS_INTERNAL_VERSION));
    std::string why;
    if (k.attach(gate, acts, owner, &why)) logf(KILN_LOG_INFO, "ui: localRender is a client-owned kind of the Gate%s%s", why.empty() ? "" : ": ", why.c_str());
    else logf(KILN_LOG_INFO, "ui: not on the Gate (%s)", why.c_str());
}

void gate_game_ui(const char* what) { kind().noted(0, gs::kLocalRenderActGameUi, cg::world_key(), what); }

KilnResult KILN_CALL gate_outline_add(KilnOwner owner, KilnEntity entity, const KilnRenderOutline* opts, KilnHandle* out) {
    const KilnResult rc = outline_add(owner, entity, opts, out);
    if (rc == KILN_OK && out) {
        remember(*out, owner);
        kind().noted(owner, gs::kLocalRenderActOutline, cg::world_key(), "kiln.render outline", {}, cg::receipt("outline", static_cast<int64_t>(*out)));
    } else {
        kind().noted(owner, gs::kLocalRenderActOutline, cg::world_key(), "kiln.render outline", {}, {}, KILN_GATE_REFUSED,
                     "gate:refused: kiln.render refused the outline (" + std::to_string(rc) + ")");
    }
    return rc;
}
KilnResult KILN_CALL gate_outline_remove(KilnHandle handle) {
    const KilnResult rc = outline_remove(handle);
    const KilnOwner owner = forget(handle);
    if (rc == KILN_OK) kind().noted(owner, gs::kLocalRenderActClearOutlines, cg::world_key(), "kiln.render outline_remove", {}, cg::receipt("cleared", true));
    return rc;
}
KilnResult KILN_CALL gate_outline_clear(KilnOwner owner) {
    const KilnResult rc = outline_clear(owner);
    if (rc == KILN_OK) kind().noted(owner, gs::kLocalRenderActClearOutlines, cg::world_key(), "kiln.render outline_clear", {}, cg::receipt("cleared", true));
    return rc;
}

}  // namespace kui

// SPDX-License-Identifier: MIT
// kiln.client's client-owned kind on the Gate (lane G15; DESIGN 2.6, owner decision 12), in kiln-core: localPlayer
// (schema/registry/localPlayer.json). Its views: the local player's entity and the client session (kiln.client's state),
// the game's crosshair trace (kiln.client.crosshair's newest sample). Its actions: build, one building action through the
// local player's own input path (kiln.client building input, for Kiln.Gate under the calling mod's owner at the client
// turn; the server still checks it as the player's own input), and input (one step of game input through
// kiln.client.game_input's plays under the calling mod's owner, answered when the game decided it: client_gate_input.h;
// the old repeats, holds and players are recorded with their mod). kiln.client's table keeps its immediate behaviour and records each building request and game input
// repeat with the Gate under its caller. A game client's only (kiln.client starts nothing of this on a server); the kind
// registers when the Gate's tables are up (kiln.client's start, then again at a client world's start). On a dedicated server
// kiln.client names the six client-owned kinds no server service registers (client_gate_server.h), so that a server mod's
// write and a client's request of one are refused gate:client_owned like localCamera's.
// No game memory here: client.cpp, client_input.cpp and the crosshair and game input services touch it.
#include <atomic>
#include <mutex>
#include <string>

#include "../gate_schema.g.h"
#include "../log.h"
#include "../registry.h"
#include "client_gate.h"
#include "client_gate_build.h"
#include "client_gate_input.h"
#include "client_gate_server.h"
#include "gate_host.h"
#include "service.h"
#include "services/kiln_client.h"
#include "services/kiln_client_crosshair.h"

namespace kiln::clientgate {
namespace {

namespace gs = kiln::gate::schema;

std::atomic<KilnOwner> g_owner{0};

KilnOwner owner() {
    KilnOwner o = g_owner.load();
    if (!o) {
        static std::mutex mu;
        std::lock_guard l(mu);
        o = g_owner.load();
        if (!o) g_owner.store(o = reg::owner_create("kiln.client"));
    }
    return o;
}

const KilnClientApi* client() { return static_cast<const KilnClientApi*>(svc::find(KILN_CLIENT_SERVICE, KILN_CLIENT_VERSION)); }

KilnResult KILN_CALL player_read(void*, uint32_t field, const KilnGateKey&, KilnContentValue* out) {
    if (field < 2) {
        const KilnClientApi* c = client();
        KilnClientState st{};
        st.size = sizeof st;
        if (!c || c->state(&st) != KILN_OK) return KILN_ERR_UNAVAILABLE;
        *out = vint(field == 0 ? st.local_player : st.client_session);  // entity, session
        return KILN_OK;
    }
    const auto* x = static_cast<const KilnClientCrosshairApi*>(svc::find(KILN_CLIENT_CROSSHAIR_SERVICE, KILN_CLIENT_CROSSHAIR_VERSION));
    KilnCrosshairHit h{};
    h.size = sizeof h;
    uint32_t why = 0;
    if (!x || x->get(&h, &why) != KILN_OK) return KILN_ERR_UNAVAILABLE;
    const bool fresh = why == KILN_CROSSHAIR_REASON_NONE && (h.flags & KILN_CROSSHAIR_HIT);
    switch (field) {
    case 2: *out = vbool(fresh); return KILN_OK;                                                            // crosshair.hit
    case 3: *out = vint(fresh && (h.flags & KILN_CROSSHAIR_ENTITY) ? h.entity : 0); return KILN_OK;          // crosshair.entity
    case 4: *out = vflt(fresh && (h.flags & KILN_CROSSHAIR_DISTANCE) ? h.distance : 0.0); return KILN_OK;    // crosshair.distance
    case 5: case 6: case 7:                                                                                  // crosshair.x, .y, .z
        *out = vflt(fresh && (h.flags & KILN_CROSSHAIR_POSITION) ? h.position[field - 5] : 0.0);
        return KILN_OK;
    default: return KILN_ERR_INVALID_ARGUMENT;
    }
}

Kind& kind() {
    static Kind k = [] {
        Callbacks cb;
        cb.read = &player_read;
        return Kind(gs::kLocalPlayerRegistry, gs::kLocalPlayerFields, gs::kLocalPlayerFieldCount, gs::kLocalPlayerActions,
                    gs::kLocalPlayerActionCount, gs::kLocalPlayerKey, KILN_WORLD_CLIENT, gs::kLocalPlayerSide, cb,
                    KILN_GATE_KIND_NO_SAVE | KILN_GATE_KIND_READ_ANY_THREAD);
    }();
    return k;
}

void build(void*, kiln::gate::actions::Call& c) {
    const KilnClientApi* cl = client();
    KilnClientState st{};
    st.size = sizeof st;
    if (!cl || cl->header.size < offsetof(KilnClientApi, building_input_cancel) + sizeof(void*) || cl->state(&st) != KILN_OK || !st.local_player)
        return c.refuse("gate:unavailable: no local player in a client world now");
    KilnBuildingInput in{};
    std::string why;
    if (!build_from_args(c.args, st.local_player, &in, &why)) return c.refuse(why);
    uint32_t id = 0;
    const KilnResult rc = cl->building_input_submit(c.w.owner, st.client_session, &in, &id);
    if (rc != KILN_OK)
        return c.refuse(rc == KILN_CLIENT_ERR_BUILDING_BUSY ? "gate:refused: another building request is queued or pressed"
                        : rc == KILN_ERR_UNAVAILABLE      ? "gate:unavailable: building input is off on this build (client.building_input)"
                                                          : "gate:range: kiln.client refused the building request (" + std::to_string(rc) + ")");
    c.after = vint(id);
    c.applied(receipt("request", static_cast<int64_t>(id)));
}

// localPlayer.input's binder (v1-gate-local): kiln.client.game_input's plays under the requesting mod's owner
input::Plays& plays() {
    static input::Plays p({&game_input_play, &game_input_play_step, &game_input_unsubscribe, &reg::owner_alive}, &kind().table(),
                          &kiln::gate::table_internal);
    return p;
}

}  // namespace

// kiln.client's start and each client world's start: registers localPlayer once the Gate's tables are up
void client_gate_start() {
    if (kind().attached()) return;
    const KilnGateInternalApi* gate = kiln::gate::table_internal();
    if (!gate) return;
    const KilnOwner o = owner();
    kind().table().on(gs::kLocalPlayerActBuild, &build, nullptr);
    kind().table().on(gs::kLocalPlayerActInput, &input::Plays::handler, &plays());
    const auto* acts = static_cast<const KilnGateActionsInternalApi*>(svc::find(KILN_GATE_ACTIONS_INTERNAL_SERVICE, KILN_GATE_ACTIONS_INTERNAL_VERSION));
    std::string why;
    if (kind().attach(gate, acts, o, &why)) KLOG_I("client: localPlayer is a client-owned kind of the Gate");
    else KLOG_W("client: not on the Gate (%s)", why.c_str());
}

// a dedicated server (kiln.client's start, then each server world's start until the Gate's tables are up): the stand-ins
void client_gate_server_start() {
    static ServerStandIns stand;
    static std::atomic<bool> done{false};
    if (done.load(std::memory_order_acquire)) return;
    const KilnGateInternalApi* gate = kiln::gate::table_internal();
    if (!gate) return;
    static std::mutex mu;
    std::lock_guard l(mu);
    if (done.load(std::memory_order_relaxed)) return;
    const auto* acts = static_cast<const KilnGateActionsInternalApi*>(svc::find(KILN_GATE_ACTIONS_INTERNAL_SERVICE, KILN_GATE_ACTIONS_INTERNAL_VERSION));
    const uint32_t n = stand.attach(KILN_SIDE_SERVER, gate, acts, owner());
    done.store(true, std::memory_order_release);
    KLOG_I("client: %u of %u client-owned kinds that no service of a dedicated server registers are named on its Gate (refused gate:client_owned)",
           n, ServerStandIns::kCount);
}

// a revoked owner (kiln.client.game_input's owner-retiring, before its plays end without a done)
void client_gate_input_owner_gone(KilnOwner owner) { plays().owner_gone(owner); }

// an old call kiln.client performed for owner: action 0 build, 1 input
void client_gate_noted(KilnOwner owner, uint32_t action, const char* source, KilnResult rc, uint32_t request) {
    client_gate_start();
    if (!kind().attached()) return;
    const uint32_t act = action == 0 ? gs::kLocalPlayerActBuild : gs::kLocalPlayerActInput;
    if (rc == KILN_OK) kind().noted(owner, act, world_key(), source, {}, request ? receipt("request", static_cast<int64_t>(request)) : std::string());
    else kind().noted(owner, act, world_key(), source, {}, {}, KILN_GATE_REFUSED, "gate:refused: kiln.client answered " + std::to_string(rc));
}

}  // namespace kiln::clientgate

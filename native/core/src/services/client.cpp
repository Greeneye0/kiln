// SPDX-License-Identifier: MIT
// gate: binder localPlayer (the game client's world session, local player, input writer and game input kiln.client
// reads and emits through the local player's own input path: the client-owned kind localPlayer,
// schema/registry/localPlayer.json; DESIGN 8.1 G15)
// kiln.client: side, session state and the local player for mods; the client world's tick and task queue.
// The Gate (lane G15): kiln.client is the binder of the client-owned kind localPlayer (client_gate_kinds.cpp); its building
// requests are recorded with the Gate under their caller.
// The local player: the client world's "LocalPlayerData" singleton holds the local player's entity id at
// client.local_player.entity (EMF ENGINE_MAP 1.5: isLocalPlayer(id, lpd) = *(u32*)(lpd+4) == id; re-derived for the
// client build in docs/re/client.md). Read on the main thread at each client-world Pre and cached for any thread; it is
// also the local input selection (client_input.h).
// The building input members are client_building_input.cpp's; this file gives them the
// live facts and the world and owner ends, and their producer: the local input observation (client_input.h) as one
// kiln.hooks mid link at the sigdb point client/InputObserved, bound with the build's layout. The link goes in at the
// first submit (client_building_input.h, the lazy producer), never at the start: a game without a mod that builds never
// has it. A held client gate row (native/core/gates) would still keep it out entirely.
#include <atomic>
#include <chrono>
#include <mutex>
#include <string>

#include "../api.h"
#include "../gates.h"
#include "../guard.h"
#include "../image.h"
#include "../log.h"
#include "../registry.h"
#include "../sigdb.h"
#include "../tick.h"
#include "../worldinfo.h"
#include "client_aim.h"
#include "client_building_input.h"
#include "client_gate_build.h"
#include "client_input.h"
#include "client_state.h"
#include "game_functions/client.g.h"
#include "game_functions_host.h"
#include "hooks_internal.h"
#include "kiln_game_enum.hpp"
#include "services/kiln_client.h"
#include "services/kiln_hooks.h"
#include "service.h"

namespace kiln {
namespace {

int64_t g_lpd_entity = -1;               // offset of the entity id in LocalPlayerData; -1 = unknown
std::atomic<uint32_t> g_local{0};        // cached local player entity
uintptr_t g_lpd_world = 0, g_lpd = 0;    // main thread
bool g_lpd_logged = false;

uint32_t live_client_session() {
    KilnSessionInfo s{};
    s.size = sizeof s;
    if (tick::session(&s) != KILN_OK) return 0;  // Kiln cannot tell after a tick fault: no live client session
    const bool in_game = s.state == KILN_SESSION_HOST || s.state == KILN_SESSION_REMOTE;
    return in_game && s.worlds[KILN_WORLD_CLIENT] ? s.sessions[KILN_WORLD_CLIENT] : 0;
}

void KILN_CALL on_client_pre(const KilnTickInfo*, void*) {
    const uintptr_t world = worldinfo::world(KILN_WORLD_CLIENT);
    if (world != g_lpd_world) {
        g_lpd_world = world;
        g_lpd = world ? worldinfo::singleton(world, "LocalPlayerData") : 0;
        if (!g_lpd_logged || !g_lpd) {
            g_lpd_logged = true;
            KLOG_I("client: LocalPlayerData in client world 0x%llx: %s", static_cast<unsigned long long>(world),
                   g_lpd ? "found" : "not found");
        }
    }
    uint32_t id = 0;
    if (g_lpd && !guard::copy(&id, g_lpd + static_cast<uintptr_t>(g_lpd_entity), sizeof id)) id = 0;
    if (id != g_local.load(std::memory_order_relaxed)) {
        g_local.store(id, std::memory_order_release);
        KLOG_I("client: local player entity %u", id);
    }
    client_input::publish(id, id ? live_client_session() : 0);
}

void KILN_CALL on_world(const KilnWorldEvent* ev, void*) {
    if (ev->kind == KILN_WORLD_CLIENT && ev->event == KILN_WORLD_STARTED) clientgate::client_gate_start();  // the Gate's localPlayer
    if (ev->kind == KILN_WORLD_CLIENT && ev->event == KILN_WORLD_STOPPING) {
        g_local.store(0, std::memory_order_release);
        g_lpd_world = g_lpd = 0;  // main thread: the client world is destroyed there
        client_input::publish(0, 0);
        building_input::session_ended(ev->session);
        client_aim::session_ended();  // the records went with the world: nothing is written back
    }
}

void KILN_CALL on_owner_retiring(KilnOwner owner, void*) { building_input::owner_gone(owner); }

// ---- the building input producer: the local input observation ----
constexpr const char* kBuildingCap = "client.building_input";
constexpr const char* kObservation = "client.input_observation";
client_input::Site g_site{};

namespace gf = gate::functions;

struct ClientInputSub {
    gf::Subscription input_observed;
};
ClientInputSub& client_input_sub() {
    static auto* s = new ClientInputSub();
    return *s;
}

// The player's own cursor's verdict in the record (sigdb client.cursor_verdict; docs/re/client.md, "The cursor's verdict"):
// optional to building input. Without it a mod's placement keeps the player's verdict (positions only, as before
// 0.2.0-dev.32.2); read_layout says why here (nullptr: the layout has the verdict words).
constexpr const char* kVerdict = "client.cursor_verdict";
const char* g_verdict_why = "kiln.client has not started";

// The layout the producer writes and the place the version is read, from client.input_observation's constants (the
// build's PlayerInputType numbers and its ClientPlayerInput size are kiln.types', checked at the first request:
// building_input::resolve_names). nullptr when every one resolved, else the reason. The verdict words (cursor_flags) and
// the bits the build's server merges (verdict) are filled when client.cursor_verdict resolved, else 0 with g_verdict_why.
const char* read_layout(building_input::Layout* l) {
    struct Want {
        const char* name;
        int64_t* out;
    };
    int64_t v[6] = {};
    const Want want[] = {
        {"client/input.world", &v[0]}, {"client/input.step", &v[1]},   {"client/cpi.cursor", &v[2]},
        {"client/cpi.digital", &v[3]}, {"client/cpi.create", &v[4]},   {"client/cpi.stock", &v[5]},
    };
    for (const Want& w : want)
        if (!sigdb::constant(w.name, w.out) || *w.out < 0 || *w.out > 0x7ffffff0)
            return "a client.input_observation layout constant did not resolve";
    g_site = {static_cast<uint32_t>(v[0]), static_cast<uint32_t>(v[1])};
    // The two verdict words (cursorInput.primaryFlags, secondaryFlags at +4): over neither the two transforms nor
    // digitalInput; and the bits the hosted server merges from them (its test of bit 0, then bt of three captured bits).
    int64_t flags = 0, normal = -1, disable = -1, occupied = -1;
    if (!sigdb::feature(kVerdict) || !sigdb::constant("client/cpi.cursor_flags", &flags) ||
        !sigdb::constant("client/verdict.merge_normal", &normal) || !sigdb::constant("client/verdict.merge_disable", &disable) ||
        !sigdb::constant("client/verdict.merge_occupied", &occupied)) {
        flags = 0;
        g_verdict_why = "sigdb client.cursor_verdict (the player's own cursor verdict in ClientPlayerInput and the "
                        "server's merge of its four bits) is not resolved on this game build";
    } else if (flags < 1 || (flags + 8 > v[2] && flags < v[2] + 112) || (flags + 8 > v[3] && flags < v[3] + 8) ||
               normal < 1 || normal > 31 || disable < 1 || disable > 31 || occupied < 1 || occupied > 31) {
        flags = 0;
        g_verdict_why = "a client.cursor_verdict constant is outside its type (the verdict words over the cursor transforms "
                        "or digitalInput, or a merged bit above 31)";
    } else {
        g_verdict_why = nullptr;
    }
    *l = {};
    l->cursor = static_cast<uint32_t>(v[2]);
    l->digital = static_cast<uint32_t>(v[3]);
    l->create = static_cast<uint32_t>(v[4]);
    l->stock = static_cast<uint32_t>(v[5]);
    l->cursor_flags = static_cast<uint32_t>(flags);
    l->verdict = flags ? 1u | 1u << normal | 1u << disable | 1u << occupied : 0;
    return nullptr;
}

uintptr_t g_observation = 0;           // client/InputObserved, when the build has it (ready_observation)
const char* g_observation_why = "kiln.client has not started";  // observation_ready()'s reason while 0
building_input::Layout g_layout_ready{};  // the build's layout, read at the start

// The observation link, shared by building input and game input (client_input.h): installed once, at the first need of
// either. A checked installation: when it is the first link on the instruction (kiln.rules' camera check, at the same
// instruction, may already have placed the detour; then only kiln.hooks' cells change), the detour is written with
// every other thread stopped and checked to stand outside the replaced bytes, and refused, nothing written, when any
// thread could not be checked. Its handler reads registers only, so kiln.rules' link sees them unchanged before and after.
std::mutex g_link_mu;
client_input::Link g_link = client_input::Link::Again;  // Again: not installed (yet); under g_link_mu
bool g_link_tried = false;
// The link's priority on the tap: -1, below kiln.rules' read-only camera check (priority 0 on the same tap, rules.cpp
// "rules/client.CameraInput"). The Gate runs a tap's observers by priority, highest first (then subscription order), so
// the check always reads the game's own input camera, before the aim consumer (kiln.internal.client.aim) writes it,
// whichever of the two subscribed first. Nothing else observes this tap.
constexpr int32_t kInputObservedPriority = -1;

// Once (observation_ready(), from whichever service starts first): whether the build has the observation point and the
// local player can be known. Reads sigdb itself, so it does not depend on the order the services start in.
std::once_flag g_observation_once;
void ready_observation() {
    uintptr_t site = 0;
    int64_t lpd = -1;
    if (!hooks_enabled()) {
        g_observation_why = "hooks are off (safe idle)";
    } else if (!sigdb::feature("client.local_player") || !sigdb::feature("singletons") ||
               !sigdb::constant("client.local_player.entity", &lpd) || lpd < 0) {
        g_observation_why = "the local player is not known on this game build (sigdb client.local_player)";
    } else if (!sigdb::feature(kObservation) || !sigdb::symbol("client/InputObserved", &site) || !site) {
        g_observation_why = "sigdb client.input_observation (the local input writer's observation point) is not resolved "
                            "on this game build";
    } else {
        int64_t world = -1, step = -1;
        if (!sigdb::constant("client/input.world", &world) || world < 0 || world > 0xff ||
            !sigdb::constant("client/input.step", &step) || step < 0 || step > 0x7ffffff0) {
            g_observation_why = "a client.input_observation constant (the client world's pointer or its step) did not "
                                "resolve";
            return;
        }
        g_site = {static_cast<uint32_t>(world), static_cast<uint32_t>(step)};  // the visit's own reads, for every consumer
        g_observation = site;
        g_observation_why = nullptr;
    }
}

}  // namespace

namespace client_input {

bool observation_ready(const char** why) {
    std::call_once(g_observation_once, &ready_observation);
    if (g_observation) return true;
    if (why) *why = g_observation_why;
    return false;
}

Link ensure_link(const char** why) {
    std::call_once(g_observation_once, &ready_observation);
    std::lock_guard lock(g_link_mu);
    if (g_link != Link::Again && g_link_tried) {
        if (g_link == Link::Failed && why) *why = "hooking the local input observation point failed (kiln.log says why)";
        return g_link;
    }
    if (!g_observation) {
        if (why) *why = g_observation_why;
        return Link::Failed;
    }
    g_link_tried = true;
    const KilnGateFunctionsApi* gf_api = gate::game_functions::table();
    // At client/InputObserved (the local input writer, after it filled the ClientPlayerInput): frameBase (rbp) = the
    // client game's input object, playerInput (r14) = the ClientPlayerInput, worldCtx (rbx low32) = its entity.
    gf::Subscription sub = gf_api
        ? gf::client::inputWriter::tap_inputObserved::observe(
              gf_api, 0,
              [](const gf::client::inputWriter::tap_inputObserved::Event& ev) {
                  client_input::visit(
                      reinterpret_cast<uintptr_t>(ev.frameBase),
                      reinterpret_cast<uintptr_t>(ev.playerInput),
                      static_cast<KilnEntity>(reinterpret_cast<uintptr_t>(ev.worldCtx) & 0xffffffffu),
                      g_site);
              },
              kInputObservedPriority, 0, "kiln.client/InputObserved", &aim_disabled)
        : gf::Subscription{};
    const KilnResult rc = sub.status();
    if (rc == static_cast<KilnResult>(KILN_HOOKS_ERR_UNCHECKED)) {
        // nothing written: kiln.hooks could not check every thread (it names them above); a later request tries again
        KLOG_W("client: hooking the local input observation point (client/InputObserved) was refused: thread(s) "
               "could not be checked; a later request tries again");
        if (why) *why = "hooking the local input observation point was refused: threads that could not be checked "
                        "(kiln.log says which)";
        g_link = Link::Again;
        return g_link;
    }
    if (!sub) {
        KLOG_E("client: hooking the local input observation point (client/InputObserved) failed (%d); building input and "
               "game input stay off until the game restarts", rc);
        if (why) *why = "hooking the local input observation point failed (kiln.log says why)";
        g_link = Link::Failed;
        return g_link;
    }
    client_input_sub().input_observed = std::move(sub);
    KLOG_I("client: the local input observation point is hooked (+0x%llx)",
           static_cast<unsigned long long>(g_observation - image().base));
    g_link = Link::Bound;
    return g_link;
}

}  // namespace client_input

namespace {

// The lazy building input producer's installer: the first submit's thread, under building_input's install mutex (once
// at a time; a refusal for threads that could not be checked is tried again by later submits, up to
// building_input::kInstallAttempts, any other failure is final). The observation link may already be in (game input).
building_input::Install install_producer(building_input::Layout* layout, const char** why) {
    // The build's PlayerInputType and CursorFlag numbers by name (kiln.types loads after kiln.client: read here, at the
    // first request, never at the start), before anything is hooked.
    building_input::Layout names = g_layout_ready;
    std::string missing;
    const char* verdict_why = nullptr;
    if (const char* bad = building_input::resolve_names(game_enum::types(api()), &names, &missing, &verdict_why)) {
        KLOG_W("client: building input stays off: %s%s%s", bad, missing.empty() ? "" : "; missing: ", missing.c_str());
        *why = bad;
        return building_input::Install::Failed;
    }
    KLOG_I("client: building input: PlayerInputType MainhandAction %u, SecondaryBuildingAction %u, ContextualAction %u, "
           "ContextualAction_Hold %u, BuildingUndo %u; verdict bits 0x%x%s%s%s%s",
           static_cast<unsigned>(names.mainhand), static_cast<unsigned>(names.secondary),
           static_cast<unsigned>(names.contextual), static_cast<unsigned>(names.contextual_hold),
           static_cast<unsigned>(names.undo), names.verdict, verdict_why ? " (the player's own kept: " : "",
           verdict_why ? verdict_why : "", verdict_why ? ")" : "", missing.empty() ? "" : (" missing: " + missing).c_str());
    switch (client_input::ensure_link(why)) {
        case client_input::Link::Again:
            if (!*why || !**why)
                *why = "hooking the local input observation point was refused on every attempt: threads that could not "
                       "be checked (kiln.log says which)";
            return building_input::Install::Again;
        case client_input::Link::Failed:
            return building_input::Install::Failed;
        case client_input::Link::Bound:
            break;
    }
    *layout = names;
    KLOG_I("client: building input bound at its first request (observation +0x%llx; cursorInput %u, digitalInput %u, "
           "createBuildingItemAction %u, buildingStockCycleAction %u; undo bit %u; cursor verdict %u%s)",
           static_cast<unsigned long long>(g_observation - image().base), layout->cursor, layout->digital,
           layout->create, layout->stock, static_cast<unsigned>(layout->undo), layout->cursor_flags,
           layout->cursor_flags ? "" : ", the player's own kept");
    return building_input::Install::Bound;
}

// Once, from init() on the game client: readies the lazy producer (nothing is hooked here), or leaves it unbound with
// the reason kiln.caps shows.
void install_building_input() {
    building_input::Layout layout{};
    const char* why = nullptr;  // still nullptr after the checks: ready for the first submit
    if (!hooks_enabled()) {
        why = "hooks are off (safe idle)";
    } else if (g_lpd_entity < 0) {
        why = "the local player is not known on this game build (sigdb client.local_player)";
    } else if (!g_observation) {
        building_input::unbound_reason(nullptr);  // the default reason: no observation point on this build
        KLOG_I("client: building input unavailable: sigdb %s is not resolved on this game build", kObservation);
        return;
    } else if (gates::is_held(kBuildingCap)) {
        why = "held by the client gate until its guided client checks pass (kiln.json \"preview\" lifts it)";
    } else {
        why = read_layout(&layout);
    }
    if (why) {
        building_input::unbound_reason(why);
        KLOG_I("client: building input not bound: %s", why);
        return;
    }
    g_layout_ready = layout;
    building_input::set_installer(&install_producer);
    KLOG_I("client: building input ready on this build (observation +0x%llx); hooked at the first request",
           static_cast<unsigned long long>(g_observation - image().base));
    if (layout.cursor_flags)
        KLOG_I("client: building input: a mod's placement clears the player's own cursor verdict (ClientPlayerInput +%u, "
               "+%u: the bits 0x%x the server merges: invalid cursor, area occupied, surface normal, cursor off; checked "
               "against the build's CursorFlag names at the first request); the surface normal is the mod's to check",
               layout.cursor_flags, layout.cursor_flags + 4, layout.verdict);
    else
        KLOG_W("client: building input: a mod's placement keeps the player's own cursor verdict (an invalid crosshair "
               "refuses it): %s", g_verdict_why ? g_verdict_why : "");
}

building_input::Env env_for(KilnOwner owner) {
    return {image().side == KILN_SIDE_CLIENT, hooks_enabled(), reg::owner_alive(owner), live_client_session(),
            &reg::owner_alive};
}

KilnResult KILN_CALL c_building_input_submit(KilnOwner owner, uint64_t expected_session, const KilnBuildingInput* input,
                                             uint32_t* request_id) {
    const KilnResult rc = building_input::submit(env_for(owner), owner, expected_session, input, request_id);
    // the Gate (G15): the request recorded under its caller as localPlayer's build (client_gate_kinds.cpp)
    if (owner) clientgate::client_gate_noted(owner, 0, "kiln.client building_input_submit", rc, rc == KILN_OK && request_id ? *request_id : 0);
    return rc;
}
KilnResult KILN_CALL c_building_input_status(KilnOwner owner, uint32_t request_id, uint32_t* state) {
    return building_input::status(env_for(owner), owner, request_id, state);
}
KilnResult KILN_CALL c_building_input_cancel(KilnOwner owner, uint32_t request_id, uint32_t* cancelled) {
    return building_input::cancel(env_for(owner), owner, request_id, cancelled);
}

// ---- kiln.internal.client.aim (client_aim_internal.h): the input camera at the same observation ----
// The input camera's layout in ClientPlayerInput: sigdb render.camera's constants (the feature kiln.render's camera copy
// reads; its pattern pins the writer's own camera stores), checked to be the camera's shape: position (3 x int64, z at
// +16), then rotation (+24). Read once, at the first ready() or bind(); nothing is hooked by reading it.
constexpr const char* kAimLayoutFeature = "render.camera";
client_aim::Layout g_aim_layout{};
const char* g_aim_why = "kiln.client has not started";
std::once_flag g_aim_once;
std::atomic<bool> g_aim_bound{false}, g_aim_failed{false};

void ready_aim() {
    const char* why = nullptr;
    int64_t cam = -1, z = -1, rot = -1;
    if (image().side != KILN_SIDE_CLIENT) {
        g_aim_why = "only a game client has a local player's input";
    } else if (!client_input::observation_ready(&why) || !client_input::message_ready(&why)) {
        g_aim_why = why;
    } else if (!sigdb::feature(kAimLayoutFeature) || !sigdb::constant("render/client.cpi.camera", &cam) ||
               !sigdb::constant("render/client.cpi.position_z", &z) || !sigdb::constant("render/client.cpi.rotation", &rot)) {
        g_aim_why = "sigdb render.camera (the input camera's place in ClientPlayerInput) is not resolved on this game build";
    } else if (cam < 1 || cam > 0x7fff0000 || z != cam + 16 || rot != cam + 24) {
        g_aim_why = "a render.camera constant is outside the input camera's shape (position, then rotation)";
    } else {
        g_aim_layout = {static_cast<uint32_t>(cam), static_cast<uint32_t>(rot)};
        g_aim_why = nullptr;
    }
}

// The aim consumer (client_input::set_aim_consumer): last in the visit, the selected player only, main thread.
int64_t aim_now() {
    // MSVC's steady_clock is QueryPerformanceCounter: the clock kiln.camera stamps valid_until_ns with.
    return std::chrono::duration_cast<std::chrono::nanoseconds>(std::chrono::steady_clock::now().time_since_epoch()).count();
}

void aim_visit(uintptr_t record, uintptr_t, uintptr_t world, KilnEntity entity, uint32_t session, uint32_t step) {
    if (world != worldinfo::world(KILN_WORLD_CLIENT)) return client_aim::session_ended();  // replacement before its first Pre
    if (session == live_client_session()) client_aim::visit({record, entity, session, step}, aim_now(), g_aim_layout, client_input::guarded_memory());
}

uint32_t KILN_CALL aim_ready(const char** why) {
    std::call_once(g_aim_once, &ready_aim);
    if (g_aim_failed.load(std::memory_order_acquire)) {
        if (why) *why = "the input observation or message guard is unavailable";
        return 0;
    }
    if (!g_aim_why) return 1;
    if (why) *why = g_aim_why;
    return 0;
}

KilnResult KILN_CALL aim_bind(const char** why) {
    if (!aim_ready(why)) return KILN_ERR_UNAVAILABLE;
    if (g_aim_bound.load(std::memory_order_acquire)) return KILN_OK;
    const char* link_why = nullptr;
    const auto guard = client_input::ensure_message(&link_why);
    switch (guard == client_input::Link::Bound ? client_input::ensure_link(&link_why) : guard) {
        case client_input::Link::Bound:
            break;
        case client_input::Link::Again:
            if (why) *why = link_why && *link_why ? link_why : "hooking the local input observation point was refused: "
                                                                "threads that could not be checked (kiln.log says which)";
            return KILN_ERR_UNAVAILABLE;
        case client_input::Link::Failed:
            g_aim_failed.store(true, std::memory_order_release);
            if (why) *why = link_why && *link_why ? link_why : "hooking the local input observation point failed";
            return KILN_ERR_UNAVAILABLE;
    }
    client_input::set_aim_consumer(&aim_visit);
    if (!g_aim_bound.exchange(true, std::memory_order_acq_rel))
        KLOG_I("client: the input camera (aim) is carried at the local input observation point (+0x%llx; position +%u, "
               "rotation +%u), last after game, skill and building input",
               static_cast<unsigned long long>(g_observation - image().base), g_aim_layout.position, g_aim_layout.rotation);
    return KILN_OK;
}

KilnResult KILN_CALL aim_publish(const KilnClientAimPose* pose) {
    if (!pose) return KILN_ERR_INVALID_ARGUMENT;
    const auto local = client_input::selection();
    return client_aim::publish(*pose, g_aim_bound.load(std::memory_order_acquire) && aim_ready(nullptr) && local.session == pose->session, local.entity);
}
void KILN_CALL aim_clear(uint64_t generation) { client_aim::clear(generation); }
void KILN_CALL aim_stats(KilnClientAimStats* out) { client_aim::stats(out); }

const KilnClientAimInternalApi kAimTable = {
    {sizeof(KilnClientAimInternalApi), KILN_CLIENT_AIM_INTERNAL_VERSION},
    &aim_ready,
    &aim_bind,
    &aim_publish,
    &aim_clear,
    &aim_stats,
};

client_state::Last g_last_state;  // the highest generation and counters a good read gave (client_state.h)

// tick::session refuses after a tick fault and leaves s empty, where side 0 would read as KILN_SIDE_SERVER. The answer
// is then KILN_ERR_UNAVAILABLE with this process's own side (the exe's identity), session NONE, no local player and the
// last good counters (client_state.h): a game client never reports itself as a dedicated server.
KilnResult KILN_CALL c_state(KilnClientState* out) {
    if (!out || out->size < sizeof(KilnClientState)) return KILN_ERR_INVALID_ARGUMENT;
    KilnSessionInfo s{};
    s.size = sizeof s;
    const KilnResult rc = tick::session(&s);
    const client_state::Facts facts{image().side, g_local.load(), g_lpd_entity >= 0};
    return client_state::compose(rc, s, facts, g_last_state, out);
}

KilnResult KILN_CALL c_subscribe_tick(KilnOwner owner, int32_t phase, KilnTickFn fn, void* user, KilnHandle* out) {
    if (image().side != KILN_SIDE_CLIENT) return KILN_ERR_UNAVAILABLE;
    return tick::subscribe_world_tick(owner, KILN_WORLD_CLIENT, phase, fn, user, out);
}

KilnResult KILN_CALL c_unsubscribe(KilnHandle h) { return tick::remove(h); }

KilnResult KILN_CALL c_post(KilnOwner owner, KilnTaskFn fn, void* user) {
    if (image().side != KILN_SIDE_CLIENT) return KILN_ERR_UNAVAILABLE;
    return tick::post_world(owner, KILN_WORLD_CLIENT, fn, user);
}

bool KILN_CALL c_on_client_thread() { return tick::on_world_thread(KILN_WORLD_CLIENT); }
// the client world through the Native tier (hooks_gate.cpp, G5a): the same pointer, counted per calling module, as
// KilnApi.world (the caller: this member's return address)
uintptr_t KILN_CALL c_client_world() {
#if defined(_MSC_VER) && !defined(__clang__)
    return hooks::native_world(_ReturnAddress(), KILN_WORLD_CLIENT);
#else
    return hooks::native_world(__builtin_return_address(0), KILN_WORLD_CLIENT);
#endif
}

const KilnClientApi kTable = {
    {sizeof(KilnClientApi), KILN_CLIENT_VERSION},
    &c_state,
    &c_subscribe_tick,
    &c_unsubscribe,
    &c_post,
    &c_on_client_thread,
    &c_client_world,
    &c_building_input_submit,
    &c_building_input_status,
    &c_building_input_cancel,
};

// a dedicated server: the Gate's tables may come up after this service
void KILN_CALL on_server_world(const KilnWorldEvent* ev, void*) {
    if (ev->kind == KILN_WORLD_SERVER && ev->event == KILN_WORLD_STARTED) clientgate::client_gate_server_start();
}

bool init() {
    if (!tick::installed()) return false;
    if (image().side != KILN_SIDE_CLIENT) {  // state() still answers: dedicated server
        // the Gate (G15): the client-owned kinds no service of a dedicated server registers are named on its Gate anyway,
        // so a server mod's write and a client's request of one are refused gate:client_owned (client_gate_server.h)
        KilnHandle h = 0;
        tick::subscribe_world(0, &on_server_world, nullptr, &h);
        clientgate::client_gate_server_start();
        return true;
    }
    KilnHandle h = 0;
    tick::subscribe_world(0, &on_world, nullptr, &h);
    reg::add_owner_retiring(0, &on_owner_retiring, nullptr, &h);  // a revoked owner's building input request ends
    if (sigdb::feature("client.local_player") && sigdb::feature("singletons") &&
        sigdb::constant("client.local_player.entity", &g_lpd_entity)) {
        tick::subscribe_world_tick(0, KILN_WORLD_CLIENT, KILN_TICK_PRE, &on_client_pre, nullptr, &h);
    } else {
        g_lpd_entity = -1;
        KLOG_W("client: client.local_player unavailable on this build; local_player stays 0");
    }
    client_input::observation_ready(nullptr);
    install_building_input();
    clientgate::client_gate_start();  // the Gate's localPlayer (again at a client world's start if the Gate came later)
    return true;
}

}  // namespace

namespace client_input {
void aim_message(uintptr_t record, KilnEntity entity, uint32_t session, uint32_t step) {
    if (!g_aim_bound.load(std::memory_order_acquire)) return;
    const auto local = selection();
    if (session && local.entity == entity && local.session == session)
        client_aim::message({record, entity, session, step}, aim_now(), g_aim_layout, guarded_memory());
}

void aim_disabled(KilnHandle) {
    // Keep the remaining consumer connected so it can restore matching bytes on the next eligible visit.
    g_aim_failed.store(true, std::memory_order_release);
    client_aim::clear(0);
}
}  // namespace client_input

namespace client_aim {
const KilnClientAimInternalApi* internal_table() { return &kAimTable; }
}  // namespace client_aim
}  // namespace kiln

KILN_SERVICE(client, KILN_CLIENT_SERVICE, KILN_CLIENT_VERSION, &kiln::kTable, &kiln::init);

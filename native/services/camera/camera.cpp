// SPDX-License-Identifier: MIT
// kiln.camera (services/kiln_camera.h): camera overrides as leases. docs/kiln/services/camera.md.
//
// This file is the service around the lease model (state.h): the table, the world lifecycle and ticks that drive the
// model, the owner-retiring observer, and the capability rows. The physical sides plug in as backends (state.h,
// Backend): the server's mode maintainer, the client's render transaction, the transport bridge. An endpoint without
// a backend answers "unavailable" and its rows say why.
//
// Rows (docs/kiln/services/caps.md): camera.service (this table), and one per capability bit: camera.server_mode,
// camera.local_pose, camera.local_fov, camera.local_profile, camera.local_shake, camera.local_closer (a follow profile that
// stays clear of rock; without it the profile works as before), camera.local_motion (one that goes by its target's
// movement; the same), camera.local_tilt (one that leans into its turns and trembles; the same), camera.local_kick,
// camera.rendered_snapshot, camera.remote, camera.resource_profile (reserved), camera.local_aim (AimToo: the shown pose to the
// input camera). Every write row needs kiln.hooks' owner-retiring observer
// (hooks.owner_cleanup): without it a lease could call into a mod that is gone, so nothing is admitted. camera.remote
// is on while Kiln.Camera's transport bridge is bound (bridge.h): it binds once it owns the channel kiln.camera.
//
// The Gate (lane G15; DESIGN 2.6, owner decision 12): kiln.camera is the binder of two kinds (gate_kind.h, client_gate.h):
//  - localCamera (client-owned, the client world): the newest drawn frame's camera as views, the local player's render-only
//    leases as actions (apply, end) under the calling mod's owner at the client turn; a server refuses it gate:client_owned;
//  - playerCamera (server-owned, keyed by the player): one player's stock mode and remote visual (mode, visual, end) at the
//    server turn; a joined client's write of it becomes a request.
// The old table keeps its immediate behaviour (leases, priorities, owner retiring) and records each call with the Gate under
// its caller, on the kind of its endpoint.
#include <atomic>
#include <chrono>

#include <cstdarg>
#include <cstddef>
#include <cstdio>
#include <cstring>
#include <string>

#include "kiln_api.h"
#include "services/kiln_camera.h"
#include "services/kiln_caps.h"
#include "services/kiln_hooks.h"
#include "services/kiln_players.h"
#include "services/kiln_world.h"

#include "../../core/src/gate_schema.g.h"
#include "../../core/src/services/client_gate.h"
#include "abi_asserts.h"
#include "gate_kind.h"
#include "seh.h"
#include "state.h"
#include "mode.h"
#include "local.h"
#include "bridge.h"

namespace {

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
const KilnCapsApi* g_caps = nullptr;
bool g_client_side = false;

#define KC_STR(s) KilnStr{s, sizeof(s) - 1}

void logf(int32_t level, const char* fmt, ...) {
    char text[768];
    va_list v;
    va_start(v, fmt);
    const int n = std::vsnprintf(text, sizeof text, fmt, v);
    va_end(v);
    if (n > 0) g_api->log(g_owner, level, KilnStr{text, static_cast<size_t>(n < static_cast<int>(sizeof text) ? n : static_cast<int>(sizeof text) - 1)});
}

struct ServiceEnv : kcam::Env {
    bool call_done(KilnCameraDone fn, const KilnCameraResult& result, void* user) override { return kcam::seh_done(fn, &result, user); }
    bool call_changed(KilnCameraChanged fn, const KilnCameraChange& change, void* user) override { return kcam::seh_changed(fn, &change, user); }
    void log(int32_t level, const std::string& text) override { g_api->log(g_owner, level, KilnStr{text.data(), text.size()}); }
};

ServiceEnv g_env;
kcam::Core g_core(&g_env);

// Only the service owns tracked writes. Mods pass Kiln player ids; the connection snapshot supplies incarnation.
struct ServiceModeWorld : kcam::ModeWorld {
    const KilnWorldApi* world = nullptr;
    const KilnPlayersApi* players = nullptr;
    uint64_t server_step = 0;
    KilnResult submit(const KilnWorldWriteRequest& q, uint64_t* ticket) override { return world->write_submit(g_owner, &q, ticket); }
    KilnResult cancel(uint64_t ticket) override { return world->write_cancel(ticket); }
    bool player(KilnEntity entity, kcam::Incarnation* out) override {
        KilnPlayer p{};
        p.size = sizeof p;
        if (players->get(entity, &p) != KILN_OK || p.entity != entity || p.state != KILN_PLAYER_IN_GAME) return false;
        *out = {p.joined_step, p.handle};
        return true;
    }
    uint64_t now_ms() override { return now_ns() / 1000000; }
    uint64_t now_ns() override {
        // MSVC's steady_clock is QueryPerformanceCounter. Keep integer nanoseconds through deadline comparisons:
        // truncating the origin to milliseconds would shorten a 1 ms lease by up to almost a millisecond.
        return static_cast<uint64_t>(std::chrono::duration_cast<std::chrono::nanoseconds>(std::chrono::steady_clock::now().time_since_epoch()).count());
    }
    uint64_t step() override { return server_step; }
    void log(int32_t level, const std::string& text) override { g_env.log(level, text); }
    uint32_t write_state(uint32_t component, const std::string& who) override {
        if (!world || world->header.size < offsetof(KilnWorldApi, write_info) + sizeof(world->write_info) || !world->write_info) return KILN_WORLD_WRITES_READY;
        KilnWorldWriteInfo info{};
        info.size = sizeof info;
        return world->write_info(KilnStr{who.data(), who.size()}, component, &info) == KILN_OK ? info.state : static_cast<uint32_t>(KILN_WORLD_WRITES_READY);
    }
};
ServiceModeWorld g_mode_world;
kcam::ModeBackend g_mode(&g_core, &g_mode_world, 0xd2c927b5u, "kiln.camera");
kcam::RemoteBackend g_remote(&g_core);
uint64_t g_reported_mode = 0;
void report_rows();


// Which worlds this thread steps. A dedicated server has no client world.
uint32_t threads() {
    uint32_t t = 0;
    if (g_api->on_world_thread(KILN_WORLD_SERVER)) t |= kcam::kOnServer;
    if (g_client_side && g_api->on_world_thread(KILN_WORLD_CLIENT)) t |= kcam::kOnClient;
    return t;
}

// ---- the table ---------------------------------------------------------------------------------------------------------

KilnResult KILN_CALL t_capabilities(uint32_t endpoint, KilnEntity player, uint64_t* mask) { return g_core.capabilities(endpoint, player, mask); }

// ---- the Gate's kinds ----
namespace cg = kiln::clientgate;
namespace gs = kiln::gate::schema;
namespace ga = kiln::gate::actions;

KilnResult KILN_CALL local_read(void*, uint32_t field, const KilnGateKey&, KilnContentValue* out) {
    if (field == 4) return *out = cg::vint(g_core.live_leases()), KILN_OK;  // leases
    KilnCameraVisual v{};
    v.size = sizeof v;
    uint32_t why = 0;
    if (kcam::local_get_visual(&v, &why) != KILN_OK || !v.valid) return KILN_ERR_UNAVAILABLE;
    switch (field) {
    case 0: case 1: case 2: *out = cg::vflt(v.pose.position[field]); return KILN_OK;  // position.x, .y, .z
    case 3: *out = cg::vflt(static_cast<double>(v.fov_y_radians) * 57.29577951308232); return KILN_OK;  // fov, degrees
    case 5: *out = cg::vflt(v.near_plane); return KILN_OK;
    case 6: *out = cg::vflt(v.far_plane); return KILN_OK;
    default: return KILN_ERR_INVALID_ARGUMENT;
    }
}
KilnResult KILN_CALL player_read(void*, uint32_t field, const KilnGateKey& key, KilnContentValue* out) {
    if (field != 0) return KILN_ERR_INVALID_ARGUMENT;
    *out = cg::vint(g_core.leases_of(static_cast<uint32_t>(key.a)));
    return KILN_OK;
}
cg::Kind& local_kind() {
    static cg::Kind k = [] {
        cg::Callbacks cb;
        cb.read = &local_read;
        return cg::Kind(gs::kLocalCameraRegistry, gs::kLocalCameraFields, gs::kLocalCameraFieldCount, gs::kLocalCameraActions,
                        gs::kLocalCameraActionCount, gs::kLocalCameraKey, KILN_WORLD_CLIENT, gs::kLocalCameraSide, cb,
                        KILN_GATE_KIND_NO_SAVE | KILN_GATE_KIND_READ_ANY_THREAD);
    }();
    return k;
}
cg::Kind& player_kind() {
    static cg::Kind k = [] {
        cg::Callbacks cb;
        cb.read = &player_read;
        return cg::Kind(gs::kPlayerCameraRegistry, gs::kPlayerCameraFields, gs::kPlayerCameraFieldCount, gs::kPlayerCameraActions,
                        gs::kPlayerCameraActionCount, gs::kPlayerCameraKey, KILN_WORLD_SERVER, gs::kPlayerCameraSide, cb,
                        KILN_GATE_KIND_NO_SAVE | KILN_GATE_KIND_READ_ANY_THREAD);
    }();
    return k;
}
// an old call, on the kind of its endpoint (a local lease: localCamera; a mode or a remote visual: playerCamera[e:player])
void record_call(KilnOwner owner, uint32_t endpoint, uint32_t player, bool end, KilnResult rc, KilnCameraLease lease, const char* source) {
    const bool local = endpoint == KILN_CAMERA_LOCAL_VISUAL;
    const uint32_t act = local ? (end ? gs::kLocalCameraActEnd : gs::kLocalCameraActApply)
                               : (end ? gs::kPlayerCameraActEnd : endpoint == KILN_CAMERA_SERVER_MODE ? gs::kPlayerCameraActMode : gs::kPlayerCameraActVisual);
    cg::Kind& k = local ? local_kind() : player_kind();
    const KilnGateKey key = local ? cg::world_key() : cg::entity(player);
    if (rc == KILN_OK) k.noted(owner, act, key, source, {}, end ? cg::receipt("ended", true) : cg::receipt("lease", static_cast<int64_t>(lease)));
    else k.noted(owner, act, key, source, {}, {}, KILN_GATE_REFUSED, kcam::refusal(rc));
}
void gate_apply(void*, ga::Call& c) {
    KilnCameraRequest r{};
    std::string why;
    const bool local = c.key.kind == KILN_GATE_KEY_WORLD && (c.index == gs::kLocalCameraActApply || c.index == gs::kLocalCameraActClip || c.index == gs::kLocalCameraActLevel);
    if (!kcam::visual_from_args(c.args, local ? KILN_CAMERA_LOCAL_VISUAL : KILN_CAMERA_REMOTE_VISUAL, static_cast<uint32_t>(c.key.a), &r, &why))
        return c.refuse(why);
    KilnCameraLease lease = 0;
    const KilnResult rc = g_core.apply(c.w.owner, &r, &lease, nullptr, nullptr, threads());
    if (rc != KILN_OK) return c.refuse(kcam::refusal(rc));
    c.after = cg::vint(static_cast<int64_t>(lease));
    c.applied(cg::receipt("lease", static_cast<int64_t>(lease)));  // accepted: kiln.camera decides at the world's next Pre
}
void gate_mode(void*, ga::Call& c) {
    KilnCameraRequest r{};
    std::string why;
    if (!kcam::mode_from_args(c.args, static_cast<uint32_t>(c.key.a), &r, &why)) return c.refuse(why);
    KilnCameraLease lease = 0;
    const KilnResult rc = g_core.apply(c.w.owner, &r, &lease, nullptr, nullptr, threads());
    if (rc != KILN_OK) return c.refuse(kcam::refusal(rc));
    c.after = cg::vint(static_cast<int64_t>(lease));
    c.applied(cg::receipt("lease", static_cast<int64_t>(lease)));
}
void gate_end(void*, ga::Call& c) {
    const KilnCameraLease lease = static_cast<KilnCameraLease>(c.args.integer("lease", 0));
    uint32_t endpoint = 0, player = 0;
    if (!g_core.lease_of(c.w.owner, lease, &endpoint, &player)) return c.refuse("gate:no_key: no live camera lease " + std::to_string(lease) + " of the calling mod");
    const bool local_kind_call = c.key.kind == KILN_GATE_KEY_WORLD;
    if (local_kind_call != (endpoint == KILN_CAMERA_LOCAL_VISUAL) || (!local_kind_call && player != c.key.a))
        return c.refuse("gate:no_key: lease " + std::to_string(lease) + " is not this key's");
    const KilnResult rc = g_core.end(c.w.owner, lease, nullptr, nullptr, threads());
    if (rc != KILN_OK) return c.refuse(kcam::refusal(rc));
    c.applied(cg::receipt("ended", true));
}
void attach_gate() {
    local_kind().table().on(gs::kLocalCameraActApply, &gate_apply, nullptr);
    local_kind().table().on(gs::kLocalCameraActClip, &gate_apply, nullptr);
    local_kind().table().on(gs::kLocalCameraActLevel, &gate_apply, nullptr);
    local_kind().table().on(gs::kLocalCameraActEnd, &gate_end, nullptr);
    player_kind().table().on(gs::kPlayerCameraActMode, &gate_mode, nullptr);
    player_kind().table().on(gs::kPlayerCameraActVisual, &gate_apply, nullptr);
    player_kind().table().on(gs::kPlayerCameraActEnd, &gate_end, nullptr);
    const auto* gate = static_cast<const KilnGateInternalApi*>(g_api->service(cg::str(KILN_GATE_INTERNAL_SERVICE), KILN_GATE_INTERNAL_VERSION));
    const auto* acts = static_cast<const KilnGateActionsInternalApi*>(
        g_api->service(cg::str(KILN_GATE_ACTIONS_INTERNAL_SERVICE), KILN_GATE_ACTIONS_INTERNAL_VERSION));
    std::string a, b;
    const bool l = local_kind().attach(gate, acts, g_owner, &a), p = player_kind().attach(gate, acts, g_owner, &b);
    if (l && p) logf(KILN_LOG_INFO, "camera: localCamera (client-owned) and playerCamera are kinds of the Gate");
    else logf(KILN_LOG_INFO, "camera: not on the Gate (%s%s%s)", a.c_str(), a.empty() || b.empty() ? "" : "; ", b.c_str());
}

KilnResult KILN_CALL t_apply(KilnOwner owner, const KilnCameraRequest* request, KilnCameraLease* out_lease, KilnCameraDone done, void* user) {
    const KilnResult rc = g_core.apply(owner, request, out_lease, done, user, threads());
    if (request && request->size >= KILN_CAMERA_REQUEST_V1_BYTES && owner)
        record_call(owner, request->endpoint, request->player_entity, false, rc, rc == KILN_OK && out_lease ? *out_lease : 0, "kiln.camera apply");
    return rc;
}

KilnResult KILN_CALL t_update(KilnOwner owner, KilnCameraLease lease, uint32_t timing, const KilnCameraRequest* request, KilnCameraDone done, void* user) {
    const KilnResult rc = g_core.update(owner, lease, timing, request, done, user, threads());
    if (request && request->size >= KILN_CAMERA_REQUEST_V1_BYTES && owner)
        record_call(owner, request->endpoint, request->player_entity, false, rc, lease, "kiln.camera update");
    return rc;
}

KilnResult KILN_CALL t_end(KilnOwner owner, KilnCameraLease lease, KilnCameraDone done, void* user) {
    uint32_t endpoint = 0, player = 0;
    const bool known = g_core.lease_of(owner, lease, &endpoint, &player);
    const KilnResult rc = g_core.end(owner, lease, done, user, threads());
    if (known) record_call(owner, endpoint, player, true, rc, lease, "kiln.camera end");
    return rc;
}

// Not one of the Gate's changes: nothing of the world, the lease or its request changes.
KilnResult KILN_CALL t_kick(KilnOwner owner, KilnCameraLease lease, const KilnCameraKick* kick, uint32_t* out_reason) {
    return g_core.kick(owner, lease, kick, out_reason, threads());
}

KilnResult KILN_CALL t_subscribe(KilnOwner owner, KilnCameraChanged fn, void* user, KilnHandle* out) { return g_core.subscribe(owner, fn, user, out); }

KilnResult KILN_CALL t_unsubscribe(KilnHandle handle) { return g_core.unsubscribe(handle); }

KilnResult KILN_CALL t_get_visual(KilnCameraVisual* out, uint32_t* out_reason) { return kcam::local_get_visual(out, out_reason); }
// Framework-private (Kiln.Camera's CameraStartup). The row camera.remote follows the binding at once.
KilnResult KILN_CALL t_bind_transport(KilnOwner owner, const KilnCameraTransport* table) {
    const KilnResult rc = g_remote.bind(owner, table);
    if (rc == KILN_OK) {
        logf(KILN_LOG_INFO, "camera: transport bridge bound (owner %llu): camera.remote is on", static_cast<unsigned long long>(owner));
        report_rows();
    }
    return rc;
}
KilnResult KILN_CALL t_unbind_transport(KilnOwner owner) {
    const KilnResult rc = g_remote.unbind(owner);
    if (rc == KILN_OK) report_rows();
    else if (rc == KILN_ERR_INTERNAL)
        logf(KILN_LOG_ERROR, "camera: the transport bridge did not drain within 2 s: it stays closed and kept (its callbacks are not freed)");
    return rc;
}
KilnResult KILN_CALL t_transport_ended(KilnOwner owner, KilnCameraLease lease, uint64_t revision, uint32_t end_reason, uint32_t reason_code, KilnStr reason) {
    return g_remote.transport_ended(owner, lease, revision, end_reason, reason_code, reason);
}
// The reads of apply, update and end (since 1.0): the lease model's own state under its lock; nothing recorded with the Gate
KilnResult KILN_CALL t_lease_info(KilnCameraLease lease, KilnCameraLeaseInfo* out, KilnCameraKey* keys, uint32_t key_capacity) {
    return g_core.lease_info(lease, out, keys, key_capacity);
}
KilnResult KILN_CALL t_leases_of(uint32_t endpoint, KilnEntity player, KilnCameraLease* out, uint32_t capacity, uint32_t* out_count) {
    return g_core.leases_of(endpoint, player, out, capacity, out_count);
}

const KilnCameraApi kTable = {{sizeof(KilnCameraApi), KILN_CAMERA_VERSION},
                              &t_capabilities,
                              &t_apply,
                              &t_update,
                              &t_end,
                              &t_subscribe,
                              &t_unsubscribe,
                              &t_get_visual,
                              &t_bind_transport,
                              &t_unbind_transport,
                              &t_transport_ended,
                              &t_lease_info,
                              &t_leases_of,
                              &t_kick};

// ---- what drives the model ---------------------------------------------------------------------------------------------

// STARTED: on the world's thread, before its first Pre. STOPPING: on the thread that destroys the world.
void KILN_CALL on_world(const KilnWorldEvent* e, void*) {
    if (!e) return;
    kcam::World w;
    if (e->kind == KILN_WORLD_SERVER) w = kcam::kServer;
    else if (e->kind == KILN_WORLD_CLIENT) w = kcam::kClient;
    else return;  // the prediction world has no camera of its own
    if (e->event == KILN_WORLD_STARTED) g_core.world_started(w, e->session);
    else if (e->event == KILN_WORLD_STOPPING) g_core.world_stopping(w, e->session);
}

void KILN_CALL on_server_pre(const KilnTickInfo* tick, void*) {
    if (tick) g_mode_world.server_step = tick->step;
    g_mode.step();
    g_remote.step();  // the bridge's answers first, then what waits goes out
    g_core.pre(kcam::kServer);
    const uint64_t mode = g_mode.caps();
    if (mode != g_reported_mode) { g_reported_mode = mode; report_rows(); }
}
void KILN_CALL on_client_pre(const KilnTickInfo* tick, void*) {
    if (kcam::local_pre(tick)) report_rows();  // the client side's own step (local.h) comes before the core's
    g_core.pre(kcam::kClient);
}

// Any thread (the one that revoked the owner; kiln.core calls it holding no lock of its own). Closes the gate for the
// owner's callbacks and waits, bounded and holding no lock, for those already running on other threads; each world
// drops the owner's leases at its next Pre. kiln_hooks.h asks an observer not to wait: this one does, by the
// coordinator's ruling (DECISIONS.md "Camera owner-retiring barrier"; state.h says how).
void KILN_CALL on_owner_retiring(KilnOwner retiring, void*) { g_core.owner_retiring(retiring); }

// ---- rows --------------------------------------------------------------------------------------------------------------

void row(const char* name, bool on, uint32_t reason, const char* text) {
    if (!g_caps || !g_caps->report) return;
    const KilnStr n{name, std::strlen(name)};
    if (on) g_caps->report(g_owner, n, KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, KilnStr{text, std::strlen(text)});
    else g_caps->report(g_owner, n, KILN_CAP_UNAVAILABLE, reason, KilnStr{text, std::strlen(text)});
}

void report_rows() {
    static constexpr char kNoObserver[] = "kiln.hooks has no owner cleanup (hooks.owner_cleanup): camera writes are off";
    static constexpr char kNoBackend[] = "this build of kiln.camera does not have it yet";
    static constexpr char kClientOnly[] = "the local camera of a game client";
    static constexpr char kNoBridge[] = "Kiln.Camera has not bound its transport bridge (it binds at Kiln's first service tick once the channel "
                                        "kiln.camera is open; kiln.log says why not)";
    const bool writes = g_core.writes();
    uint64_t mode = 0, local = 0, remote = 0;
    g_core.capabilities(KILN_CAMERA_SERVER_MODE, 0, &mode);
    g_core.capabilities(KILN_CAMERA_LOCAL_VISUAL, 0, &local);
    g_core.capabilities(KILN_CAMERA_REMOTE_VISUAL, 0, &remote);
    row("camera.service", true, 0, "");
    const auto write_row = [&](const char* name, uint64_t have, uint64_t bit, bool client_only) {
        if (have & bit) row(name, true, 0, "");
        else if (client_only && !g_client_side) row(name, false, KILN_CAP_REASON_WRONG_SIDE, kClientOnly);
        else if (!writes) row(name, false, KILN_CAP_REASON_SERVICE_OLDER, kNoObserver);
        else if (uint32_t why = 0; const char* text = client_only ? kcam::local_why(bit, &why) : nullptr) row(name, false, why, text);
        else row(name, false, KILN_CAP_REASON_SERVICE_MISSING, kNoBackend);
    };
    if (!(mode & KILN_CAMERA_CAP_SERVER_MODE) && writes && g_mode.down() != kcam::ModeBackend::kUp) {
        switch (g_mode.down()) {
        case kcam::ModeBackend::kProgramOff:
            row("camera.server_mode", false, KILN_CAP_REASON_FAULTED, "kiln.world's write program does not run in this server world (kiln.log says why)");
            break;
        case kcam::ModeBackend::kBroken:
            row("camera.server_mode", false, KILN_CAP_REASON_FAULTED, "kiln.world refused the NetworkCameraControl write (not declared or out of range)");
            break;
        default:
            row("camera.server_mode", false, KILN_CAP_REASON_SERVICE_MISSING,
                "kiln.world's tracked writes or kiln.players cannot be used on this build (kiln.log says which)");
            break;
        }
    } else {
        write_row("camera.server_mode", mode, KILN_CAMERA_CAP_SERVER_MODE, false);
    }
    write_row("camera.local_pose", local, KILN_CAMERA_CAP_LOCAL_POSE, true);
    write_row("camera.local_fov", local, KILN_CAMERA_CAP_LOCAL_FOV, true);
    write_row("camera.local_profile", local, KILN_CAMERA_CAP_LOCAL_PROFILE, true);
    write_row("camera.local_shake", local, KILN_CAMERA_CAP_LOCAL_SHAKE, true);
    write_row("camera.local_aim", local, KILN_CAMERA_CAP_LOCAL_AIM, true);
    write_row("camera.local_closer", local, KILN_CAMERA_CAP_LOCAL_CLOSER, true);
    write_row("camera.local_motion", local, KILN_CAMERA_CAP_LOCAL_MOTION, true);
    write_row("camera.local_tilt", local, KILN_CAMERA_CAP_LOCAL_TILT, true);
    if (local & KILN_CAMERA_CAP_LOCAL_CUT) row("camera.local_cut", true, 0, kcam::local_cut_note());
    else write_row("camera.local_cut", local, KILN_CAMERA_CAP_LOCAL_CUT, true);
    write_row("camera.local_detail", local, KILN_CAMERA_CAP_LOCAL_DETAIL, true);
    write_row("camera.local_kick", local, KILN_CAMERA_CAP_LOCAL_KICK, true);
    if (!(remote & KILN_CAMERA_CAP_REMOTE) && writes) row("camera.remote", false, KILN_CAP_REASON_SERVICE_MISSING, kNoBridge);
    else write_row("camera.remote", remote, KILN_CAMERA_CAP_REMOTE, false);
    if (local & KILN_CAMERA_CAP_RENDERED_SNAPSHOT) row("camera.rendered_snapshot", true, 0, "");
    else if (!g_client_side) row("camera.rendered_snapshot", false, KILN_CAP_REASON_WRONG_SIDE, kClientOnly);
    else if (uint32_t why = 0; const char* text = kcam::local_why(KILN_CAMERA_CAP_RENDERED_SNAPSHOT, &why)) row("camera.rendered_snapshot", false, why, text);
    else row("camera.rendered_snapshot", false, KILN_CAP_REASON_SERVICE_MISSING, kNoBackend);
    row("camera.resource_profile", false, KILN_CAP_REASON_RESERVED, "not in this version: kiln.camera does not apply stock camera resource profiles");
}

// ---- start -------------------------------------------------------------------------------------------------------------

void KILN_CALL on_ready(void*) {
    g_caps = static_cast<const KilnCapsApi*>(g_api->service(KC_STR(KILN_CAPS_SERVICE), KILN_CAPS_VERSION));
    // The observer's two slots are at the table's end: ask for the size that covers them, not for the whole table of
    // this build (a later core may be larger, an older one ends before them).
    const auto* hooks = static_cast<const KilnHooksApi*>(g_api->service(KC_STR(KILN_HOOKS_SERVICE), 2));
    constexpr size_t kObserverEnd = offsetof(KilnHooksApi, unsubscribe_owner_retiring) + sizeof(void*);
    KilnHandle h = 0;
    const bool observer = hooks && hooks->header.size >= kObserverEnd && hooks->subscribe_owner_retiring && g_api->feature(KC_STR("hooks.owner_cleanup")) &&
                          hooks->subscribe_owner_retiring(g_owner, &on_owner_retiring, nullptr, &h) == KILN_OK;
    // All kiln_plugin_main callbacks have registered by now: player scans and tracked-write results must precede us.
    KilnHandle tick_handle = 0;
    const bool server_tick = g_api->subscribe_world_tick(g_owner, KILN_WORLD_SERVER, KILN_TICK_PRE, &on_server_pre, nullptr, &tick_handle) == KILN_OK;
    g_core.set_writes(observer && server_tick);
    if (!server_tick) logf(KILN_LOG_WARN, "camera: server Pre unavailable: camera writes are off");
    g_mode_world.world = static_cast<const KilnWorldApi*>(g_api->service(KC_STR(KILN_WORLD_SERVICE), KILN_WORLD_VERSION));
    g_mode_world.players = static_cast<const KilnPlayersApi*>(g_api->service(KC_STR(KILN_PLAYERS_SERVICE), KILN_PLAYERS_VERSION));
    const auto* world = g_mode_world.world;
    const auto* players = g_mode_world.players;
    const bool mode_dependencies = world && world->header.size >= offsetof(KilnWorldApi, write_declare) + sizeof(world->write_declare) &&
        world->write_declare && world->write_submit && world->write_cancel && players &&
        players->header.size >= offsetof(KilnPlayersApi, get) + sizeof(players->get) && players->get;
    // write_declare itself checks the tracked backend. KilnApi.feature sees only sigdb names, not service rows.
    const KilnStr ncc = KC_STR("NetworkCameraControl");
    const bool declared = mode_dependencies && world->write_declare(g_owner, KC_STR(KILN_CAMERA_SERVICE), &ncc, 1) == KILN_OK;
    g_mode.set_ready(declared);
    g_core.set_backend(KILN_CAMERA_SERVER_MODE, &g_mode);
    g_core.set_backend(KILN_CAMERA_REMOTE_VISUAL, &g_remote);
    if (!declared) logf(KILN_LOG_WARN, "camera: maintained Mode unavailable (tracked writes, player records, or NCC declaration missing)");

    if (!observer) logf(KILN_LOG_WARN, "camera: kiln.hooks has no owner-retiring observer (hooks.owner_cleanup): no camera write is admitted");
    kcam::local_start(g_api, g_owner, &g_core, g_client_side);  // the client side: render hooks, snapshot, local backend
    attach_gate();
    report_rows();
    uint64_t mode = 0, local = 0;
    g_core.capabilities(KILN_CAMERA_SERVER_MODE, 0, &mode);
    g_core.capabilities(KILN_CAMERA_LOCAL_VISUAL, 0, &local);
    logf(KILN_LOG_INFO, "camera: ready (%s; owner cleanup %s; capability bits: server 0x%llx, local 0x%llx)", g_client_side ? "client" : "dedicated server",
         observer ? "on" : "missing", static_cast<unsigned long long>(mode), static_cast<unsigned long long>(local));
}

}  // namespace

namespace kcam {
static std::atomic<bool> brick_ready{};
const char* local_cut_note() {
    return brick_ready.load() ? "" :
        "Voxel shading is missing for camera cuts. Walls, floors and lava may look flat. Check the overlay hooks and shader log.";
}
void local_brick_status(bool ready) {
    if (brick_ready.exchange(ready) == ready) return;
    uint64_t local{};
    g_core.capabilities(KILN_CAMERA_LOCAL_VISUAL, 0, &local);
    if (local & KILN_CAMERA_CAP_LOCAL_CUT) row("camera.local_cut", true, 0, local_cut_note());
}
}  // namespace kcam

extern "C" KILN_EXPORT KilnResult KILN_CALL kiln_plugin_main(const KilnApi* api, KilnOwner owner, KilnPluginInfo* info) {
    if (api->abi_version != KILN_ABI_VERSION || api->size < sizeof(KilnApi)) return KILN_ERR_UNAVAILABLE;
    g_api = api;
    g_owner = owner;
    g_client_side = api->side() == KILN_SIDE_CLIENT;
    info->id = KC_STR(KILN_CAMERA_SERVICE);
    info->version = KilnStr{"1", 1};
    info->on_ready = &on_ready;
    // A lease belongs to one world and ends with it: without the world's start and stop there is no service.
    KilnHandle h = 0;
    if (!api->feature(KC_STR("world.lifecycle")) || api->subscribe_world(owner, &on_world, nullptr, &h) != KILN_OK) {
        logf(KILN_LOG_WARN, "camera: world lifecycle is unavailable on this build: kiln.camera is unavailable");
        return KILN_ERR_UNAVAILABLE;
    }
    if (g_client_side && api->subscribe_world_tick(owner, KILN_WORLD_CLIENT, KILN_TICK_PRE, &on_client_pre, nullptr, &h) != KILN_OK) {
        logf(KILN_LOG_WARN, "camera: the world ticks cannot be subscribed: kiln.camera is unavailable");
        return KILN_ERR_UNAVAILABLE;
    }
    return api->register_service(owner, KC_STR(KILN_CAMERA_SERVICE), &kTable);
}

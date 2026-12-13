// SPDX-License-Identifier: MIT
// gate: binder localPlayer (the game client's building cursor kiln.client.build_cursor writes: the cursor query's result
// in client_cursor's own frame, the client-owned kind localPlayer, schema/registry/localPlayer.json; DESIGN 8.1 G15)
// kiln.client.build_cursor v1 (abi/services/kiln_client_build_cursor.h): the table, the live facts and the hook. The
// rules are client_build_cursor.cpp's (host-tested); this file gives them the game: the client world's Pre (its session)
// and STOPPING, the registry's owner-retiring observer, and the producer: one kiln.hooks mid link at the sigdb point
// client/CursorQueryObserved (client_cursor, right after its call of the cursor query). The link goes in at the first
// begin of the process (the lazy producer, client_build_cursor.h), never at the start: a game without a mod that sets a
// building target never has it. A held client gate row (native/core/gates) would keep it out entirely.
#include <atomic>

#include "../api.h"
#include "../gates.h"
#include "../guard.h"
#include "../image.h"
#include "../log.h"
#include "../registry.h"
#include "../sigdb.h"
#include "../tick.h"
#include "../worldinfo.h"
#include "client_build_cursor.h"
#include "client_build_cursor_voxel.h"
#include "game_functions/client.g.h"
#include "game_functions_host.h"
#include "services/kiln_client_build_cursor.h"
#include "services/kiln_hooks.h"
#include "service.h"

namespace kiln {
namespace {

namespace bc = build_cursor;

constexpr const char* kCap = "client.build_cursor";
constexpr const char* kFeature = "client.build_cursor_query";

uintptr_t g_site = 0;  // client/CursorQueryObserved, when the producer can be installed
bc::Layout g_layout;   // from the build's captures, checked (make_layout)

bool guarded_copy(void*, uintptr_t dst, const void* src, size_t n) {
    return dst && src && guard::copy(reinterpret_cast<void*>(dst), reinterpret_cast<uintptr_t>(src), n);
}
const bc::Memory kMem{&guarded_copy, nullptr};

namespace gf = gate::functions;

struct BuildCursorSub {
    gf::Subscription cursor_query;
};
BuildCursorSub& build_cursor_sub() {
    static auto* s = new BuildCursorSub();
    return *s;
}

uint32_t live_client_session() {
    KilnSessionInfo s{};
    s.size = sizeof s;
    if (tick::session(&s) != KILN_OK) return 0;
    const bool in_game = s.state == KILN_SESSION_HOST || s.state == KILN_SESSION_REMOTE;
    return in_game && s.worlds[KILN_WORLD_CLIENT] ? s.sessions[KILN_WORLD_CLIENT] : 0;
}

void KILN_CALL on_client_pre(const KilnTickInfo*, void*) {
    const uint32_t live = live_client_session();
    bc::session_live(live);
    bool installed = false;
    bc::usable(nullptr, &installed);
    if (installed) build_cursor_voxel::refresh(live, worldinfo::world(KILN_WORLD_CLIENT));
}

void KILN_CALL on_world(const KilnWorldEvent* ev, void*) {
    if (ev->kind == KILN_WORLD_CLIENT && ev->event == KILN_WORLD_STOPPING) {
        bc::session_ended(ev->session);
        build_cursor_voxel::clear(ev->session);
    }
}

void KILN_CALL on_owner_retiring(KilnOwner owner, void*) { bc::owner_gone(owner); }

// The lazy producer's installer: the first begin's thread, under client_build_cursor's install mutex. A checked
// installation, as kiln.client.crosshair's: when it is the first link on the instruction, the detour is written with
// every other thread stopped and checked to stand outside the replaced bytes, and refused, nothing written, when a thread
// could not be checked.
bc::Install install_producer(bc::Layout* layout, const char** why) {
    const KilnGateFunctionsApi* gf_api = gate::game_functions::table();
    // At client/CursorQueryObserved: frameBase (rbp) = client_cursor's frame, result at [rbp + client/cursorq.result].
    gf::Subscription sub = gf_api
        ? gf::client::cursorTrace::tap_cursorQueryObserved::observe(
              gf_api, 0,
              [](const gf::client::cursorTrace::tap_cursorQueryObserved::Event& ev) {
                  bc::apply(reinterpret_cast<uintptr_t>(ev.frameBase), kMem, build_cursor_voxel::source());
              },
              0, 0, "kiln.client.build_cursor/CursorQueryObserved")
        : gf::Subscription{};
    const KilnResult rc = sub.status();
    if (rc == static_cast<KilnResult>(KILN_HOOKS_ERR_UNCHECKED)) {
        KLOG_W("client.build_cursor: hooking the cursor query (client/CursorQueryObserved) was refused: thread(s) "
               "could not be checked; a later begin tries again");
        *why = "hooking the building cursor's query was refused on every attempt: threads that could not be checked "
               "(kiln.log says which)";
        return bc::Install::Again;
    }
    if (!sub) {
        KLOG_E("client.build_cursor: hooking the cursor query (client/CursorQueryObserved) at the first begin failed "
               "(%d); building targets stay off until the game restarts",
               rc);
        *why = "hooking the building cursor's query failed at the first begin (kiln.log says why)";
        return bc::Install::Failed;
    }
    build_cursor_sub().cursor_query = std::move(sub);
    *layout = g_layout;
    KLOG_I("client.build_cursor: hooked at the first begin (query +0x%llx, result at rbp+0x%x)",
           static_cast<unsigned long long>(g_site - image().base), g_layout.result);
    return bc::Install::Bound;
}

// Once, from init() on the game client: readies the lazy producer (nothing is hooked here), or leaves it unbound with
// the reason kiln.caps shows.
void ready_producer() {
    uintptr_t site = 0;
    int64_t result = 0, valid = 0, normal = 0, valid_at = 0, material_at = 0;
    const char* why = nullptr;
    if (!hooks_enabled()) {
        why = "hooks are off (safe idle)";
    } else if (!sigdb::feature(kFeature) || !sigdb::symbol("client/CursorQueryObserved", &site) || !site ||
               !sigdb::constant("client/cursorq.result", &result) || !sigdb::constant("client/cursorq.valid", &valid) ||
               !sigdb::constant("client/cursorq.normal", &normal) ||
               !sigdb::constant("client/cursorq.valid_at", &valid_at) ||
               !sigdb::constant("client/cursorq.material_at", &material_at)) {
        bc::unbound_reason(nullptr);  // the default reason: no verified cursor query on this build
        KLOG_I("client.build_cursor: unavailable: sigdb %s is not resolved on this game build", kFeature);
        return;
    } else if (result <= 0 || valid <= 0 || normal <= 0 || valid_at <= 0 || material_at <= 0) {
        why = "sigdb client/cursorq.* has an offset at or below 0";
    } else if ((why = bc::make_layout(static_cast<uint64_t>(result), static_cast<uint64_t>(valid),
                                      static_cast<uint64_t>(normal), static_cast<uint64_t>(valid_at),
                                      static_cast<uint64_t>(material_at), &g_layout))) {
    } else if (gates::is_held(kCap)) {
        why = "held by the client gate until its guided client checks pass (kiln.json \"preview\" lifts it)";
    }
    if (why) {
        bc::unbound_reason(why);
        KLOG_I("client.build_cursor: not bound: %s", why);
        return;
    }
    g_site = site;
    bc::set_installer(&install_producer);
    KLOG_I("client.build_cursor: ready on this build (query +0x%llx); hooked at the first begin",
           static_cast<unsigned long long>(site - image().base));
}

bc::Env env_of(KilnOwner owner) {
    return {image().side == KILN_SIDE_CLIENT, hooks_enabled(), owner != 0 && reg::owner_alive(owner),
            live_client_session()};
}

KilnResult KILN_CALL c_begin(KilnOwner owner, uint64_t* out_session) {
    const bc::Env env = env_of(owner);
    const KilnResult rc = bc::begin(env, owner, out_session);
    // When begin() runs on the client world thread (e.g. a mod's Client.Tick handler), resolve the client voxel
    // binding immediately so a SetTarget in the same tick gets terrain material without waiting for the next Pre.
    if (rc == KILN_OK && env.live_session && tick::on_world_thread(KILN_WORLD_CLIENT))
        build_cursor_voxel::refresh(env.live_session, worldinfo::world(KILN_WORLD_CLIENT));
    return rc;
}

KilnResult KILN_CALL c_set(KilnOwner owner, uint64_t session, const KilnBuildCursorTarget* target) {
    return bc::set(env_of(owner), owner, session, target);
}

KilnResult KILN_CALL c_end(KilnOwner owner, uint64_t session, uint32_t reason) { return bc::end(owner, session, reason); }

KilnResult KILN_CALL c_status(KilnOwner owner, uint64_t session, KilnBuildCursorStatus* out) {
    return bc::status(owner, session, out);
}

const KilnClientBuildCursorApi kTable = {
    {sizeof(KilnClientBuildCursorApi), KILN_CLIENT_BUILD_CURSOR_VERSION},
    &c_begin,
    &c_set,
    &c_end,
    &c_status,
};

bool init() {
    if (!tick::installed()) return false;
    if (image().side != KILN_SIDE_CLIENT) return true;  // the table answers: begin is unavailable on a dedicated server
    KilnHandle h = 0;
    tick::subscribe_world(0, &on_world, nullptr, &h);
    tick::subscribe_world_tick(0, KILN_WORLD_CLIENT, KILN_TICK_PRE, &on_client_pre, nullptr, &h);
    reg::add_owner_retiring(0, &on_owner_retiring, nullptr, &h);
    build_cursor_voxel::init();
    ready_producer();
    return true;
}

}  // namespace
}  // namespace kiln

KILN_SERVICE(client_build_cursor, KILN_CLIENT_BUILD_CURSOR_SERVICE, KILN_CLIENT_BUILD_CURSOR_VERSION, &kiln::kTable,
             &kiln::init);

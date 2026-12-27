// SPDX-License-Identifier: MIT
// Host test of the Gate's client-owned kinds (lane G15; DESIGN 2.6, owner decision 12) on the REAL Gate core
// (src/services/gate_core.cpp) and the real actions store (src/services/gate_actions_store.cpp, lane G10), as the services
// register them (src/services/client_gate.h) from the generated descriptors (src/gate_schema.g.h):
//  - a joined client: a client kind's Gate action applies at the client world's turn, through the binder, under the mod's
//    owner, and is never sent (no request); its view fields read on any thread; a view field refuses writes;
//  - old front-ends: noted() records each call per (action, mod) and queues nothing; a per-frame path is coalesced to one
//    record a second per (owner, action, key);
//  - a dedicated server: the same kind refuses every write gate:client_owned and never calls the binder;
//  - a server-owned per-player kind (playerCamera): applied on the server keyed by the recipient; on a joined client a
//    write becomes a request (sent, never applied locally), and without a channel it is refused gate:server_owned;
//  - the binders' argument mappers (screen/gate_kind.h, camera/gate_kind.h, audio/gate_kind.h, client_gate_build.h,
//    markers/gate_spec.h): the schema's checked arguments to the services' own records; what the schema cannot say is
//    refused gate:range;
//  - v1-gate-media: localAudio.voiceover/narrate, localMarkers.set and playerMarkers.send list their arguments in the catalog
//    and dispatch once with one record under the shipping side rules.
// Run by test-client-gate.sh (ASan/UBSan).
#include <chrono>
#include <cstdio>
#include <cstring>
#include <memory>
#include <string>
#include <thread>
#include <vector>

#include "gate_test_support.h"
#include "../src/gate_schema.g.h"
#include "../src/services/client_gate.h"
#include "../src/services/client_gate_build.h"
#include "../src/services/client_gate_server.h"
#include "../src/services/gate_actions_store.h"
#include "../../services/audio/gate_kind.h"
#include "../../services/camera/gate_kind.h"
#include "../../services/markers/gate_spec.h"
#include "../../services/screen/gate_kind.h"

namespace {
using namespace gt;
namespace cg = kiln::clientgate;
namespace gs = kiln::gate::schema;
namespace A = kiln::gate::actions;

kiln::gate::Gate* g_real = nullptr;
kiln::gate::ActionStore* g_store = nullptr;
KilnResult KILN_CALL t_register_kind(KilnOwner s, const KilnGateKindDesc* d, uint32_t* k, uint32_t* f) { return g_real->register_kind(s, d, k, f); }
KilnResult KILN_CALL t_unregister_kind(KilnOwner s, uint32_t k) { return g_real->unregister_kind(s, k); }
KilnGateInternalApi internal_table() {
    KilnGateInternalApi t{};
    t.header = {sizeof t, KILN_GATE_INTERNAL_VERSION};
    t.kind_desc_size = sizeof(KilnGateKindDesc);
    t.bind_write_size = sizeof(KilnGateBindWrite);
    t.register_kind = &t_register_kind;
    t.unregister_kind = &t_unregister_kind;
    return t;
}
const KilnGateActionsInternalApi kActionsInternal = {
    {sizeof(KilnGateActionsInternalApi), KILN_GATE_ACTIONS_INTERNAL_VERSION},
    sizeof(KilnGateActionDesc),
    sizeof(KilnGateActionRecord),
    [](KilnOwner s, const KilnGateKindDesc* k, uint32_t f, const KilnGateActionDesc* a, uint32_t n) -> KilnResult {
        return g_store->register_actions(s, k, f, a, n);
    },
    [](const KilnGateActionRecord* r) -> KilnResult { return g_store->record(r); },
};

bool has(const std::string& s, const std::string& part) { return s.find(part) != std::string::npos; }

// a fake screen service: what its binder reads and what its actions do
struct Screen {
    uint32_t playing = 2;
    bool ready = true;
    std::vector<std::pair<KilnOwner, std::string>> calls;
    uint32_t next = 41;
};
Screen* g_screen = nullptr;

KilnResult KILN_CALL screen_read(void*, uint32_t f, const KilnGateKey&, KilnContentValue* out) {
    if (f == 0) return *out = cg::vint(g_screen->playing), KILN_OK;
    if (f == 1) return *out = cg::vbool(g_screen->ready), KILN_OK;
    return KILN_ERR_INVALID_ARGUMENT;
}
void screen_play(void*, A::Call& c) {
    KilnScreenEffect e{};
    std::string why;
    if (!kscreen::effect_from_args(c.args, &e, &why)) return c.refuse(why);
    g_screen->calls.emplace_back(c.w.owner, "play exposure " + std::to_string(e.exposure));
    const uint32_t h = g_screen->next++;
    c.after = cg::vint(h);
    c.applied(cg::receipt("handle", static_cast<int64_t>(h)));
}
void screen_stop(void*, A::Call& c) {
    g_screen->calls.emplace_back(c.w.owner, "stop " + std::to_string(c.args.integer("handle", 0)));
    c.applied(cg::receipt("stopped", static_cast<int64_t>(1)));
}

struct Side {
    Core core;
    std::unique_ptr<kiln::gate::Gate> g;
    std::unique_ptr<kiln::gate::ActionStore> store;
    KilnGateInternalApi t = internal_table();
    KilnOwner svc = 0, mod = 0, other = 0;
    uint64_t step = 0;
    int sent = 0;
    explicit Side(uint32_t side) {
        core.side = side;
        if (side == KILN_SIDE_CLIENT) core.worlds[KILN_WORLD_SERVER] = false, core.worlds[KILN_WORLD_CLIENT] = true;
        core.world_thread[0] = core.world_thread[1] = core.world_thread[2] = std::this_thread::get_id();
        g = std::make_unique<kiln::gate::Gate>(core.env());
        core.gate = g.get();
        g_real = g.get();
        kiln::gate::ActionsEnv env;
        env.user = this;
        env.owner_label = [](void* u, KilnOwner o) {
            KilnGateOwnerInfo info{};
            info.size = sizeof info;
            const KilnResult rc = static_cast<Side*>(u)->g->owner_info(o, &info);
            return rc == KILN_OK || rc == KILN_ERR_REVOKED ? std::string(info.label) : std::string();
        };
        env.field_by_name = [](void* u, std::string_view r, std::string_view f) { return static_cast<Side*>(u)->g->field_by_name(r, f); };
        env.now_us = [](void*) -> uint64_t { return 1000; };
        env.log = [](void*, int, const char*) {};
        store = std::make_unique<kiln::gate::ActionStore>(env);
        g_store = store.get();
        svc = core.make("service:kiln-screen");
        mod = core.make("mod:shiny");
        other = core.make("mod:dim");
        g->world_started(side == KILN_SIDE_CLIENT ? KILN_WORLD_CLIENT : KILN_WORLD_SERVER, 1);
    }
    void turn(uint32_t w) { g->turn(w, ++step); }
    KilnGateResult act(KilnOwner o, const char* ref, const char* json, uint32_t world) {
        KilnGateWrite w{};
        w.size = sizeof w;
        w.kind = KILN_GATE_ACTION;
        w.ref = ks(ref);
        w.json = ks(json);
        uint64_t t = 0;
        KilnGateResult r{};
        r.size = sizeof r;
        if (g->write(o, &w, &t) != KILN_OK) return std::snprintf(r.reason, sizeof r.reason, "write() failed"), r;
        turn(world);
        g->result(t, &r);
        return r;
    }
    std::string records() {
        std::string buf(256 * 1024, '\0');
        size_t n = 0;
        if (store->records_json(buf.data(), buf.size(), &n) != KILN_OK) return {};
        buf.resize(std::min(n, buf.size()));
        return buf;
    }
    std::string catalog() {
        std::string buf(256 * 1024, '\0');
        size_t n = 0;
        if (store->catalog_json(buf.data(), buf.size(), &n) != KILN_OK) return {};
        buf.resize(std::min(n, buf.size()));
        return buf;
    }
    uint64_t queued(uint32_t w) {
        KilnGateStatus s{};
        s.size = sizeof s;
        s.world_kind = w;
        g->status(&s);
        return s.queued;
    }
};

KilnResult KILN_CALL count_sink(KilnOwner, const KilnGateWrite&, std::string_view, uint64_t, void* user) {
    ++*static_cast<int*>(user);
    return KILN_OK;
}

std::unique_ptr<cg::Kind> make_screen_kind() {
    cg::Callbacks cb;
    cb.read = &screen_read;
    auto k = std::make_unique<cg::Kind>(gs::kLocalScreenRegistry, gs::kLocalScreenFields, gs::kLocalScreenFieldCount,
                                        gs::kLocalScreenActions, gs::kLocalScreenActionCount, gs::kLocalScreenKey, KILN_WORLD_CLIENT,
                                        gs::kLocalScreenSide, cb, KILN_GATE_KIND_NO_SAVE | KILN_GATE_KIND_READ_ANY_THREAD);
    k->table().on(gs::kLocalScreenActPlay, &screen_play, nullptr);
    k->table().on(gs::kLocalScreenActStop, &screen_stop, nullptr);
    return k;
}

void client_side() {
    Screen screen;
    g_screen = &screen;
    Side c(KILN_SIDE_CLIENT);
    c.g->set_request_sink(&count_sink, &c.sent);
    auto kind = make_screen_kind();
    std::string why;
    check(kind->attach(&c.t, &kActionsInternal, c.svc, &why) && why.empty(), "client: localScreen registers with kiln.internal.gate and its actions' catalog (" + why + ")");
    check(kind->attach(&c.t, &kActionsInternal, c.svc), "client: a second attach is a no-op");
    check(has(c.catalog(), R"("action":"localScreen.play")") && has(c.catalog(), R"("side":"client")"),
          "client: the catalog lists localScreen's actions as client-side (" + c.catalog().substr(0, 160) + ")");
    KilnGateField f{};
    f.size = sizeof f;
    KilnGateKey key{};
    check(c.g->resolve(ks("localScreen[world].playing"), &f, &key) == KILN_OK && (f.flags & KILN_GATE_F_CLIENT_OWNED) &&
              (f.flags & KILN_GATE_F_READ_ONLY) && !(f.flags & KILN_GATE_F_SAVED) && f.side == KILN_SIDE_CLIENT &&
              f.world_kind == KILN_WORLD_CLIENT && key.kind == KILN_GATE_KEY_WORLD,
          "client: localScreen.playing is client-owned, read-only, never saved, in the client world");
    KilnGateField fa{};
    fa.size = sizeof fa;
    check(c.g->resolve(ks("localScreen[local].play"), &fa, &key) == KILN_OK && (fa.flags & KILN_GATE_F_ACTION) && fa.reason[0] == 0 &&
              fa.id == kind->field(gs::kLocalScreenFieldPlay),
          "client: localScreen[local].play is an action, writable here (\"local\" names the world key)");
    KilnContentValue v{};
    check(c.g->read(c.mod, f.id, &key, &v) == KILN_OK && v.i == 2, "client: the view reads through the binder (2 playing)");
    std::thread other([&] {
        KilnContentValue w{};
        check(c.g->read(c.mod, f.id, &key, &w) == KILN_OK && w.i == 2, "client: ... on any thread (READ_ANY_THREAD)");
    });
    other.join();

    const KilnGateResult r = c.act(c.mod, "localScreen[world].play", R"({"exposure": -2, "seconds": 3, "tint": [1, 0.5, 0.5, 0.4]})", KILN_WORLD_CLIENT);
    check(r.outcome == KILN_GATE_APPLIED && r.after.i == 41 && screen.calls.size() == 1 && screen.calls[0].first == c.mod &&
              has(screen.calls[0].second, "-2.0"),
          std::string("client: a Gate action plays an effect at the client turn, under the mod's owner, its handle in after (") + r.reason + ")");
    check(c.sent == 0, "client: a client-owned action is never sent (no request)");
    const KilnGateResult bad = c.act(c.mod, "localScreen[world].play", R"({"exposure": 40})", KILN_WORLD_CLIENT);
    check(bad.outcome == KILN_GATE_REFUSED && has(bad.reason, "gate:range") && has(bad.reason, "exposure") && screen.calls.size() == 1,
          std::string("client: an argument out of the schema's range is refused gate:range, nothing played (") + bad.reason + ")");
    const KilnGateResult color = c.act(c.mod, "localScreen[world].play", R"({"fill": [0, 0, 2, 1]})", KILN_WORLD_CLIENT);
    check(color.outcome == KILN_GATE_REFUSED && has(color.reason, "fill") && screen.calls.size() == 1,
          std::string("client: a colour outside [0, 1] is refused by the mapper (") + color.reason + ")");
    const KilnGateResult typo = c.act(c.mod, "localScreen[world].stop", R"({"handel": 41})", KILN_WORLD_CLIENT);
    check(typo.outcome == KILN_GATE_REFUSED && has(typo.reason, "handel"), "client: an unknown argument is refused");
    KilnGateWrite w{};
    w.size = sizeof w;
    w.kind = KILN_GATE_ONCE;
    w.ref = ks("localScreen[world].playing");
    w.value = vi(5);
    uint64_t t = 0;
    KilnGateResult ro{};
    ro.size = sizeof ro;
    check(c.g->write(c.mod, &w, &t) == KILN_OK && c.g->result(t, &ro) == KILN_OK && ro.outcome == KILN_GATE_REFUSED &&
              has(ro.reason, "gate:read_only"),
          "client: a view field refuses writes gate:read_only");
    check(has(c.records(), R"("action":"localScreen.play","who":"shiny","calls":3)"),
          "client: the records count the mod's Gate calls of localScreen.play (" + c.records().substr(0, 300) + ")");

    // old front-ends: noted
    const uint64_t before = c.queued(KILN_WORLD_CLIENT);
    kind->noted(c.mod, gs::kLocalScreenActPlay, cg::world_key(), "kiln.screen play", "{}", cg::receipt("handle", static_cast<int64_t>(7)));
    kind->noted(c.other, gs::kLocalScreenActPlay, cg::world_key(), "kiln.screen play");
    kind->noted(0, gs::kLocalScreenActStop, cg::world_key(), "kiln.screen stop");
    check(c.queued(KILN_WORLD_CLIENT) == before, "client: a noted call queues nothing");
    const std::string rec = c.records();
    check(has(rec, R"("action":"localScreen.play","who":"shiny","calls":4,"noted":1)") && has(rec, R"("who":"dim","calls":1,"noted":1)"),
          "client: an old play is recorded under the caller's mod (noted), another mod's under its own");
    check(has(rec, R"("action":"localScreen.stop","who":"kiln.screen")"), "client: an unowned old call is recorded under the service");
    check(kind->noted_coalesced(c.mod, gs::kLocalScreenActStop, cg::world_key(), "per frame") &&
              !kind->noted_coalesced(c.mod, gs::kLocalScreenActStop, cg::world_key(), "per frame") && kind->coalesced() == 1,
          "client: a per-frame path is recorded once a second per (owner, action, key)");
    kind->set_window_ms(0);
    check(kind->noted_coalesced(c.mod, gs::kLocalScreenActStop, cg::world_key(), "per frame"), "client: ... and again past the window");
    check(c.sent == 0, "client: noted calls are never sent either");
}

void server_side() {
    Screen screen;
    g_screen = &screen;
    Side s(KILN_SIDE_SERVER);
    auto kind = make_screen_kind();
    check(kind->attach(&s.t, &kActionsInternal, s.svc), "server: localScreen registers too (only to be refused)");
    const KilnGateResult r = s.act(s.mod, "localScreen[world].play", R"({"exposure": -2})", KILN_WORLD_SERVER);
    check(r.outcome == KILN_GATE_REFUSED && has(r.reason, "gate:client_owned") && screen.calls.empty(),
          std::string("server: a server mod's play of a client-owned kind is refused gate:client_owned, the binder never called (") + r.reason + ")");
    KilnGateField f{};
    f.size = sizeof f;
    KilnGateKey key{};
    check(s.g->resolve(ks("localScreen[world].play"), &f, &key) == KILN_OK && has(f.reason, "gate:client_owned"),
          "server: resolve says why: gate:client_owned");
    KilnGateWrite w{};
    w.size = sizeof w;
    w.kind = KILN_GATE_ONCE;
    w.ref = ks("localScreen[world].playing");
    w.value = vi(5);
    uint64_t t = 0;
    KilnGateResult ro{};
    ro.size = sizeof ro;
    check(s.g->write(s.mod, &w, &t) == KILN_OK && s.g->result(t, &ro) == KILN_OK && ro.outcome == KILN_GATE_REFUSED &&
              has(ro.reason, "gate:client_owned"),
          std::string("server: a write to a client-only view is refused gate:client_owned (") + ro.reason + ")");
}

// a dedicated server has no service for six client-owned kinds (kiln-screen, kiln-audio and kiln-ui.dll are skipped there,
// kiln.ui.values and kiln.client's local player are a game client's only): the stand-ins name them on its Gate, so every
// client-owned kind is refused alike (gate:client_owned, not gate:unmapped) and a client's kiln:gate request for one is
// refused before the server's mods see it (the net check's condition: the ref resolves to a client-side field)
void server_stand_ins() {
    Screen screen;
    g_screen = &screen;
    {
        Side s(KILN_SIDE_SERVER);
        const KilnGateResult none = s.act(s.mod, "localAudio[world].play", "{}", KILN_WORLD_SERVER);
        check(none.outcome == KILN_GATE_REFUSED && has(none.reason, "gate:unmapped"),
              std::string("server, before the stand-ins: no localAudio kind here (") + none.reason + ")");
        auto real = make_screen_kind();  // as if kiln.screen ran on this server: its own kind stays
        check(real->attach(&s.t, &kActionsInternal, s.svc), "server: a service's own localScreen registers first");
        cg::ServerStandIns stand;
        const uint32_t n = stand.attach(KILN_SIDE_SERVER, &s.t, &kActionsInternal, s.svc);
        check(n == cg::ServerStandIns::kCount - 1,
              "server: the stand-ins name the five client-owned kinds no service registered (" + std::to_string(n) + ")");
        check(stand.attach(KILN_SIDE_SERVER, &s.t, &kActionsInternal, s.svc) == n, "server: a second attach changes nothing");
        const char* const acts[] = {"localScreen[world].play", "localAudio[world].play", "localAudio[world].stop",
                                    "localRender[world].outline", "localUi[world].closeDetails", "localPlayer[world].build"};
        for (const char* ref : acts) {
            const KilnGateResult r = s.act(s.mod, ref, "{}", KILN_WORLD_SERVER);
            check(r.outcome == KILN_GATE_REFUSED && has(r.reason, "gate:client_owned"),
                  std::string("server: ") + ref + " is refused gate:client_owned (" + r.reason + ")");
        }
        const KilnGateResult vo = s.act(s.mod, "localAudio[world].voiceover", "{}", KILN_WORLD_SERVER);
        check(vo.outcome == KILN_GATE_REFUSED && has(vo.reason, "gate:client_owned"),
              std::string("server: voiceover belongs to the client (") + vo.reason + ")");
        check(screen.calls.empty(), "server: no binder ran (the service's own localScreen neither)");
        const char* const fields[] = {"localScreen[world].playing", "localAudio[world].live", "localRender[world].outlines",
                                      "localUi[world].providers",   "localMap[world].open",   "localPlayer[world].entity"};
        for (const char* ref : fields) {
            KilnGateField f{};
            f.size = sizeof f;
            KilnGateKey key{};
            const bool ok = s.g->resolve(ks(ref), &f, &key) == KILN_OK;
            check(ok && f.side == KILN_SIDE_CLIENT && (f.flags & KILN_GATE_F_CLIENT_OWNED) && f.world_kind == KILN_WORLD_CLIENT,
                  std::string("server: ") + ref + " resolves as a client-owned field (a client's request for it is refused before GateRequestEvent)");
        }
        KilnGateField f{};
        f.size = sizeof f;
        KilnGateKey key{};
        KilnContentValue v{};
        check(s.g->resolve(ks("localAudio[world].live"), &f, &key) == KILN_OK && s.g->read(s.mod, f.id, &key, &v) == KILN_ERR_UNAVAILABLE,
              "server: a stand-in's view reads as unavailable (no binder here)");
        check(s.g->resolve(ks("localScreen[world].playing"), &f, &key) == KILN_OK && s.g->read(s.mod, f.id, &key, &v) == KILN_OK && v.i == 2,
              "server: the service's own localScreen still reads through its binder");
        KilnGateHold h{};
        h.size = sizeof h;
        h.kind = KILN_GATE_PIN;
        h.ref = ks("localPlayer[world].entity");
        h.lo = vi(1);
        KilnHandle hh = 0;
        check(s.g->hold(s.mod, &h, &hh, nullptr) != KILN_OK && hh == 0, "server: a hold of a stand-in's field is refused");
        check(s.queued(KILN_WORLD_SERVER) == 0 && s.queued(KILN_WORLD_CLIENT) == 0, "server: nothing of it is queued");
    }
    {
        Side c(KILN_SIDE_CLIENT);
        cg::ServerStandIns stand;
        check(stand.attach(KILN_SIDE_CLIENT, &c.t, &kActionsInternal, c.svc) == 0, "client: no stand-in on a game client");
        KilnGateField f{};
        f.size = sizeof f;
        KilnGateKey key{};
        check(c.g->resolve(ks("localAudio[world].live"), &f, &key) != KILN_OK, "client: ... the services register the real kinds there");
    }
}

// a server-owned per-player kind: playerCamera (server world, side server, key entity)
uint32_t g_mode_calls = 0;
void mode_handler(void*, A::Call& c) {
    ++g_mode_calls;
    c.applied(cg::receipt("lease", static_cast<int64_t>(7)));
}
KilnResult KILN_CALL no_read(void*, uint32_t, const KilnGateKey&, KilnContentValue* out) { return *out = cg::vint(0), KILN_OK; }
std::unique_ptr<cg::Kind> make_player_camera() {
    cg::Callbacks cb;
    cb.read = &no_read;
    auto k = std::make_unique<cg::Kind>(gs::kPlayerCameraRegistry, gs::kPlayerCameraFields, gs::kPlayerCameraFieldCount,
                                        gs::kPlayerCameraActions, gs::kPlayerCameraActionCount, gs::kPlayerCameraKey, KILN_WORLD_SERVER,
                                        gs::kPlayerCameraSide, cb);
    k->table().on(gs::kPlayerCameraActMode, &mode_handler, nullptr);
    return k;
}

void server_owned() {
    {
        Side s(KILN_SIDE_SERVER);
        auto kind = make_player_camera();
        check(kind->attach(&s.t, &kActionsInternal, s.svc), "server: playerCamera registers (server world, keyed by the player)");
        const KilnGateResult r = s.act(s.mod, "playerCamera[e:3].mode", R"({"camera": 4, "durationMs": 2000})", KILN_WORLD_SERVER);
        check(r.outcome == KILN_GATE_APPLIED && g_mode_calls == 1, std::string("server: a server mod's mode for player e:3 applies at the server turn (") + r.reason + ")");
        const KilnGateResult missing = s.act(s.mod, "playerCamera[e:3].mode", R"({"camera": 4})", KILN_WORLD_SERVER);
        check(missing.outcome == KILN_GATE_REFUSED && has(missing.reason, "durationMs") && g_mode_calls == 1,
              std::string("server: a required argument left out is refused (") + missing.reason + ")");
        kind->noted(s.mod, gs::kPlayerCameraActMode, cg::entity(3), "kiln.camera apply SERVER_MODE");
        check(has(s.records(), R"("action":"playerCamera.mode","who":"shiny","calls":3,"noted":1)"),
              "server: an old server send is recorded under the mod (" + s.records().substr(0, 200) + ")");
        const KilnGateResult bad = s.act(s.mod, "playerCamera[x:3].mode", R"({"camera": 1, "durationMs": 5})", KILN_WORLD_SERVER);
        check(bad.outcome == KILN_GATE_REFUSED && has(bad.reason, "gate:no_key"), std::string("server: a key that is no entity: gate:no_key (") + bad.reason + ")");
        const KilnGateResult unproven = s.act(s.mod, "playerCamera[e:3].visual", R"({"durationMs": 5})", KILN_WORLD_SERVER);
        check(unproven.outcome == KILN_GATE_REFUSED && has(unproven.reason, "has no handler"),
              std::string("server: an action without a handler on this build is refused (") + unproven.reason + ")");
    }
    {
        Side c(KILN_SIDE_CLIENT);
        auto kind = make_player_camera();
        check(kind->attach(&c.t, &kActionsInternal, c.svc), "client: playerCamera registers on a joined client too");
        const KilnGateResult r = c.act(c.mod, "playerCamera[e:3].mode", R"({"camera": 4, "durationMs": 2000})", KILN_WORLD_SERVER);
        check(r.outcome == KILN_GATE_REFUSED && has(r.reason, "gate:server_owned") && g_mode_calls == 1,
              std::string("client: without a channel a server-owned action is refused gate:server_owned, never applied here (") + r.reason + ")");
        c.g->set_request_sink(&count_sink, &c.sent);
        uint64_t t = 0;
        KilnGateWrite w{};
        w.size = sizeof w;
        w.kind = KILN_GATE_ACTION;
        w.ref = ks("playerCamera[e:3].mode");
        w.json = ks(R"({"camera": 4, "durationMs": 2000})");
        check(c.g->write(c.mod, &w, &t) == KILN_OK && c.sent == 1 && g_mode_calls == 1,
              "client: with the channel it becomes a request to the server (sent), never applied locally");
    }
}

// An action's key is its kind's. The core checks a value write's key kind, not an action's, so a call by field handle
// (kiln.gate write() with field and key) may carry any key; kiln.camera and kiln.markers serve a client-owned and a
// server-owned kind with one handler each and tell the two apart by the key's kind. An entity key on localCamera.apply
// would run playerCamera's REMOTE_VISUAL endpoint for that entity from a client-owned kind, a world key on
// playerMarkers.clear the local store's clear, and a missing key on localCamera.apply the remote endpoint for entity 0.
struct KeySeen {
    uint32_t calls = 0;
    uint32_t kind = 99;
    uint64_t a = 0;
};
KeySeen g_seen;
void seen_handler(void*, A::Call& c) {
    ++g_seen.calls;
    g_seen.kind = c.key.kind;
    g_seen.a = c.key.a;
    c.applied();
}
KilnGateResult act_by_handle(Side& s, const cg::Kind& k, uint32_t action_field, const KilnGateKey& key, const char* json, uint32_t world) {
    KilnGateWrite w{};
    w.size = sizeof w;
    w.kind = KILN_GATE_ACTION;
    w.field = k.field(action_field);
    w.key = key;
    w.json = ks(json);
    uint64_t t = 0;
    KilnGateResult r{};
    r.size = sizeof r;
    if (s.g->write(s.mod, &w, &t) != KILN_OK) return std::snprintf(r.reason, sizeof r.reason, "write() failed"), r;
    s.turn(world);
    s.g->result(t, &r);
    return r;
}
void action_keys() {
    g_seen = KeySeen{};
    const char* lens = R"({"durationMs": 500, "fov": 40})";
    {
        Side c(KILN_SIDE_CLIENT);
        cg::Callbacks cb;
        cb.read = &no_read;
        cg::Kind local(gs::kLocalCameraRegistry, gs::kLocalCameraFields, gs::kLocalCameraFieldCount, gs::kLocalCameraActions,
                       gs::kLocalCameraActionCount, gs::kLocalCameraKey, KILN_WORLD_CLIENT, gs::kLocalCameraSide, cb);
        local.table().on(gs::kLocalCameraActApply, &seen_handler, nullptr);
        check(local.attach(&c.t, &kActionsInternal, c.svc), "keys: localCamera registers on a client");
        KilnGateResult r = act_by_handle(c, local, gs::kLocalCameraFieldApply, KilnGateKey{sizeof(KilnGateKey), KILN_GATE_KEY_ENTITY, 7, 0}, lens,
                                         KILN_WORLD_CLIENT);
        check(r.outcome == KILN_GATE_REFUSED && has(r.reason, "gate:no_key") && g_seen.calls == 0,
              std::string("keys: an entity key on the client-owned localCamera.apply is refused gate:no_key, no handler runs (") + r.reason + ")");
        r = act_by_handle(c, local, gs::kLocalCameraFieldApply, KilnGateKey{sizeof(KilnGateKey), KILN_GATE_KEY_NONE, 0, 0}, lens, KILN_WORLD_CLIENT);
        check(r.outcome == KILN_GATE_APPLIED && g_seen.calls == 1 && g_seen.kind == KILN_GATE_KEY_WORLD,
              std::string("keys: a world kind's action without a key gets its world key (") + r.reason + ")");
        r = c.act(c.mod, "localCamera[world].apply", lens, KILN_WORLD_CLIENT);
        check(r.outcome == KILN_GATE_APPLIED && g_seen.calls == 2 && g_seen.kind == KILN_GATE_KEY_WORLD, "keys: the text ref's world key, as before");
    }
    {
        Side s(KILN_SIDE_SERVER);
        cg::Callbacks cb;
        cb.read = &no_read;
        cg::Kind player(gs::kPlayerCameraRegistry, gs::kPlayerCameraFields, gs::kPlayerCameraFieldCount, gs::kPlayerCameraActions,
                        gs::kPlayerCameraActionCount, gs::kPlayerCameraKey, KILN_WORLD_SERVER, gs::kPlayerCameraSide, cb);
        player.table().on(gs::kPlayerCameraActVisual, &seen_handler, nullptr);
        check(player.attach(&s.t, &kActionsInternal, s.svc), "keys: playerCamera registers on a server");
        KilnGateResult r = act_by_handle(s, player, gs::kPlayerCameraFieldVisual, KilnGateKey{sizeof(KilnGateKey), KILN_GATE_KEY_WORLD, 0, 0}, lens,
                                         KILN_WORLD_SERVER);
        check(r.outcome == KILN_GATE_REFUSED && has(r.reason, "gate:no_key") && g_seen.calls == 2,
              std::string("keys: a world key on the per-player playerCamera.visual is refused gate:no_key (") + r.reason + ")");
        r = act_by_handle(s, player, gs::kPlayerCameraFieldVisual, KilnGateKey{sizeof(KilnGateKey), KILN_GATE_KEY_ENTITY, 0, 0}, lens, KILN_WORLD_SERVER);
        check(r.outcome == KILN_GATE_REFUSED && has(r.reason, "gate:no_key") && g_seen.calls == 2,
              std::string("keys: entity 0 is no recipient (") + r.reason + ")");
        r = s.act(s.mod, "playerCamera[e:9].visual", lens, KILN_WORLD_SERVER);
        check(r.outcome == KILN_GATE_APPLIED && g_seen.calls == 3 && g_seen.kind == KILN_GATE_KEY_ENTITY && g_seen.a == 9,
              "keys: playerCamera[e:9] reaches its handler with e:9, as before");
    }
}

// the generated descriptor of an action, to check a mapper's arguments as the framework does
bool args_of(const KilnGateActionDesc* acts, uint32_t index, const char* json, A::Args* out, std::string* why) {
    return A::parse(acts[index], json, out, why);
}

// playerMarkers.suppress is a Gate action like unsend (Kiln.Markers' SuppressSent: the calling mod's sent marker by its key,
// one recipient, the server's tick thread): it was refused gate:unproven with no arguments although the old call is proven
// and takes one plain key
void suppress_action() {
    A::Args a;
    std::string why;
    const KilnGateActionDesc& d = gs::kPlayerMarkersActions[gs::kPlayerMarkersActSuppress];
    check(gs::kPlayerMarkersFields[d.field].mapping == 0, "suppress: playerMarkers.suppress is proven (mapped)");
    check(args_of(gs::kPlayerMarkersActions, gs::kPlayerMarkersActSuppress, R"({"key": "camp"})", &a, &why) && a.text("key") == "camp",
          "suppress: it takes the marker's key (" + why + ")");
    check(!args_of(gs::kPlayerMarkersActions, gs::kPlayerMarkersActSuppress, "{}", &a, &why) && has(why, "key"), "suppress: the key is required");
    Side s(KILN_SIDE_SERVER);
    cg::Callbacks cb;
    cb.read = &no_read;
    cg::Kind player(gs::kPlayerMarkersRegistry, gs::kPlayerMarkersFields, gs::kPlayerMarkersFieldCount, gs::kPlayerMarkersActions,
                    gs::kPlayerMarkersActionCount, gs::kPlayerMarkersKey, KILN_WORLD_SERVER, gs::kPlayerMarkersSide, cb);
    g_seen = KeySeen{};
    player.table().on(gs::kPlayerMarkersActSuppress, &seen_handler, nullptr);
    check(player.attach(&s.t, &kActionsInternal, s.svc), "suppress: playerMarkers registers on a server");
    const KilnGateResult r = s.act(s.mod, "playerMarkers[e:12].suppress", R"({"key": "camp"})", KILN_WORLD_SERVER);
    check(r.outcome == KILN_GATE_APPLIED && g_seen.calls == 1 && g_seen.a == 12,
          std::string("suppress: a server mod's suppress for e:12 reaches its handler at the server turn (") + r.reason + ")");
}

void screen_mapper() {
    A::Args a;
    std::string why;
    KilnScreenEffect e{};
    check(args_of(gs::kLocalScreenActions, gs::kLocalScreenActPlay, "{}", &a, &why) && kscreen::effect_from_args(a, &e, &why) &&
              e.size == sizeof e && e.strength == 1 && e.seconds == -1 && e.contrast == 1 && e.vignette_radius == 0.5f,
          "screen: no arguments: kiln_screen_effect_defaults (no change)");
    check(args_of(gs::kLocalScreenActions, gs::kLocalScreenActPlay, R"({"fill": [0, 0, 0, 1], "fadeIn": 0.5, "seconds": 2, "order": 3})", &a, &why) &&
              kscreen::effect_from_args(a, &e, &why) && e.fill[3] == 1 && e.fade_in == 0.5f && e.seconds == 2 && e.order == 3,
          "screen: a fade to black");
    check(args_of(gs::kLocalScreenActions, gs::kLocalScreenActPlay, R"({"tint": [1, 1]})", &a, &why) && !kscreen::effect_from_args(a, &e, &why) &&
              has(why, "tint"),
          "screen: a colour is 4 numbers");
    check(!args_of(gs::kLocalScreenActions, gs::kLocalScreenActPlay, R"({"gamma": 0})", &a, &why) && has(why, "gamma"),
          "screen: gamma 0 is refused by the schema (0.1..5)");
}

void camera_mapper() {
    A::Args a;
    std::string why;
    KilnCameraRequest r{};
    check(args_of(gs::kLocalCameraActions, gs::kLocalCameraActApply, R"({"durationMs": 3000, "fov": 40, "priority": 5})", &a, &why) &&
              kcam::visual_from_args(a, KILN_CAMERA_LOCAL_VISUAL, 9, &r, &why) && r.size == sizeof r && r.parts == KILN_CAMERA_LENS &&
              r.endpoint == KILN_CAMERA_LOCAL_VISUAL && r.player_entity == 0 && r.lens_source == KILN_CAMERA_LENS_CONSTANT &&
              r.fov_y_degrees == 40 && r.duration_ms == 3000 && r.priority == 5 && r.input_policy == KILN_CAMERA_VISUAL_ONLY,
          "camera: a lens lease for the local player (player 0: LOCAL_VISUAL's local player)");
    check(args_of(gs::kLocalCameraActions, gs::kLocalCameraActClip, R"({"near":2,"far":500,"durationMs":350})", &a, &why) &&
              kcam::visual_from_args(a, KILN_CAMERA_LOCAL_VISUAL, 0, &r, &why) && r.parts == KILN_CAMERA_CLIP &&
              r.near_plane == 2 && r.far_plane == 500 &&
              !kcam::visual_from_args(a, KILN_CAMERA_REMOTE_VISUAL, 9, &r, &why), "camera: clip pair alone and local only");
    check(args_of(gs::kLocalCameraActions, gs::kLocalCameraActLevel,
                  R"({"durationMs":350,"cutAbove":0,"detailX":170.25,"detailY":-3,"detailZ":4,"detailRadius":120,"near":1,"far":900})", &a, &why) &&
              kcam::visual_from_args(a, KILN_CAMERA_LOCAL_VISUAL, 0, &r, &why) &&
              r.parts == (KILN_CAMERA_CLIP | KILN_CAMERA_CUT_ABOVE | KILN_CAMERA_DETAIL_CENTRE | KILN_CAMERA_DETAIL_RADIUS) &&
              r.detail_centre[0] == 170.25 && r.detail_centre[1] == -3 && r.detail_radius == 120 && r.cut_above == 0 &&
              !kcam::visual_from_args(a, KILN_CAMERA_REMOTE_VISUAL, 9, &r, &why), "camera: local level cut with terrain centre and planes");
    check(args_of(gs::kLocalCameraActions, gs::kLocalCameraActLevel, R"({"durationMs":350,"detailRadius":20})", &a, &why) &&
              !kcam::visual_from_args(a, KILN_CAMERA_LOCAL_VISUAL, 0, &r, &why), "camera: radius alone refused");
    check(args_of(gs::kLocalCameraActions, gs::kLocalCameraActLevel,
                  R"({"durationMs":500,"cutAbove":3,"cutPointX":12.25,"cutPointZ":-2,"cutRiseX":0.5,"cutRiseZ":-1})", &a, &why) &&
              kcam::visual_from_args(a, KILN_CAMERA_LOCAL_VISUAL, 0, &r, &why) &&
              r.parts == (KILN_CAMERA_CUT_ABOVE | KILN_CAMERA_CUT_SLOPE) && r.cut_point_x == 12.25 && r.cut_point_z == -2 &&
              r.cut_rise_x == .5f && r.cut_rise_z == -1 && !kcam::visual_from_args(a, KILN_CAMERA_REMOTE_VISUAL, 7, &r, &why),
          "camera: complete slope on a local cut");
    for (auto bad : {R"({"durationMs":500,"cutPointX":1,"cutPointZ":2,"cutRiseX":0,"cutRiseZ":0})",
                     R"({"durationMs":500,"cutAbove":12,"cutPointX":1,"cutPointZ":2,"cutRiseZ":0})"})
        check(args_of(gs::kLocalCameraActions, gs::kLocalCameraActLevel, bad, &a, &why) &&
                  !kcam::visual_from_args(a, KILN_CAMERA_LOCAL_VISUAL, 0, &r, &why), "camera: incomplete slope refused");
    check(args_of(gs::kLocalCameraActions, gs::kLocalCameraActClip, R"({"near":2,"far":2,"durationMs":350})", &a, &why) &&
              !kcam::visual_from_args(a, KILN_CAMERA_LOCAL_VISUAL, 0, &r, &why), "camera: coincident planes refused");
    check(args_of(gs::kPlayerCameraActions, gs::kPlayerCameraActVisual, R"({"durationMs": 800, "shakeAmplitude": 0.2, "shakeFalloffMs": 300})", &a, &why) &&
              kcam::visual_from_args(a, KILN_CAMERA_REMOTE_VISUAL, 9, &r, &why) && r.parts == KILN_CAMERA_SHAKE && r.player_entity == 9 &&
              r.shake.amplitude_metres == 0.2f && r.shake.frequency_hz == 8.0f && r.shake.falloff_ms == 300 && r.lens_source == 0,
          "camera: a shake sent to player 9 (REMOTE_VISUAL)");
    check(args_of(gs::kLocalCameraActions, gs::kLocalCameraActApply, R"({"durationMs": 800})", &a, &why) &&
              !kcam::visual_from_args(a, KILN_CAMERA_LOCAL_VISUAL, 0, &r, &why) && has(why, "a lens"),
          "camera: a lease with neither lens nor shake is refused");
    check(args_of(gs::kLocalCameraActions, gs::kLocalCameraActApply, R"({"durationMs": 100, "fov": 50, "blendInMs": 80, "blendOutMs": 80})", &a, &why) &&
              !kcam::visual_from_args(a, KILN_CAMERA_LOCAL_VISUAL, 0, &r, &why) && has(why, "blend"),
          "camera: blends longer than the lease are refused");
    check(!args_of(gs::kLocalCameraActions, gs::kLocalCameraActApply, R"({"fov": 50})", &a, &why) && has(why, "durationMs"),
          "camera: durationMs is required (the schema)");
    check(args_of(gs::kPlayerCameraActions, gs::kPlayerCameraActMode, R"({"camera": 12, "durationMs": 5000, "transition": "lerp"})", &a, &why) &&
              kcam::mode_from_args(a, 4, &r, &why) && r.parts == KILN_CAMERA_MODE && r.endpoint == KILN_CAMERA_SERVER_MODE &&
              r.player_entity == 4 && r.camera_id == 12 && r.transition_override == KILN_CAMERA_TRANSITION_LERP &&
              r.input_policy == KILN_CAMERA_STOCK_MODE && r.duration_ms == 5000,
          "camera: a stock mode for player 4 (SERVER_MODE, stock input)");
    check(!args_of(gs::kPlayerCameraActions, gs::kPlayerCameraActMode, R"({"camera": 46, "durationMs": 5})", &a, &why) && has(why, "camera"),
          "camera: a stock camera id past 45 is refused (the schema)");
    check(has(kcam::refusal(KILN_ERR_WRONG_THREAD), "gate:wrong_thread") && has(kcam::refusal(KILN_ERR_UNAVAILABLE), "gate:unavailable"),
          "camera: kiln.camera's immediate refusals as gate: tokens");
}

void audio_mapper() {
    A::Args a;
    std::string why;
    KilnAudioPlay p{};
    uint8_t g[16] = {};
    check(kau::guid_bytes("00112233-4455-6677-8899-aabbccddeeff", g) && g[0] == 0x33 && g[3] == 0x00 && g[4] == 0x55 && g[6] == 0x77 &&
              g[8] == 0x88 && g[15] == 0xff,
          "audio: a GUID in .NET's ToByteArray order (the game's byte order)");
    check(!kau::guid_bytes("00000000-0000-0000-0000-000000000000", g) && !kau::guid_bytes("0011-22", g), "audio: an empty or short GUID is no cue");
    check(args_of(gs::kLocalAudioActions, gs::kLocalAudioActPlay, R"({"cue": "{00112233-4455-6677-8899-aabbccddeeff}", "at": [1, 2, 3], "volume": 0.5, "fadeInMs": 20})", &a, &why) &&
              kau::play_from_args(a, &p, &why) && p.size == sizeof p && p.flags == KILN_AUDIO_AT && p.position.y == 2 && p.volume == 0.5f &&
              p.fade_in_ns == 20000000 && p.scene == KILN_AUDIO_SCENE_GAME,
          "audio: a cue at a place (scene game, faded in)");
    check(args_of(gs::kLocalAudioActions, gs::kLocalAudioActPlay, R"({"cue": "00112233-4455-6677-8899-aabbccddeeff", "follow": 77, "at": [0, 0, 0]})", &a, &why) &&
              kau::play_from_args(a, &p, &why) && p.flags == (KILN_AUDIO_AT | KILN_AUDIO_FOLLOW | KILN_AUDIO_VERIFY) && p.entity == 77,
          "audio: follow + at follows only an entity near there (VERIFY)");
    check(args_of(gs::kLocalAudioActions, gs::kLocalAudioActPlay, R"({"cue": "00112233-4455-6677-8899-aabbccddeeff", "scene": 5})", &a, &why) &&
              !kau::play_from_args(a, &p, &why) && has(why, "voice chat"),
          "audio: the voice chat scene is refused");
    check(!args_of(gs::kLocalAudioActions, gs::kLocalAudioActPlay, R"({"volume": 1})", &a, &why) && has(why, "cue"), "audio: cue is required (the schema)");
    check(!args_of(gs::kLocalAudioActions, gs::kLocalAudioActPlay, R"({"cue": "x", "scene": 7})", &a, &why) && has(why, "scene"),
          "audio: a scene past the game's 7 is refused (the schema)");
}

void build_mapper() {
    A::Args a;
    std::string why;
    KilnBuildingInput in{};
    check(args_of(gs::kLocalPlayerActions, gs::kLocalPlayerActBuild, R"({"action": "select", "item": 812, "slot": 3})", &a, &why) &&
              cg::build_from_args(a, 42, &in, &why) && in.size == sizeof in && in.action == KILN_BUILDING_ACTION_SELECT &&
              in.player == 42 && in.item_id == 812 && in.slot == 3 && in.scale[0] == 1 && in.rotation[3] == 1,
          "build: select an item in slot 3 for the local player (scale 1, identity rotation)");
    check(args_of(gs::kLocalPlayerActions, gs::kLocalPlayerActBuild, R"({"action": "place", "position": [1, 2, 3], "rotation": [0, 0.7071, 0, 0.7071]})", &a, &why) &&
              cg::build_from_args(a, 42, &in, &why) && in.action == KILN_BUILDING_ACTION_PLACE && in.position[2] == 3 && in.rotation[1] > 0.7,
          "build: place at a position, rotated");
    check(args_of(gs::kLocalPlayerActions, gs::kLocalPlayerActBuild, R"({"action": "place"})", &a, &why) &&
              !cg::build_from_args(a, 42, &in, &why) && has(why, "position"),
          "build: place without a position is refused");
    check(args_of(gs::kLocalPlayerActions, gs::kLocalPlayerActBuild, R"({"action": "dismantle", "position": [0, 0, 0]})", &a, &why) &&
              !cg::build_from_args(a, 42, &in, &why) && has(why, "target"),
          "build: dismantle without its target is refused");
    check(args_of(gs::kLocalPlayerActions, gs::kLocalPlayerActBuild, R"({"action": "remove", "position": [0, 0, 0], "scale": [1, 0, 1]})", &a, &why) &&
              !cg::build_from_args(a, 42, &in, &why) && has(why, "scale"),
          "build: a scale of 0 is refused");
    check(!args_of(gs::kLocalPlayerActions, gs::kLocalPlayerActBuild, R"({"action": "jump"})", &a, &why) && has(why, "action"),
          "build: an action the schema does not name is refused");
    check(args_of(gs::kLocalPlayerActions, gs::kLocalPlayerActBuild, R"({"action": "undo"})", &a, &why) &&
              cg::build_from_args(a, 42, &in, &why) && in.action == KILN_BUILDING_ACTION_UNDO,
          "build: undo needs nothing more");
}

// v1-gate-media's mappers (audio/gate_kind.h voiceover and narrate, markers/gate_spec.h set and send) on the generated
// descriptors. Every argument is optional on the wire, since LocalAudio.Voiceover(key) and the other key-only builders
// send {}. What the typed builders require (line; key, position, text) is answered by the mapper with gate:range, the
// service never called. JSON null counts as left out; false, zero and "" are values; with a duplicate key the last one
// counts (the JSON parser's reading).
void media_mapper() {
    A::Args a;
    std::string why;
    kau::LineRequest q;
    const std::string line = R"("line": "00112233-4455-6677-8899-aabbccddeeff")";
    auto vo = [&](const std::string& body) { return args_of(gs::kLocalAudioActions, gs::kLocalAudioActVoiceover, ("{" + body + "}").c_str(), &a, &why); };
    auto nr = [&](const std::string& body) { return args_of(gs::kLocalAudioActions, gs::kLocalAudioActNarrate, ("{" + body + "}").c_str(), &a, &why); };
    check(vo("") && !kau::voiceover_from_args(a, &q, &why) && has(why, "gate:range: voiceover: \"line\" is required") && has(why, "nothing was played"),
          "media: voiceover's {} (the key-only builder's) passes the schema; the mapper refuses it without its line (" + why + ")");
    check(vo(R"("line": null)") && !kau::voiceover_from_args(a, &q, &why) && has(why, "\"line\" is required"), "media: a null line is left out");
    check(vo(R"("line": "")") && !kau::voiceover_from_args(a, &q, &why) && has(why, "\"line\" is a GUID"),
          "media: an empty line is a malformed GUID, not a missing one");
    check(vo(R"("line": "00000000-0000-0000-0000-000000000000")") && !kau::voiceover_from_args(a, &q, &why) && has(why, "not all zero"),
          "media: the zero GUID is no line");
    check(!vo(R"("line": 5)") && has(why, "line"), "media: a line that is no string is refused by the schema");
    check(vo(line) && kau::voiceover_from_args(a, &q, &why) && q.line[0] == 0x33 && q.speaker == 0 && !q.has_at,
          "media: a line alone: no speaker, no position (Voiceover.Play(line))");
    check(vo(line + R"(, "speaker": 0, "at": null)") && kau::voiceover_from_args(a, &q, &why) && q.speaker == 0 && !q.has_at,
          "media: speaker 0 and a null position are what leaving them out gives");
    check(vo(line + R"(, "speaker": 77, "at": [1, 2, 3])") && kau::voiceover_from_args(a, &q, &why) && q.speaker == 77 && q.has_at &&
              q.at.z == 3,
          "media: a speaker and a place (Voiceover.Play(line, speaker, at))");
    check(vo(line + R"(, "at": [0, 0, 0])") && kau::voiceover_from_args(a, &q, &why) && q.has_at, "media: the origin is a position given");
    check(!vo(line + R"(, "speaker": -1)") && has(why, "speaker"), "media: a speaker below 0 is refused (the schema)");
    check(!vo(line + R"(, "speaker": 4294967296)") && has(why, "speaker"), "media: a speaker past 32 bits is refused (the schema)");
    check(!vo(line + R"(, "at": [1, 2])") && has(why, "at"), "media: a position is 3 numbers (the schema)");
    check(!vo(line + R"(, "nameLoca": 1)") && has(why, "nameLoca"), "media: narrate's arguments are not voiceover's");
    check(vo(R"("line": "x", )" + line) && kau::voiceover_from_args(a, &q, &why) && q.line[0] == 0x33, "media: a duplicate key: the last one counts");
    check(nr("") && !kau::narrate_from_args(a, &q, &why) && has(why, "gate:range: narrate: \"line\" is required"),
          "media: narrate's {} passes the schema; the mapper refuses it without its line");
    check(nr(line) && kau::narrate_from_args(a, &q, &why) && q.name_loca == 0 && q.description_loca == 0,
          "media: narrate's loca tags are 0 when left out (Voiceover.Narrate(line))");
    check(nr(line + R"(, "nameLoca": 7, "descriptionLoca": 0)") && kau::narrate_from_args(a, &q, &why) && q.name_loca == 7 &&
              q.description_loca == 0,
          "media: a name tag, description 0 given");
    check(!nr(line + R"(, "nameLoca": 4294967296)") && has(why, "nameLoca"), "media: a loca tag past 32 bits is refused (the schema)");
    check(!nr(line + R"(, "speaker": 1)") && has(why, "speaker"), "media: voiceover's arguments are not narrate's");

    const KilnGateActionDesc* acts[] = {gs::kLocalMarkersActions, gs::kPlayerMarkersActions};
    const uint32_t index[] = {gs::kLocalMarkersActSet, gs::kPlayerMarkersActSend};
    const char* names[] = {"set", "send"};
    for (int i = 0; i < 2; ++i) {
        const std::string n = names[i];
        auto mk = [&](const std::string& body) { return args_of(acts[i], index[i], ("{" + body + "}").c_str(), &a, &why); };
        kmk::gate::SpecRequest r;
        check(mk("") && !kmk::gate::spec_from_args(names[i], a, &r, &why) && has(why, "gate:range: " + n + ": \"key\" is required") &&
                  has(why, i ? "no marker was sent" : "no marker was set"),
              "media: " + n + "'s {} passes the schema; the mapper refuses it without its key (" + why + ")");
        check(mk(R"("key": "k", "text": "x")") && !kmk::gate::spec_from_args(names[i], a, &r, &why) && has(why, "\"position\" is required"),
              "media: " + n + " without a position");
        check(mk(R"("key": "k", "position": [1, 2, 3], "text": null)") && !kmk::gate::spec_from_args(names[i], a, &r, &why) &&
                  has(why, "\"text\" is required"),
              "media: " + n + ": a null text is left out");
        check(mk(R"("key": "k", "position": [1, 2, 3], "text": "")") && kmk::gate::spec_from_args(names[i], a, &r, &why) && r.text.empty() &&
                  r.spec.base.size == sizeof(KilnMarkerSpec) && r.spec.base.surfaces == (KILN_MARKER_MAP | KILN_MARKER_COMPASS) &&
                  r.spec.base.rgba == 0xffffffffu && r.spec.base.show_icon == 1 && r.spec.base.text_style == 0 && !r.appearance && !r.has_icon,
              "media: " + n + ": an empty text is a value; the rest are MarkerSpec's defaults, no appearance tail");
        check(mk(R"("key": "k", "position": [1, 2, 3], "text": "x", "showIcon": false, "priority": 0, "showDistance": false, "icon": null)") &&
                  kmk::gate::spec_from_args(names[i], a, &r, &why) && r.spec.base.show_icon == 0 && r.spec.base.priority == 0 && !r.appearance &&
                  !r.has_icon && r.spec.base.size == sizeof(KilnMarkerSpec),
              "media: " + n + ": false and zero are values; showDistance false adds no tail; a null icon is none");
        check(mk(R"("key": "k", "position": [1, 2, 3], "text": "x", "bar": 0, "shape": "none", "textStyle": "bossName", "mapLabel": "nativeTooltip")") &&
                  kmk::gate::spec_from_args(names[i], a, &r, &why) && r.appearance && r.spec.base.size == sizeof(KilnMarkerSpecEx) &&
                  r.spec.appearance == (KILN_MARKER_APPEAR_BAR | KILN_MARKER_APPEAR_SHAPE) && r.spec.bar == 0 && r.spec.shape == 3 &&
                  r.spec.base.text_style == 5 && r.spec.base.map_label_mode == KILN_MARKER_LABEL_NATIVE_TOOLTIP,
              "media: " + n + ": a bar of 0 and the shape none are given (the Ex tail), names to their numbers");
        check(mk(R"("key": "a", "position": [1, 2, 3], "text": "x", "key": "b")") && kmk::gate::spec_from_args(names[i], a, &r, &why) && r.key == "b",
              "media: " + n + ": a duplicate key: the last one counts");
        check(!mk(R"("key": "k", "position": [1, 2, 3], "text": "x", "follow": 5)") && has(why, "follow"),
              "media: " + n + " has no follow (a capture lease is one process's handle)");
        check(!mk(R"("key": "k", "position": [1, 2, 3], "text": "x", "textStyle": "huge")") && has(why, "textStyle"),
              "media: " + n + ": a text style the schema does not name is refused");
        check(!mk(R"("key": 5, "position": [1, 2, 3], "text": "x")") && has(why, "key"), "media: " + n + ": a key that is no string is refused");
    }
}

// The shipping Gate dispatches each media action once and records its receipt once;
// a client-owned action is refused gate:client_owned on a server, and a server-owned one on a joined client becomes a
// request (gate:server_owned without a channel), never run there.
uint32_t g_media_calls = 0;
char kVoiceover[] = "voiceover", kNarrate[] = "narrate", kSet[] = "set", kSend[] = "send";
void media_handler(void* what, A::Call& c) {
    ++g_media_calls;
    const std::string action = static_cast<const char*>(what);
    std::string why;
    if (action == kVoiceover || action == kNarrate) {
        kau::LineRequest q;
        if (!(action == kVoiceover ? kau::voiceover_from_args(c.args, &q, &why) : kau::narrate_from_args(c.args, &q, &why))) return c.refuse(why);
        return c.applied(cg::receipt("sound", static_cast<int64_t>(5)));
    }
    kmk::gate::SpecRequest q;
    if (!kmk::gate::spec_from_args(action.c_str(), c.args, &q, &why)) return c.refuse(why);
    c.applied(cg::receipt("affected", static_cast<int64_t>(1)));
}
std::unique_ptr<cg::Kind> media_kind(int which) {
    cg::Callbacks cb;
    cb.read = &no_read;
    const uint32_t flags = KILN_GATE_KIND_NO_SAVE | KILN_GATE_KIND_READ_ANY_THREAD;
    std::unique_ptr<cg::Kind> k;
    if (which == 0) {
        k = std::make_unique<cg::Kind>(gs::kLocalAudioRegistry, gs::kLocalAudioFields, gs::kLocalAudioFieldCount, gs::kLocalAudioActions,
                                       gs::kLocalAudioActionCount, gs::kLocalAudioKey, KILN_WORLD_CLIENT, gs::kLocalAudioSide, cb, flags);
        k->table().on(gs::kLocalAudioActVoiceover, &media_handler, kVoiceover);
        k->table().on(gs::kLocalAudioActNarrate, &media_handler, kNarrate);
    } else if (which == 1) {
        k = std::make_unique<cg::Kind>(gs::kLocalMarkersRegistry, gs::kLocalMarkersFields, gs::kLocalMarkersFieldCount, gs::kLocalMarkersActions,
                                       gs::kLocalMarkersActionCount, gs::kLocalMarkersKey, KILN_WORLD_CLIENT, gs::kLocalMarkersSide, cb, flags);
        k->table().on(gs::kLocalMarkersActSet, &media_handler, kSet);
    } else {
        k = std::make_unique<cg::Kind>(gs::kPlayerMarkersRegistry, gs::kPlayerMarkersFields, gs::kPlayerMarkersFieldCount, gs::kPlayerMarkersActions,
                                       gs::kPlayerMarkersActionCount, gs::kPlayerMarkersKey, KILN_WORLD_SERVER, gs::kPlayerMarkersSide, cb, flags);
        k->table().on(gs::kPlayerMarkersActSend, &media_handler, kSend);
    }
    return k;
}
// one action's catalog entry ({"action":"<name>", ... up to the next entry)
std::string entry_of(const std::string& catalog, const std::string& action) {
    const size_t at = catalog.find("{\"action\":\"" + action + "\"");
    if (at == std::string::npos) return {};
    const size_t next = catalog.find("{\"action\":", at + 1);
    return catalog.substr(at, next == std::string::npos ? std::string::npos : next - at);
}
size_t count_of(const std::string& s, const std::string& part) {
    size_t n = 0;
    for (size_t at = s.find(part); at != std::string::npos; at = s.find(part, at + part.size())) ++n;
    return n;
}
void media_gate() {
    const char* vo = R"({"line": "00112233-4455-6677-8899-aabbccddeeff", "speaker": 77})";
    const char* nr = R"({"line": "00112233-4455-6677-8899-aabbccddeeff", "nameLoca": 7})";
    const char* mark = R"({"key": "camp", "position": [3670, 820, 1500], "text": "Camp", "surfaces": 2})";
    g_media_calls = 0;
    {
        Side c(KILN_SIDE_CLIENT);
        c.g->set_request_sink(&count_sink, &c.sent);
        auto audio = media_kind(0), local = media_kind(1), player = media_kind(2);
        check(audio->attach(&c.t, &kActionsInternal, c.svc) && local->attach(&c.t, &kActionsInternal, c.svc) &&
                  player->attach(&c.t, &kActionsInternal, c.svc),
              "media: localAudio, localMarkers and playerMarkers register on a joined client");
        const std::string cat = c.catalog();
        const std::string e_vo = entry_of(cat, "localAudio.voiceover"), e_nr = entry_of(cat, "localAudio.narrate"),
                          e_set = entry_of(cat, "localMarkers.set"), e_send = entry_of(cat, "playerMarkers.send");
        // each argument: type, required, then its range or values, then its doc
        check(has(e_vo, R"("line":{"type":"string","required":false,)") && has(e_vo, R"("speaker":{"type":"int","required":false,"min":0,"max":4294967295,)") &&
                  has(e_vo, R"("at":{"type":"vec3","required":false,)") && has(e_vo, R"("receipt":{"sound":"int"})") && has(e_vo, R"("state":"proven")"),
              "media: the catalog lists voiceover's arguments, none required on the wire, its receipt, proven (" + e_vo.substr(0, 400) + ")");
        check(has(e_nr, R"("line":{"type":"string","required":false,)") && has(e_nr, R"("nameLoca":{"type":"int","required":false,"min":0,"max":4294967295,)") &&
                  has(e_nr, R"("descriptionLoca":{)") && has(e_nr, R"("state":"proven")"),
              "media: ... narrate's");
        for (const std::string* e : {&e_set, &e_send})
            check(has(*e, R"("key":{"type":"string","required":false,)") && has(*e, R"("position":{"type":"vec3","required":false,)") &&
                      has(*e, R"("textStyle":{"type":"enum","required":false,"values":["none","playerName","mapPlayerName","mapLabel","placeName","bossName","title","notice","hint"])") &&
                      has(*e, R"("shape":{"type":"enum","required":false,"values":["diamond","circle","square","none"])") && !has(*e, "\"follow\"") &&
                      has(*e, R"("state":"proven")"),
                  "media: ... set's and send's, the marker JSON's names (" + e->substr(0, 200) + ")");
        check(has(e_set, R"("receipt":{"affected":"int"})") && has(e_send, R"("committed":"bool")") && has(e_send, R"("affected":"int")") &&
                  has(e_send, R"("queued":"int")") && has(e_send, R"("refused":"int")") && has(e_send, R"("delivery":"string")") &&
                  has(e_send, R"("side":"server")") && has(e_set, R"("side":"client")"),
              "media: set's receipt is affected; send's keeps committed and the delivery");

        KilnGateResult r = c.act(c.mod, "localAudio[world].voiceover", vo, KILN_WORLD_CLIENT);
        std::string rec = c.records();
        check(r.outcome == KILN_GATE_APPLIED && g_media_calls == 1 && c.sent == 0 && count_of(rec, R"("receipt":{"sound":5})") == 1 &&
                  has(rec, R"("action":"localAudio.voiceover","key":)") && has(rec, R"("arguments":{"line":"00112233-4455-6677-8899-aabbccddeeff","speaker":77})"),
              std::string("media: voiceover runs its handler once at the client turn, one record with its receipt (") + r.reason + ")");
        r = c.act(c.mod, "localAudio[world].narrate", nr, KILN_WORLD_CLIENT);
        rec = c.records();
        check(r.outcome == KILN_GATE_APPLIED && g_media_calls == 2 && count_of(rec, R"("receipt":{"sound":5})") == 2,
              std::string("media: narrate likewise (") + r.reason + ")");
        r = c.act(c.mod, "localAudio[world].voiceover", "{}", KILN_WORLD_CLIENT);
        rec = c.records();
        check(r.outcome == KILN_GATE_REFUSED && has(r.reason, "gate:range: voiceover: \"line\" is required") && g_media_calls == 3 &&
                  count_of(rec, R"("receipt":{"sound":5})") == 2 && has(rec, R"("outcome":"refused")"),
              std::string("media: the key-only request reaches the handler and is refused there, recorded once (") + r.reason + ")");
        r = c.act(c.mod, "localMarkers[world].set", mark, KILN_WORLD_CLIENT);
        check(r.outcome == KILN_GATE_APPLIED && g_media_calls == 4 && c.sent == 0 && count_of(c.records(), R"("receipt":{"affected":1})") == 1,
              std::string("media: set runs at the client turn, never sent (") + r.reason + ")");
        // the server-owned send on a joined client: a request to the server, its handler never run here
        uint64_t t = 0;
        KilnGateWrite w{};
        w.size = sizeof w;
        w.kind = KILN_GATE_ACTION;
        w.ref = ks("playerMarkers[e:3].send");
        w.json = ks(mark);
        check(c.g->write(c.mod, &w, &t) == KILN_OK && c.sent == 1 && g_media_calls == 4,
              "media: send on a joined client becomes a request (sent), never run there");
        c.g->set_request_sink(nullptr, nullptr);
        r = c.act(c.mod, "playerMarkers[e:3].send", mark, KILN_WORLD_SERVER);
        check(r.outcome == KILN_GATE_REFUSED && has(r.reason, "gate:server_owned") && g_media_calls == 4 && c.sent == 1,
              std::string("media: ... without a channel it is refused gate:server_owned (") + r.reason + ")");
    }
    {
        Side s(KILN_SIDE_SERVER);
        auto audio = media_kind(0), local = media_kind(1), player = media_kind(2);
        check(audio->attach(&s.t, &kActionsInternal, s.svc) && local->attach(&s.t, &kActionsInternal, s.svc) &&
                  player->attach(&s.t, &kActionsInternal, s.svc),
              "media: the three register on a server");
        KilnGateResult r = s.act(s.mod, "localAudio[world].voiceover", vo, KILN_WORLD_SERVER);
        check(r.outcome == KILN_GATE_REFUSED && has(r.reason, "gate:client_owned") && g_media_calls == 4,
              std::string("media: voiceover activated on a server is refused gate:client_owned, no handler (") + r.reason + ")");
        r = s.act(s.mod, "localMarkers[world].set", mark, KILN_WORLD_SERVER);
        check(r.outcome == KILN_GATE_REFUSED && has(r.reason, "gate:client_owned") && g_media_calls == 4,
              std::string("media: set likewise (") + r.reason + ")");
        r = s.act(s.mod, "playerMarkers[e:3].send", mark, KILN_WORLD_SERVER);
        check(r.outcome == KILN_GATE_APPLIED && g_media_calls == 5 && count_of(s.records(), R"("receipt":{"affected":1})") == 1,
              std::string("media: send activated on a server runs once at the server turn, keyed by the recipient (") + r.reason + ")");
        r = s.act(s.mod, "playerMarkers[world].send", mark, KILN_WORLD_SERVER);
        check(r.outcome != KILN_GATE_APPLIED && g_media_calls == 5, std::string("media: send's key is a player's, no world key (") + r.reason + ")");
    }
}

// the cost of an old front-end's record (DESIGN 9.1): printed, and bounded loosely so a regression shows
void cost() {
    Screen screen;
    g_screen = &screen;
    Side c(KILN_SIDE_CLIENT);
    auto kind = make_screen_kind();
    kind->attach(&c.t, &kActionsInternal, c.svc);
    constexpr int n = 20000;
    auto t0 = std::chrono::steady_clock::now();
    for (int i = 0; i < n; ++i) kind->noted(c.mod, gs::kLocalScreenActPlay, cg::world_key(), "kiln.screen play", {}, R"({"handle":7})");
    auto t1 = std::chrono::steady_clock::now();
    for (int i = 0; i < n; ++i) kind->noted_coalesced(c.mod, gs::kLocalScreenActStop, cg::world_key(), "per frame");
    auto t2 = std::chrono::steady_clock::now();
    const double noted = std::chrono::duration<double, std::micro>(t1 - t0).count() / n;
    const double coalesced = std::chrono::duration<double, std::micro>(t2 - t1).count() / n;
    std::printf("COST noted %.2f us per call, noted_coalesced %.3f us per call (ASan/UBSan build), %d calls each\n", noted, coalesced, n);
    check(noted < 200 && coalesced < 50, "cost: an old call's record stays in microseconds");
    check(c.queued(KILN_WORLD_CLIENT) == 0, "cost: and queues nothing for the turn");
}

}  // namespace

int main() {
    client_side();
    server_side();
    server_stand_ins();
    server_owned();
    action_keys();
    suppress_action();
    screen_mapper();
    camera_mapper();
    audio_mapper();
    build_mapper();
    media_mapper();
    media_gate();
    cost();
    return finish("client_gate_test");
}

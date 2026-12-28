// SPDX-License-Identifier: MIT
// EMF's v33 marker cases as conformance checks of kiln-emf (kiln#215).
//
// The cases and their names are EMF's (matenm and the EMF contributors, MIT; EMF 0.6.24 tests/test_api_markers.cpp).
// There they run through EMF's core state over a fake world (its marker store, the UiPlayData camera, the sender).
// Here the production api_markers.cpp is linked, the calls go through the slots fill_markers() wires (world_to_screen
// through fill_v40() and the production api_v40.cpp), and what stands in for EMF's fake world is a fake kiln.markers
// (with the same rules as the service for keys, text and surfaces), a fake kiln.markers.map (the game's own map
// rows) and a fake kiln.render (a camera and its age). What a case asserts is the documented behaviour of the call.
// What EMF reads out of its own store (an owner name, a snapshot) became the record kiln.markers holds for the mod.
//
// A case tagged [differs] asserts what kiln-emf does where that is not what EMF does; the tag's text names the row in
// docs/kiln/emf-parity.md. `conformance_test_api_markers --test-case="*[differs]*" --list-test-cases` lists them.
//
// Re-seated (8 of EMF's 14): marker_set, world_to_screen (2), marker_send / marker_unsend, the client tick (the
// followed entity), marker_types, the server tick, a new world.
// Left out (6):
//  - "api v33: version 33, size 920, the seven marker functions set": only the table's layout (tests/abi_test.cpp has
//    it); the six slots api_markers.cpp fills are required by every case here.
//  - "markers.test: a marker 10 m ahead of the player ...": EMF's console command; kiln-emf has no such command.
//  - "the markers commands run on any game ...", "markers: the console says when the game's HUD scope and its map
//    screen were last seen", "client tick: the game's HUD screen byte is read from UiPlayData ...", "screen: the
//    console says which game screen is open ...": EMF's console commands and its UiPlayData / HUD-scope capture, which
//    kiln-emf does not have: kiln.markers and kiln.render own the drawing, the camera and the screen state.
// Not asserted: that a refusal is logged once per ten seconds (kiln-emf asks refuse() for once-per-mod-and-key and the
// dedup sits in util.cpp, which is Win32: the case checks the request), that the local player's position is read
// (kiln.markers follows the entity itself), and that a server's markers received by a client go with a new client
// world (kiln.markers' received layer, not this adapter).
#include <doctest.h>

#include <cstdio>
#include <cstring>
#include <map>
#include <set>
#include <string>
#include <tuple>
#include <vector>

#include "emf_internal.h"
#include "services/kiln_markers.h"
#include "services/kiln_markers_map.h"
#include "services/kiln_render.h"

namespace kemf {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 1;
uint32_t g_side = KILN_SIDE_CLIENT;
Services S;
static Mod* g_caller = nullptr;
Mod* caller_mod(const void*) { return g_caller; }
struct Refusal {
    std::string fn, why;
    bool once;
};
static std::vector<Refusal> g_refusals;
void unsupported(const Mod*, const char*, const char*) {}
void refuse(const Mod*, const char* fn, const char* why, bool once) { g_refusals.push_back({fn, why ? why : "", once}); }
void note_call(const char*) {}
bool image_native(uint32_t, KilnHandle*, std::shared_ptr<MarkerLoan>&) { return false; }
static uint64_t g_clock_ms = 1000;
uint64_t now_ms() { return g_clock_ms; }
void fill_terrain(EmfApi*) {}
}  // namespace kemf
using namespace kemf;

namespace {

// ------------------------------------------------------------------------------------- the fake kiln.markers ----
struct Rec {
    uint32_t surfaces = 0;
    KilnVec3 pos{};
    uint32_t follow = 0;  // the entity the anchor was captured for
    std::string text;
    uint32_t icon = 0;
};
using LKey = std::pair<KilnOwner, std::string>;
using SKey = std::tuple<KilnOwner, uint32_t, std::string>;  // recipient 0 = every player
std::map<KilnOwner, std::string> g_bound;
std::map<LKey, Rec> g_local;
std::map<SKey, Rec> g_sent;
std::set<SKey> g_suppressed;
std::vector<std::string> g_calls;
std::set<uint32_t> g_players, g_client_entities, g_server_entities;
std::map<uint64_t, uint32_t> g_anchors;
uint64_t g_next_anchor = 100;
std::vector<KilnMarkerGameRowDetail> g_rows;
bool g_tick_thread = true;
uintptr_t g_worlds[3] = {0x1000, 0, 0x3000};

std::string str(KilnStr s) { return std::string(s.ptr ? s.ptr : "", s.ptr ? s.len : 0); }
bool key_ok(const std::string& k) {
    if (k.empty() || k.size() > 64) return false;
    for (char c : k)
        if (!((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_' || c == '.' || c == ':' || c == '-'))
            return false;
    return true;
}
KilnResult bad(KilnMarkerResult* r, const char* why) {
    std::snprintf(r->reason, sizeof r->reason, "%s", why);
    return KILN_ERR_INVALID_ARGUMENT;
}
KilnResult status(KilnMarkerResult* r, uint32_t s, const char* why = "") {
    r->status = s;
    r->committed = s == KILN_MARKER_ACCEPTED;
    std::snprintf(r->reason, sizeof r->reason, "%s", why);
    return KILN_OK;
}
void reset(KilnMarkerResult* r) {
    const uint32_t size = r->size;
    *r = {};
    r->size = size;
}
bool validate(const KilnMarkerSpec& s, Rec* out) {
    if (!s.surfaces || (s.surfaces & ~7u) || !key_ok(str(s.key))) return false;
    if (!s.follow && (s.position.x < -1000 || s.position.x > 12000 || s.position.z < -1000 || s.position.z > 12000)) return false;
    out->surfaces = s.surfaces;
    out->pos = s.follow ? KilnVec3{} : s.position;
    out->follow = s.follow ? g_anchors.at(s.follow) : 0;
    out->text = str(s.text);
    out->icon = s.icon_type;
    return true;
}

KilnResult KILN_CALL f_bind(KilnOwner owner, KilnStr ns) {
    const std::string n = str(ns);
    if (!owner || !key_ok(n)) return KILN_ERR_INVALID_ARGUMENT;
    for (const auto& [o, b] : g_bound)
        if (b == n && o != owner) return KILN_ERR_INVALID_ARGUMENT;
    g_bound[owner] = n;
    return KILN_OK;
}
KilnResult KILN_CALL f_release_owner(KilnOwner owner) {
    std::erase_if(g_local, [&](const auto& kv) { return kv.first.first == owner; });
    std::erase_if(g_sent, [&](const auto& kv) { return std::get<0>(kv.first) == owner; });
    g_bound.erase(owner);
    return KILN_OK;
}
KilnResult KILN_CALL f_catalog_count(uint32_t* count, uint64_t* generation) {
    *count = 0, *generation = 0;
    return KILN_OK;
}
KilnResult KILN_CALL f_catalog_at(uint32_t, KilnMarkerIcon*) { return KILN_ERR_NOT_FOUND; }
KilnResult KILN_CALL f_resolve(KilnStr, KilnMarkerIcon*, KilnMarkerResult*) { return KILN_ERR_INVALID_ARGUMENT; }
KilnResult KILN_CALL f_world_epoch(uint32_t, uint64_t* epoch) {
    *epoch = 1;
    return KILN_OK;
}
KilnResult KILN_CALL f_capture(KilnOwner, uint32_t kind, uint64_t, KilnEntity entity, KilnMarkerAnchorResult* out) {
    const uint32_t size = out->size;
    *out = {};
    out->size = size;
    g_calls.push_back("capture " + std::to_string(entity));
    if (!(kind == KILN_WORLD_CLIENT ? true : g_tick_thread)) return KILN_ERR_WRONG_THREAD;
    if (!(kind == KILN_WORLD_CLIENT ? g_client_entities : g_server_entities).count(entity)) {
        out->status = KILN_MARKER_NOT_FOUND;
        return KILN_OK;
    }
    out->status = KILN_MARKER_ACCEPTED;
    out->anchor = g_next_anchor++;
    g_anchors[out->anchor] = entity;
    return KILN_OK;
}
KilnResult KILN_CALL f_release_anchor(KilnOwner, KilnMarkerAnchor) { return KILN_OK; }
KilnResult KILN_CALL f_set_local(KilnOwner owner, const KilnMarkerSpec* spec, KilnMarkerResult* r) {
    reset(r);
    Rec rec;
    if (!validate(*spec, &rec)) return bad(r, "invalid");
    if (!g_bound.count(owner)) return bad(r, "not bound");
    g_calls.push_back("set " + str(spec->key));
    g_local[{owner, str(spec->key)}] = rec;
    status(r, KILN_MARKER_ACCEPTED);
    r->affected = 1;
    return KILN_OK;
}
KilnResult KILN_CALL f_remove_local(KilnOwner owner, KilnStr key, KilnMarkerResult* r) {
    reset(r);
    if (!g_local.erase({owner, str(key)})) return status(r, KILN_MARKER_NOT_FOUND, "NotFound");
    status(r, KILN_MARKER_ACCEPTED);
    r->affected = 1;
    return KILN_OK;
}
KilnResult KILN_CALL f_clear_local(KilnOwner owner, KilnMarkerResult* r) {
    reset(r);
    r->affected = static_cast<uint32_t>(std::erase_if(g_local, [&](const auto& kv) { return kv.first.first == owner; }));
    return status(r, KILN_MARKER_ACCEPTED);
}
KilnResult KILN_CALL f_send(KilnOwner owner, KilnEntity to, const KilnMarkerSpec* spec, KilnMarkerResult* r) {
    reset(r);
    Rec rec;
    if (!validate(*spec, &rec)) return bad(r, "invalid");
    if (!g_tick_thread) return KILN_ERR_WRONG_THREAD;
    if (to && !g_players.count(to)) return status(r, KILN_MARKER_NOT_FOUND, "NotFound: player is not connected");
    g_calls.push_back("send " + std::to_string(to) + " " + str(spec->key));
    g_sent[{owner, to, str(spec->key)}] = rec;
    status(r, KILN_MARKER_ACCEPTED);
    r->affected = 1;
    r->queued = to ? 1u : static_cast<uint32_t>(g_players.size());
    return KILN_OK;
}
KilnResult KILN_CALL f_unsend(KilnOwner owner, KilnEntity to, KilnStr key, KilnMarkerResult* r) {
    reset(r);
    if (!g_tick_thread) return KILN_ERR_WRONG_THREAD;
    g_calls.push_back("unsend " + std::to_string(to) + " " + str(key));
    if (!g_sent.erase({owner, to, str(key)})) return status(r, KILN_MARKER_NOT_FOUND, "NotFound");
    status(r, KILN_MARKER_ACCEPTED);
    r->affected = 1;
    r->queued = to ? 1u : static_cast<uint32_t>(g_players.size());
    return KILN_OK;
}
KilnResult KILN_CALL f_clear_sent(KilnOwner, KilnEntity, KilnMarkerResult* r) {
    reset(r);
    return status(r, KILN_MARKER_ACCEPTED);
}
KilnResult KILN_CALL f_suppress(KilnOwner owner, KilnEntity to, KilnStr key, KilnMarkerResult* r) {
    reset(r);
    g_suppressed.insert({owner, to, str(key)});
    return status(r, KILN_MARKER_ACCEPTED);
}
KilnResult KILN_CALL f_subscribe(KilnOwner, KilnMarkerChangedFn, KilnMarkerVisibilityFn, KilnMarkerCatalogFn, void*, KilnHandle* out) {
    *out = 77;
    return KILN_OK;
}
KilnResult KILN_CALL f_unsubscribe(KilnHandle) { return KILN_OK; }
KilnResult KILN_CALL f_game_rows(KilnMarkerGameRowDetail* out, uint32_t cap, uint32_t* n, uint64_t*) {
    *n = static_cast<uint32_t>(g_rows.size());
    for (uint32_t i = 0; out && i < cap && i < *n; ++i) out[i] = g_rows[i];
    return KILN_OK;
}

// ------------------------------------------------------------------------------------- the fake kiln.render ------
bool g_frame = false;  // a camera frame is known
uint64_t g_frame_ms = 0;
constexpr uint64_t kFrameFreshMs = 500;  // native/services/ui/render.cpp kCamFreshMs
// A camera at the origin looking along +z, a 1920 x 1080 screen: x' = 0.5 * x / z, y' = y / z.
bool KILN_CALL r_world_to_screen(const double world[3], float, float, float out[3]) {
    out[0] = out[1] = out[2] = 0;
    if (!g_frame || g_clock_ms - g_frame_ms > kFrameFreshMs || world[2] <= 0) return false;
    out[0] = static_cast<float>((0.5 * world[0] / world[2] * 0.5 + 0.5) * 1920);
    out[1] = static_cast<float>((0.5 - world[1] / world[2] * 0.5) * 1080);
    out[2] = static_cast<float>(world[2]);
    return true;
}

KilnMarkersApi g_markers{};
KilnMarkersMapApi g_map{};
KilnRenderApi g_render{};
KilnApi g_kapi{};

const void* KILN_CALL service(KilnStr name, uint32_t) {
    if (str(name) == KILN_MARKERS_SERVICE) return &g_markers;
    if (str(name) == KILN_MARKERS_MAP_SERVICE) return &g_map;
    if (str(name) == KILN_RENDER_SERVICE) return &g_render;
    return nullptr;
}

Mod g_mod_a;

void wire() {
    g_markers.header = {sizeof g_markers, KILN_MARKERS_VERSION};
    g_markers.bind_owner = &f_bind;
    g_markers.release_owner = &f_release_owner;
    g_markers.catalog_count = &f_catalog_count;
    g_markers.catalog_at = &f_catalog_at;
    g_markers.catalog_resolve = &f_resolve;
    g_markers.world_epoch = &f_world_epoch;
    g_markers.capture_anchor = &f_capture;
    g_markers.release_anchor = &f_release_anchor;
    g_markers.set_local = &f_set_local;
    g_markers.set_local_ex = +[](KilnOwner o, const KilnMarkerSpecEx* s, KilnMarkerResult* r) -> KilnResult { return f_set_local(o, &s->base, r); };
    g_markers.send_ex = +[](KilnOwner o, KilnEntity to, const KilnMarkerSpecEx* s, KilnMarkerResult* r) -> KilnResult { return f_send(o, to, &s->base, r); };
    g_markers.remove_local = &f_remove_local;
    g_markers.clear_local = &f_clear_local;
    g_markers.send = &f_send;
    g_markers.unsend = &f_unsend;
    g_markers.clear_sent = &f_clear_sent;
    g_markers.suppress_sent = &f_suppress;
    g_markers.subscribe = &f_subscribe;
    g_markers.unsubscribe = &f_unsubscribe;
    g_map.header = {sizeof g_map, KILN_MARKERS_MAP_VERSION};
    g_map.game_rows_detail = &f_game_rows;
    g_render.header = {sizeof g_render, KILN_RENDER_VERSION};
    g_render.world_to_screen = &r_world_to_screen;
    g_kapi.service = &service;
    g_kapi.on_tick_thread = [] { return g_tick_thread; };
    g_kapi.world = [](uint32_t kind) { return kind < 3 ? g_worlds[kind] : uintptr_t{0}; };
    g_mod_a.id = "mod-a";
    g_mod_a.owner = 11;
}

struct Fixture {
    EmfApi table{};
    Fixture() {
        static const bool wired = (wire(), true);
        (void)wired;
        markers_shutdown();  // the adapter's statics: every mod's state, the types seen, the queued calls
        g_bound.clear(), g_local.clear(), g_sent.clear(), g_suppressed.clear(), g_calls.clear(), g_anchors.clear();
        g_players.clear(), g_client_entities.clear(), g_server_entities.clear(), g_rows.clear();
        g_refusals.clear();
        g_worlds[0] = 0x1000, g_worlds[2] = 0x3000;
        g_tick_thread = true;
        g_frame = false, g_frame_ms = 0;
        g_clock_ms = 1000;
        g_side = KILN_SIDE_CLIENT;
        g_api = &g_kapi;
        g_caller = &g_mod_a;
        fill_v40(&table);
        fill_markers(&table);
        REQUIRE(table.marker_set);
        REQUIRE(table.marker_remove);
        REQUIRE(table.marker_clear);
        REQUIRE(table.marker_types);
        REQUIRE(table.marker_send);
        REQUIRE(table.marker_unsend);
        REQUIRE(table.world_to_screen);
    }
    ~Fixture() {
        markers_shutdown();
        g_api = nullptr, g_caller = nullptr;
    }
    EmfWorld* sw() { return reinterpret_cast<EmfWorld*>(g_worlds[0]); }
    EmfWorld* cw() { return reinterpret_cast<EmfWorld*>(g_worlds[2]); }
    const Rec* local_of(const std::string& key) {
        const auto it = g_local.find({g_mod_a.owner, key});
        return it == g_local.end() ? nullptr : &it->second;
    }
    const Rec* sent_of(uint32_t to, const std::string& key) {
        const auto it = g_sent.find({g_mod_a.owner, to, key});
        return it == g_sent.end() ? nullptr : &it->second;
    }
    static size_t calls(const std::string& prefix) {
        size_t n = 0;
        for (const auto& c : g_calls) n += c.rfind(prefix, 0) == 0;
        return n;
    }
};

EmfMarker mk(const char* id, double x = 10, double y = 0, double z = 20) {
    EmfMarker m{};
    m.size = sizeof(EmfMarker);
    m.id = id;
    m.x = x;
    m.y = y;
    m.z = z;
    m.flags = EMF_MARKER_WORLD;
    return m;
}

}  // namespace

TEST_CASE("marker_set: a mod's markers on a game, removed and cleared by that mod; refused on the dedicated server") {
    Fixture f;
    const EmfApi* api = &f.table;
    const EmfMarker a = mk("a"), b = mk("b");
    CHECK(api->marker_set(&a));
    CHECK(api->marker_set(&b));
    CHECK(g_bound[g_mod_a.owner] == "emf:mod-a");  // EMF: the owner "emf_tests.exe" in its store; Kiln: the mod's namespace
    CHECK(f.local_of("a"));
    CHECK(f.local_of("b"));
    CHECK(g_local.size() == 2);
    CHECK(api->marker_remove("a"));
    CHECK_FALSE(api->marker_remove("a"));
    CHECK(api->marker_clear() == 1u);
    CHECK(g_local.empty());
    const EmfMarker bad = mk("no spaces");
    g_refusals.clear();
    CHECK_FALSE(api->marker_set(&bad));
    CHECK_FALSE(api->marker_set(&bad));
    // EMF logs the same refusal once per 10 s; kiln-emf asks refuse() for it once per mod and call, the dedup is there
    REQUIRE(g_refusals.size() == 2);
    CHECK(g_refusals[0].once);
    CHECK(g_refusals[0].why == g_refusals[1].why);
    CHECK_FALSE(api->marker_set(nullptr));
    g_side = KILN_SIDE_SERVER;
    CHECK_FALSE(api->marker_set(&a));
}

TEST_CASE("world_to_screen: false without a UI frame; the newest frame's camera when there is one") {
    Fixture f;
    float x = 0, y = 0;
    CHECK_FALSE(f.table.world_to_screen(0, 0, 10, &x, &y));  // no camera frame yet
    g_frame = true, g_frame_ms = g_clock_ms;
    REQUIRE(f.table.world_to_screen(0, 0, 10, &x, &y));
    CHECK(x == doctest::Approx(960));
    CHECK(y == doctest::Approx(540));
    CHECK_FALSE(f.table.world_to_screen(0, 0, -10, &x, &y));  // behind the camera
}

TEST_CASE("marker_send / marker_unsend: through the sender; refused where no world runs it") {
    Fixture f;
    g_players = {5};
    const EmfMarker two[] = {mk("a"), mk("b")};
    CHECK(f.table.marker_send(5, two, 2) == 1u);
    CHECK(f.sent_of(5, "a"));
    CHECK(f.sent_of(5, "b"));
    CHECK(f.table.marker_unsend(5, "a") == 1u);
    CHECK_FALSE(f.sent_of(5, "a"));
    CHECK(f.sent_of(5, "b"));
    g_worlds[0] = 0;  // no server world on this game
    CHECK(f.table.marker_send(5, two, 2) == 0u);
}

TEST_CASE("the client tick: the local player's position, followed entities, and a new client world clears received markers") {
    Fixture f;
    g_client_entities = {77};
    EmfMarker beast = mk("beast", 0, 0, 0);
    beast.entity = 77;
    CHECK(f.table.marker_set(&beast));
    REQUIRE(f.local_of("beast"));
    CHECK(f.local_of("beast")->follow == 77u);  // kiln.markers follows the entity, not the x, y, z
    EmfMarker later = mk("later", 5, 0, 6);
    later.entity = 78;  // the world does not know it yet: drawn at x, y, z, followed once it is there
    CHECK(f.table.marker_set(&later));
    REQUIRE(f.local_of("later"));
    CHECK(f.local_of("later")->follow == 0u);
    CHECK(f.local_of("later")->pos.x == 5);
    g_client_entities.insert(78);
    g_clock_ms += 1000;
    markers_after_step(f.cw(), EMF_WORLD_CLIENT);
    CHECK(f.local_of("later")->follow == 78u);
}

TEST_CASE("marker_types: the types the game's own map entries used") {
    Fixture f;
    const uint32_t type = 0x813080bcu;
    KilnMarkerGameRowDetail row{};
    row.size = sizeof row;
    row.entity = 9;
    row.marker.type = type;
    g_rows.push_back(row);
    EmfMapMarkerType t[4];
    REQUIRE(f.table.marker_types(t, 4) == 1u);
    CHECK(t[0].id == type);
    CHECK(t[0].size == sizeof(EmfMapMarkerType));
    CHECK(f.table.marker_types(nullptr, 0) == 1u);
}

TEST_CASE("the server tick: a new server world starts the sender afresh") {
    Fixture f;
    g_players = {5};
    EmfMarker beast = mk("beast", 0, 0, 0);
    beast.entity = 77;
    REQUIRE(f.table.marker_send(5, &beast, 1) == 1u);
    markers_after_step(f.sw(), EMF_WORLD_SERVER);
    markers_world_stopping(EMF_WORLD_SERVER);  // another world: nothing of the old one is followed
    g_server_entities = {77};
    g_calls.clear();
    g_clock_ms += 5000;
    markers_after_step(f.sw(), EMF_WORLD_SERVER);
    CHECK(Fixture::calls("capture") == 0);
    CHECK(Fixture::calls("send") == 0);
}

TEST_CASE("a new world: a client world's setup drops a server's markers, the map list's state and the UiPlayData; a server's restarts the sender [differs] (marker_set (33): a mod's markers end with the client world; EMF keeps them across worlds)") {
    Fixture f;
    g_players = {5};
    const EmfMarker own = mk("own");
    REQUIRE(f.table.marker_set(&own));
    markers_world_stopping(EMF_WORLD_CLIENT);
    // EMF: the game's own mods keep theirs (one marker left, "own"); Kiln: the mod's markers end with the client world
    CHECK_FALSE(f.table.marker_remove("own"));
    CHECK(f.table.marker_clear() == 0u);
    EmfMarker beast = mk("beast", 0, 0, 0);
    beast.entity = 77;
    REQUIRE(f.table.marker_send(5, &beast, 1) == 1u);
    markers_world_stopping(EMF_WORLD_SERVER);
    g_server_entities = {77};
    g_calls.clear();
    g_clock_ms += 5000;
    markers_after_step(f.sw(), EMF_WORLD_SERVER);
    CHECK(Fixture::calls("send") == 0);  // nothing of the old world is followed
}

TEST_CASE("world_to_screen: false once the newest frame is older than 250 ms (a menu, a loading screen)") {
    Fixture f;
    g_frame = true, g_frame_ms = g_clock_ms;
    float x = 0, y = 0;
    CHECK(f.table.world_to_screen(0, 0, 10, &x, &y));
    g_clock_ms += 1000;
    CHECK_FALSE(f.table.world_to_screen(0, 0, 10, &x, &y));
}

// SPDX-License-Identifier: MIT
// localMarkers.set and playerMarkers.send (v1-gate-media) on the real glue (markers.cpp, included), store and link, in a
// hosting game client (both worlds; a fake core, anchors and surfaces stand-ins as in ready_test.cpp): the handlers
// attach_gate() registers, driven through each kind's action callback as the Gate's turn calls it (cg::Kind ->
// Table::dispatch over the generated descriptors), with kiln.internal.gate and kiln.internal.gate.actions faked so each
// record is seen.
//  - set: a request and Markers.Set's call with the same inputs store the same record (left-out arguments are MarkerSpec's
//    defaults), under the calling mod's namespace (bound on its first marker as Kiln.Markers binds it); the store's own
//    rules refuse in its words; a request without key, position or text is refused gate:range, the store never called;
//  - send: applied only when the player's link took it (MarkerResult.Ok); a marker stored but delivered to nobody yet is
//    refused with committed true in its receipt and stays stored (an identical retry likewise); a recipient that is not
//    connected stores nothing; one record per call, the `sent` view counts accepted sends only, as for the old call.
#include <algorithm>
#include <cmath>
#include <map>
#include <string>
#include <vector>

#include "check.h"
#include "../markers.cpp"
#include "bridge.h"
#include "../../../core/src/entity_stamp.h"
#include "services/kiln_world.h"

// ---- stand-ins for the parts that hook the game or draw (glue.h), as ready_test.cpp's --------------------------------------
namespace kmk {
void pins_start(bool) {}
void pins_pre() {}
void pins_types(PinTypeRead, void*) {}
void pins_ready() {}
void pins_world(const KilnWorldEvent&) {}
void pins_post() {}
const KilnPinsApi kPinsTable = {{sizeof(KilnPinsApi), KILN_PINS_VERSION}, nullptr, nullptr, nullptr, nullptr, nullptr, nullptr};
void anchors_start() {}
void anchors_ready() {}
void anchors_world(const KilnWorldEvent&) {}
void anchors_post(uint32_t) {}
KilnResult anchors_capture(KilnOwner, uint32_t, uint64_t, KilnEntity, KilnMarkerAnchorResult*) { return KILN_ERR_UNAVAILABLE; }
KilnResult anchors_release(KilnOwner, KilnMarkerAnchor) { return KILN_ERR_UNAVAILABLE; }
void anchors_release_owner(KilnOwner) {}
bool anchors_follow(uint64_t, KilnVec3*, uint32_t*) { return false; }
// The reads' case (reads_*): leases 500 to 599 stand for live leases of any owner and world; incarnation = lease + 1000,
// its entity = lease - 400. Every other lease is refused, as before.
uint32_t anchors_retain(KilnOwner, uint32_t, KilnMarkerAnchor lease, uint64_t* serial, char*, size_t) {
    if (lease < 500 || lease >= 600) return KILN_MARKER_INVALID_ANCHOR;
    *serial = lease + 1000;
    return KILN_MARKER_ACCEPTED;
}
void anchors_drop(uint64_t) {}
KilnResult pin_scale_set(KilnOwner, double) { return KILN_ERR_UNAVAILABLE; }
KilnResult pin_scale_get(double*) { return KILN_ERR_UNAVAILABLE; }
bool anchors_entity(uint64_t serial, uint32_t* entity) {
    if (serial < 1500 || serial >= 1600) return false;
    *entity = static_cast<uint32_t>(serial - 1400);
    return true;
}
void surfaces_ready() {}
// A UI Remove waits for client Post. Like surfaces.cpp, identify the local
// row by publisher generation and key, and discard the pick at teardown.
uint64_t picked_generation = 0;
void surfaces_world(const KilnWorldEvent& e, std::vector<Note>*) {
    if (e.kind == KILN_WORLD_CLIENT && e.event == KILN_WORLD_STOPPING) picked_generation = 0;
}
void surfaces_client_post(std::vector<Note>*) {}
void surfaces_apply_deletes() {
    if (picked_generation) g.store->player_delete_local(picked_generation, "before", 100);
    picked_generation = 0;
}
KilnResult game_rules_set(KilnOwner, const KilnMarkerGameRule*, uint32_t) { return KILN_ERR_UNAVAILABLE; }
KilnResult marker_rules_set(KilnOwner, uint32_t, const KilnMarkerRule*, uint32_t) { return KILN_ERR_UNAVAILABLE; }
KilnResult marker_rules_order(KilnOwner, uint32_t, uint64_t*) { return KILN_ERR_UNAVAILABLE; }
KilnResult marker_rule_hits_copy(KilnMarkerRuleHit*, uint32_t, uint32_t*, uint64_t*) { return KILN_ERR_UNAVAILABLE; }
KilnResult hidden_watch_set(KilnOwner, uint32_t) { return KILN_ERR_UNAVAILABLE; }
KilnResult kind_add(KilnOwner, const KilnMarkerKind*, uint32_t*) { return KILN_ERR_UNAVAILABLE; }
KilnResult kind_remove(KilnOwner, uint32_t) { return KILN_ERR_UNAVAILABLE; }
KilnResult kinds_copy(KilnMarkerKind*, uint32_t, uint32_t*) { return KILN_ERR_UNAVAILABLE; }
KilnResult kind_set_on(uint32_t, uint32_t) { return KILN_ERR_UNAVAILABLE; }
KilnResult kind_subscribe(KilnOwner, KilnMarkerKindFilterFn, void*) { return KILN_ERR_UNAVAILABLE; }
IconAnswer icon_answer(uint32_t id, void* ctx) { return CatalogHolder::check(id, ctx); }
KilnResult game_rows_detail_copy(KilnMarkerGameRowDetail*, uint32_t, uint32_t* count, uint64_t*) {
    if (count) *count = 0;
    return KILN_ERR_UNAVAILABLE;
}
KilnResult game_rows_copy(KilnMarkerGameRow*, uint32_t, uint32_t* count, uint64_t*) {
    if (count) *count = 0;
    return KILN_ERR_UNAVAILABLE;
}
}  // namespace kmk

namespace {
// ---- the fake core -----------------------------------------------------------------------------------------------------------
std::string str_of(KilnStr v) { return v.ptr && v.len ? std::string(v.ptr, v.len) : std::string(); }

struct Fake {
    const KilnMarkersApi* markers = nullptr;
    const KilnMarkersBridgeApi* bridge = nullptr;
    KilnTickFn client_post = nullptr, server_post = nullptr;
    KilnWorldEventFn world = nullptr;
    std::map<std::string, KilnGateKindDesc> kinds;  // by registry
    std::map<std::string, uint32_t> first;
    std::map<KilnOwner, std::string> mods;  // owner_info: the bound mod id ("" none)
    KilnOwner revoked = 0;
    void (*on_thread_check)() = nullptr;
    uint32_t generation = 3;
    uint64_t joined = 27;
} F;

struct Rec {
    uint32_t field, outcome, flags;
    KilnOwner owner;
    uint64_t ticket;
    std::string receipt, reason;
};
std::vector<Rec> g_recs;

KilnResult KILN_CALL f_register_kind(KilnOwner, const KilnGateKindDesc* d, uint32_t* kind, uint32_t* first) {
    const std::string name = str_of(d->registry);
    F.kinds[name] = *d;
    *kind = static_cast<uint32_t>(F.kinds.size());
    *first = F.first[name] = 1000 * *kind;
    return KILN_OK;
}
KilnResult KILN_CALL f_unregister_kind(KilnOwner, uint32_t) { return KILN_OK; }
KilnResult KILN_CALL f_owner_info(KilnOwner owner, KilnGateOwnerInfo* out) {
    if (!out || out->size < sizeof *out) return KILN_ERR_INVALID_ARGUMENT;
    std::memset(out, 0, sizeof *out);
    out->size = sizeof *out;
    auto it = F.mods.find(owner);
    if (it == F.mods.end()) return KILN_ERR_REVOKED;
    out->kind = it->second.empty() ? KILN_GATE_OWNER_PLUGIN : KILN_GATE_OWNER_MOD;
    std::snprintf(out->mod, sizeof out->mod, "%s", it->second.c_str());
    std::snprintf(out->label, sizeof out->label, "%s", it->second.empty() ? "plugin:x" : it->second.c_str());
    return owner == F.revoked ? KILN_ERR_REVOKED : KILN_OK;
}
KilnGateInternalApi gate_table() {
    KilnGateInternalApi t{};
    t.header = {sizeof t, KILN_GATE_INTERNAL_VERSION};
    t.kind_desc_size = sizeof(KilnGateKindDesc);
    t.bind_write_size = sizeof(KilnGateBindWrite);
    t.register_kind = &f_register_kind;
    t.unregister_kind = &f_unregister_kind;
    t.owner_info = &f_owner_info;
    return t;
}
const KilnGateInternalApi kGate = gate_table();
const KilnGateActionsInternalApi kActs = {
    {sizeof(KilnGateActionsInternalApi), KILN_GATE_ACTIONS_INTERNAL_VERSION},
    sizeof(KilnGateActionDesc),
    sizeof(KilnGateActionRecord),
    [](KilnOwner, const KilnGateKindDesc*, uint32_t, const KilnGateActionDesc*, uint32_t) -> KilnResult { return KILN_OK; },
    [](const KilnGateActionRecord* r) -> KilnResult {
        g_recs.push_back(Rec{r->field, r->outcome, r->flags, r->owner, r->ticket, str_of(r->receipt), str_of(r->reason)});
        return KILN_OK;
    },
};

KilnCapsApi g_caps_table{};
KilnAssetsApi g_assets_table{};
KilnHooksApi g_hooks_table{};
KilnPlayersApi g_players_table{};
KilnWorldApi g_world_table{};
KilnOwnerRetiringFn g_retiring = nullptr;
KilnResult KILN_CALL c_report(KilnOwner, KilnStr, uint32_t, uint32_t, KilnStr) { return KILN_OK; }
KilnResult KILN_CALL a_read(const KilnAssetKey*, void*, size_t, size_t* len) {
    if (len) *len = 0;
    return KILN_ERR_NOT_FOUND;
}
KilnResult KILN_CALL a_when_ready(void(KILN_CALL*)(void*), void*) { return KILN_OK; }  // the catalog stays warming up
KilnResult KILN_CALL h_subscribe_owner_retiring(KilnOwner, KilnOwnerRetiringFn fn, void*, KilnHandle* out) {
    g_retiring = fn;
    *out = 3;
    return KILN_OK;
}
std::vector<std::pair<KilnOwner, std::string>> g_warnings;
void KILN_CALL k_log(KilnOwner owner, int32_t level, KilnStr text) {
    if (level == KILN_LOG_WARN) g_warnings.emplace_back(owner, str_of(text));
}
KilnResult KILN_CALL k_build_info(KilnBuildInfo* out) {
    out->side = KILN_SIDE_CLIENT;
    std::memset(out->exe_sha256, '0', 64);
    out->exe_sha256[64] = 0;
    return KILN_OK;
}
bool KILN_CALL k_feature(KilnStr name) { return str_of(name) == "world.lifecycle"; }
const void* KILN_CALL k_service(KilnStr name, uint32_t) {
    const std::string n = str_of(name);
    if (n == KILN_CAPS_SERVICE) return &g_caps_table;
    if (n == KILN_ASSETS_SERVICE) return &g_assets_table;
    if (n == KILN_HOOKS_SERVICE) return &g_hooks_table;
    if (n == KILN_PLAYERS_SERVICE) return &g_players_table;
    if (n == KILN_WORLD_SERVICE) return &g_world_table;
    if (n == KILN_GATE_INTERNAL_SERVICE) return &kGate;
    if (n == KILN_GATE_ACTIONS_INTERNAL_SERVICE) return &kActs;
    return nullptr;
}
KilnResult KILN_CALL k_register(KilnOwner, KilnStr name, const void* table) {
    if (str_of(name) == KILN_MARKERS_SERVICE) F.markers = static_cast<const KilnMarkersApi*>(table);
    if (str_of(name) == KILN_MARKERS_BRIDGE_SERVICE) F.bridge = static_cast<const KilnMarkersBridgeApi*>(table);
    return KILN_OK;
}
uint32_t KILN_CALL k_side() { return KILN_SIDE_CLIENT; }
bool KILN_CALL k_on_world_thread(uint32_t) {
    if (F.on_thread_check) F.on_thread_check();
    return true;
}
KilnResult KILN_CALL k_world_tick(KilnOwner, uint32_t kind, int32_t phase, KilnTickFn fn, void*, KilnHandle* out) {
    if (phase != KILN_TICK_PRE) (kind == KILN_WORLD_CLIENT ? F.client_post : F.server_post) = fn;
    if (out) *out = 1;
    return KILN_OK;
}
KilnResult KILN_CALL k_subscribe_world(KilnOwner, KilnWorldEventFn fn, void*, KilnHandle* out) {
    F.world = fn;
    if (out) *out = 2;
    return KILN_OK;
}
KilnApi make_api() {
    g_caps_table.header = {sizeof(KilnCapsApi), KILN_CAPS_VERSION};
    g_caps_table.report = &c_report;
    g_assets_table.header = {sizeof(KilnAssetsApi), KILN_ASSETS_VERSION};
    g_assets_table.resource_read = &a_read;
    g_assets_table.when_resources_ready = &a_when_ready;
    g_hooks_table.header = {sizeof(KilnHooksApi), KILN_HOOKS_VERSION};
    g_hooks_table.subscribe_owner_retiring = &h_subscribe_owner_retiring;
    g_world_table.header = {sizeof g_world_table, KILN_WORLD_VERSION};
    g_world_table.entity_open = [](KilnOwner, uint64_t, uint32_t kind, uint64_t, KilnEntity id, KilnObjectRef* ref) -> KilnResult {
        if (kind != KILN_WORLD_SERVER || id != 100 || !F.generation) return KILN_ERR_NOT_FOUND;
        ref->generation = F.generation;
        return KILN_OK;
    };
    g_players_table.header = {sizeof g_players_table, KILN_PLAYERS_VERSION};
    g_players_table.get = [](KilnEntity id, KilnPlayer* player) -> KilnResult {
        if (id != 100 || !F.joined) return KILN_ERR_NOT_FOUND;
        player->state = KILN_PLAYER_IN_GAME;
        player->entity = id;
        player->handle = 65;
        player->joined_step = F.joined;
        return KILN_OK;
    };
    KilnApi api{};
    api.size = sizeof(KilnApi);
    api.abi_version = KILN_ABI_VERSION;
    api.log = &k_log;
    api.build_info = &k_build_info;
    api.feature = &k_feature;
    api.service = &k_service;
    api.register_service = &k_register;
    api.side = &k_side;
    api.on_world_thread = &k_on_world_thread;
    api.subscribe_world_tick = &k_world_tick;
    api.subscribe_world = &k_subscribe_world;
    return api;
}

constexpr KilnOwner kAlpha = 31, kBeta = 32, kPlugin = 33, kGone = 34, kSquatter = 35, kService = 7;
uint64_t g_ticket = 0;

KilnGateResult act(const char* registry, const KilnGateActionDesc* acts, uint32_t action, KilnGateKey key, KilnOwner owner,
                   const std::string& json) {
    KilnGateBindWrite w{};
    w.size = sizeof w;
    w.bind = KILN_GATE_BIND_ACTION;
    w.field = acts[action].field;
    w.owner = owner;
    w.ticket = ++g_ticket;
    w.json = KilnStr{json.data(), json.size()};
    KilnGateResult out{};
    out.size = sizeof out;
    const KilnGateKindDesc& d = F.kinds[registry];
    if (d.action) d.action(d.user, &key, &w, &out);
    return out;
}
KilnGateResult set(KilnOwner owner, const std::string& json) {
    return act("localMarkers", gs::kLocalMarkersActions, gs::kLocalMarkersActSet, KilnGateKey{sizeof(KilnGateKey), KILN_GATE_KEY_WORLD, 0, 0},
               owner, json);
}
KilnGateResult send(KilnOwner owner, uint32_t to, const std::string& json) {
    return act("playerMarkers", gs::kPlayerMarkersActions, gs::kPlayerMarkersActSend, KilnGateKey{sizeof(KilnGateKey), KILN_GATE_KEY_ENTITY, to, 0},
               owner, json);
}
bool has(const std::string& s, const std::string& part) { return s.find(part) != std::string::npos; }
const kmk::ClientRow* row(const std::vector<kmk::ClientRow>& rows, const std::string& ns, const std::string& key) {
    for (const auto& r : rows)
        if (r.source == KILN_MARKER_LOCAL && r.ns == ns && r.key == key) return &r;
    return nullptr;
}
uint32_t sent_to(uint32_t entity) {
    KilnContentValue v{};
    player_read(nullptr, 0, KilnGateKey{sizeof(KilnGateKey), KILN_GATE_KEY_ENTITY, entity, 0}, &v);
    return static_cast<uint32_t>(v.i);
}
KilnMarkerSpec base_spec(const char* key, const char* text) {
    KilnMarkerSpec s{};
    s.size = sizeof s;
    s.surfaces = KILN_MARKER_COMPASS;
    s.key = KilnStr{key, std::strlen(key)};
    s.position = KilnVec3{3670, 820, 1500};
    s.rgba = 0xffffffffu;
    s.text = KilnStr{text, std::strlen(text)};
    s.show_icon = 1;
    return s;
}
// the hosted loopback's handshake: the server and the hosting player's own receiver exchange their messages
void settle() {
    for (int i = 0; i < 40; ++i) {
        if (F.client_post) F.client_post(nullptr, nullptr);
        uint32_t done = 0;
        F.bridge->pump(1, 16, nullptr, nullptr, &done);
        if (F.server_post) F.server_post(nullptr, nullptr);
        F.bridge->pump(0, 16, nullptr, nullptr, &done);
    }
}

void setup() {
    static KilnApi api = make_api();
    KilnPluginInfo info{};
    info.size = sizeof info;
    CHECK_EQ(kiln_plugin_main(&api, kService, &info), KILN_OK);
    if (info.on_ready) info.on_ready(info.user);
    CHECK(F.markers && F.bridge && F.world && F.client_post && F.server_post);
    CHECK(F.kinds.count("localMarkers") && F.kinds.count("playerMarkers"));
    F.mods = {{kAlpha, "mod.alpha"}, {kBeta, "mod.beta"}, {kPlugin, ""}, {kGone, "mod.gone"}, {kSquatter, "mod.squatter"}};
    for (const uint32_t kind : {static_cast<uint32_t>(KILN_WORLD_CLIENT), static_cast<uint32_t>(KILN_WORLD_SERVER)}) {
        KilnWorldEvent e{sizeof(KilnWorldEvent), KILN_WORLD_STARTED, kind, 1, 0x1000};
        F.world(&e, nullptr);
    }
    g_switches.compass = true;  // the surfaces' rows (a stand-in here)
    g_switches.world = true;
    CHECK_EQ(F.bridge->attach(kService), KILN_OK);  // Kiln.Markers' built-in receiver: markers.send on
}

void set_action() {
    kmk_test::begin();
    // Markers.Set's call, as Kiln.Markers makes it (bind, then set_local) ...
    CHECK_EQ(F.markers->bind_owner(kAlpha, KilnStr{"mod.alpha", 9}), KILN_OK);
    KilnMarkerSpec s = base_spec("old", "Raid entrance");
    KilnMarkerResult r{};
    r.size = sizeof r;
    g_recs.clear();
    CHECK_EQ(F.markers->set_local(kAlpha, &s, &r), KILN_OK);
    CHECK(r.status == KILN_MARKER_ACCEPTED && g_recs.size() == 1 && (g_recs[0].flags & KILN_GATE_ACTION_NOTED));
    // ... and a request with the same inputs: the same record, recorded once
    g_recs.clear();
    KilnGateResult g = set(kAlpha, R"({"key": "new", "position": [3670, 820, 1500], "text": "Raid entrance", "surfaces": 2})");
    CHECK(g.outcome == KILN_GATE_APPLIED);
    if (g.outcome != KILN_GATE_APPLIED) std::printf("  set: %s\n", g.reason);
    CHECK(g_recs.size() == 1 && !(g_recs[0].flags & KILN_GATE_ACTION_NOTED) && g_recs[0].owner == kAlpha && g_recs[0].ticket == g_ticket &&
          g_recs[0].receipt == R"({"affected":1})" && g_recs[0].field == F.first["localMarkers"] + gs::kLocalMarkersActions[gs::kLocalMarkersActSet].field);
    std::vector<kmk::ClientRow> rows;
    g_store.snapshot_client(&rows);
    const kmk::ClientRow *a = row(rows, "mod.alpha", "old"), *b = row(rows, "mod.alpha", "new");
    CHECK(a && b && a->rec.same(b->rec));
    // every argument given, the appearance tail as Markers.Set's Ex call takes it
    KilnMarkerSpecEx ex{};
    ex.base = base_spec("old2", "Boss");
    ex.base.size = sizeof ex;
    ex.base.surfaces = KILN_MARKER_COMPASS | KILN_MARKER_WORLD;
    ex.base.height = 2.5f;
    ex.base.max_distance = 300;
    ex.base.priority = -7;
    ex.base.rgba = 0x9A732BFFu;
    ex.base.text_style = 5;
    ex.base.show_icon = 0;
    ex.appearance = KILN_MARKER_APPEAR_DISTANCE | KILN_MARKER_APPEAR_BAR | KILN_MARKER_APPEAR_SHAPE;
    ex.bar = 0.25f;
    ex.shape = 1;
    CHECK_EQ(F.markers->set_local_ex(kAlpha, &ex, &r), KILN_OK);
    g = set(kAlpha, R"({"key": "new2", "position": [3670, 820, 1500], "text": "Boss", "surfaces": 6, "height": 2.5, "maxDistance": 300,
        "priority": -7, "rgba": 2591239167, "mapLabel": "none", "textStyle": "bossName", "showIcon": false, "showDistance": true,
        "bar": 0.25, "shape": "circle"})");
    CHECK(g.outcome == KILN_GATE_APPLIED);
    rows.clear();
    g_store.snapshot_client(&rows);
    a = row(rows, "mod.alpha", "old2"), b = row(rows, "mod.alpha", "new2");
    CHECK(a && b && a->rec.same(b->rec) && b->rec.appearance == 7u && b->rec.shape == 1u && b->rec.text_style == 5u);
    // false, zero and the defaults' own values are what leaving them out gives
    g = set(kAlpha, R"({"key": "new3", "position": [3670, 820, 1500], "text": "Raid entrance", "surfaces": 2, "height": 0, "maxDistance": 0,
        "priority": 0, "rgba": 4294967295, "mapLabel": "none", "textStyle": "none", "showIcon": true, "showDistance": false, "icon": null,
        "bar": null, "shape": null})");
    rows.clear();
    g_store.snapshot_client(&rows);
    a = row(rows, "mod.alpha", "old"), b = row(rows, "mod.alpha", "new3");
    CHECK(g.outcome == KILN_GATE_APPLIED && a && b && a->rec.same(b->rec));
    // setting it again with the same value: applied, nothing changed
    g_recs.clear();
    g = set(kAlpha, R"({"key": "new", "position": [3670, 820, 1500], "text": "Raid entrance", "surfaces": 2})");
    CHECK(g.outcome == KILN_GATE_APPLIED && g_recs.size() == 1 && g_recs[0].receipt == R"({"affected":0})");
    // a Gate-only mod: its namespace is its mod id, bound on its first marker
    g = set(kBeta, R"({"key": "camp", "position": [1, 2, 3], "text": "", "surfaces": 2})");
    std::string ns;
    CHECK(g.outcome == KILN_GATE_APPLIED && g_store.publisher(kBeta, &ns, nullptr) && ns == "mod.beta");
    CHECK_EQ(F.markers->bind_owner(kBeta, KilnStr{"mod.beta", 8}), KILN_OK);  // Kiln.Markers' later Bind: the same namespace
    // refusals: the request's own (gate:range, the store never called) ...
    struct Bad {
        const char* json;
        const char* needle;
    };
    const Bad bad[] = {
        {"", "\"key\" is required"},
        {"{}", "\"key\" is required"},
        {R"({"key": null, "position": [1, 2, 3], "text": "x"})", "\"key\" is required"},
        {R"({"key": "k", "text": "x"})", "\"position\" is required"},
        {R"({"key": "k", "position": [1, 2, 3]})", "\"text\" is required"},
        {R"({"key": "k", "position": [1, 2], "text": "x"})", "\"position\" is vec3"},
        {R"({"key": "k", "position": [1, 2, 3], "text": 5})", "\"text\" is string"},
        {R"({"key": "k", "position": [1, 2, 3], "text": "x", "shape": "star"})", "\"shape\" is enum"},
        {R"({"key": "k", "position": [1, 2, 3], "text": "x", "follow": 5})", "no argument \"follow\""},
        {R"({"key": "k", "position": [1, 2, 3], "text": "x", "priority": 2147483648})", "\"priority\" is int"},
        {"{\"key\": \"k\",", "not JSON"},
    };
    for (const Bad& x : bad) {
        const uint32_t before = g_store.local_count();
        g_recs.clear();
        g = set(kAlpha, x.json);
        CHECK(g.outcome == KILN_GATE_REFUSED && has(g.reason, "gate:range") && has(g.reason, x.needle) && g_store.local_count() == before &&
              g_recs.size() == 1);
        if (!has(g.reason, x.needle)) std::printf("  %s -> %s\n", x.json, g.reason);
    }
    // ... and the store's, in its words (validate)
    const Bad store_says[] = {
        {R"({"key": "", "position": [1, 2, 3], "text": "x"})", "key"},
        {R"({"key": "bad key", "position": [1, 2, 3], "text": "x"})", "key"},
        {R"({"key": "k", "position": [99999, 2, 3], "text": "x"})", "position"},
        {R"({"key": "k", "position": [1e300, 2, 3], "text": "x"})", "position"},
        {R"({"key": "k", "position": [1, 2, 3], "text": "x", "surfaces": 0})", "surfaces"},
        {R"({"key": "k", "position": [1, 2, 3], "text": "x", "surfaces": 8})", "surfaces"},
        {R"({"key": "k", "position": [1, 2, 3], "text": "x", "priority": 40000})", "priority"},
        {R"({"key": "k", "position": [1, 2, 3], "text": "x", "height": 500})", "height"},
        {R"({"key": "k", "position": [1, 2, 3], "text": "x", "surfaces": 2, "bar": 2})", "bar"},
        {R"({"key": "k", "position": [1, 2, 3], "text": "a\nb"})", "text"},
    };
    for (const Bad& x : store_says) {
        const uint32_t before = g_store.local_count();
        g = set(kAlpha, x.json);
        CHECK(g.outcome == KILN_GATE_REFUSED && has(g.reason, "gate:refused") && has(g.reason, x.needle) && g_store.local_count() == before);
        if (!has(g.reason, x.needle) || !has(g.reason, "gate:refused")) std::printf("  %s -> %s\n", x.json, g.reason);
    }
    g = set(kAlpha, R"({"key": "k", "position": [1, 2, 3], "text": "x", "surfaces": 1, "icon": "type:0000002a"})");
    CHECK(g.outcome == KILN_GATE_REFUSED && has(g.reason, "gate:refused: icon: CatalogNotReady"));
    g = set(kAlpha, R"({"key": "k", "position": [1, 2, 3], "text": "x", "icon": "\u0001"})");
    CHECK(g.outcome == KILN_GATE_REFUSED && has(g.reason, "gate:refused: icon: an icon name is"));
    g = set(kAlpha, R"({"key": "k", "position": [1, 2, 3], "text": "x"})");  // map + compass by default: the map needs an icon
    CHECK(g.outcome == KILN_GATE_REFUSED && has(g.reason, "gate:refused"));
    g_switches.compass = false;
    g = set(kAlpha, R"({"key": "k", "position": [1, 2, 3], "text": "x", "surfaces": 2})");
    CHECK(g.outcome == KILN_GATE_REFUSED && has(g.reason, "gate:unavailable: markers.compass is off"));
    if (!has(g.reason, "gate:unavailable")) std::printf("  compass off -> %s\n", g.reason);
    g_switches.compass = true;
    // the caller: no mod (a plugin's owner), a namespace another owner holds, an unloading mod
    g = set(kPlugin, R"({"key": "k", "position": [1, 2, 3], "text": "x", "surfaces": 2})");
    CHECK(g.outcome == KILN_GATE_REFUSED && has(g.reason, "gate:refused") && has(g.reason, "mod id"));
    CHECK_EQ(F.markers->bind_owner(kService, KilnStr{"mod.squatter", 12}), KILN_OK);
    g = set(kSquatter, R"({"key": "k", "position": [1, 2, 3], "text": "x", "surfaces": 2})");
    CHECK(g.outcome == KILN_GATE_REFUSED && has(g.reason, "NamespaceInUse") && has(g.reason, "mod.squatter"));
    g = set(kGone, R"({"key": "k", "position": [1, 2, 3], "text": "x", "surfaces": 2})");
    CHECK(g.outcome == KILN_GATE_APPLIED);
    if (g_retiring) g_retiring(kGone, nullptr);
    F.revoked = kGone;
    g = set(kGone, R"({"key": "k2", "position": [1, 2, 3], "text": "x", "surfaces": 2})");
    CHECK(g.outcome == KILN_GATE_REFUSED && has(g.reason, "gate:revoked"));
    rows.clear();
    g_store.snapshot_client(&rows);
    CHECK(row(rows, "mod.gone", "k") == nullptr);  // the unloading mod's request markers went with it
    kmk_test::end("gate.localMarkers_set");
}

void send_action() {
    kmk_test::begin();
    // a network player (entity 12) whose link has not said HELLO: the server stores the marker, delivers to nobody yet
    KilnMarkerPeer p{};
    p.size = sizeof p;
    p.role = kmk::kRoleServer;
    p.peer = 0x40;
    p.route = kmk::kRouteNetwork;
    p.entity = 12;
    p.max_message_bytes = 16384;
    p.flags = kmk::kHasPlayer | kmk::kNetworkReady | kmk::kHasMarkersChannel;
    p.generation = 77;
    p.record_schema = 3;
    CHECK_EQ(F.bridge->peer_up(&p), KILN_OK);
    const std::string camp = R"({"key": "camp", "position": [3670, 820, 1500], "text": "Camp", "surfaces": 2})";
    g_recs.clear();
    KilnGateResult g = send(kAlpha, 12, camp);
    CHECK(g.outcome == KILN_GATE_REFUSED && has(g.reason, "gate:refused: stored, not delivered (unsend or clear removes it); NotReady: stored") &&
          !has(g.reason, "retr") && !has(g.reason, "rolled"));
    std::printf("  stored, not delivered: %s\n", g.reason);
    CHECK(g_recs.size() == 1 && g_recs[0].outcome == KILN_GATE_REFUSED && g_recs[0].ticket == g_ticket && has(g_recs[0].reason, "full or stalled)") &&
          g_recs[0].receipt == R"({"committed":true,"affected":1,"queued":0,"refused":1,"delivery":"notReady"})" &&
          g_recs[0].field == F.first["playerMarkers"] + gs::kPlayerMarkersActions[gs::kPlayerMarkersActSend].field);
    if (!g_recs.empty()) std::printf("  its receipt: %s\n", g_recs[0].receipt.c_str());
    CHECK_EQ(sent_to(12), 0u);
    // the identical retry: still stored (nothing changed), still not delivered, one more record
    g_recs.clear();
    g = send(kAlpha, 12, camp);
    CHECK(g.outcome == KILN_GATE_REFUSED && g_recs.size() == 1 && has(g_recs[0].receipt, R"("committed":true,"affected":0)") &&
          has(g_recs[0].receipt, R"("delivery":"notReady")"));
    if (!g_recs.empty()) std::printf("  identical retry's receipt: %s\n", g_recs[0].receipt.c_str());
    // the old call's record for the same: noted, refused, as before (unchanged)
    g_recs.clear();
    KilnMarkerSpec s = base_spec("camp", "Camp");
    KilnMarkerResult r{};
    r.size = sizeof r;
    CHECK_EQ(F.markers->send(kAlpha, 12, &s, &r), KILN_OK);
    CHECK(r.committed == 1 && r.status == KILN_MARKER_NOT_READY && g_recs.size() == 1 && (g_recs[0].flags & KILN_GATE_ACTION_NOTED) &&
          g_recs[0].outcome == KILN_GATE_REFUSED);
    // a recipient that is not connected: nothing stored
    g_recs.clear();
    g = send(kAlpha, 99, camp);
    CHECK(g.outcome == KILN_GATE_REFUSED && has(g.reason, "NotFound") && !has(g.reason, "stored") && g_recs.size() == 1 &&
          g_recs[0].receipt == R"({"committed":false,"affected":0,"queued":0,"refused":0,"delivery":"notFound"})");
    // the request's own refusals and the store's words, as for set
    g = send(kAlpha, 12, R"({"position": [1, 2, 3], "text": "x"})");
    CHECK(g.outcome == KILN_GATE_REFUSED && has(g.reason, "gate:range: send: \"key\" is required"));
    g = send(kAlpha, 12, R"({"key": "k", "position": [1, 2, 3], "text": "x", "surfaces": 9})");
    CHECK(g.outcome == KILN_GATE_REFUSED && has(g.reason, "gate:refused") && has(g.reason, "surfaces"));
    g = send(kAlpha, 12, R"({"key": "k", "position": [1, 2, 3], "text": "x", "surfaces": 1, "icon": "type:0000002a"})");
    CHECK(g.outcome == KILN_GATE_REFUSED && has(g.reason, "icon"));

    // the hosting player (entity 100) through the loopback: once its receiver said HELLO, a send is taken
    KilnMarkerPeer srv{};
    srv.size = sizeof srv;
    srv.role = kmk::kRoleServer;
    srv.peer = kmk::kLoopbackServerPeer;
    srv.route = kmk::kRouteLoopback;
    srv.entity = 100;
    srv.max_message_bytes = 16384;
    srv.flags = kmk::kHasPlayer | kmk::kNetworkReady | kmk::kHasMarkersChannel;
    srv.generation = 9;
    srv.record_schema = 3;
    KilnMarkerPeer cli = srv;
    cli.role = kmk::kRoleClient;
    cli.peer = kmk::kServerPeer;
    cli.entity = 0;
    cli.flags = kmk::kNetworkReady | kmk::kHasMarkersChannel;
    CHECK_EQ(F.bridge->peer_up(&srv), KILN_OK);
    CHECK_EQ(F.bridge->peer_up(&cli), KILN_OK);
    settle();
    g_recs.clear();
    g = send(kAlpha, 100, R"({"key": "host", "position": [3670, 820, 1500], "text": "Host", "surfaces": 2, "showDistance": true})");
    CHECK(g.outcome == KILN_GATE_APPLIED && g_recs.size() == 1 && g_recs[0].outcome == KILN_GATE_APPLIED &&
          g_recs[0].receipt == R"({"committed":true,"affected":1,"queued":1,"refused":0,"delivery":"accepted"})");
    if (g.outcome != KILN_GATE_APPLIED) std::printf("  loopback send -> %s\n", g.reason);
    if (!g_recs.empty()) std::printf("  accepted receipt: %s\n", g_recs[0].receipt.c_str());
    CHECK_EQ(sent_to(100), 1u);  // the `sent` view counts the accepted request, as the old call's
    CHECK_EQ(F.markers->send(kAlpha, 100, &s, &r), KILN_OK);
    CHECK(r.status == KILN_MARKER_ACCEPTED);
    CHECK_EQ(sent_to(100), 2u);
    settle();
    std::vector<kmk::ClientRow> rows;
    g_store.snapshot_client(&rows);
    bool received = false;
    for (const auto& x : rows) received |= x.source == KILN_MARKER_RECEIVED && x.key == "host" && x.ns == "mod.alpha" && x.rec.appearance == 1u;
    CHECK(received);  // the hosting player's own receiver shows the request's marker, its appearance with it

    // Accepted includes an unchanged, already synchronised send. Entity 12 has the same key
    // but is still not ready. Its link must not be retried or counted for entity 100.
    g_recs.clear();
    g = send(kAlpha, 100, camp);
    CHECK(g.outcome == KILN_GATE_APPLIED && g_recs.size() == 1 &&
          g_recs[0].receipt == R"({"committed":true,"affected":0,"queued":0,"refused":0,"delivery":"accepted"})");
    CHECK_EQ(sent_to(100), 3u);
    CHECK_EQ(F.markers->send(kAlpha, 100, &s, &r), KILN_OK);
    CHECK(r.status == KILN_MARKER_ACCEPTED && r.committed && !r.affected && !r.queued && !r.refused);
    CHECK_EQ(sent_to(100), 4u);
    CHECK_EQ(sent_to(12), 0u);
    s = base_spec("broadcast", "For everyone");
    CHECK_EQ(F.markers->send(kAlpha, 0, &s, &r), KILN_OK);
    CHECK(r.status == KILN_MARKER_PARTIAL && r.committed && r.queued == 1 && r.refused == 1);
    CHECK_EQ(sent_to(100), 4u);
    settle();

    // A new target layer equal to the broadcast is a real store change. Player 12 still
    // has no HELLO. The matching broadcast on the host cannot make this send successful.
    const std::string same = R"({"key":"broadcast","position":[3670,820,1500],"text":"For everyone","surfaces":2})";
    g_recs.clear();
    g = send(kAlpha, 12, same);
    CHECK(g.outcome == KILN_GATE_REFUSED && has(g.reason, "NotReady") && g_recs.size() == 1 &&
          g_recs[0].owner == kAlpha && g_recs[0].ticket == g_ticket && !(g_recs[0].flags & KILN_GATE_ACTION_NOTED) &&
          g_recs[0].receipt == R"({"committed":true,"affected":1,"queued":0,"refused":1,"delivery":"notReady"})");
    CHECK_EQ(sent_to(12), 0u);
    CHECK_EQ(F.markers->unsend(kAlpha, 12, s.key, &r), KILN_OK);
    CHECK(r.affected == 1 && r.committed);
    g_recs.clear();
    CHECK_EQ(F.markers->send(kAlpha, 12, &s, &r), KILN_OK);
    CHECK(r.status == KILN_MARKER_NOT_READY && r.committed && r.affected == 1 && !r.queued && r.refused == 1);
    CHECK(g_recs.size() == 1 && g_recs[0].outcome == KILN_GATE_REFUSED && (g_recs[0].flags & KILN_GATE_ACTION_NOTED));
    CHECK_EQ(sent_to(12), 0u);

    // The ready host already has the broadcast. Its own identical override pins
    // that value without queuing a duplicate. Unsend reveals the new broadcast.
    g_recs.clear();
    g = send(kAlpha, 100, same);
    CHECK(g.outcome == KILN_GATE_APPLIED && sent_to(100) == 5 && g_recs.size() == 1 &&
          g_recs[0].receipt == R"({"committed":true,"affected":1,"queued":0,"refused":0,"delivery":"accepted"})");
    s = base_spec("broadcast", "Changed");
    CHECK_EQ(F.markers->send(kAlpha, 0, &s, &r), KILN_OK);
    CHECK(r.committed && r.affected == 1 && !r.queued && !r.refused);
    auto host_sees = [&](const char* label) {
        settle();
        rows.clear();
        g_store.snapshot_client(&rows);
        for (const auto& x : rows)
            if (x.source == KILN_MARKER_RECEIVED && x.ns == "mod.alpha" && x.key == "broadcast") return x.rec.text == label;
        return false;
    };
    CHECK(host_sees("For everyone"));
    CHECK_EQ(F.markers->unsend(kAlpha, 100, s.key, &r), KILN_OK);
    CHECK(host_sees("Changed"));
    kmk_test::end("gate.playerMarkers_send");
}

void ordinary_release_and_rebind() {
    kmk_test::begin();
    constexpr KilnOwner owner = 37;
    F.mods[owner] = "old";
    const std::string mark = R"({"key":"target","position":[1,2,3],"text":"Target","surfaces":2})";
    const auto accepted = sent_to(100);
    CHECK_EQ(send(owner, 100, mark).outcome, KILN_GATE_APPLIED);
    settle();
    // Use the actual release table entry at the server thread check. The request
    // already has an owner and binding, but hasn't taken the server lock yet.
    auto rebind = [] {
        F.on_thread_check = nullptr;
        CHECK_EQ(F.markers->release_owner(owner), KILN_OK);
        CHECK(!g_store.publisher(owner, nullptr, nullptr));
        CHECK_EQ(F.markers->bind_owner(owner, KilnStr{"new", 3}), KILN_OK);
    };
    F.on_thread_check = rebind;
    g_recs.clear();
    auto g = send(owner, 100, mark);
    CHECK(!F.on_thread_check && g.outcome == KILN_GATE_REFUSED && has(g.reason, "publisher"));
    CHECK(g_recs.size() == 1 && g_recs[0].owner == owner && g_recs[0].ticket == g_ticket &&
          g_recs[0].receipt == R"({"committed":false,"affected":0,"queued":0,"refused":0,"delivery":"notReady"})");
    // Rebinding even the same namespace creates a different publisher.
    auto spec = base_spec("legacy", "Legacy");
    KilnMarkerResult r{};
    r.size = sizeof r;
    F.on_thread_check = rebind;
    CHECK_EQ(F.markers->send(owner, 100, &spec, &r), KILN_OK);
    CHECK(!F.on_thread_check && !r.committed && !r.queued && r.status == KILN_MARKER_NOT_READY);
    CHECK(g_recs.size() == 2 && g_recs[1].outcome == KILN_GATE_REFUSED && (g_recs[1].flags & KILN_GATE_ACTION_NOTED));
    CHECK_EQ(sent_to(100), accepted + 1);

    // Local Set has its own validation before taking the store lock. Release
    // and rebind from the fixture's icon check during that interval.
    auto catalog = std::make_shared<kmk::Catalog>();
    kmk::IconRow icon;
    icon.id = 42;
    icon.key = kmk::canonical_key(icon.id);
    icon.surfaces = KILN_MARKER_MAP;
    catalog->rows.push_back(icon);
    CHECK(g_catalog.publish(catalog, true, ""));
    g_switches.map = true;
    g_store.set_icon_check([](uint32_t id, void*) {
        CHECK_EQ(F.markers->release_owner(owner), KILN_OK);
        CHECK_EQ(F.markers->bind_owner(owner, KilnStr{"fresh", 5}), KILN_OK);
        return kmk::CatalogHolder::check(id, &g_catalog);
    }, nullptr);
    const std::string local = R"({"key":"local","position":[1,2,3],"text":"Local","surfaces":1,"icon":"type:0000002a"})";
    g = set(owner, local);
    g_store.set_icon_check(&kmk::CatalogHolder::check, &g_catalog);
    CHECK(g.outcome == KILN_GATE_REFUSED && has(g.reason, "publisher") && g_recs.size() == 3 && g_recs.back().receipt.empty());
    auto rows = [] {
        settle();
        std::vector<kmk::ClientRow> all;
        g_store.snapshot_client(&all);
        unsigned found = 0;
        for (const auto& x : all) {
            CHECK(x.ns != "old" && x.ns != "new");
            if (x.ns == "fresh") {
                if (x.source == KILN_MARKER_LOCAL && x.key == "local") found |= 1;
                else if (x.source == KILN_MARKER_RECEIVED && x.key == "target") found |= 2;
                else if (x.source == KILN_MARKER_RECEIVED && x.key == "legacy") found |= 4;
                else CHECK(false);
            }
        }
        return found;
    };
    CHECK_EQ(rows(), 0u);
    CHECK_EQ(set(owner, local).outcome, KILN_GATE_APPLIED);
    CHECK_EQ(send(owner, 100, mark).outcome, KILN_GATE_APPLIED);
    CHECK_EQ(F.markers->send(owner, 100, &spec, &r), KILN_OK);
    CHECK(r.committed && r.queued == 1 && r.status == KILN_MARKER_ACCEPTED);
    CHECK_EQ(rows(), 7u);
    CHECK_EQ(sent_to(100), accepted + 3);
    CHECK_EQ(F.markers->release_owner(owner), KILN_OK);
    CHECK_EQ(rows(), 0u);
    g_retiring(owner, nullptr);
    CHECK_EQ(F.markers->bind_owner(owner, KilnStr{"fresh", 5}), KILN_ERR_REVOKED);
    g_switches.map = false;
    kmk_test::end("gate.ordinary_release_and_rebind");
}

void send_during_retirement() {
    kmk_test::begin();
    constexpr KilnOwner owner = 36;
    F.mods[owner] = "mod.retiring";
    auto received = [] {
        settle();
        std::vector<kmk::ClientRow> rows;
        g_store.snapshot_client(&rows);
        for (const auto& r : rows)
            if (r.source == KILN_MARKER_RECEIVED && r.ns == "mod.retiring") return true;
        return false;
    };
    CHECK_EQ(send(owner, 100, R"({"key":"before","position":[1,2,3],"text":"Before","surfaces":2})").outcome, KILN_GATE_APPLIED);
    CHECK(received());
    const auto accepted = sent_to(100);

    // Pause owner_retiring after closing admission but before taking the
    // server lock. The binding and layers still exist until that cleanup.
    kiln::retire::mark(owner);
    g_subs.close_owner(owner);
    CHECK(g_store.publisher(owner, nullptr, nullptr));
    g_recs.clear();
    auto g = send(owner, 100, R"({"key":"late","position":[1,2,3],"text":"Late","surfaces":2})");
    CHECK(g.outcome == KILN_GATE_REFUSED && has(g.reason, "gate:revoked") && g_recs.size() == 1 &&
          g_recs[0].owner == owner && g_recs[0].ticket == g_ticket && g_recs[0].receipt.empty());
    auto s = base_spec("legacy", "Late legacy");
    KilnMarkerResult r{};
    r.size = sizeof r;
    CHECK_EQ(F.markers->send(owner, 100, &s, &r), KILN_ERR_REVOKED);
    CHECK(!r.committed && !r.queued && g_recs.size() == 2 && g_recs[1].owner == owner &&
          g_recs[1].outcome == KILN_GATE_REFUSED && (g_recs[1].flags & KILN_GATE_ACTION_NOTED));
    // Local writes can run on another thread while the observer waits for
    // the server lock. No new marker should appear, even before cleanup.
    const auto before = g_store.local_count();
    g_recs.clear();
    g = set(owner, R"({"key":"late","position":[1,2,3],"text":"Late","surfaces":2})");
    CHECK(g.outcome == KILN_GATE_REFUSED && has(g.reason, "gate:revoked") && g_recs.size() == 1 &&
          g_recs[0].owner == owner && g_recs[0].ticket == g_ticket && g_recs[0].receipt.empty());
    CHECK_EQ(F.markers->set_local(owner, &s, &r), KILN_ERR_REVOKED);
    CHECK(!r.committed && g_recs.size() == 2 && g_recs.back().outcome == KILN_GATE_REFUSED &&
          (g_recs.back().flags & KILN_GATE_ACTION_NOTED));
    CHECK_EQ(g_store.local_count(), before);
    CHECK_EQ(F.markers->bind_owner(owner, KilnStr{"mod.retiring", 12}), KILN_ERR_REVOKED);
    kmk::link_release_owner(owner, true);
    CHECK(!g_store.publisher(owner, nullptr, nullptr));
    kmk::anchors_release_owner(owner);
    CHECK(!received());
    CHECK_EQ(sent_to(100), accepted);
    kmk_test::end("gate.set_and_send_during_retirement");
}

void replace_server_world() {
    kmk_test::begin();
    // tick.cpp can start another world without seeing the previous destroy.
    // Keep the connections and publisher alive across that boundary.
    constexpr KilnOwner owner = 38;
    F.mods[owner] = "mod.world";
    settle();
    const std::string mark = R"({"key":"private","position":[1,2,3],"text":"Private","surfaces":2})";
    CHECK_EQ(send(owner, 100, mark).outcome, KILN_GATE_APPLIED);
    auto shared = base_spec("shared", "Shared");
    KilnMarkerResult r{};
    r.size = sizeof r;
    CHECK_EQ(F.markers->send(owner, 0, &shared, &r), KILN_OK);
    CHECK(r.committed && r.queued == 1);
    settle();
    uint64_t epoch = 0;
    CHECK_EQ(g_store.world_epoch(KILN_WORLD_SERVER, &epoch), KILN_OK);
    CHECK(epoch && sent_to(100));
    g_recs.clear();
    struct End {
        uint64_t epoch;
        unsigned cleared;
    } end{epoch, 0};
    KilnHandle handle = 0;
    auto changed = [](const KilnMarkerChange* c, void* data) {
        if (c->kind != KILN_MARKER_CLEARED || std::string(c->owner) != "mod.world") return;
        auto& end = *static_cast<End*>(data);
        uint64_t live = 0;
        CHECK_EQ(g_store.world_epoch(KILN_WORLD_SERVER, &live), KILN_OK);
        CHECK(!live && c->cause == KILN_MARKER_WORLD_STOPPED && c->world_epoch == end.epoch);
        end.cleared += c->affected;
    };
    CHECK_EQ(F.markers->subscribe(owner, changed, nullptr, nullptr, &end, &handle), KILN_OK);
    KilnWorldEvent replacement{sizeof(KilnWorldEvent), KILN_WORLD_STARTED, KILN_WORLD_SERVER, 3, 0x3000};
    F.world(&replacement, nullptr);
    CHECK_EQ(sent_to(100), 0u);
    CHECK_EQ(end.cleared, 2u);
    F.server_post(nullptr, nullptr);
    CHECK_EQ(end.cleared, 2u);
    CHECK_EQ(F.markers->unsubscribe(handle), KILN_OK);
    CHECK(g_recs.empty());
    // New stores of the same values must be additions while the receiver
    // handshakes again. A prior target or broadcast would make these no-ops.
    CHECK_EQ(send(owner, 100, mark).outcome, KILN_GATE_REFUSED);
    CHECK(g_recs.size() == 1 && has(g_recs.front().receipt, R"("committed":true,"affected":1)"));
    CHECK_EQ(F.markers->send(owner, 0, &shared, &r), KILN_OK);
    CHECK(r.committed && r.affected == 1 && g_recs.size() == 2 && (g_recs.back().flags & KILN_GATE_ACTION_NOTED));
    CHECK_EQ(F.markers->release_owner(owner), KILN_OK);
    kmk_test::end("gate.replace_server_world");
}

void set_across_client_worlds() {
    kmk_test::begin();
    // A local write can span world teardown without losing its publisher.
    // Switch worlds during icon validation with the same owner and key.
    g_switches.map = true;
    g_store.set_icon_check([](uint32_t id, void*) {
        KilnWorldEvent stop{sizeof(KilnWorldEvent), KILN_WORLD_STOPPING, KILN_WORLD_CLIENT, 1, 0x1000};
        F.world(&stop, nullptr);
        KilnWorldEvent start{sizeof(KilnWorldEvent), KILN_WORLD_STARTED, KILN_WORLD_CLIENT, 2, 0x2000};
        F.world(&start, nullptr);
        return kmk::CatalogHolder::check(id, &g_catalog);
    }, nullptr);
    auto spec = base_spec("before", "Before");
    spec.surfaces = KILN_MARKER_MAP;
    spec.icon_type = 42;  // the catalog published in ordinary_release_and_rebind
    KilnMarkerResult r{};
    r.size = sizeof r;
    g_recs.clear();
    CHECK_EQ(F.markers->set_local(kAlpha, &spec, &r), KILN_OK);
    CHECK(!r.committed && r.status == KILN_MARKER_NOT_READY && has(r.reason, "world"));
    CHECK_EQ(g_store.local_count(), 0u);
    CHECK(g_recs.size() == 1 && g_recs[0].outcome == KILN_GATE_REFUSED && (g_recs[0].flags & KILN_GATE_ACTION_NOTED));
    g_store.set_icon_check(&kmk::CatalogHolder::check, &g_catalog);
    CHECK_EQ(F.markers->set_local(kAlpha, &spec, &r), KILN_OK);
    CHECK(r.committed && r.affected == 1 && r.status == KILN_MARKER_ACCEPTED);
    CHECK_EQ(g_store.local_count(), 1u);
    g_switches.map = false;
    kmk_test::end("gate.set_across_client_worlds");
}

void replace_client_world() {
    kmk_test::begin();
    // The local set left a map marker. A Remove from its last UI frame
    // must not delete the same publisher's fresh Gate row before the first Post.
    std::vector<kmk::ClientRow> rows;
    g_store.snapshot_client(&rows);
    CHECK(std::any_of(rows.begin(), rows.end(), [](const auto& row) {
        return row.source == KILN_MARKER_LOCAL && row.key == "before" && row.rec.surfaces == KILN_MARKER_MAP;
    }));
    CHECK(g_store.publisher(kAlpha, nullptr, &kmk::picked_generation) && kmk::picked_generation);
    KilnWorldEvent replacement{sizeof(KilnWorldEvent), KILN_WORLD_STARTED, KILN_WORLD_CLIENT, 3, 0x3000};
    F.world(&replacement, nullptr);
    CHECK(!kmk::picked_generation && !g_store.local_count());
    g_recs.clear();
    const std::string mark = R"({"key":"before","position":[1,2,3],"text":"Fresh","surfaces":2})";
    CHECK_EQ(set(kAlpha, mark).outcome, KILN_GATE_APPLIED);
    F.client_post(nullptr, nullptr);
    CHECK_EQ(g_store.local_count(), 1u);
    CHECK(g_recs.size() == 1 && g_recs[0].receipt == R"({"affected":1})");
    kmk_test::end("gate.replace_client_world");
}

void send_across_server_worlds() {
    kmk_test::begin();
    constexpr KilnOwner owner = 39;
    F.mods[owner] = "mod.restart";
    // Publisher, peer and entity survive while the server changes during
    // validation. Neither a Gate request nor a direct call may cross it.
    auto replace = [] {
        F.on_thread_check = nullptr;
        static uint32_t session = 3;
        KilnWorldEvent start{sizeof(KilnWorldEvent), KILN_WORLD_STARTED, KILN_WORLD_SERVER, ++session, 0x4000};
        F.world(&start, nullptr);
    };
    g_recs.clear();
    F.on_thread_check = replace;
    const auto result = send(owner, 100, R"({"key":"old","position":[1,2,3],"text":"Old","surfaces":2})");
    CHECK(!F.on_thread_check && result.outcome == KILN_GATE_REFUSED && has(result.reason, "world"));
    CHECK(g_recs.size() == 1 && g_recs[0].receipt == R"({"committed":false,"affected":0,"queued":0,"refused":0,"delivery":"notReady"})");
    auto mark = base_spec("old", "Old");
    KilnMarkerResult r{};
    r.size = sizeof r;
    F.on_thread_check = replace;
    CHECK_EQ(F.markers->send(owner, 100, &mark, &r), KILN_OK);
    CHECK(!F.on_thread_check && !r.committed && r.status == KILN_MARKER_NOT_READY && has(r.reason, "world"));
    CHECK(g_recs.size() == 2 && (g_recs.back().flags & KILN_GATE_ACTION_NOTED));
    CHECK_EQ(F.markers->send(owner, 100, &mark, &r), KILN_OK);
    CHECK(r.committed && r.affected == 1 && g_recs.size() == 3);
    CHECK_EQ(F.markers->release_owner(owner), KILN_OK);
    kmk_test::end("gate.send_across_server_worlds");
}

void recipient_identity() {
    kmk_test::begin();
    const auto& d = F.kinds.at("playerMarkers");
    const auto stamp = kiln::entitystamp::player(65, F.joined);
    const std::string ref = "e:100." + std::to_string(stamp);
    KilnGateKey session = cg::entity(100), generation = cg::entity(100);
    CHECK_EQ(d.resolve_key(d.user, cg::str(ref), &session), KILN_OK);
    CHECK_EQ(session.b, stamp);
    CHECK_EQ(d.resolve_key(d.user, cg::str("e:100.3"), &generation), KILN_OK);
    CHECK_EQ(generation.b, 3u);
    for (auto bad : {"e:0", "e:4294967396", "e:100.", "e:100.-1", "e:100.3x", "e:100.+3", "e:100.4294967296",
                     "e:100.18446744073709551619", "e:100.2305843009213693953", "e:100.3458764513820540929"}) {
        KilnGateKey key{};
        CHECK_EQ(d.resolve_key(d.user, cg::str(bad), &key), KILN_ERR_NOT_FOUND);
    }
    // Unrelated client kinds retain the original 32-bit generation syntax.
    KilnGateKey unused{};
    CHECK_EQ(cg::entity_key(ref, &unused), KILN_ERR_NOT_FOUND);
    const std::string mark = R"({"key":"bound","position":[1,2,3],"text":"Bound","surfaces":2})";
    auto call = [&](uint32_t action, KilnGateKey key, const std::string& args) {
        return act("playerMarkers", gs::kPlayerMarkersActions, action, key, kBeta, args);
    };
    session.b = stamp;  // also exercise pre-resolved binary keys
    CHECK_EQ(d.key_alive(d.user, &session), KILN_GATE_KEY_ALIVE);
    CHECK_EQ(d.key_alive(d.user, &generation), KILN_GATE_KEY_ALIVE);
    CHECK_EQ(call(gs::kPlayerMarkersActSend, cg::entity(0), mark).outcome, KILN_GATE_REFUSED);
    auto overflow = cg::entity(100);
    overflow.a += 1ull << 32;
    CHECK_EQ(call(gs::kPlayerMarkersActSend, overflow, mark).outcome, KILN_GATE_REFUSED);
    CHECK_EQ(call(gs::kPlayerMarkersActSend, session, mark).outcome, KILN_GATE_APPLIED);
    CHECK_EQ(call(gs::kPlayerMarkersActUnsend, generation, R"({"key":"bound"})").outcome, KILN_GATE_APPLIED);
    const auto accepted = sent_to(100);
    ++F.joined;  // a replacement in the same slot even without a generation change
    CHECK_EQ(d.key_alive(d.user, &session), KILN_GATE_KEY_GONE);
    CHECK_EQ(d.key_alive(d.user, &generation), KILN_GATE_KEY_ALIVE);
    ++F.generation;
    CHECK_EQ(d.key_alive(d.user, &generation), KILN_GATE_KEY_GONE);
    for (auto stale : {session, generation}) {
        for (auto action : {gs::kPlayerMarkersActSend, gs::kPlayerMarkersActUnsend, gs::kPlayerMarkersActSuppress, gs::kPlayerMarkersActClear}) {
            auto result = call(action, stale, action == gs::kPlayerMarkersActSend ? mark :
                                            action == gs::kPlayerMarkersActClear ? "{}" : R"({"key":"camp"})");
            CHECK(result.outcome == KILN_GATE_DROPPED && has(result.reason, "gate:stale_key"));
        }
    }
    CHECK_EQ(sent_to(100), accepted);
    session.b = kiln::entitystamp::player(65, F.joined);
    CHECK_EQ(call(gs::kPlayerMarkersActSend, session, mark).outcome, KILN_GATE_APPLIED);
    settle();
    auto received = [] {
        std::vector<kmk::ClientRow> rows;
        g_store.snapshot_client(&rows);
        for (const auto& r : rows)
            if (r.source == KILN_MARKER_RECEIVED && r.ns == "mod.beta" && r.key == "bound") return true;
        return false;
    };
    CHECK(received());
    g_retiring(kBeta, nullptr);
    settle();
    CHECK(!received());
    CHECK(!g_store.publisher(kBeta, nullptr, nullptr));
    CHECK_EQ(call(gs::kPlayerMarkersActSend, session, mark).outcome, KILN_GATE_REFUSED);
    F.joined = 0;
    CHECK_EQ(d.key_alive(d.user, &session), KILN_GATE_KEY_GONE);
    CHECK(sent_to(100) > 0);
    KilnWorldEvent stop{sizeof(KilnWorldEvent), KILN_WORLD_STOPPING, KILN_WORLD_SERVER, 1, 0x1000};
    F.world(&stop, nullptr);
    CHECK_EQ(sent_to(100), 0u);
    CHECK_EQ(send(kAlpha, 100, mark).outcome, KILN_GATE_REFUSED);
    KilnWorldEvent start{sizeof(KilnWorldEvent), KILN_WORLD_STARTED, KILN_WORLD_SERVER, 2, 0x2000};
    F.world(&start, nullptr);
    CHECK_EQ(sent_to(100), 0u);
    kmk_test::end("gate.playerMarkers_recipient");
}

// ---- since 1.0: the reads through the table (get_local, list_client, list_sent) ---------------------------------------------
KilnStr kstr(const char* k) { return KilnStr{k, std::strlen(k)}; }
KilnMarkerRecord record_at(const std::vector<uint8_t>& buf, size_t offset) {
    KilnMarkerRecord r{};
    std::memcpy(&r, buf.data() + offset, sizeof r);
    return r;
}
uint32_t follow_acquire(KilnOwner owner, uint32_t kind, KilnMarkerAnchor lease, uint64_t* serial, char* why, size_t cap, void*) {
    return kmk::anchors_retain(owner, kind, lease, serial, why, cap);
}
void follow_release(uint64_t serial, void*) { kmk::anchors_drop(serial); }

void reads_local() {
    kmk_test::begin();
    constexpr KilnOwner kReader = 40, kOther = 41, kLeaving = 42;
    const KilnMarkersApi* m = F.markers;
    CHECK(m->header.size == sizeof(KilnMarkersApi) && m->header.size >= offsetof(KilnMarkersApi, list_sent) + sizeof(m->list_sent));
    CHECK(m->get_local && m->list_client && m->list_sent);
    CHECK_EQ(m->bind_owner(kReader, kstr("mod.reader")), KILN_OK);
    CHECK_EQ(m->bind_owner(kOther, kstr("mod.other")), KILN_OK);
    CHECK_EQ(m->bind_owner(kLeaving, kstr("mod.leaving")), KILN_OK);
    KilnMarkerRecord rec{};
    rec.size = sizeof rec;
    // the argument rule
    CHECK_EQ(m->get_local(0, kstr("plate"), &rec), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(m->get_local(kReader, kstr("bad key"), &rec), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(m->get_local(kReader, KilnStr{nullptr, 0}, &rec), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(m->get_local(kReader, kstr("plate"), nullptr), KILN_ERR_INVALID_ARGUMENT);
    KilnMarkerRecord small{};
    small.size = offsetof(KilnMarkerRecord, map_scale) - 8;  // below the smallest record taken (392)
    CHECK_EQ(m->get_local(kReader, kstr("plate"), &small), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(m->get_local(kReader, kstr("plate"), &rec), KILN_ERR_NOT_FOUND);  // nothing set
    // every field of set_local_ex reads back
    KilnMarkerSpecEx ex{};
    ex.base = base_spec("plate", "Reader");
    ex.base.size = sizeof ex;
    ex.base.surfaces = KILN_MARKER_COMPASS | KILN_MARKER_WORLD;
    ex.base.position = KilnVec3{3670.25, -0.0, 1500};
    ex.base.height = 2;
    ex.base.max_distance = 50;
    ex.base.rgba = 0xaabbccddu;
    ex.base.priority = -3;
    ex.base.text_style = 2;
    ex.base.show_icon = 0;
    ex.appearance = KILN_MARKER_APPEAR_BAR | KILN_MARKER_APPEAR_SHAPE;
    ex.bar = 0.5f;
    ex.shape = 1;
    ex.image = 77;
    KilnMarkerResult r{};
    r.size = sizeof r;
    CHECK_EQ(m->set_local_ex(kReader, &ex, &r), KILN_OK);
    CHECK_EQ(r.status, KILN_MARKER_ACCEPTED);
    uint64_t gen = 0;
    CHECK(g_store.publisher(kReader, nullptr, &gen));
    std::memset(&rec, 0xee, sizeof rec);
    rec.size = sizeof rec;
    CHECK_EQ(m->get_local(kReader, kstr("plate"), &rec), KILN_OK);
    CHECK(rec.size == sizeof rec && rec.source == KILN_MARKER_LOCAL && rec.recipient == 0u && rec.flags == 0u && rec.owner == kReader);
    CHECK(rec.publisher_generation == gen && rec.follow == 0u && rec.follow_entity == 0u && rec.scale == 0.0f);
    CHECK(rec.surfaces == (KILN_MARKER_COMPASS | KILN_MARKER_WORLD) && rec.position.x == 3670.25 && rec.position.y == 0 &&
          !std::signbit(rec.position.y) && rec.position.z == 1500);
    CHECK(rec.height == 2.0f && rec.max_distance == 50.0f && rec.icon_type == 0u && rec.rgba == 0xaabbccddu && rec.priority == -3);
    CHECK(rec.map_label_mode == 0u && rec.text_style == 2u && rec.show_icon == 0u);
    CHECK(rec.appearance == (KILN_MARKER_APPEAR_BAR | KILN_MARKER_APPEAR_SHAPE) && rec.bar == 0.5f && rec.shape == 1u && rec.image == 77u);
    CHECK(std::strcmp(rec.ns, "mod.reader") == 0 && std::strcmp(rec.key, "plate") == 0 && std::strcmp(rec.text, "Reader") == 0);
    // a newer caller's larger record: its size and its tail stay
    struct Big {
        KilnMarkerRecord r;
        uint8_t tail[24];
    } big;
    std::memset(&big, 0x5a, sizeof big);
    big.r.size = sizeof big;
    CHECK_EQ(m->get_local(kReader, kstr("plate"), &big.r), KILN_OK);
    CHECK(big.r.size == sizeof big && big.tail[0] == 0x5a && big.tail[23] == 0x5a && std::strcmp(big.r.text, "Reader") == 0);
    // kiln#330: a map size nobody has tried is used as given and said once, in the mod's own name, whichever call has it;
    // another kind of size still gets its own line
    g_warnings.clear();
    KilnMarkerSpecEx sized{};
    sized.base = base_spec("sized", "Sized");
    sized.base.size = sizeof sized;
    sized.appearance = KILN_MARKER_APPEAR_MAP_SCALE;
    sized.map_scale = 40.0f;
    CHECK_EQ(m->set_local_ex(kReader, &sized, &r), KILN_OK);
    sized.map_scale = 50.0f;
    CHECK_EQ(m->set_local_ex(kReader, &sized, &r), KILN_OK);
    (void)m->send_ex(kReader, 1, &sized, &r);
    const auto said = [](const char* what) {
        return std::count_if(g_warnings.begin(), g_warnings.end(), [&](const auto& w) { return w.second.find(what) != std::string::npos; });
    };
    CHECK(said("map scale 40") == 1 && said("map scale") == 1);
    CHECK(!g_warnings.empty() && g_warnings.front().first == kReader);
    CHECK_EQ(m->get_local(kReader, kstr("sized"), &rec), KILN_OK);
    CHECK(rec.map_scale == 50.0f);
    (void)m->set_compass_scale(kReader, 100.0);
    CHECK(said("compass strip scale") == 1);
    (void)m->set_compass_scale(kReader, 0.0);
    CHECK_EQ(m->remove_local(kReader, kstr("sized"), &r), KILN_OK);
    CHECK_EQ(m->get_local(kOther, kstr("plate"), &rec), KILN_ERR_NOT_FOUND);  // the caller's own only
    // a followed record: its incarnation and that incarnation's entity (the stand-in: lease 550 -> 1550, entity 150)
    g_store.set_follow(&follow_acquire, &follow_release, nullptr);
    g_switches.anchors_client = true;
    KilnMarkerSpec fs = base_spec("nameplate", "Name");
    fs.surfaces = KILN_MARKER_WORLD;
    fs.follow = 550;
    CHECK_EQ(m->set_local(kReader, &fs, &r), KILN_OK);
    CHECK_EQ(r.status, KILN_MARKER_ACCEPTED);
    CHECK_EQ(m->get_local(kReader, kstr("nameplate"), &rec), KILN_OK);
    CHECK(rec.flags == KILN_MARKER_RECORD_FOLLOWS && rec.follow == 1550u && rec.follow_entity == 150u && rec.position.x == 0);
    // list_client: every publisher's local records, by namespace then key, then the received ones
    KilnMarkerSpec o = base_spec("a", "Other");
    CHECK_EQ(m->set_local(kOther, &o, &r), KILN_OK);
    KilnMarkerSpec z = base_spec("z", "Leaving");
    CHECK_EQ(m->set_local(kLeaving, &z, &r), KILN_OK);
    uint32_t count = 99;
    CHECK_EQ(m->list_client(nullptr, 1, &count), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(m->list_client(&rec, 1, nullptr), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(m->list_client(&small, 1, &count), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(m->list_client(nullptr, 0, &count), KILN_OK);
    const uint32_t all = count;
    CHECK(all >= 4u);
    std::vector<uint8_t> buf(408 * std::max<size_t>(all + 1, 3), 0x77);
    // a caller's record from before map_scale (392 bytes): the fields up to pad, nothing past its stride
    const uint32_t old_stride = 392;
    std::memcpy(buf.data(), &old_stride, sizeof old_stride);
    CHECK_EQ(m->list_client(reinterpret_cast<KilnMarkerRecord*>(buf.data()), 2, &count), KILN_OK);
    CHECK(record_at(buf, 0).size == 392u && record_at(buf, 392).size == 392u && buf[784] == 0x77);
    std::fill(buf.begin(), buf.end(), uint8_t{0x77});
    const uint32_t stride = 408;
    std::memcpy(buf.data(), &stride, sizeof stride);
    CHECK_EQ(m->list_client(reinterpret_cast<KilnMarkerRecord*>(buf.data()), 2, &count), KILN_OK);
    CHECK_EQ(count, all);  // the full count, two written
    CHECK(record_at(buf, 0).size == 408u && record_at(buf, 408).size == 408u && buf[400] == 0x77 && buf[815] == 0x77 && buf[816] == 0x77);
    CHECK_EQ(m->list_client(reinterpret_cast<KilnMarkerRecord*>(buf.data()), all + 1, &count), KILN_OK);
    CHECK_EQ(count, all);
    std::vector<std::string> mine;
    bool ordered = true, received_last = true, seen_received = false;
    std::pair<std::string, std::string> last_local;
    for (uint32_t i = 0; i < count; ++i) {
        const KilnMarkerRecord x = record_at(buf, size_t{i} * stride);
        const std::string id = std::string(x.ns) + "/" + x.key;
        if (x.source == KILN_MARKER_LOCAL) {
            received_last &= !seen_received;
            const std::pair<std::string, std::string> here{x.ns, x.key};
            ordered &= last_local.first.empty() || here > last_local;
            last_local = here;
        } else {
            seen_received = true;
            CHECK(x.source == KILN_MARKER_RECEIVED && x.owner == 0u);
        }
        if (x.owner == kReader || x.owner == kOther || x.owner == kLeaving) mine.push_back(id);
    }
    CHECK(ordered && received_last);
    const std::vector<std::string> want = {"mod.leaving/z", "mod.other/a", "mod.reader/nameplate", "mod.reader/plate"};
    CHECK(mine == want);
    // a revoked owner has nothing from the moment its revoke began, before its release ran
    kiln::retire::mark(kLeaving);
    CHECK_EQ(m->get_local(kLeaving, kstr("z"), &rec), KILN_ERR_NOT_FOUND);
    CHECK_EQ(m->list_client(nullptr, 0, &count), KILN_OK);
    CHECK_EQ(count, all - 1);
    g_retiring(kLeaving, nullptr);
    CHECK_EQ(m->list_client(nullptr, 0, &count), KILN_OK);
    CHECK_EQ(count, all - 1);
    // removed: nothing
    CHECK_EQ(m->remove_local(kReader, kstr("plate"), &r), KILN_OK);
    CHECK_EQ(m->get_local(kReader, kstr("plate"), &rec), KILN_ERR_NOT_FOUND);
    kmk_test::end("gate.reads_local: get_local and list_client through the table (arguments, every field, stride, order, revoke)");
}

void reads_sent() {
    kmk_test::begin();
    constexpr KilnOwner kSender = 43;
    const KilnMarkersApi* m = F.markers;
    CHECK_EQ(m->bind_owner(kSender, kstr("mod.sender")), KILN_OK);
    uint32_t count = 99;
    KilnMarkerRecord rows[4] = {};
    rows[0].size = sizeof rows[0];
    CHECK_EQ(m->list_sent(0, 0, rows, 4, &count), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(m->list_sent(kSender, 0, rows, 4, nullptr), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(m->list_sent(kSender, 0, nullptr, 4, &count), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(m->list_sent(kSender, 0, rows, 4, &count), KILN_OK);
    CHECK_EQ(count, 0u);
    KilnMarkerResult r{};
    r.size = sizeof r;
    KilnMarkerSpec b = base_spec("b", "Broadcast");
    CHECK_EQ(m->send(kSender, 0, &b, &r), KILN_OK);
    CHECK_EQ(r.committed, 1u);
    KilnMarkerSpec t = base_spec("t", "Target");
    t.priority = 4;
    CHECK_EQ(m->send(kSender, 100, &t, &r), KILN_OK);
    CHECK_EQ(r.committed, 1u);
    KilnMarkerSpec f = base_spec("f", "Follows");
    f.surfaces = KILN_MARKER_WORLD;
    f.follow = 560;  // the stand-in: incarnation 1560, entity 160
    CHECK_EQ(m->send(kSender, 100, &f, &r), KILN_OK);
    CHECK_EQ(r.committed, 1u);
    CHECK_EQ(m->suppress_sent(kSender, 100, kstr("b"), &r), KILN_OK);
    CHECK_EQ(r.committed, 1u);
    CHECK_EQ(m->list_sent(kSender, 0, rows, 4, &count), KILN_OK);
    CHECK_EQ(count, 1u);
    CHECK(rows[0].source == KILN_MARKER_SERVER_BROADCAST && rows[0].recipient == 0u && rows[0].owner == kSender && rows[0].flags == 0u &&
          std::strcmp(rows[0].key, "b") == 0 && std::strcmp(rows[0].text, "Broadcast") == 0 && std::strcmp(rows[0].ns, "mod.sender") == 0);
    rows[0].size = sizeof rows[0];
    CHECK_EQ(m->list_sent(kSender, 100, rows, 4, &count), KILN_OK);
    CHECK_EQ(count, 3u);
    if (count == 3) {
        CHECK(std::strcmp(rows[0].key, "b") == 0 && rows[0].flags == KILN_MARKER_RECORD_SUPPRESSED && rows[0].surfaces == 0u &&
              rows[0].text[0] == 0 && rows[0].rgba == 0u && rows[0].show_icon == 0u && rows[0].source == KILN_MARKER_SERVER_TARGET &&
              rows[0].recipient == 100u);
        CHECK(std::strcmp(rows[1].key, "f") == 0 && rows[1].flags == KILN_MARKER_RECORD_FOLLOWS && rows[1].follow == 1560u &&
              rows[1].follow_entity == 160u && rows[1].position.x == 0);
        CHECK(std::strcmp(rows[2].key, "t") == 0 && rows[2].flags == 0u && rows[2].priority == 4 && rows[2].position.x == 3670 &&
              rows[2].recipient == 100u && std::strcmp(rows[2].text, "Target") == 0);
    }
    CHECK_EQ(m->list_sent(kSender, 99, rows, 4, &count), KILN_OK);  // not connected
    CHECK_EQ(count, 0u);
    CHECK_EQ(m->list_sent(kSender, 100, nullptr, 0, &count), KILN_OK);
    CHECK_EQ(count, 3u);
    // a revoked owner's layers read as empty at once
    kiln::retire::mark(kSender);
    CHECK_EQ(m->list_sent(kSender, 100, nullptr, 0, &count), KILN_OK);
    CHECK_EQ(count, 0u);
    g_retiring(kSender, nullptr);
    CHECK_EQ(m->list_sent(kSender, 0, nullptr, 0, &count), KILN_OK);
    CHECK_EQ(count, 0u);
    kmk_test::end("gate.reads_sent: list_sent through the table (the broadcast, a player's layer with its suppression, a follow, revoke)");
}

}  // namespace

int main() {
    setup();
    set_action();
    send_action();
    send_during_retirement();
    ordinary_release_and_rebind();
    recipient_identity();
    set_across_client_worlds();
    replace_server_world();
    replace_client_world();
    send_across_server_worlds();
    reads_local();
    reads_sent();
    return kmk_test::finish("gate_test");
}

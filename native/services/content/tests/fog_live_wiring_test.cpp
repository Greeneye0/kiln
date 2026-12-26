// SPDX-License-Identifier: MIT
// kiln.content, host test: live fog's wiring in the live back-end (registry_live.cpp, fog_live.h) over the real store
// and a fake render route (the hook table fog_live.cpp fills on the client). What it proves: which game:fog edits the back-end
// hands to the route and which keep their old answers, that a change the route carries is answered PendingResource (never
// Applied), that a field the route refuses at binding fails its change whole before anything is published, and that every
// commit, revert and world end hands the route the composition it must show (world 0 at a world's end). It proves nothing about
// the renderer (fog_render_test.cpp) or the game (fog_live_sigdb_test.py; the owner's client check). Harness stubs as
// registry_live_review_test.cpp. fog_live_wiring_test.sh builds and runs it.
#include <windows.h>
#include <cstdarg>
#include <cstdio>
#include <cstdlib>
#include <cmath>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <map>
#include <set>
#include <stdexcept>
#include <string>
#include <thread>
#include <sys/stat.h>
#include "../content.h"
#include "../refs.h"
#include "../registry/formulas.h"
#include "../registry/report.h"
#include "../registry/schema_ir.h"
#include "../registry_live.h"
#include "../store.cpp"
#include "../registry_live.cpp"

namespace kc {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 1;
KilnResult registry::stage::bound_owner(KilnOwner owner, std::string* mod) {
    if (!owner) return KILN_ERR_REVOKED;
    if (mod) *mod = owner == 113 ? "stack" : "change";
    return KILN_OK;
}
Engine E;
RecipeLayout RL;
DropLayout DL;
std::unordered_map<uint32_t, std::vector<uint8_t>> g_category_guid;
namespace {
alignas(16) uint8_t g_arena[1 << 20];  // the made-up game memory (real addresses, so near memory is within reach)
size_t g_near = 1 << 19;
Registry g_regs[7];  // KILN_CONTENT_ITEMS .. KILN_CONTENT_RANDOM_LOOT
}  // namespace
uintptr_t A(size_t off) { return reinterpret_cast<uintptr_t>(g_arena) + off; }
void logf(int, const char* fmt, ...) {
    va_list a;
    va_start(a, fmt);
    std::vfprintf(stderr, fmt, a);
    va_end(a);
    std::fputc('\n', stderr);
}
bool rd(uintptr_t address, void* out, size_t n) {
    if (address < A(0) || address + n > A(sizeof g_arena)) return false;
    std::memcpy(out, reinterpret_cast<const void*>(address), n);
    return true;
}
size_t write_batch(std::vector<Write>& writes, uintptr_t*) {
    for (const Write& w : writes) std::memcpy(reinterpret_cast<void*>(w.addr), w.bytes, w.n);
    return writes.size();
}
void* near_alloc(uintptr_t, size_t n) {
    void* p = g_arena + g_near;
    g_near += (n + 15) & ~size_t(15);
    return p;
}
void* near_alloc_between(uintptr_t target, uintptr_t, uintptr_t, size_t n) { return near_alloc(target, n); }
Registry& reg(uint32_t kind) { return g_regs[kind]; }
const Entry* Registry::get(uint32_t id) const {
    auto it = by_id.find(id);
    return it == by_id.end() ? nullptr : &entries[it->second];
}
const Entry* Registry::lookup(const std::string& key) const {
    for (const Entry& e : entries)
        if (lower(guid_text(e.guid)) == lower(key) || e.name == key) return &e;
    return nullptr;
}
std::string lower(std::string s) {
    for (char& c : s) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
    return s;
}
std::string guid_text(const uint8_t g[16]) {
    char b[40];
    std::snprintf(b, sizeof b, "%02x%02x%02x%02x-%02x%02x-%02x%02x-%02x%02x-%02x%02x%02x%02x%02x%02x", g[0], g[1], g[2], g[3], g[4], g[5],
                  g[6], g[7], g[8], g[9], g[10], g[11], g[12], g[13], g[14], g[15]);
    return b;
}
std::vector<size_t> g_stack_at = {0x31000, 0x31040};  // where the table's stacks are (newcontent may move them)
bool walk_drop_table(uintptr_t resource, std::vector<DropStackRef>* out) {
    out->clear();
    if (resource != A(0x30000)) return false;
    for (size_t s : g_stack_at) out->push_back({A(s), 0});
    return true;
}
bool patch_code_byte(uintptr_t, uint8_t, uint8_t) { return false; }
uintptr_t type_by_hash(uint32_t) { return 0; }
std::string read_text(uintptr_t, uint64_t) { return {}; }
bool guid_parse(const std::string& s, uint8_t out[16]) {
    std::string h;
    for (char c : s)
        if (c != '-') h += c;
    if (h.size() != 32) return false;
    for (int i = 0; i < 16; ++i) out[i] = static_cast<uint8_t>(std::stoul(h.substr(2 * i, 2), nullptr, 16));
    return true;
}
uint32_t fnv1a(const void* data, size_t n) {
    uint32_t h = 2166136261u;
    for (size_t i = 0; i < n; ++i) h = (h ^ static_cast<const uint8_t*>(data)[i]) * 16777619u;
    return h;
}
// kiln.gamedata's item configs: the sword has a ManaCost config (float at +0x40) with a tooltip row (+0x44, Normal format)
bool gd_item_config_slot(const Entry& e, const std::string& path, GdValueSlot* out, std::string* why) {
    if (e.id != 0x222 || path != "impactValues.0xaf236ece") return *why = "the item has no such configuration (Kiln's live back-end does not add one)", false;
    out->addr = e.addr + 0x40, out->kind = 1000, out->id = e.id, out->field = 7;
    out->f.path = "impactValues.0xaf236ece.value", out->f.offset = 0, out->f.bytes = 4, out->f.vt = KILN_CV_FLOAT, out->f.writable = true;
    out->tip = e.addr + 0x44, out->tip_format = 0;
    return true;
}
bool gd_ui_scale(uint8_t, double v, int64_t* out) { return *out = std::llround(v), true; }
// attr-gear R1's seams: the items in this review have no rows Kiln can write and no config to add (registry_live_test.cpp has them)
bool gd_item_rows(const Entry&, GdItemRows*, std::string* why) { return *why = "none here", false; }
bool gd_item_row_slot(const Entry&, uint32_t, GdValueSlot*, std::string* why) { return *why = "none here", false; }
bool gd_item_config_add(const Entry&, const std::string&, uint32_t, GdConfigAdd*, std::string* why) { return *why = "none here", false; }
// dev.32's gamedata-section registries are not part of this review's cases (registry_gd_live_test.cpp has them)
bool gd_section_entry(uint32_t, const std::string&, uint32_t, Entry*) { return false; }
bool gd_value_slot(uint32_t, const Entry&, const std::string&, GdValueSlot*, std::string* why) { return *why = "none here", false; }
bool gd_shown_config(uint32_t, const Entry&, const std::string&, std::string*, std::string* why) { return *why = "none here", false; }
bool gd_list_size(uint32_t, const Entry&, const std::string&, uint32_t*, std::string* why) { return *why = "none here", false; }
bool gd_event_slots(uint32_t, const Entry&, const std::string&, std::vector<GdValueSlot>*, std::string* why) { return *why = "none here", false; }
bool gd_variant_slots(uint32_t, const Entry&, const std::string&, const std::string&,
                      const std::vector<std::string>&, std::vector<std::vector<GdValueSlot>>*, std::string* why) {
    return *why = "none here", false;
}
void gd_section_written() {}
bool read_recipe_stacks(const Entry&, uint32_t, std::vector<KilnContentStack>*) { return false; }
bool nc_is_new(uint32_t, uint32_t) { return false; }
void nc_pack_add(KilnOwner, uint32_t, const std::string&, const std::string&, ApplyResult*) {}
// packs.cpp's per-mod rollback of a pack that throws: no new content in this test
void nc_pack_mark(KilnOwner) {}
uint32_t nc_pack_rollback(KilnOwner) { return 0; }
void nc_pack_unmark() {}
bool is_kitbash_key(const Schema&, const std::string&) { return false; }
void kitbash(const Schema&, const std::string&, const nlohmann::ordered_json&, const ItemFind&,
             const std::vector<uintptr_t>&, KitbashOut*, uintptr_t) {}
}  // namespace kc

namespace {
using namespace kc;
int checks = 0;
void check(bool yes, const std::string& name) {
    if (!yes) throw std::runtime_error(name);
    ++checks;
}

// ---- the fake render route ----
struct Published {
    uint64_t world = 0;
    std::map<std::string, std::pair<double, size_t>> fields;  // field -> (composed result, rows of live points)
};
size_t live_rows(const registry::FieldOutcome& fo) {
    size_t n = 0;
    for (const auto& r : fo.chain) n += registry::is_live_registry_row(r);
    return n;
}
std::map<std::string, std::string> g_off;           // field -> why the route cannot carry it (parse side)
std::map<std::string, std::string> g_check_refuse;  // field -> why the snapshot cannot carry its composition (binding)
std::vector<Published> g_pub;
uint64_t g_updates = 0, g_published_at = 0;
bool g_foreign = false;
const registry::map::RegMap* g_seen_rm = nullptr;
std::string f_refusal(const std::string& field, const registry::map::RegMap* rm) {
    g_seen_rm = rm;
    const auto it = g_off.find(field);
    return it == g_off.end() ? std::string() : it->second;
}
void f_check(const FogFields& fields, std::map<std::string, std::string>* refused) {
    for (const auto& [name, why] : g_check_refuse)
        if (const auto it = fields.find(name); it != fields.end() && live_rows(*it->second)) (*refused)[name] = why;
}
uint64_t f_publish(const FogFields& fields, uint64_t world, std::map<std::string, std::string>*) {
    Published p;
    p.world = world;
    for (const auto& [name, fo] : fields) p.fields[name] = {fo->result.as_double(), live_rows(*fo)};
    g_pub.push_back(std::move(p));
    g_published_at = g_updates;
    return g_pub.size();
}
std::map<uint64_t, KilnGateResult> g_results;
const FogLiveHooks kFake = {&f_refusal, &f_check, &f_publish, [] { return g_updates; },
    [](const std::string& field, uint64_t world, uint64_t after, float* value) {
        if (after >= g_updates || g_published_at >= g_updates || g_pub.empty() || g_pub.back().world != world)
            return FogLiveHooks::Sample::Waiting;
        if (g_foreign || !g_pub.back().fields.contains(field)) return FogLiveHooks::Sample::Failed;
        *value = static_cast<float>(g_pub.back().fields.at(field).first);
        return FogLiveHooks::Sample::Applied;
    }};

std::shared_ptr<registry::map::RegMap> g_regmap;
const char* const kFields[] = {
    "decorative.density", "decorative.extinction", "dangerous.density", "dangerous.extinction", "deadly.density",
    "deadly.extinction", "cloud.density", "cloud.extinction", "trees.density", "trees.extinction", "weather.rain",
    "weather.snow", "weather.blizzard", "barrier.dangerous", "barrier.deadly", "height.density", "height.extinction",
    "decorative.noiseBlend", "dangerous.noiseBlend", "deadly.noiseBlend", "cloud.noiseBlend", "trees.noiseBlend",
    "cameraFade.slope", "cameraFade.offset", "cameraFade.power",
    "noise.detail.scaleX", "noise.detail.scaleY", "noise.detail.scaleZ", "noise.detail.morphSpeed",
    "noise.cloud.tiling", "noise.cloud.windScale", "noise.barrier.scale", "noise.barrier.morphSpeed",
};

// The start: game:fog's base (every field 1.0 but the height pair), an optional GameStart edit, installed; then a world.
const std::thread::id tick = std::this_thread::get_id();
void start(const std::vector<registry::ModInput>& mods = {}) {
    std::string e;
    store_reset(false, &e);
    for (Registry& r : g_regs) r = Registry{};
    const registry::Schema& sc = registry_schema();
    registry::BaseModel base;
    registry::BaseModel::Entry fog;
    fog.id = "game:fog";
    for (const char* f : kFields) fog.fields[f] = registry::Value::number(1.0);
    fog.fields["height.density"] = registry::Value::number(0.5), fog.fields["height.extinction"] = registry::Value::number(0.25);
    base.registries["fog"].push_back(fog);
    RegistryLive in;
    in.schema = std::make_shared<const registry::Schema>(sc);
    in.on_world_thread = [](uint32_t) { return std::this_thread::get_id() == tick; };
    in.regmap = g_regmap;
    in.base = base;
    in.mods = mods;
    in.result = registry::compose(sc, in.base, {}, mods);
    in.boot_fields = in.result.fields;
    for (const char* f : kFields) in.decoded.insert(std::string("fog.") + f);
    registry_live_install(std::move(in));
    fog_client_event(KILN_WORLD_STARTED, 1);
    registry_live_world_begin(KILN_WORLD_SERVER);
    const auto schema = registry_live_schema();
    {
        std::lock_guard lock(store_mutex());
        registry_live_apply({}, schema.get());
    }
    registry_live_publish();
}
registry::ModInput gamestart(const std::string& mod, const std::string& field, const registry::json& op) {
    const registry::json doc = {{"ir", 1}, {"mod", mod}, {"stage", "alter"}, {"source", mod + "/content/fog.json"},
                                {"edits", {{{"registry", "fog"}, {"select", {{"id", "game:fog"}}}, {"field", field}, {"op", op}}}}};
    registry::ModInput m;
    m.id = mod;
    registry::Batch b;
    std::vector<registry::Refusal> refused;
    std::string err;
    if (!registry::parse_batch(doc, registry_schema(), &b, &refused, &err) || !refused.empty()) throw std::runtime_error("gamestart batch: " + err);
    m.batches.push_back(std::move(b));
    return m;
}

std::string ir(const std::vector<std::pair<std::string, std::string>>& edits) {
    std::string out = R"({"ir":1,"mod":"change","stage":"alter","edits":[)";
    for (size_t i = 0; i < edits.size(); ++i)
        out += std::string(i ? "," : "") + R"({"registry":"fog","select":"game:fog","field":")" + edits[i].first + R"(","op":)" + edits[i].second + "}";
    return out + "]}";
}
// one live change of owner 77: its commit reply (rc in *rc), its handle in *h
RegistryLiveReply change(const std::vector<std::pair<std::string, std::string>>& edits, uint64_t* h = nullptr, KilnResult* rc = nullptr,
                         uint32_t point = KILN_REGISTRY_LIVE_MANUAL) {
    uint64_t handle = 0;
    RegistryLiveReply reply;
    if (registry_live_begin(77, "change", point, &handle) != KILN_OK) throw std::runtime_error("begin");
    registry_live_submit(77, handle, ir(edits), &reply, nullptr);
    const KilnResult r = registry_live_commit(77, handle, &reply);
    if (h) *h = handle;
    if (rc) *rc = r;
    return reply;
}
bool has(const std::string& text, const std::string& needle) { return text.find(needle) != std::string::npos; }
// a float field's composed value may be a 32-bit float's double
bool is(const std::pair<double, size_t>& got, double v, size_t rows) { return got.second == rows && std::fabs(got.first - v) <= 1e-6 * std::max(1.0, std::fabs(v)); }
std::pair<double, size_t> last(const std::string& field) {
    if (g_pub.empty()) return {0, 0};
    const auto it = g_pub.back().fields.find(field);
    return it == g_pub.back().fields.end() ? std::pair<double, size_t>{0, 0} : it->second;
}

// Without the route (the host suites and older releases): game:fog answers as before.
void without_route() {
    g_fog_live = nullptr;
    start();
    check(change({{"decorative.density", R"({"mul":2})"}}).outcome == RegistryLiveOutcome::RestartRequired,
          "no route: a resource field is read at game start (RestartRequired)");
    check(change({{"height.density", "0.1"}}).outcome == RegistryLiveOutcome::RestartRequired, "no route: the height pair as before");
}

// The route carries both parts: a live change is handed over and answered PendingResource, never Applied.
void carried() {
    g_fog_live = &kFake, g_off.clear(), g_check_refuse.clear();
    start();
    g_pub.clear();
    uint64_t h = 0;
    KilnResult rc = KILN_OK;
    RegistryLiveReply r = change({{"decorative.density", R"({"mul":2})"}}, &h, &rc);
    check(rc == KILN_OK && r.outcome == RegistryLiveOutcome::PendingResource && r.accepted == 1, "a carried resource field: PendingResource");
    check(has(r.reason, "next fog update"), "its reply says it waits for the renderer's fog update: " + r.reason);
    check(g_seen_rm == g_regmap.get(), "the route is asked with the start's regmap");
    check(!g_pub.empty() && g_pub.back().world == registry_live_status().world && g_pub.back().world != 0, "handed over for this world");
    check(is(last("decorative.density"), 2.0, 1), "the composed value with its live row");
    // the height pair: no boot mapping (regmap/common marks it unproven), carried through the route's own proof
    uint64_t hh = 0;
    r = change({{"height.density", R"({"mul":3})"}}, &hh, &rc);
    check(rc == KILN_OK && r.outcome == RegistryLiveOutcome::PendingResource && r.accepted == 1, "a carried height field skips the boot mapping");
    check(is(last("height.density"), 1.5, 1) && last("decorative.density").second == 1,
          "both changes' rows handed over together");
    // revert: the composition without it goes to the renderer
    RegistryLiveReply rv;
    check(registry_live_revert(77, h, &rv) == KILN_OK && rv.outcome == RegistryLiveOutcome::Reverted, "revert");
    check(last("decorative.density").second == 0 && last("height.density").second == 1, "the reverted change's rows are gone, the other's stay");
}

// The route is off for a field: a resource field keeps its old answer (with why), a height field is refused (no start writes it).
void route_off() {
    g_fog_live = &kFake, g_check_refuse.clear();
    g_off = {{"height.extinction", "this game build does not qualify render.fog_height"}, {"weather.snow", "the render link failed"}};
    start();
    RegistryLiveReply r = change({{"height.extinction", "0.5"}});
    check(r.outcome == RegistryLiveOutcome::Refused && r.accepted == 0, "an uncarried height field is refused, not RestartRequired");
    check(has(r.reason, "live fog is off here: this game build does not qualify render.fog_height"), "with the route's reason: " + r.reason);
    r = change({{"weather.snow", "0.5"}});
    check(r.outcome == RegistryLiveOutcome::RestartRequired && has(r.reason, "live fog is off here: the render link failed"),
          "an uncarried resource field: RestartRequired, saying why live fog is off: " + r.reason);
    check(change({{"weather.rain", "0.5"}}).outcome == RegistryLiveOutcome::PendingResource, "another field of the same build is carried");
    r = change({{"height.extinction", "0.5"}, {"weather.rain", "0.25"}}, nullptr, nullptr, KILN_REGISTRY_LIVE_WORLD_LOAD);
    check(r.outcome == RegistryLiveOutcome::PendingResource && r.accepted == 1 && r.refused == 1 &&
          has(r.reason, "height.extinction") && has(r.reason, "render.fog_height") && is(last("weather.rain"), 0.25, 2),
          "a pending WorldLoad commit keeps the height refusal and both valid rain layers");
    registry_live_world_stop();
    r = change({{"weather.snow", "0.5"}, {"height.density", "0.75"}}, nullptr, nullptr, KILN_REGISTRY_LIVE_MOD_LOAD);
    check(r.outcome == RegistryLiveOutcome::PendingWorld && r.accepted == 1 && r.refused == 1 &&
          has(r.reason, "RestartRequired: fog.weather.snow") && has(r.reason, "the render link failed"),
          "a pre-world commit keeps the resource field's restart reason");
}

// A route refusal precedes a later exclusive conflict. Manual field conflicts can also leave a valid edit.
void admission_reasons() {
    g_fog_live = &kFake, g_check_refuse.clear();
    auto boot = gamestart("packmod", "weather.blizzard", 0.625);
    boot.batches.front().edits.front().exclusive = true;
    g_off = {{"height.extinction", "height group unavailable"}};
    start({boot});
    auto r = change({{"height.extinction", "0.75"}, {"weather.blizzard", "0.9"}, {"weather.rain", "0.3"}},
                    nullptr, nullptr, KILN_REGISTRY_LIVE_WORLD_LOAD);
    check(r.outcome == RegistryLiveOutcome::PendingResource && r.accepted == 1 && r.refused == 2 &&
          has(r.reason, "height group unavailable") && is(last("weather.rain"), 0.3, 1),
          "WorldLoad keeps the first refusal alongside a valid rain layer: " + r.reason);
    r = change({{"weather.blizzard", "0.9"}, {"weather.snow", "0.4"}});
    check(r.outcome == RegistryLiveOutcome::PendingResource && r.accepted == 1 && r.refused == 1 &&
          has(r.reason, "Conflict (exclusive)") && is(last("weather.snow"), 0.4, 1),
          "a manual conflict is still reported when snow is pending: " + r.reason);
    r = change({{"height.extinction", "0.75"}, {"weather.blizzard", "0.9"}}, nullptr, nullptr, KILN_REGISTRY_LIVE_WORLD_LOAD);
    check(r.outcome == RegistryLiveOutcome::Refused && !r.accepted && r.refused == 2 && has(r.reason, "height group unavailable"),
          "a wholly refused change keeps the first refusal: " + r.reason);
    // Another registry's refusal is no less true because a fog row of the same change waits for the renderer.
    for (uint32_t point : {KILN_REGISTRY_LIVE_MOD_LOAD, KILN_REGISTRY_LIVE_WORLD_LOAD, KILN_REGISTRY_LIVE_HOT_RELOAD, KILN_REGISTRY_LIVE_MANUAL}) {
        auto mixed = registry::json::parse(ir({{"weather.rain", "0.2"}}));
        mixed["edits"].push_back({{"registry", "items"}, {"select", "game:material_t1_wood_logs"}, {"field", "noSuchField"}, {"op", 3}});
        uint64_t h = 0;
        check(registry_live_begin(77, "change", point, &h) == KILN_OK && registry_live_submit(77, h, mixed.dump(), &r, nullptr) == KILN_OK &&
              registry_live_commit(77, h, &r) == KILN_OK && r.outcome == RegistryLiveOutcome::PendingResource && r.accepted == 1 &&
              r.refused == 1 && has(r.reason, "noSuchField"), "the pending text never hides a refused item edit: " + r.reason);
    }
    r = change({{"weather.rain", "0.1"}});
    check(r.outcome == RegistryLiveOutcome::PendingResource && !r.refused && r.reason == kFogPending, "nothing refused: the pending text: " + r.reason);
    g_off.clear();
}

// The snapshot cannot carry a composition: the change fails whole at binding, and nothing of it reaches the renderer.
void refused_at_binding() {
    g_fog_live = &kFake, g_off.clear();
    g_check_refuse = {{"weather.rain", "the composed value is no finite 32-bit float"}};
    start();
    g_pub.clear();
    KilnResult rc = KILN_OK;
    const RegistryLiveReply r = change({{"weather.rain", "0.5"}, {"trees.extinction", "0.3"}}, nullptr, &rc);
    check(r.outcome == RegistryLiveOutcome::Refused && !r.accepted && r.refused == 1, "the manual change is refused whole");
    check(has(r.reason, "live fog: the composed value is no finite 32-bit float"), "naming the route's reason: " + r.reason);
    check(last("weather.rain").second == 0 && last("trees.extinction").second == 0, "none of its rows is handed over (its other field neither)");
    const auto rain = change({{"weather.rain", "0.5"}}, nullptr, nullptr, KILN_REGISTRY_LIVE_WORLD_LOAD);
    check(rain.outcome == RegistryLiveOutcome::Refused && !rain.accepted && rain.refused == 1, "one refused rain entry counts once");
    g_check_refuse["weather.snow"] = "cannot carry snow";
    const auto both = change({{"weather.rain", "0.5"}, {"weather.snow", "0.75"}}, nullptr, nullptr, KILN_REGISTRY_LIVE_WORLD_LOAD);
    check(both.outcome == RegistryLiveOutcome::Refused && !both.accepted && both.refused == 2, "two refused entries count twice");
    const auto mixed = change({{"weather.rain", "0.5"}, {"height.density", "0.75"}}, nullptr, nullptr, KILN_REGISTRY_LIVE_WORLD_LOAD);
    check(mixed.outcome == RegistryLiveOutcome::PendingResource && mixed.refused == 1 && is(last("height.density"), 0.75, 1) &&
          !last("weather.rain").second, "a failed rain entry leaves its valid neighbor pending");
    g_check_refuse.clear();
    check(change({{"trees.extinction", "0.3"}}).outcome == RegistryLiveOutcome::PendingResource && last("trees.extinction").second == 1,
          "a later change of the other field alone goes through");
}

// A GameStart edit and a live change on one field: the composition the route gets holds both rows in registry order.
void mixed_owners() {
    g_fog_live = &kFake, g_off.clear(), g_check_refuse.clear();
    start({gamestart("packmod", "cloud.density", 0.4)});
    g_pub.clear();
    check(change({{"cloud.density", R"({"mul":2})"}}).outcome == RegistryLiveOutcome::PendingResource, "a live change over a GameStart edit");
    check(is(last("cloud.density"), 0.8, 1), "the composed value is the live op over the GameStart value (0.4 x 2)");
}

void world_load() {
    g_fog_live = &kFake, g_off.clear(), g_check_refuse.clear();
    start();
    std::string why;
    check(g_regmap->mapping("fog", "height.density", &why) == registry::map::Mapping::Mapped &&
          g_regmap->field_never_read("fog", "height.density"), "height mapped read-never");
    for (const char* f : kFields) {
        auto boot = gamestart("packmod", f, 0.2);
        std::vector<registry::Refusal> refused;
        registry::refuse_unmapped_edits(*g_regmap, registry_schema(), &boot.batches[0], &refused);
        const bool height = std::string_view(f).starts_with("height.");
        check(fog_height_readable(f) == height, std::string("only the live height pair is live-height-readable ") + f);
        check(refused.empty() && boot.batches[0].edits.size() == 1, std::string("boot ") + f);
    }
    auto r = change({{"height.density", R"({"mul":3})"}, {"trees.density", "0.4"},
                     {"cameraFade.slope", R"({"mul":0.5})"}, {"cameraFade.offset", R"({"mul":0.5})"},
                     {"noise.detail.scaleX", R"({"mul":2})"}, {"decorative.noiseBlend", "0.25"}},
                    nullptr, nullptr, KILN_REGISTRY_LIVE_WORLD_LOAD);
    check(r.outcome == RegistryLiveOutcome::PendingResource && r.accepted == 6 &&
          is(last("trees.density"), 0.4, 1) && is(last("cameraFade.slope"), 0.5, 1) &&
          is(last("cameraFade.offset"), 0.5, 1) && is(last("noise.detail.scaleX"), 2.0, 1) &&
          is(last("decorative.noiseBlend"), 0.25, 1), "WorldLoad pending");
    std::string v;
    check(registry_live_read("fog", "game:fog", "height.density", &v) == KILN_OK && std::stod(v) == 1.5, "live height composition readable");
    check(registry_live_read("fog", "game:fog", "height.density", &v, "change") == KILN_OK && std::stod(v) == 0.5, "reauthor excludes own height");
    check(registry_live_read("fog", "game:fog", "cameraFade.slope", &v) == KILN_OK && std::stod(v) == 0.5, "live cameraFade.slope readable");
    check(registry_live_read("fog", "game:fog", "cameraFade.slope", &v, "change") == KILN_OK && std::stod(v) == 1.0, "reauthor excludes own cameraFade.slope");
    g_off["height.density"] = "unqualified";
    check(!fog_height_readable("height.density"), "unqualified height is not live-height-readable");
    check(registry_live_read("fog", "game:fog", "height.density", &v) == KILN_OK && std::stod(v) == 1.5,
          "mapped height resource still readable even when live fog height is unqualified");
    {
        auto saved = g.in->regmap;
        auto modified = std::make_shared<registry::map::RegMap>(*g.in->regmap);
        modified->registries.at("fog").rows.at("height.density").state = registry::map::RowState::Unproven;
        modified->build.rows["fog.height.density"] = registry::map::BuildRow::Unproven;
        g.in->regmap = modified;
        check(registry_live_read("fog", "game:fog", "height.density", &v) == KILN_ERR_UNAVAILABLE, "unproven + unqualified height: no live read");
        g.in->regmap = saved;
    }
    g_off.clear();
    const auto digest = g_regmap->common_digest;
    g_regmap->common_digest = "changed";
    check(!fog_height_readable("height.density"), "changed digest blocks the resolved view exception");
    const auto read = registry_live_read("fog", "game:fog", "height.density", &v);
    auto invalid = change({{"height.extinction", "0.1"}});
    g_regmap->common_digest = digest;
    check(read == KILN_ERR_UNAVAILABLE && invalid.outcome == RegistryLiveOutcome::Refused && !last("height.extinction").second,
          "renderer proof never bypasses a changed regmap");
    const auto exe = g_regmap->build.exe_sha256;
    g_regmap->build.exe_sha256 = "another build";
    check(!fog_height_readable("height.density"), "another executable blocks the resolved view exception");
    const auto wrong = registry_live_read("fog", "game:fog", "height.density", &v);
    invalid = change({{"height.extinction", "0.1"}});
    g_regmap->build.exe_sha256 = exe;
    check(wrong == KILN_ERR_UNAVAILABLE && invalid.outcome == RegistryLiveOutcome::Refused, "height proof needs the same client record");
}

void selector_order() {
    g_fog_live = &kFake, g_off.clear(), g_check_refuse.clear();
    start();
    uint64_t h = 0;
    RegistryLiveReply r;
    auto batch = registry::json::parse(ir({{"height.density", "2"}, {"weather.rain", "3"}, {"height.extinction", "4"}}));
    batch["edits"][0]["n"] = 17;
    batch["edits"][1]["select"] = {{"id", "game:fog"}, {"where", {{"height.density", 2}}}};
    batch["edits"][2]["select"] = {{"id", "game:fog"}, {"where", {{"weather.rain", 3}}}};
    check(registry_live_begin(77, "change", KILN_REGISTRY_LIVE_MANUAL, &h) == KILN_OK &&
          registry_live_submit(77, h, batch.dump(), &r, nullptr) == KILN_OK && r.accepted == 3 &&
          registry_live_commit(77, h, &r) == KILN_OK && r.outcome == RegistryLiveOutcome::PendingResource, "mixed selectors admitted");
    check(is(last("weather.rain"), 3, 1) && is(last("height.extinction"), 4, 1),
          "a selector sees earlier edits in submission order across the two fog groups");
}

void client_draft() {
    g_fog_live = &kFake, g_off.clear(), g_check_refuse.clear();
    start();
    uint64_t h = 0;
    RegistryLiveReply r;
    check(registry_live_begin(77, "change", KILN_REGISTRY_LIVE_MANUAL, &h) == KILN_OK, "host draft");
    fog_client_event(KILN_WORLD_STOPPING, 1);
    fog_client_event(KILN_WORLD_STARTED, 2);
    auto rc = registry_live_submit(77, h, ir({{"weather.rain", "3"}}), &r, nullptr);
    if (rc == KILN_OK) rc = registry_live_commit(77, h, &r);
    check((rc != KILN_OK || r.outcome == RegistryLiveOutcome::Refused || r.outcome == RegistryLiveOutcome::WorldRequired) &&
          !last("weather.rain").second, "a draft opened under the old client cannot start editing its replacement");

    start();
    g.in->decoded.insert("items.maxStack");
    auto mixed = registry::json::parse(ir({{"cloud.density", "0.75"}}));
    mixed["edits"].push_back({{"registry", "items"}, {"select", "game:material_t1_wood_logs"}, {"field", "maxStack"}, {"op", 30}});
    check(registry_live_begin(77, "change", KILN_REGISTRY_LIVE_MANUAL, &h) == KILN_OK &&
          registry_live_submit(77, h, mixed.dump(), &r, nullptr) == KILN_OK && r.accepted == 2, "both manual edits admitted");
    fog_client_event(KILN_WORLD_STARTED, 2);
    check(!registry_live_status().drafts && registry_live_commit(77, h, &r) == KILN_ERR_NOT_FOUND,
          "a manual draft cannot commit just the other edit after its fog client expires");
}

void startup_label() {
    g_fog_live = &kFake, g_off.clear(), g_check_refuse.clear();
    auto boot = gamestart("packmod", "cloud.density", 0.5);
    boot.batches[0].source = "live:7:2:0:code";  // source is author-supplied metadata
    start({boot});
    auto boot_only = [] {
        const auto result = registry_live_result().value();
        const auto row = registry::report_json(registry_schema(), result, {}).at("fields").at(0);
        return result.fog_samples.empty() && row.at("result") == 0.5 && row.at("winner") == "packmod";
    };
    check(boot_only(), "a GameStart source label cannot put a field on the render route");
    uint64_t h = 0;
    check(change({{"cloud.density", R"({"mul":1.5})"}}, &h).outcome == RegistryLiveOutcome::PendingResource &&
          is(last("cloud.density"), 0.75, 1), "only the live multiplier is a render row");
    RegistryLiveReply reply;
    check(registry_live_revert(77, h, &reply) == KILN_OK && boot_only(), "a revert leaves the startup row alone");

    boot.batches[0].source = "live:" + std::to_string(g_next_change + 1) + ":2:0:code";
    boot.batches[0].edits.front().select.id = "game:missing";
    start({boot});
    check(!g.stage_result->refused.empty(), "the missing startup target has its own refusal");
    reply = change({{"height.density", "0.75"}}, &h, nullptr, KILN_REGISTRY_LIVE_WORLD_LOAD);
    check(reply.outcome == RegistryLiveOutcome::PendingResource && !reply.refused && is(last("height.density"), 0.75, 1),
          "a GameStart refusal cannot reject a live edit with the same source and number");
}

// A reloaded pack changes what will be written at the next start. Live layers
// can match or mask that value and must not affect the restart comparison.
void pack_reload() {
    g_fog_live = &kFake, g_off.clear(), g_check_refuse.clear();
    auto boot = gamestart("packmod", "cloud.density", 0.5);
    boot.batches.front().source = "content/fog.json";
    start({boot});
    RegistrySection section;
    section.mod = boot.id, section.source = boot.batches.front().source, section.rel = boot.id + "/" + section.source;
    auto reload = [&](double value, bool rain) {
        section.batches = gamestart(boot.id, "cloud.density", value).batches;
        auto& batch = section.batches.front();
        batch.source = section.source;
        if (rain) {
            batch.edits.push_back(gamestart(boot.id, "weather.rain", 0.25).batches.front().edits.front());
            batch.edits.back().n = 1;
        }
        ++section.hash;
        const auto schema = registry_live_schema();
        {
            std::lock_guard lock(store_mutex());
            registry_live_apply({section}, schema.get());
        }
        registry_live_publish();
        std::set<std::string> restart;
        const auto result = registry_live_result().value();
        for (const auto& row : result.refused)
            if (row.mod == boot.id && row.reason.starts_with("RestartRequired: ")) restart.insert(row.field);
        return restart;
    };
    check(reload(0.5, false).empty(), "the initial pack matches the boot values");
    uint64_t h = 0;
    check(change({{"cloud.density", R"({"mul":1.5})"}, {"weather.rain", R"({"mul":2})"}}, &h).outcome ==
          RegistryLiveOutcome::PendingResource, "live multipliers over the boot value and game base");
    check(reload(0.75, true) == std::set<std::string>{"cloud.density", "weather.rain"},
          "a pack change matching the live result still needs a restart");
    check(reload(0.5, false).empty(), "returning the pack to its startup values clears the restart notice");
    // Rebuilding after an unrelated entry fails replays the kept pack inputs.
    g.entry_failures[{"items", "packmod:absent"}] = "entry unavailable in this world";
    reload(0.75, true);
    check(is(last("cloud.density"), 0.75, 1) && is(last("weather.rain"), 2, 1),
          "a rebuild cannot slip a new pack field underneath a live edit");
    RegistryLiveReply reply;
    check(registry_live_revert(77, h, &reply) == KILN_OK && is(last("cloud.density"), 0.5, 0) &&
          !g.in->result.fields.contains({"fog", "game:fog", "weather.rain"}), "revert exposes only the actual startup rows");

    // A GameStart code selector can first match the proposed pack, with no rain row written at startup.
    auto conditional = gamestart(boot.id, "weather.rain", 0.25).batches.front();
    conditional.source = "code";
    conditional.stage = registry::Stage::Final;
    conditional.edits.front().select.where = {{"cloud.density", 0.75}};
    boot.batches.push_back(conditional);
    start({boot});
    reload(0.5, false);
    check(!g.in->boot_fields.contains({"fog", "game:fog", "weather.rain"}) &&
          change({{"weather.rain", R"({"mul":2})"}}, &h).outcome == RegistryLiveOutcome::PendingResource,
          "rain starts from the game base when the code selector did not match");
    reload(0.75, false);
    g.entry_failures[{"items", "packmod:absent"}] = "entry unavailable in this world";
    reload(0.75, false);
    check(is(last("weather.rain"), 2, 1), "replaying startup code cannot change live rain before a restart");
    check(registry_live_revert(77, h, &reply) == KILN_OK && !g.in->result.fields.contains({"fog", "game:fog", "weather.rain"}),
          "revert never reveals the newly selected GameStart value");
}

void deferred_base() {
    g_fog_live = &kFake, g_off.clear(), g_check_refuse.clear();
    start({gamestart("packmod", "cloud.density", 0.5)});
    // A deferred decode sees a different cloud value and a rain write the boot writer refused.
    registry::stage::LiveData data;
    data.base = g.in->base;
    data.decoded = g.in->decoded;
    data.result = registry::compose(*g.in->schema, data.base, {},
        {gamestart("packmod", "cloud.density", 0.75), gamestart("other", "weather.rain", 0.25)});
    {
        std::lock_guard lock(store_mutex());
        install_live_base(std::move(data));
    }
    check(change({{"cloud.density", R"({"mul":2})"}, {"weather.rain", R"({"mul":2})"}}).outcome ==
          RegistryLiveOutcome::PendingResource && is(last("cloud.density"), 1, 1) && is(last("weather.rain"), 2, 1),
          "the full base keeps the written cloud value and leaves the refused rain field at its game value");
}

void hosted_reauthor() {
    g_fog_live = &kFake, g_off.clear(), g_check_refuse.clear();
    for (bool stop : {true, false}) {
        start();
        const auto world = registry_live_status().world;
        uint64_t h = 0;
        auto r = change({{"height.extinction", "0.3"}}, &h, nullptr, KILN_REGISTRY_LIVE_WORLD_LOAD);
        check(h && r.outcome == RegistryLiveOutcome::PendingResource, "retained WorldLoad change");
        if (stop) fog_client_event(KILN_WORLD_STOPPING, 1);
        fog_client_event(KILN_WORLD_STARTED, 2);
        registry_live_publish();
        check(registry_live_status().world == world && !registry_live_status().active && !last("height.extinction").second,
              "client rows expire while the host's world stays up");
        uint64_t ticket = 0;
        uint32_t stale = 0;
        const auto rc = registry_live_prepare({{77, "change", KILN_REGISTRY_LIVE_WORLD_LOAD, ir({{"height.extinction", "0.9"}})}},
                                              {{77, h}}, registry_live_epoch(), &ticket, &stale);
        check(rc == KILN_OK && ticket && !stale, "Reauthor can replace the managed host's retained handle, rc=" + std::to_string(rc));
        std::vector<RegistryLiveReply> replies;
        std::vector<uint64_t> handles;
        check(registry_live_install_turn(ticket, 0, &replies, &handles, &stale) == KILN_OK && replies.size() == 2 &&
              replies[0].outcome == RegistryLiveOutcome::PendingResource && replies[1].outcome == RegistryLiveOutcome::Reverted &&
              is(last("height.extinction"), 0.9, 1) && registry_live_status().active == 1, "only the new WorldLoad edit lands");
        fog_client_event(KILN_WORLD_STOPPING, 2);
        if (stop) registry_live_world_stop();
        else registry_live_world_begin(KILN_WORLD_SERVER);
        RegistryLiveReply reply;
        check(registry_live_revert(77, handles.at(0), &reply) == KILN_ERR_NOT_FOUND && !registry_live_status().active,
              "end of host world drops retained handles");
    }
}

void retired_on_restart() {
    g_fog_live = &kFake, g_off.clear(), g_check_refuse.clear();
    start();
    check(change({{"weather.snow", "0.5"}}, nullptr, nullptr, KILN_REGISTRY_LIVE_MOD_LOAD).outcome ==
          RegistryLiveOutcome::PendingResource, "process fog change");
    fog_client_event(KILN_WORLD_STOPPING, 1);
    registry_live_owner_gone(77);
    fog_client_event(KILN_WORLD_STARTED, 2);
    g_pub.clear();
    registry_live_publish();
    check(!g_pub.empty() && !registry_live_status().active, "the replacement registry tick ran owner cleanup");
    for (const auto& p : g_pub)
        check(!p.fields.contains("weather.snow") || !p.fields.at("weather.snow").second,
              "the first refresh cannot publish a retired process owner's rows");
}

void render_report() {
    g_fog_live = &kFake, g_off.clear(), g_check_refuse.clear();
    start({gamestart("packmod", "trees.density", 0.75)});
    auto row = [](const std::string& field) {
        const auto doc = registry::report_json(registry_schema(), registry_live_result().value(), {});
        for (const auto& f : doc.at("fields")) if (f.at("field") == field) return f;
        throw std::runtime_error("missing " + field);
    };
    check(change({{"weather.rain", "0.5"}}).outcome == RegistryLiveOutcome::PendingResource, "pending report");
    registry_live_publish();
    auto f = row("weather.rain");
    check(f["result"].is_null() && f["winner"].is_null() && f["writers"].back()["value"] == 0.5 &&
          row("trees.density")["result"] == 0.75, "pending render has no applied result or winner, startup still does");
    ++g_updates;
    registry_live_publish();
    check(row("weather.rain")["result"] == 0.5 && row("weather.rain")["winner"] == "change", "confirmed render reported");
    g_foreign = true;
    ++g_updates;
    registry_live_publish();
    g_foreign = false;
    f = row("weather.rain");
    check(f["result"].is_null() && f["winner"].is_null(), "lost ownership invalidates the report");
    std::string v;
    check(registry_live_read("fog", "game:fog", "weather.rain", &v) == KILN_OK && std::stod(v) == 0.5,
          "the authored composition stays available after a skipped write");

    // Production posts sliced reports. Changes emit one event, later acknowledgments refresh only the report.
    std::function<void()> work;
    unsigned changes = 0, refreshes = 0;
    g.in->post_live_report = [&](auto job) { work = std::move(job); };
    g.in->changed = [&](registry::Result, bool application) { if (application) ++changes; };
    g.in->report = [&](registry::Result, bool application) { if (!application) ++refreshes; };
    auto pump = [&] {
        registry_live_publish();
        check(bool(work), "posted a sliced report");
        std::thread(std::move(work)).join();
    };
    check(change({{"weather.rain", "0.25"}}).outcome == RegistryLiveOutcome::PendingResource, "second render pending");
    pump();
    check(row("weather.rain")["result"].is_null(), "sliced report also waits for the correct publication");
    ++g_updates;
    pump();
    check(row("weather.rain")["result"] == 0.25 && changes == 1 && refreshes == 1, "confirmation is just a refresh");
    ++g_updates;
    registry_live_publish();
    check(!work, "no report per frame");
    g.in->post_live_report = {}, g.in->changed = {}, g.in->report = {};
}

void before_world() {
    g_fog_live = &kFake, g_off.clear(), g_check_refuse.clear();
    start();
    registry_live_world_stop();
    g_pub.clear();
    auto pending = change({{"weather.blizzard", "0.6"}}, nullptr, nullptr, KILN_REGISTRY_LIVE_MOD_LOAD);
    check(pending.outcome == RegistryLiveOutcome::PendingWorld && g_pub.empty(), "no menu publication from a pending mod load");
    registry_live_world_begin(KILN_WORLD_CLIENT);
    const auto schema = registry_live_schema();
    {
        std::lock_guard lock(store_mutex());
        registry_live_apply({}, schema.get());
    }
    check(g_pub.back().world && is(last("weather.blizzard"), 0.6, 1), "process edit reaches joined client world");
    check(change({{"height.extinction", "0.9"}}, nullptr, nullptr, KILN_REGISTRY_LIVE_HOT_RELOAD).outcome ==
          RegistryLiveOutcome::PendingResource, "HotReload uses live fog");
    g_pub.clear();
    start();
    check(g_pub.size() >= 2 && !g_pub.front().world && !last("weather.blizzard").second, "reinstall disarms old world before replacement");
}

void prepared() {
    g_fog_live = &kFake, g_off.clear(), g_check_refuse.clear();
    start();
    g_pub.clear();
    auto prepare = [&](uint64_t replaced) {
        uint64_t ticket = 0;
        uint32_t stale = 0;
        KilnResult rc = KILN_ERR_INTERNAL;
        std::thread worker([&] {
            std::vector<RegistryLiveCall> calls;
            std::vector<std::pair<KilnOwner, uint64_t>> old;
            if (replaced) old.emplace_back(77, replaced);
            else calls.push_back({77, "change", KILN_REGISTRY_LIVE_WORLD_LOAD, ir({{"height.extinction", "0.9"}})});
            rc = registry_live_prepare(calls, old, registry_live_epoch(), &ticket, &stale);
        });
        worker.join();
        check(rc == KILN_OK && ticket && !stale, "off-thread preparation");
        return ticket;
    };
    std::vector<RegistryLiveReply> replies;
    std::vector<uint64_t> handles;
    uint32_t stale = 0;
    auto land = [&](uint64_t t) { return registry_live_install_turn(t, 0, &replies, &handles, &stale); };
    registry_live_discard(prepare(0));
    uint64_t ticket = prepare(0);
    check(g_pub.empty(), "preparation and discard publish nothing");
    fog_client_event(KILN_WORLD_STOPPING, 1);
    fog_client_event(KILN_WORLD_STARTED, 2);
    check(land(ticket) == KILN_ERR_UNAVAILABLE && stale == 1 && !last("height.extinction").second,
          "a prepared change cannot follow the next client into the same host");
    ticket = prepare(0);
    check(land(ticket) == KILN_OK && replies.size() == 1 && handles.size() == 1 && handles[0] &&
          replies[0].outcome == RegistryLiveOutcome::PendingResource && is(last("height.extinction"), 0.9, 1), "prepared WorldLoad lands pending");
    ticket = prepare(handles[0]);
    check(land(ticket) == KILN_OK && replies.size() == 1 && replies[0].outcome == RegistryLiveOutcome::Reverted &&
          last("height.extinction").second == 0, "replacement-only turn restores");
    ticket = prepare(0);
    registry_live_world_stop();
    check(land(ticket) != KILN_OK && g_pub.back().world == 0 && !last("height.extinction").second, "expired ticket cannot reach menu");
}

void gate_pending() {
    g_fog_live = &kFake, g_off.clear(), g_check_refuse.clear();
    start();
    const KilnGateKindDesc* fog = nullptr;
    for (auto* d : registry_live_gate_kinds(registry_schema()))
        if (std::string(d->registry.ptr, d->registry.len) == "fog") fog = d;
    check(fog && fog->world_kind == KILN_WORLD_CLIENT && fog->side == KILN_SIDE_CLIENT, "Gate fog is client-local even when joined");
    KilnGateKey key{};
    check(fog->resolve_key(fog->user, {"game:fog", 8}, &key) == KILN_OK, "resolve fog");
    const auto* retained = gate_id_of(key.a);
    std::atomic<bool> inserted{true};
    std::thread insert_keys([&] {
        for (int i = 0; i < 512; ++i) {
            const auto id = "game:entry_" + std::to_string(i);
            KilnGateKey other{};
            if (fog->resolve_key(fog->user, {id.data(), id.size()}, &other) != KILN_OK) inserted = false;
        }
    });
    insert_keys.join();
    check(inserted && retained && retained == gate_id_of(key.a) && *retained == "game:fog", "Gate key references survive insertions");
    KilnGateBindWrite w{};
    w.size = sizeof w, w.owner = 85, w.bind = KILN_GATE_BIND_LAYER, w.op = KILN_GATE_OP_SET;
    KilnGateInternalApi gate{};
    gate.header = {sizeof gate, KILN_GATE_INTERNAL_VERSION};
    gate.kind_desc_size = sizeof(KilnGateKindDesc), gate.bind_write_size = sizeof w;
    gate.register_kind = [](KilnOwner, const KilnGateKindDesc*, uint32_t*, uint32_t*) -> KilnResult { return KILN_OK; };
    gate.complete = [](uint64_t ticket, const KilnGateResult* r) -> KilnResult {
        check(!store_locked_here(), "Gate completion outside store");
        check(!g_results.contains(ticket), "Gate ticket completed once");
        g_results[ticket] = *r;
        return KILN_OK;
    };
    check(registry_live_gate_register(&gate, 1, registry_schema()) > 0, "Gate binder registration");
    w.ticket = 1;
    w.value.type = KILN_CV_FLOAT, w.value.f = 0.7;
    for (w.field = 0; w.field < fog->field_count; ++w.field) {
        const auto name = fog->fields[w.field].name;
        if (std::string(name.ptr, name.len) == "height.density") break;
    }
    KilnGateResult result{};
    check(fog->write(fog->user, &key, &w, &result) == KILN_OK && result.outcome == KILN_GATE_PENDING &&
          is(last("height.density"), 0.7, 1), "Gate keeps pending layer");
    registry_live_publish();
    check(g_results.empty(), "no early Gate success");
    w.ticket = 2;
    w.value.f = 0.8;
    check(fog->write(fog->user, &key, &w, &result) == KILN_OK && result.outcome == KILN_GATE_PENDING &&
          is(last("height.density"), 0.8, 1), "Gate replaces pending layer");
    ++g_updates;
    registry_live_publish();
    check(g_results.empty(), "the host registry cannot race the client Gate's pending transition");
    fog_client_pre();
    check(g_results.at(1).outcome == KILN_GATE_DROPPED && g_results.at(2).outcome == KILN_GATE_APPLIED &&
          g_results.at(2).after.f == 0.8f, "only current Gate edit confirmed");
    w.ticket = 3;
    w.value.f = 0.3;
    auto hosted = [&] {
        std::string source = "temporary";
        w.source = {source.data(), source.size()};
        fog->write(fog->user, &key, &w, &result);
    };
    KilnContentValue read{};
    KilnResult read_rc = KILN_ERR_INTERNAL;
    std::thread([&] {
        read_rc = fog->read(fog->user, &key, w.field, &read);
        hosted();
    }).join();
    check(read_rc == KILN_OK && std::fabs(read.f - 0.8) < 1e-6, "hosted Gate reads this world's composition");
    check(result.outcome == KILN_GATE_PENDING && is(last("height.density"), 0.8, 1), "hosted client hands off to registry tick");
    registry_live_publish();
    check(is(last("height.density"), 0.3, 1) && !g_results.count(3), "hosted edit waits for renderer");
    registry_live_owner_gone(85);
    registry_live_publish();
    fog_client_pre();
    check(!last("height.density").second && g_results.at(3).outcome == KILN_GATE_DROPPED, "owner retirement drops Gate layer");
    w.owner = 86, w.ticket = 4;
    std::thread(hosted).join();
    const uint64_t registry_world = registry_live_status().world;
    w.source = {};
    w.owner = 87, w.ticket = 5;
    fog->write(fog->user, &key, &w, &result);
    check(result.outcome == KILN_GATE_PENDING, "one in the renderer, one waiting for the host");
    check(change({{"weather.rain", "0.3"}}).outcome == RegistryLiveOutcome::PendingResource, "hosted change");
    check(change({{"weather.snow", "0.4"}}, nullptr, nullptr, KILN_REGISTRY_LIVE_MOD_LOAD).outcome ==
          RegistryLiveOutcome::PendingResource, "hosted process edit");
    std::thread([] { fog_client_event(KILN_WORLD_STOPPING, 1); }).join();
    check(registry_live_status().world == registry_world && !g_pub.back().world &&
          g_results.at(4).outcome == KILN_GATE_DROPPED && g_results.at(5).outcome == KILN_GATE_DROPPED,
          "client stop drops pending tickets while host lives");
    ++g_updates;
    registry_live_publish();
    check(!g_pub.back().world, "no server re-arm in the menu");
    fog_client_event(KILN_WORLD_STARTED, 2);
    fog_client_event(KILN_WORLD_STOPPING, 1);  // late teardown cannot cancel the replacement
    registry_live_publish();
    fog_client_pre();
    check(g_pub.back().world == registry_world && !last("height.density").second && !last("weather.rain").second &&
          is(last("weather.snow"), 0.4, 1), "only process edits return for a new hosted client");
    w.owner = 88, w.ticket = 6;
    std::thread(hosted).join();
    registry_live_world_stop();
    fog_client_pre();
    check(g_results.at(6).outcome == KILN_GATE_DROPPED, "server-first teardown also settles the client ticket");
    start();
    registry_live_publish();
    fog_client_pre();
    check(!last("height.density").second && g_results.contains(4) && g_results.at(4).outcome == KILN_GATE_DROPPED,
          "expired hosted edit is dropped and cannot cross worlds");
}

// A world nobody edits fog in pays nothing for it: its tick takes the store's lock once, as before live fog. A live change needs
// no more. Only a Gate write of fog does, until its layer is gone.
void idle_tick() {
    g_fog_live = &kFake, g_off.clear(), g_check_refuse.clear();
    start();
    registry_live_publish();
    auto locks = [] {
        const uint64_t before = store_mutex().acquisitions();
        registry_live_publish();
        return store_mutex().acquisitions() - before;
    };
    check(locks() == 1, "an idle tick takes the store's lock once");
    check(change({{"weather.rain", "0.3"}}).outcome == RegistryLiveOutcome::PendingResource, "a live change");
    registry_live_publish();
    check(locks() == 1, "a live change's ticks take it once too");
    const KilnGateKindDesc* fog = nullptr;
    for (auto* d : registry_live_gate_kinds(registry_schema()))
        if (std::string(d->registry.ptr, d->registry.len) == "fog") fog = d;
    KilnGateKey key{};
    check(fog && fog->resolve_key(fog->user, {"game:fog", 8}, &key) == KILN_OK, "resolve Gate fog");
    KilnGateBindWrite w{};
    w.size = sizeof w, w.owner = 95, w.ticket = 95, w.bind = KILN_GATE_BIND_LAYER, w.op = KILN_GATE_OP_SET;
    w.value.type = KILN_CV_FLOAT, w.value.f = 0.6;
    for (w.field = 0; w.field < fog->field_count; ++w.field)
        if (std::string(fog->fields[w.field].name.ptr, fog->fields[w.field].name.len) == "weather.snow") break;
    KilnGateResult result{};
    std::thread([&] { fog->write(fog->user, &key, &w, &result); }).join();  // a hosted client's write waits for this thread
    check(result.outcome == KILN_GATE_PENDING && !last("weather.snow").second, "a Gate write from the client's thread waits");
    registry_live_publish();
    check(is(last("weather.snow"), 0.6, 1), "the next tick takes it up");
    ++g_updates;
    registry_live_publish();
    fog_client_pre();
    check(g_results.at(95).outcome == KILN_GATE_APPLIED, "and a later one confirms it");
    registry_live_owner_gone(95);
    registry_live_publish(), registry_live_publish();
    check(!last("weather.snow").second && locks() == 1, "with its layer gone a tick takes the lock once again");
}

void gate_mixed_owners() {
    start();
    const KilnGateKindDesc* fog = nullptr;
    for (auto* d : registry_live_gate_kinds(registry_schema()))
        if (std::string(d->registry.ptr, d->registry.len) == "fog") fog = d;
    KilnGateKey key{};
    check(fog && fog->resolve_key(fog->user, {"game:fog", 8}, &key) == KILN_OK, "resolve Gate fog");
    auto write = [&](KilnOwner owner, uint64_t ticket, const char* field, double v, uint32_t op = KILN_GATE_OP_SET) {
        KilnGateBindWrite w{};
        w.size = sizeof w, w.owner = owner, w.ticket = ticket, w.bind = KILN_GATE_BIND_LAYER, w.op = op;
        if (owner == 113) w.generation = KILN_GATE_GEN_STACK;
        w.value.type = KILN_CV_FLOAT, w.value.f = v;
        for (; w.field < fog->field_count; ++w.field) {
            const auto name = fog->fields[w.field].name;
            if (std::string(name.ptr, name.len) == field) break;
        }
        KilnGateResult r{};
        check(fog->write(fog->user, &key, &w, &r) == KILN_OK, "Gate write");
        return r.outcome;
    };
    check(write(111, 11, "height.extinction", 0.6) == KILN_GATE_PENDING &&
          write(112, 12, "height.extinction", 0.7) == KILN_GATE_PENDING, "two owners waiting");
    ++g_updates;
    registry_live_publish();
    fog_client_pre();
    check(g_results.at(11).outcome == KILN_GATE_DROPPED && g_results.at(12).outcome == KILN_GATE_APPLIED,
          "another owner's absolute value cannot confirm the first ticket");
    check(write(111, 13, "weather.snow", 0.9) == KILN_GATE_PENDING && is(last("height.extinction"), 0.7, 2),
          "changing a second field leaves the first field's winner alone");
    registry_live_owner_gone(112);
    registry_live_publish();
    check(is(last("height.extinction"), 0.6, 1), "remaining owner's retained layer returns");
    check(write(111, 0, "height.extinction", 1.0) == KILN_GATE_REFUSED && is(last("height.extinction"), 0.6, 1),
          "no unconfirmable ticket");
    fog_client_event(KILN_WORLD_STOPPING, 1);
    check(g_results.at(13).outcome == KILN_GATE_DROPPED, "new owner's pending ticket settled on stop");
    start();
    check(change({{"weather.rain", "3"}}).outcome == RegistryLiveOutcome::PendingResource, "relative edit base");
    check(write(111, 14, "weather.rain", 0.5) == KILN_GATE_PENDING, "retained before refusal");
    check(write(111, 15, "weather.rain", 2e38, KILN_GATE_OP_MUL) == KILN_GATE_REFUSED &&
          is(last("weather.rain"), 0.5, 2), "a rejected replacement keeps the last accepted layer");
    check(write(113, 16, "height.density", 0.9) == KILN_GATE_PENDING &&
          write(111, 17, "height.density", 0.7) == KILN_GATE_PENDING, "stack and base height layers");
    ++g_updates;
    registry_live_publish();
    fog_client_pre();
    check(g_results.at(14).outcome == KILN_GATE_APPLIED && !g_results.contains(15), "only the retained layer completes");
    check(g_results.at(16).outcome == KILN_GATE_APPLIED && g_results.at(17).outcome == KILN_GATE_DROPPED,
          "height acknowledgement follows the renderer's generation bands");
    check(write(111, 18, "weather.blizzard", 0.2) == KILN_GATE_PENDING, "pending before replacement");
    fog_client_event(KILN_WORLD_STARTED, 2);  // missed client stop
    registry_live_publish();
    fog_client_pre();
    check(g_results.at(18).outcome == KILN_GATE_DROPPED && !last("weather.blizzard").second,
          "a replacement client settles the old ticket once");
    check(write(111, 19, "weather.blizzard", 0.3) == KILN_GATE_PENDING, "new client can write");
    ++g_updates;
    registry_live_publish();
    fog_client_event(KILN_WORLD_STOPPING, 2);
    fog_client_event(KILN_WORLD_STOPPING, 2);
    fog_client_pre();
    check(g_results.at(19).outcome == KILN_GATE_APPLIED && g_results.at(19).after.f == 0.3f,
          "the stop delivers a confirmation already seen by the host exactly once");

    start();
    check(write(113, 20, "weather.rain", 0.75) == KILN_GATE_PENDING &&
          write(111, 21, "weather.rain", 0.25) == KILN_GATE_PENDING, "stack and base resource layers");
    ++g_updates;
    registry_live_publish();
    fog_client_pre();
    check(g_results.at(20).outcome == KILN_GATE_APPLIED && g_results.at(20).after.f == 0.75f &&
          g_results.at(21).outcome == KILN_GATE_DROPPED && is(last("weather.rain"), 0.75, 2),
          "the resource field also keeps the stack value over a later legacy write");
    registry_live_owner_gone(113);
    registry_live_publish();
    check(is(last("weather.rain"), 0.25, 1), "the older generation's retained value returns");

    auto boot = gamestart("packmod", "weather.rain", 0.625);
    boot.generation = 1;
    start({boot});
    check(write(111, 22, "weather.rain", -1) == KILN_GATE_PENDING, "a legacy layer below the startup stack");
    ++g_updates;
    registry_live_publish();
    fog_client_pre();
    check(g_results.at(22).outcome == KILN_GATE_DROPPED && is(last("weather.rain"), 0.625, 1),
          "a sample of a startup stack value cannot confirm a hidden live layer");

    boot.batches.front().edits.front().exclusive = true;
    start({boot});
    check(change({{"weather.rain", "1"}}).outcome == RegistryLiveOutcome::Refused,
          "matching the game value is no agreement with the exclusive owner");
    check(change({{"weather.rain", "0.625"}}).outcome == RegistryLiveOutcome::PendingResource,
          "matching absolute values still agree across generations");

    boot = gamestart("packmod", "weather.rain", {{"mul", 2}, {"base", "game"}});
    boot.generation = 1;
    start({boot});
    check(write(111, 23, "weather.rain", -1) == KILN_GATE_PENDING, "a legacy layer below a game-base operation");
    ++g_updates;
    registry_live_publish();
    fog_client_pre();
    check(g_results.at(23).outcome == KILN_GATE_DROPPED && is(last("weather.rain"), 2, 1),
          "the game-base operation keeps its original input and masks the legacy layer");
}

void generation_order() {
    g_fog_live = &kFake, g_off.clear(), g_check_refuse.clear();
    start();
    g.in->generations["stack"] = 1;
    auto ops = registry::json::parse(ir({{"height.density", R"({"mul":3})"}, {"cloud.density", R"({"add":1})"}}));
    ops["mod"] = "stack";
    uint64_t top = 0, below = 0;
    RegistryLiveReply r;
    check(registry_live_begin(113, "stack", KILN_REGISTRY_LIVE_WORLD_LOAD, &top) == KILN_OK &&
          registry_live_submit(113, top, ops.dump(), &r, nullptr) == KILN_OK &&
          registry_live_commit(113, top, &r) == KILN_OK && r.outcome == RegistryLiveOutcome::PendingResource,
          "WorldLoad stack layer");
    check(change({{"height.density", "2"}, {"cloud.density", "4"}}, &below).outcome == RegistryLiveOutcome::PendingResource,
          "a legacy writer arrives later");
    auto read = [](const std::string& field, const std::string& exclude = "") {
        std::string v;
        check(registry_live_read("fog", "game:fog", field, &v, exclude) == KILN_OK, "read " + field);
        return std::stod(v);
    };
    check(read("height.density") == 6 && read("cloud.density") == 5, "authored reads agree with the two generation bands");
    check(read("height.density", "stack") == 2 && read("height.density", "change") == 1.5,
          "each Reauthor read excludes only its own rows");
    registry_live_publish();
    const auto pending = registry::report_json(registry_schema(), registry_live_result().value(), {});
    check(pending.at("fields").size() == 2, "both fog fields are pending");
    for (const auto& f : pending.at("fields"))
        check(f["winner"].is_null() && f["result"].is_null(), "no generation is confirmed before a sample");
    ++g_updates;
    registry_live_publish();
    const auto doc = registry::report_json(registry_schema(), registry_live_result().value(), {});
    check(doc.at("fields").size() == 2, "both fog fields have a render report");
    for (const auto& f : doc.at("fields")) {
        const auto& writers = f.at("writers");
        check(writers.size() == 2 && writers.front()["mod"] == "change" && writers.back()["mod"] == "stack" &&
              f["winner"] == "stack" && f["result"] == (f["field"] == "height.density" ? 6 : 5),
              "the report lists writers in evaluation order " + f.dump());
    }
    check(registry_live_revert(77, below, &r) == KILN_OK && is(last("cloud.density"), 2, 1) &&
          is(last("height.density"), 1.5, 1), "revert recomputes stack rows on the original base");
    auto final = registry::json::parse(ir({{"height.density", "2"}, {"cloud.density", "4"}, {"weather.rain", "7"}, {"weather.snow", "8"}}));
    final["stage"] = "final";
    final["edits"][2]["select"] = {{"id", "game:fog"}, {"where", {{"height.density", 6}}}};
    final["edits"][3]["select"] = {{"id", "game:fog"}, {"where", {{"cloud.density", 5}}}};
    check(registry_live_begin(77, "change", KILN_REGISTRY_LIVE_WORLD_LOAD, &below) == KILN_OK &&
          registry_live_submit(77, below, final.dump(), &r, nullptr) == KILN_OK && r.accepted == 4 &&
          registry_live_commit(77, below, &r) == KILN_OK && r.outcome == RegistryLiveOutcome::PendingResource &&
          read("height.density") == 6 && read("cloud.density") == 5 && is(last("weather.rain"), 7, 1) && is(last("weather.snow"), 8, 1),
          "Final selectors see their own edits under the existing stack");
    check(registry_live_revert(77, below, &r) == KILN_OK, "remove Final edits");
    check(change({{"height.density", "2e38"}}).outcome == RegistryLiveOutcome::Refused &&
          read("height.density") == 1.5, "a new lower input cannot overflow the existing stack");
    static const auto refuse_pair = [] {
        auto hooks = kFake;
        hooks.check = [](const FogFields& fields, std::map<std::string, std::string>* refused) {
            if (live_rows(*fields.at("height.density")) == 2) (*refused)["height.density"] = "cannot carry this pair";
        };
        return hooks;
    }();
    g_fog_live = &refuse_pair;
    const auto invalid = change({{"height.density", "2"}, {"cloud.density", "8"}});
    g_fog_live = &kFake;
    check(invalid.outcome == RegistryLiveOutcome::Refused && is(last("height.density"), 1.5, 1) &&
          is(last("cloud.density"), 2, 1), "binding rejects the new transaction and preserves both stack operations");
    check(change({{"height.density", "-2"}, {"height.density", R"({"add":1})"}}).outcome ==
              RegistryLiveOutcome::PendingResource && read("height.density") == -3,
          "legacy edits keep their own order below the stack and can make negative values");
    check(registry_live_revert(113, top, &r) == KILN_OK && read("height.density") == -1, "removing the stack reveals both legacy rows");
}

// A per-entry WorldLoad refusal belongs to the unrenderable operation, even with later writers on the same field.
void prepared_height_refusal() {
    static unsigned binding_checks;
    static const auto hooks = [] {
        auto h = kFake;
        h.check = [](const FogFields& fields, std::map<std::string, std::string>* refused) {
            ++binding_checks;
            for (const auto& [name, fo] : fields) if (fog_height_field(name))
                for (const auto& row : fo->chain) if (row.op.base_game) (*refused)[name] = "unsupported height base";
        };
        return h;
    }();
    g_fog_live = &hooks, g_off.clear(), g_check_refuse.clear();
    auto boot = gamestart("packmod", "trees.density", 0.625);
    boot.batches[0].source = "live:" + std::to_string(g_next_change + 3) + ":2:0:code";
    start({boot});
    g.in->generations["stack"] = 1;
    auto one = ir({{"height.density", R"({"mul":2,"base":"game"})"}, {"weather.snow", "1.25"}});
    auto two = registry::json::parse(ir({{"height.density", R"({"mul":4})"}, {"weather.rain", "1.75"}}));
    two["mod"] = "stack";
    std::vector<RegistryLiveReply> replies;
    std::vector<uint64_t> handles;
    uint64_t ticket = 0;
    uint32_t stale = 0;
    check(registry_live_prepare({{77, "change", KILN_REGISTRY_LIVE_WORLD_LOAD, one},
                                 {113, "stack", KILN_REGISTRY_LIVE_WORLD_LOAD, two.dump()}},
                                {}, registry_live_epoch(), &ticket, &stale) == KILN_OK && !stale, "prepare both authors");
    check(registry_live_install_turn(ticket, 0, &replies, &handles, &stale) == KILN_OK && !stale, "install both authors");
    check(replies.size() == 2 && replies[0].outcome == RegistryLiveOutcome::PendingResource &&
          replies[1].outcome == RegistryLiveOutcome::PendingResource && replies[0].refused == 1 && !replies[1].refused,
          "only the first author has an unsupported operation");
    check(is(last("height.density"), 2, 1) && is(last("weather.snow"), 1.25, 1) && is(last("weather.rain"), 1.75, 1),
          "both weather edits and the second author's height multiplier survive");

    // A refused replacement with no other edits must roll back, leaving the old layer replaceable.
    auto invalid = registry::json::parse(ir({{"height.density", R"({"mul":2,"base":"game"})"}}));
    invalid["mod"] = "stack";
    const auto old = handles.at(1);
    check(registry_live_prepare({{113, "stack", KILN_REGISTRY_LIVE_WORLD_LOAD, invalid.dump()}},
                                {{113, old}}, registry_live_epoch(), &ticket, &stale) == KILN_OK && !stale &&
          registry_live_install_turn(ticket, 0, &replies, &handles, &stale) == KILN_OK && !stale &&
          replies.at(0).outcome == RegistryLiveOutcome::Refused && replies.at(1).outcome == RegistryLiveOutcome::Refused &&
          replies.at(0).refused == 1 && !replies.at(0).accepted && g.changes.contains(old) && is(last("height.density"), 2, 1),
          "a failed height binding keeps the prior WorldLoad layer even if a startup label matches the replacement");

    for (bool supported : {true, false}) {
        start();
        g.in->generations["stack"] = 1;
        auto first = registry::json::parse(one);
        first["edits"][0]["exclusive"] = true;
        if (supported) first["edits"][0]["op"].erase("base");
        check(registry_live_prepare({{77, "change", KILN_REGISTRY_LIVE_WORLD_LOAD, first.dump()},
                                     {113, "stack", KILN_REGISTRY_LIVE_WORLD_LOAD, two.dump()}},
                                    {}, registry_live_epoch(), &ticket, &stale) == KILN_OK && !stale &&
              registry_live_install_turn(ticket, 0, &replies, &handles, &stale) == KILN_OK && !stale, "exclusive WorldLoad turn");
        check(replies.at(0).refused == !supported && replies.at(1).refused == supported &&
              is(last("height.density"), supported ? 1 : 2, 1) && is(last("weather.snow"), 1.25, 1) &&
              is(last("weather.rain"), 1.75, 1), supported ? "a valid exclusive height still wins" :
              "a refused exclusive height cannot block the following author");
    }

    // Repeated bad steps from one batch must not force a full registry replay for each one.
    // Use diagnostic numbers out of order, interleave good edits and keep an existing layer.
    start();
    g.in->generations["stack"] = 1;
    check(change({{"cloud.density", "0.75"}}).outcome == RegistryLiveOutcome::PendingResource, "retain cloud layer");
    auto many = registry::json::parse(one);
    auto bad = many["edits"][0];
    bad["exclusive"] = true;
    std::set<uint32_t> expected;
    for (unsigned i = 0; i < 32; ++i) {
        bad["n"] = 100 - i;
        expected.insert(100 - i);
        many["edits"].push_back(bad);
        if (i == 15) many["edits"].push_back({{"registry", "fog"}, {"select", "game:fog"},
                                              {"field", "height.extinction"}, {"op", 0.875}});
    }
    // The rejected steps make this selector true only on the trial composition.
    // On retry it should disappear without another refusal.
    bad["n"] = 200;
    bad["select"] = {{"id", "game:fog"}, {"where", {{"height.density", 1}}}};
    many["edits"].push_back(bad);
    bad["n"] = 201;
    bad["field"] = "height.extinction";
    many["edits"].push_back(bad);
    expected.insert(0);
    binding_checks = 0;
    check(registry_live_prepare({{77, "change", KILN_REGISTRY_LIVE_WORLD_LOAD, many.dump()},
                                 {113, "stack", KILN_REGISTRY_LIVE_WORLD_LOAD, two.dump()}},
                                {}, registry_live_epoch(), &ticket, &stale) == KILN_OK && !stale &&
          registry_live_install_turn(ticket, 0, &replies, &handles, &stale) == KILN_OK && !stale, "repeated height refusals");
    std::set<uint32_t> rejected;
    for (const auto& r : g.changes.at(handles.at(0)).world_rows) rejected.insert(r.n);
    check(rejected == expected && replies.at(0).refused == expected.size() && !replies.at(1).refused &&
          replies.at(0).outcome == RegistryLiveOutcome::PendingResource && replies.at(1).outcome == RegistryLiveOutcome::PendingResource,
          "each selected unsupported step is refused once for its own author");
    check(is(last("height.density"), 2, 1) && is(last("height.extinction"), 0.875, 1) && is(last("cloud.density"), 0.75, 1) &&
          is(last("weather.snow"), 1.25, 1) && is(last("weather.rain"), 1.75, 1), "unrelated fields and existing layers survive");
    check(binding_checks == 2, "one trial and one final binding, got " + std::to_string(binding_checks));

    // The upper layer was submitted first. A later legacy edit runs below it, but its selector
    // must be retried without the rejected upper value, even on the same field.
    start();
    g.in->generations["stack"] = 1;
    auto upper = registry::json::parse(one);
    upper["mod"] = "stack";
    auto lower = registry::json::parse(one);
    lower["edits"][0]["select"] = {{"id", "game:fog"}, {"where", {{"height.density", 1}}}};
    lower["edits"][1]["field"] = "weather.rain";
    check(registry_live_prepare({{113, "stack", KILN_REGISTRY_LIVE_WORLD_LOAD, upper.dump()},
                                 {77, "change", KILN_REGISTRY_LIVE_WORLD_LOAD, lower.dump()}},
                                {}, registry_live_epoch(), &ticket, &stale) == KILN_OK && !stale &&
          registry_live_install_turn(ticket, 0, &replies, &handles, &stale) == KILN_OK && !stale &&
          replies.at(0).refused == 1 && !replies.at(1).refused && !last("height.density").second &&
          is(last("weather.rain"), 1.25, 1) && is(last("weather.snow"), 1.25, 1), "a trial value cannot charge a later legacy author");
}

// World end and the next world: world 0 is handed over (every owned value goes back); a process change comes back with the
// next world, a world change does not.
void world_end() {
    g_fog_live = &kFake, g_off.clear(), g_check_refuse.clear();
    start();
    g_pub.clear();
    check(change({{"deadly.density", "0.7"}}).outcome == RegistryLiveOutcome::PendingResource, "a world change");
    check(change({{"barrier.deadly", "0.9"}}, nullptr, nullptr, KILN_REGISTRY_LIVE_MOD_LOAD).outcome == RegistryLiveOutcome::PendingResource,
          "a process change (mod load)");
    registry_live_world_stop();
    check(!g_pub.empty() && g_pub.back().world == 0, "the world's end hands world 0 over");
    check(last("deadly.density").second == 0, "the world change ended with its world");
    registry_live_world_begin(KILN_WORLD_SERVER);
    const auto schema = registry_live_schema();
    {
        std::lock_guard lock(store_mutex());
        registry_live_apply({}, schema.get());
    }
    check(g_pub.back().world == registry_live_status().world && g_pub.back().world != 0, "the next world's application hands its world over");
    check(is(last("barrier.deadly"), 0.9, 1) && last("deadly.density").second == 0,
          "the process change comes back with it, the world change does not");
    check(change({{"deadly.density", "0.8"}}).outcome == RegistryLiveOutcome::PendingResource, "second world change");
    registry_live_world_begin(KILN_WORLD_SERVER);
    {
        std::lock_guard lock(store_mutex());
        registry_live_apply({}, schema.get());
    }
    check(is(last("barrier.deadly"), 0.9, 1) && !last("deadly.density").second, "direct world replacement expires fog");
}
}  // namespace

int main() {
    g_registry_stack_guard = [](std::string*) { return true; };
    std::vector<std::string> errs;
    g_regmap = std::make_shared<registry::map::RegMap>();
    // the client record of build 27410447 (fog is the client's registry)
    if (!registry::map::load_dir(KILN_REGMAP_DIR, "client", "189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478", g_regmap.get(), &errs) ||
        !g_regmap->has_build) {
        std::printf("FAIL cannot load the regmap at %s\n", KILN_REGMAP_DIR);
        return 2;
    }
    int failed = 0;
    const std::pair<const char*, void (*)()> groups[] = {{"without_route", &without_route}, {"carried", &carried}, {"route_off", &route_off},
                                                         {"admission_reasons", &admission_reasons}, {"refused_at_binding", &refused_at_binding},
                                                         {"mixed_owners", &mixed_owners},
                                                         {"world_load", &world_load}, {"selector_order", &selector_order}, {"client_draft", &client_draft},
                                                         {"startup_label", &startup_label}, {"hosted_reauthor", &hosted_reauthor},
                                                         {"pack_reload", &pack_reload}, {"deferred_base", &deferred_base},
                                                         {"prepared_height_refusal", &prepared_height_refusal},
                                                         {"retired_on_restart", &retired_on_restart}, {"render_report", &render_report},
                                                         {"before_world", &before_world}, {"prepared", &prepared}, {"gate_pending", &gate_pending},
                                                         {"idle_tick", &idle_tick},
                                                         {"gate_mixed_owners", &gate_mixed_owners}, {"generation_order", &generation_order},
                                                         {"world_end", &world_end}};
    for (const auto& [name, fn] : groups) {
        try {
            fn();
            std::printf("fog-live-wiring: PASS %s\n", name);
        } catch (const std::exception& e) {
            ++failed;
            std::printf("fog-live-wiring: FAIL %s: %s\n", name, e.what());
        }
    }
    g_fog_live = nullptr;
    std::printf("fog-live-wiring: %d check(s), %d failed group(s)\n", checks, failed);
    return failed ? 1 : 0;
}

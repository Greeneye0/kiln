// SPDX-License-Identifier: MIT
// kiln.content, host test: Kiln 1.0 live fog's wiring in the live back-end (registry_live.cpp, fog_live.h) over the real store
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
#include "../registry/schema_ir.h"
#include "../registry_live.h"
#include "../store.cpp"
#include "../registry_live.cpp"

namespace kc {
const KilnApi* g_api = nullptr;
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
    for (const auto& r : fo.chain) n += r.kind == registry::WriterKind::Registry && r.source.rfind("live:", 0) == 0;
    return n;
}
std::map<std::string, std::string> g_off;           // field -> why the route cannot carry it (parse side)
std::map<std::string, std::string> g_check_refuse;  // field -> why the snapshot cannot carry its composition (binding)
std::vector<Published> g_pub;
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
    return g_pub.size();
}
void f_progress(uint64_t* published, uint64_t* read) { *published = g_pub.size(), *read = 0; }
const FogLiveHooks kFake = {&f_refusal, &f_check, &f_publish, &f_progress};

std::shared_ptr<registry::map::RegMap> g_regmap;
const char* const kFields[] = {"decorative.density", "decorative.extinction", "dangerous.density", "dangerous.extinction", "deadly.density",
                               "deadly.extinction", "cloud.density", "cloud.extinction", "trees.density", "trees.extinction", "weather.rain",
                               "weather.snow", "weather.blizzard", "barrier.dangerous", "barrier.deadly", "height.density", "height.extinction"};

// The start: game:fog's base (every field 1.0 but the height pair), an optional GameStart edit, installed; then a world.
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
    in.on_world_thread = [](uint32_t) { return true; };
    in.regmap = g_regmap;
    in.base = base;
    in.mods = mods;
    in.result = registry::compose(sc, in.base, {}, mods);
    for (const char* f : kFields) in.decoded.insert(std::string("fog.") + f);
    registry_live_install(std::move(in));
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

// Without the route (every process before Kiln 1.0, the host suites): game:fog answers as before.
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
}

// The snapshot cannot carry a composition: the change fails whole at binding, and nothing of it reaches the renderer.
void refused_at_binding() {
    g_fog_live = &kFake, g_off.clear();
    g_check_refuse = {{"weather.rain", "the composed value is no finite 32-bit float"}};
    start();
    g_pub.clear();
    KilnResult rc = KILN_OK;
    const RegistryLiveReply r = change({{"weather.rain", "0.5"}, {"trees.extinction", "0.3"}}, nullptr, &rc);
    check(r.outcome == RegistryLiveOutcome::Refused, "the change is refused whole");
    check(has(r.reason, "live fog: the composed value is no finite 32-bit float"), "naming the route's reason: " + r.reason);
    check(last("weather.rain").second == 0 && last("trees.extinction").second == 0, "none of its rows is handed over (its other field neither)");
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
                                                         {"refused_at_binding", &refused_at_binding}, {"mixed_owners", &mixed_owners},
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

// SPDX-License-Identifier: MIT
// kiln.content, host test (fix-gamedata-gate-writes): a mod built for the Gate setting GameData one entry at a time
// (GameDataEntry.Set: kiln.gamedata's set_json) paid a whole registry turn per write over every edit it had made (codefront::set,
// O(n^2)), as ContentEntry.Set did before 0.2.0-dev.32.25. Over the real kiln.gamedata table (gamedata_api.cpp, its own translation
// unit, gamedata_api_host.cpp, reached as kiln.content registers it), the real Gate front end (code_frontend.cpp), registry and store
// (registry_live_test.cpp's bench world: items "Bench_0000".., 16 bytes apart, maxStackSize at 0, rarity at 4) and a fake of the rest
// of kiln.gamedata below: its items section is kiln.content's items (as refresh_items), a path is a field of kiln.content's items
// schema at the same place, and its code band (apply_value) is a store layer of that leaf.
//   - n writes land in one registry turn at the next flush point (the step's Post: codefront::settle), the report as before;
//   - a read lands what it can see: Get / GetJson of the written field, a lookup of the written entry (its MODIFIED flag),
//     kiln.content's read of those bytes; Count and a read of another entry or another field land nothing; a GameData read lands a
//     ContentEntry write of what it reads; the last write of a field wins;
//   - a write the registry refuses at its turn ends as today's refusal: "stays a GameDataEntry code write" in kiln.log, then the
//     code band (apply_value); a value the code band cannot take is its own turn now, its errors in the report as before;
//   - a loop that reads as it goes (EntryAt, Get, GetJson, Set, then a read of another field of the entry) lands once;
//   - own-item-edits: a mod's writes of the items it made (adopted by the real registry_entries_adopt, as a block's are) are
//     registry edits under their Kiln ids, in one turn, without a warning (More Spells' 17 zones); one the registry holds no
//     entry of stays the code band quietly; a document naming them (Content.Apply) applies;
//   - its review: a write is on the item it names, whatever dots, case or shared names; a value a landed turn left out is the code
//     band's, never nowhere.
// KILN_GD_COST_N / KILN_GD_LOOP_N="300,1000,3000" (gate_writes_cost_test.sh, -O2): the numbers for the report, no checks.
#define main registry_live_baseline_main
#include "registry_live_test.cpp"
#undef main
#include "../gamedata.h"
#include "../registry_entries.h"

// ============================================================================================= kiln.gamedata, faked =====
namespace kc {
KilnOwner g_owner = 0x6D;  // kiln.content's own owner: the kiln.gamedata table registers as it
uint32_t active_kind() { return KILN_WORLD_SERVER; }
std::string data_dir() { return "."; }
std::string ref_text(const uint8_t g[16]) {  // game.cpp's
    return std::all_of(g, g + 16, [](uint8_t b) { return b == 0; }) ? "none" : guid_text(g);
}
void boot_late_check() {}
namespace gd {
namespace {
GRegistry g_sections[KILN_GD_BALANCE + 1];
TType g_root;                                // an entry's root struct: resolve below takes paths from it
std::map<std::string, TType> g_leaf_types;   // a leaf type per kiln.content items field
std::map<const TType*, Field> g_leaves;
}  // namespace
int g_after = 0;                     // after_changes calls
std::vector<std::string> g_applied;  // the code band's writes (apply_value): "<entry>.<path>"
GRegistry& greg(uint32_t s) { return g_sections[s <= KILN_GD_BALANCE ? s : 0]; }
bool valid_section(uint32_t s) { return s >= KILN_GD_TEMPLATES && s <= KILN_GD_BALANCE; }
void res_world_begins() {}   // gamedata_res.cpp's world gate (gd_world_ready/gd_world_reset): no game resources here
void res_world_stopped() {}
const char* section_name(uint32_t s) {
    static const char* const names[] = {"?", "templates", "arsenals", "sequences", "buffs", "perks", "skills", "items", "balance"};
    return names[s <= KILN_GD_BALANCE ? s : 0];
}
void GRegistry::clear() {
    entries.clear(), by_id.clear(), by_name.clear(), by_lower.clear();
    available = false;
}
void GRegistry::add(GEntry e) {
    const auto i = static_cast<uint32_t>(entries.size());
    by_id.emplace(e.id, i), by_name.emplace(e.name, i), by_lower.emplace(lower(e.name), i);
    entries.push_back(std::move(e));
}
const GEntry* GRegistry::get(uint32_t id) const {
    const auto it = by_id.find(id);
    return it == by_id.end() ? nullptr : &entries[it->second];
}
const GEntry* GRegistry::lookup(const std::string& key) const {
    if (const auto it = by_name.find(key); it != by_name.end()) return &entries[it->second];
    if (const auto it = by_lower.find(lower(key)); it != by_lower.end()) return &entries[it->second];
    return nullptr;
}
std::vector<const GEntry*> GRegistry::select(const std::string& sel) const {
    if (const GEntry* e = lookup(sel)) return {e};
    return {};
}
const TType* TType::resolved() const { return this; }
const TField* TType::field(const std::string&) const { return nullptr; }
const TType* type_hash(uint32_t) { return nullptr; }
bool blob_array(uintptr_t, uintptr_t*, uint32_t*) { return false; }
bool blob_variant(uintptr_t, uint32_t*, uintptr_t*, uint32_t*) { return false; }
Node root_of(uint32_t, const GEntry& e) { return Node{&g_root, e.addr}; }
// a path: a field of kiln.content's items schema, at its place in the entry (kiln.gamedata reads the same ItemInfo)
bool resolve(Root, Node root, const std::string& path, std::vector<Resolved>* out, std::string* err, bool* first_missing) {
    out->clear(), err->clear();
    if (first_missing) *first_missing = false;
    const Field* f = reg(KILN_CONTENT_ITEMS).schema.find(path);
    if (!f || root.t != &g_root) return *err = "no field " + path, false;
    TType& t = g_leaf_types[f->path];
    t.name = f->path, t.kind = K_U32;
    Field leaf = *f;
    leaf.offset = 0;
    g_leaves[&t] = leaf;
    Resolved r;
    r.node = Node{&t, root.addr + f->offset};
    r.path = f->path;
    out->push_back(r);
    return true;
}
bool leaf_of(const TType* t, Field* f) {
    const auto it = g_leaves.find(t);
    if (it == g_leaves.end()) return false;
    *f = it->second;
    return true;
}
bool identity_field(const std::string& name) { return name == "id" || name == "guid"; }
// numbers (whole, float), {"reset": true}; an unsigned field takes nothing below 0
bool parse_leaf(const Field& f, const gjson& v, const uint8_t*, uint8_t* out, bool* reset, std::string* err) {
    *reset = false;
    std::memset(out, 0, 16);
    if (v.is_object() && v.contains("reset")) return *reset = true, true;
    if (!v.is_number()) return *err = "takes a number", false;
    if (f.vt == KILN_CV_FLOAT) {
        const float x = v.get<float>();
        std::memcpy(out, &x, 4);
        return true;
    }
    const int64_t x = v.get<int64_t>();
    if (!f.is_signed && x < 0) return *err = "takes no value below 0", false;
    std::memcpy(out, &x, f.bytes);
    return true;
}
uint32_t apply_value(KilnOwner owner, uint64_t seq, uint32_t section, const GEntry& e, const std::string& path, const gjson& value,
                     const std::string& source, std::vector<std::string>* errs) {
    std::vector<Resolved> rs;
    std::string err;
    Field f;
    uint8_t b[16];
    bool reset = false;
    const std::string what = std::string(section_name(section)) + " " + e.name + "." + path;
    if (!resolve(greg(section).root, root_of(section, e), path, &rs, &err) || !leaf_of(rs[0].node.t, &f) ||
        !parse_leaf(f, value, nullptr, b, &reset, &err))
        return errs->push_back(what + ": " + err), 0;
    const uintptr_t at = rs[0].node.addr + f.offset;
    if (reset) store_drop(owner, at);
    else if (!store_put(owner, seq, GD_KIND_BASE + section, e.id, 0, -1, at, f.bytes, b, source)) return errs->push_back(what + ": not readable"), 0;
    g_applied.push_back(e.name + "." + path);
    return 1;
}
void after_changes() {
    ++g_after;
    std::string err;
    store_flush(&err);
}
bool reset_path(KilnOwner owner, uint32_t section, const GEntry& e, const std::string& path) {
    std::vector<Resolved> rs;
    std::string err;
    Field f;
    return resolve(greg(section).root, root_of(section, e), path, &rs, &err) && leaf_of(rs[0].node.t, &f) &&
           store_drop(owner, rs[0].node.addr + f.offset);
}
bool entry_modified(uint32_t, uint32_t) { return false; }
uint32_t changed_entries(uint32_t, std::vector<uint32_t>*) { return 0; }
gjson leaf_json(const Field& f, const uint8_t* b, bool) {
    if (f.vt == KILN_CV_FLOAT) {
        float x;
        std::memcpy(&x, b, 4);
        return x;
    }
    uint32_t x;
    std::memcpy(&x, b, 4);
    return x;
}
gjson node_json(const Node&, int) { return gjson::object(); }
void enumerate(Root, Node, const std::string&, size_t, const std::function<void(const std::string&, const Node&, const Field&)>&) {}
std::string entry_key(uint32_t, const GEntry& e) { return e.name; }
const char* res_via() { return "the test"; }
// a world: kiln.gamedata's items are kiln.content's (refresh_items)
bool build_sections(uintptr_t, std::string*) {
    for (GRegistry& r : g_sections) r.clear();
    GRegistry& I = g_sections[KILN_GD_ITEMS];
    I.section = KILN_GD_ITEMS, I.label = "items", I.qtype = "keen::ItemInfo", I.type = &g_root, I.root = Root::Plain;
    for (const Entry& e : reg(KILN_CONTENT_ITEMS).entries) {
        GEntry g;
        g.id = e.id, g.name = e.name, g.addr = e.addr;
        std::memcpy(g.guid, e.guid, 16);
        I.add(std::move(g));
    }
    I.available = true;
    return true;
}
void changes_boot() {}
void changes_tick() {}
void changes_world_reset() {}
void ext_world_reset() {}
void clones_boot() {}
void clones_tick(uint64_t) {}
void clones_world_ready(uintptr_t, uint32_t) {}
void clones_world_reset() {}
bool creature_room_boot() { return false; }
void creature_room_tick(uint64_t) {}
void creature_room_reset() {}
void creature_budget(uint32_t, KilnCapacityInfo*) {}
void clones_owner_revoked(KilnOwner) {}
void configs_build() {}
gjson configs_json() { return gjson::array(); }
gjson clones_status() { return gjson::object(); }
std::string clones_json() { return "[]"; }
std::string externals_json() { return "[]"; }
std::string waiting_json() { return "[]"; }
KilnResult register_external(const External&) { return KILN_ERR_UNAVAILABLE; }
KilnResult unregister_external(const std::string&) { return KILN_ERR_UNAVAILABLE; }
KilnResult clones_define(KilnOwner, uint32_t, const std::string&, bool, const std::string&, std::string*) { return KILN_ERR_UNAVAILABLE; }
KilnResult define_buff_result(KilnOwner, const std::string&, uint32_t, KilnDefinitionReply*, std::string*) { return KILN_ERR_UNAVAILABLE; }
KilnResult buff_receipt(const uint8_t[16], KilnDefinitionReply*, std::string*) { return KILN_ERR_UNAVAILABLE; }
void buff_budget(KilnCapacityInfo*) {}
}  // namespace gd
}  // namespace kc

// ============================================================================================= the cases =========
namespace {
const KilnGamedataApi* g_gd = nullptr;  // the table kiln.content registers (gd_boot)
KilnResult KILN_CALL fake_register(KilnOwner, KilnStr name, const void* table) {
    if (std::string(name.ptr, name.len) == KILN_GAMEDATA_SERVICE) g_gd = static_cast<const KilnGamedataApi*>(table);
    return KILN_OK;
}
const void* KILN_CALL fake_service(KilnStr, uint32_t) { return nullptr; }
bool KILN_CALL fake_on_world_thread(uint32_t) { return true; }
KilnOwner KILN_CALL fake_owner_create(KilnStr) {  // the registry's own owners (registry_owner, stand-ins), as the null API's
    static KilnOwner next = 0x7E610001;
    return next++;
}
KilnApi g_fake_api = [] {
    KilnApi a{};
    a.size = sizeof a;
    a.owner_create = &fake_owner_create;
    a.register_service = &fake_register;
    a.service = &fake_service;
    a.on_world_thread = &fake_on_world_thread;
    return a;
}();

// A world of n bench items with kiln.gamedata ready over it (its items: kiln.content's, the world's three first; bench item i at 3 + i).
void gd_bench(size_t n) {
    codefront::forget(77), codefront::forget(78);  // what a failed case before left
    bench_world(n);
    kc::gd::g_applied.clear();
    g_fell.clear();
    kc::gd_world_ready(A(0x1000), KILN_WORLD_SERVER);
}
uint32_t bench_id(size_t i) { return 0x70000 + static_cast<uint32_t>(i); }
KilnStr ks(const std::string& s) { return KilnStr{s.data(), s.size()}; }
// GameDataEntry.SetJson as the managed side calls it: rc, and the report it hands back
KilnResult gd_set(KilnOwner owner, size_t i, const std::string& value, const std::string& path = "maxStackSize", std::string* report = nullptr) {
    char rep[8192] = {};
    size_t len = 0;
    const KilnResult rc = g_gd->set_json(owner, KILN_GD_ITEMS, bench_id(i), ks(path), ks(value), rep, sizeof rep, &len);
    if (report) *report = std::string(rep, std::min(len, sizeof rep - 1));
    return rc;
}
int64_t gd_get(size_t i, const std::string& path = "maxStackSize") {
    KilnContentValue cur{}, orig{};
    return g_gd->get(KILN_GD_ITEMS, bench_id(i), ks(path), &cur, &orig) == KILN_OK ? cur.i : -1;
}
kc::gjson gd_get_json(size_t i, const std::string& path = "maxStackSize") {
    char b[4096] = {};
    size_t len = 0;
    const KilnResult rc = g_gd->get_json(KILN_GD_ITEMS, bench_id(i), ks(path), b, sizeof b, &len);
    return rc == KILN_OK ? kc::gjson::parse(std::string(b, len), nullptr, false) : kc::gjson();
}
bool logged(const std::string& text) {
    return std::any_of(g_log_lines.begin(), g_log_lines.end(), [&](const std::string& l) { return l.find(text) != std::string::npos; });
}
const std::string kOk = R"({"applied":1,"errors":[]})";

// n GameDataEntry.Set writes of one field per entry: one registry turn at the step's Post (was: n turns, n(n+1)/2 edits composed).
void gd_gate_writes_one_turn() {
    constexpr size_t N = 200;
    gd_bench(N);
    GateCost cost;
    bool reported = true;
    for (size_t i = 0; i < N; ++i) {
        std::string rep;
        reported = gd_set(77, i, std::to_string(100 + i), "maxStackSize", &rep) == KILN_OK && rep == kOk && reported;
        cost.look(77);
    }
    const size_t before = cost.turns;
    const bool waited = bench_at(0) == 10;
    codefront::settle();  // the step's Post (kiln.content's on_post_settle)
    cost.look(77);
    size_t landed = 0;
    for (size_t i = 0; i < N; ++i) landed += bench_at(i) == 100 + i;
    check(reported && before == 0 && waited && cost.turns == 1 && cost.edits == N && landed == N && g_fell.empty() && kc::gd::g_applied.empty(),
          "200 GameDataEntry.Set writes, each reported applied: no turn while they run, one turn of 200 edits at the Post: " + std::to_string(before) +
              " turn(s) before, " + std::to_string(cost.turns) + " turn(s), " + std::to_string(cost.edits) + " edit(s), " + std::to_string(landed) +
              " landed, " + std::to_string(kc::gd::g_applied.size()) + " in the code band");
    codefront::forget(77);
    g_generations.clear();
    g_stage_extra = {};
}

// What a read lands: what it can see, nothing else.
void gd_gate_writes_reads_see() {
    gd_bench(8);
    GateCost cost;
    gd_set(77, 0, "100");
    check(gd_get(0) == 100, "read-after-write: a Get of the written field lands it first (100)");
    cost.look(77);
    const size_t turns = cost.turns;
    gd_set(77, 1, "101");
    KilnGdEntry e{};
    e.size = sizeof e;
    const bool looked_away = g_gd->count(KILN_GD_ITEMS) == 3 + 8 && gd_get(2) == 10 && gd_get(1, "rarity") == 0 &&
                             g_gd->entry_at(KILN_GD_ITEMS, 3 + 3, &e) == KILN_OK && g_gd->find(KILN_GD_ITEMS, ks(bench_name(2)), &e) == KILN_OK &&
                             gd_get_json(4).value("value", 0) == 10;
    cost.look(77);
    check(looked_away && cost.turns == turns && bench_at(1) == 10,
          "Count, reads of other entries and of another field of the written one land nothing: " + std::to_string(cost.turns - turns) + " turn(s), " +
              std::to_string(bench_at(1)));
    check(g_gd->entry_at(KILN_GD_ITEMS, 3 + 1, &e) == KILN_OK && e.id == bench_id(1) && bench_at(1) == 101,
          "a lookup of the written entry (its MODIFIED flag) lands it: " + std::to_string(bench_at(1)));
    cost.look(77);
    const size_t t3 = cost.turns;
    gd_set(77, 3, "50"), gd_set(77, 3, "90");
    check(g_gd->find(KILN_GD_ITEMS, ks(lower(bench_name(3))), &e) == KILN_OK && bench_at(3) == 90 && (cost.look(77), cost.turns == t3 + 1),
          "a Find in another spelling lands it; the last write wins (90), one turn");
    gd_set(77, 4, "44");
    check(gd_get_json(4).value("value", 0) == 44, "a GetJson of the written field lands it (44)");
    gd_set(77, 5, "55");
    const bool content_other = content_read(bench_name(5), 4, 4), content_same = content_read(bench_name(5), 0, 4);
    check(!content_other && content_same && bench_at(5) == 55, "kiln.content's read of those bytes lands a GameData write, of other bytes nothing (55)");
    put(77, bench_name(6), 66);  // ContentEntry.Set
    check(gd_get(6, "rarity") == 0 && bench_at(6) == 10 && gd_get(6) == 66, "a GameData read of what a ContentEntry write changes lands it (66), of other bytes nothing");
    cost.look(77);
    const size_t t0 = cost.turns;
    gd_set(77, 7, "70"), put(77, bench_name(7), 71), gd_set(77, 7, "72");
    codefront::settle();
    cost.look(77);
    check(bench_at(7) == 72 && cost.turns == t0 + 1, "GameDataEntry and ContentEntry writes of one field: the last wins, one turn (72)");
    codefront::forget(77);
    g_generations.clear();
    g_stage_extra = {};
}

// A write the registry refuses at its turn ends as today's refusal of it: kiln.log names it, then the code band (apply_value), the
// write having reported applied; a value the code band cannot take is its own turn at once, its errors in the report as before.
void gd_gate_writes_refusal() {
    gd_bench(8);
    g_log_lines.clear();
    std::string rep;
    // itemLevelRange.minLevel: one to one, refused at its turn (the bench base did not read it); entry 7's place has no neighbour
    const KilnResult rc = gd_set(77, 7, "3", "itemLevelRange.minLevel", &rep);
    const bool waited = at<uint32_t>(BENCH_AT + 16 * 7 + 0x10) == 0 && kc::gd::g_applied.empty();
    gd_set(77, 6, "60");
    codefront::settle();
    check(rc == KILN_OK && rep == kOk && waited && at<uint32_t>(BENCH_AT + 16 * 7 + 0x10) == 3 && bench_at(6) == 60 &&
              kc::gd::g_applied == std::vector<std::string>{"Bench_0007.itemLevelRange.minLevel"} &&
              logged("change (built for the Gate): items Bench_0007.itemLevelRange.minLevel stays a GameDataEntry code write"),
          "a refused write: applied at the write, the code band at its turn, said in kiln.log; the other write landed: " + rep);
    g_log_lines.clear();
    const KilnResult bad = gd_set(77, 5, "-4", "maxStackSize", &rep);  // u32: the code band cannot take it
    const auto r = kc::gjson::parse(rep, nullptr, false);
    check(bad == KILN_ERR_INVALID_ARGUMENT && r.value("applied", -1) == 0 && r.contains("errors") && r["errors"].size() == 1 && bench_at(5) == 10,
          "a value the code band cannot take: its own turn now, refused with its errors in the report as before: " + rep);
    // its code write of a path no Kiln field is (stays the code band at once) lands after what waits of it
    gd_set(77, 4, "40");
    check(gd_set(77, 3, "7", "perkIds[0]", &rep) == KILN_OK && bench_at(4) == 40 && rep == kOk, "its code write lands what waits of it first");
    codefront::forget(77);
    g_generations.clear();
    g_stage_extra = {};
}

// A read-then-write loop over the registry (foreach over GameData.Items: EntryAt, Get, GetJson as GameDataEntry.Get reads an int,
// Set, then a read of another field of the entry): its reads never see a write that waits, one turn.
void gd_gate_writes_read_loop() {
    const char* list = std::getenv("KILN_GD_LOOP_N");
    const std::string ns = list && *list ? list : "300";
    for (size_t at_ = 0; at_ < ns.size();) {
        const size_t comma = ns.find(',', at_);
        const size_t n = std::stoul(ns.substr(at_, comma - at_));
        at_ = comma == std::string::npos ? ns.size() : comma + 1;
        gd_bench(n);
        GateCost cost;
        const auto t0 = std::chrono::steady_clock::now();
        for (size_t i = 0; i < n; ++i) {
            KilnGdEntry e{};
            e.size = sizeof e;
            g_gd->entry_at(KILN_GD_ITEMS, static_cast<uint32_t>(3 + i), &e);
            const int64_t v = gd_get(i);
            gd_get_json(i);
            gd_set(77, i, std::to_string(v * 10 + static_cast<int64_t>(i % 50)));
            gd_get(i, "rarity");
            cost.look(77);
        }
        codefront::settle();  // the step's Post
        cost.look(77);
        const double ms = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - t0).count();
        size_t landed = 0;
        for (size_t i = 0; i < n; ++i) landed += bench_at(i) == 100 + i % 50;
        std::printf("gamedata reads-then-writes n=%zu: %.1f ms, %zu registry turn(s), %zu edit(s) serialized, %zu to the code band, %zu landed\n",
                    n, ms, cost.turns, cost.edits, kc::gd::g_applied.size(), landed);
        if (!list)
            check(cost.turns == 1 && cost.edits == n && landed == n && kc::gd::g_applied.empty(),
                  "a loop that reads each entry, then writes it: " + std::to_string(cost.turns) + " turn(s), " + std::to_string(cost.edits) +
                      " edit(s), " + std::to_string(landed) + " of " + std::to_string(n) + " landed");
        codefront::forget(77);
    }
    g_generations.clear();
    g_stage_extra = {};
}

// Items the mod "change" made, 0x200 apart from here (their launch velocity at +0xf0): own_world.
constexpr size_t OWN_AT = 0x68000;
const std::string kSpeed = "equipment.placedEntityLocalSpawnVelocity.z";
std::string own_name(size_t i, size_t n) { return i < n ? "change.zone-" + std::to_string(i) : std::string("change.orphan"); }
uint32_t own_id(size_t i) {
    const uint8_t guid[16] = {0xC0, static_cast<uint8_t>(i), 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9};
    return fnv1a(guid, 16);
}
// A world with n items of the mod's adopted as registry entries at the world's begin (registry_entries_adopt, over definitions
// like the game's Sword_T2), and one more whose base is no registry entry ("change.orphan").
void own_world(size_t n) {
    codefront::forget(77), codefront::forget(78);
    world();
    g_files.clear();
    g_generations = {{"change", 1}};
    Registry& I = g_regs[KILN_CONTENT_ITEMS];
    std::vector<FrontEndEntry> defs;
    for (size_t i = 0; i <= n; ++i) {
        const uint8_t guid[16] = {0xC0, static_cast<uint8_t>(i), 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9};
        add_entry(I, own_id(i), "", OWN_AT + 0x200 * i, guid);
        I.entries.back().name = own_name(i, n);
        mem<uint32_t>(OWN_AT + 0x200 * i, 10);
        defs.push_back({false, KILN_CONTENT_ITEMS, guid_text(guid), own_name(i, n), i < n ? "Sword_T2" : "Nothing_Of_The_Game", "change",
                        "NewContent.Register"});
    }
    g_stage_extra = [defs](RegistryLive& in) {
        in.adopt = [defs](RegistryLive* target) {
            std::vector<std::string> notes;
            return registry_entries_adopt(target, defs, &notes);
        };
    };
    stage({});
    registry_live_world_begin();
    apply_registry_files({});
    registry::stage::LiveTableEnv env;
    env.bound_mod = &two_bound_mods;
    env.generation = [] { return uint64_t(1); };
    registry::stage::live_table(env);
    kc::gd::g_applied.clear(), g_fell.clear(), g_log_lines.clear();
    kc::gd_world_ready(A(0x1000), KILN_WORLD_SERVER);
}
double own_speed(uint32_t id) {
    char b[4096] = {};
    size_t len = 0;
    if (g_gd->get_json(KILN_GD_ITEMS, id, ks(kSpeed), b, sizeof b, &len) != KILN_OK) return -1;
    return kc::gjson::parse(std::string(b, len), nullptr, false).value("value", -1.0);
}
size_t logged_times(const std::string& text) {
    return static_cast<size_t>(std::count_if(g_log_lines.begin(), g_log_lines.end(), [&](const std::string& l) { return l.find(text) != std::string::npos; }));
}

void gd_gate_writes_own_items() {
    constexpr size_t N = 34;  // More Spells' 17 zones and their Eternals
    own_world(N);
    GateCost cost;
    bool reported = true;
    for (size_t i = 0; i < N; ++i) {  // the mod's loop: find by name, read, set where it is 0
        KilnGdEntry e{};
        e.size = sizeof e;
        reported = g_gd->find(KILN_GD_ITEMS, ks(own_name(i, N)), &e) == KILN_OK && reported;
        if (own_speed(e.id) != 0) reported = false;
        char rep[1024] = {};
        size_t len = 0;
        reported = g_gd->set_json(77, KILN_GD_ITEMS, e.id, ks(kSpeed), ks("0.001"), rep, sizeof rep, &len) == KILN_OK &&
                   std::string(rep) == kOk && reported;
        cost.look(77);
    }
    const size_t before = cost.turns;
    codefront::settle();  // the step's Post
    cost.look(77);
    size_t landed = 0;
    for (size_t i = 0; i < N; ++i) landed += at<float>(OWN_AT + 0x200 * i + 0xf0) == 0.001f;
    check(reported && landed == N && kc::gd::g_applied.empty() && !logged("no entry") && !logged("stays a GameDataEntry code write"),
          "34 writes of the mod's own items are registry edits, without a warning: " + std::to_string(landed) + " landed, " +
              std::to_string(kc::gd::g_applied.size()) + " in the code band, " + std::to_string(logged_times("no entry")) + " 'no entry' lines");
    check(before == 0 && cost.turns == 1 && cost.edits == N,
          "one registry turn for all of them at the Post: " + std::to_string(before) + " turn(s) before, " + std::to_string(cost.turns) +
              " turn(s), " + std::to_string(cost.edits) + " edit(s)");
    check(own_speed(own_id(5)) == static_cast<double>(0.001f), "read back: " + std::to_string(own_speed(own_id(5))));
    std::string field, why;
    kc::registry::json kv;
    check(registry_live_content_field("items", kSpeed, 0.001, &field, &kv, &why) && field == "launch.speed",
          "the velocity member is launch.speed, never its second name arrowSpeed (an Arrow Speed tooltip row): " + field + " " + why);
    check(registry_live_field_alone("items", "launch.speed"), "a field's second name is not another field that reads it");
    check(g_gd->reset(77, KILN_GD_ITEMS, own_id(5), ks(kSpeed)) == KILN_OK && own_speed(own_id(5)) == 0 && own_speed(own_id(6)) > 0,
          "Reset takes that item's edit off, the others stay: " + std::to_string(own_speed(own_id(5))));

    // one the registry holds no entry of (its base is none): the code band, said once, no turn and no refusal
    cost.look(77);
    const size_t turns = cost.turns;
    char rep[1024] = {};
    size_t len = 0;
    const KilnResult rc = g_gd->set_json(77, KILN_GD_ITEMS, own_id(N), ks(kSpeed), ks("0.001"), rep, sizeof rep, &len);
    cost.look(77);
    check(rc == KILN_OK && std::string(rep) == kOk && at<float>(OWN_AT + 0x200 * N + 0xf0) == 0.001f && cost.turns == turns &&
              !logged("no entry") && logged("change.orphan.equipment.placedEntityLocalSpawnVelocity.z stays a GameDataEntry code write "
                                            "(the registry holds no items entry of it)"),
          "an item the registry holds no entry of: the code band at once, named in kiln.log, no registry turn");

    // a document (Content.Apply, block rules) naming them by name: its values apply, none is lost
    codefront::ojson rest;
    size_t n = 0;
    std::vector<std::string> kept;
    codefront::apply(77, "change", codefront::ojson::parse(R"({"items": {"change.zone-0": {"maxStackSize": 70}, "change.orphan": {"maxStackSize": 80}}})"),
                     &rest, &n, &kept);
    check(n == 1 && at<uint32_t>(OWN_AT) == 70 && !rest["items"].contains("change.zone-0") && rest["items"].contains("change.orphan") &&
              kept.size() == 1 && !logged("no entry"),
          "Content.Apply: the adopted item's value is a registry edit (70: " + std::to_string(at<uint32_t>(OWN_AT)) +
              "), the other's stays in the document for the code band: " + rest.dump());
    codefront::forget(77);
    g_generations.clear();
    g_stage_extra = {};
}

// Review of own-item-edits: which item a name reaches. Items of mods whose ids and names hold dots, one mod's id the beginning of
// another's, another mod's item, a game item with dots, one that has a game item's name: each write is on the item it names, or
// refused into the code band of that item; never on another one.
struct MadeItem {
    std::string name, mod, base;
};
void names_world(const std::vector<MadeItem>& made) {
    codefront::forget(77), codefront::forget(78);
    world();
    g_files.clear();
    g_generations = {{"change", 1}, {"other", 1}};
    Registry& I = g_regs[KILN_CONTENT_ITEMS];
    std::vector<FrontEndEntry> defs;
    const uint8_t dotted[16] = {0xC0, 0xFF, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9};
    for (size_t i = 0; i < made.size(); ++i) {
        const uint8_t guid[16] = {0xC0, static_cast<uint8_t>(i), 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9};
        add_entry(I, own_id(i), "", OWN_AT + 0x200 * i, guid);
        I.entries.back().name = made[i].name;
        mem<uint32_t>(OWN_AT + 0x200 * i, 10);
        defs.push_back({false, KILN_CONTENT_ITEMS, guid_text(guid), made[i].name, made[i].base, made[i].mod, "NewContent.Register"});
    }
    add_entry(I, fnv1a(dotted, 16), "change.Dotted.Game_Item", OWN_AT + 0x200 * made.size(), dotted);  // the game's own, named so
    mem<uint32_t>(OWN_AT + 0x200 * made.size(), 10);
    const std::string game_guid = guid_text(dotted);
    const uint32_t number = fnv1a(dotted, 16);
    g_stage_extra = [defs, game_guid, number](RegistryLive& in) {
        registry::BaseModel::Entry b;
        b.id = "game:change.dotted.game_item";
        b.fields["maxStack"] = registry::Value::integer(10);
        in.base.registries["items"].push_back(b);
        in.ids["items|" + b.id] = game_guid, in.nums["items|" + b.id] = number;
        // two loot entries of items that share a name: known by their items' numbers, no GUID (model.cpp id_table)
        in.ids["loot|game:twin"] = "", in.nums["loot|game:twin"] = 0x1001;
        const uint8_t twin[16] = {0xD0, 1};
        in.ids["loot|game:twin~d001"] = "", in.nums["loot|game:twin~d001"] = fnv1a(twin, 16);
        in.adopt = [defs](RegistryLive* target) {
            std::vector<std::string> notes;
            return registry_entries_adopt(target, defs, &notes);
        };
    };
    stage({});
    registry_live_world_begin();
    apply_registry_files({});
    registry::stage::LiveTableEnv env;
    env.bound_mod = &two_bound_mods;
    env.generation = [] { return uint64_t(1); };
    registry::stage::live_table(env);
    kc::gd::g_applied.clear(), g_fell.clear(), g_log_lines.clear();
    kc::gd_world_ready(A(0x1000), KILN_WORLD_SERVER);
}
void gd_gate_writes_names() {
    const std::vector<MadeItem> made = {
        {"change.a.b", "change", "Sword_T2"},           // change:a.b
        {"change.a.c", "change.a", "Sword_T2"},         // change.a:c, a mod whose id holds a dot and begins with the first's
        {"other.Blade-Barrier", "other", "Sword_T2"},   // another mod's, upper case
        {"NoPrefix.Name", "change", "Sword_T2"},        // change:noprefix.name
        {"sword_t2", "change", "Nothing_Of_The_Game"},  // no registry entry, and a game item's name
    };
    names_world(made);
    const size_t game = made.size();
    const auto set = [](KilnOwner owner, uint32_t id, int value) {
        char rep[1024] = {};
        size_t len = 0;
        return g_gd->set_json(owner, KILN_GD_ITEMS, id, ks("maxStackSize"), ks(std::to_string(value)), rep, sizeof rep, &len) == KILN_OK && std::string(rep) == kOk;
    };
    const auto stack = [](size_t i) { return at<uint32_t>(OWN_AT + 0x200 * i); };
    const uint32_t sword = at<uint32_t>(SWORD_AT), dotted = g_regs[KILN_CONTENT_ITEMS].entries.back().id;
    std::map<size_t, std::string> ids;
    for (size_t i = 0; i < 4; ++i) registry_live_entry_id("items", made[i].name, guid_text(g_regs[KILN_CONTENT_ITEMS].entries[3 + i].guid), &ids[i]);
    check(ids[0] == "change:a.b" && ids[1] == "change.a:c" && ids[2] == "other:blade-barrier" && ids[3] == "change:noprefix.name",
          "ids: " + ids[0] + ", " + ids[1] + ", " + ids[2] + ", " + ids[3]);
    bool wrote = true;
    for (size_t i = 0; i < made.size(); ++i) wrote = set(77, own_id(i), 20 + static_cast<int>(i)) && wrote;
    wrote = set(77, dotted, 30) && wrote;
    codefront::settle();
    bool right = true;
    for (size_t i = 0; i < made.size(); ++i) right = right && stack(i) == 20 + i;
    check(wrote && right && stack(game) == 30, "each write is on the item it names, the game's dotted one too: " + std::to_string(stack(game)));
    check(at<uint32_t>(SWORD_AT) == sword && kc::gd::g_applied == std::vector<std::string>{"sword_t2.maxStackSize"} && !logged("no entry"),
          "an item the registry does not hold that has a game item's name: its own code write, the game's item untouched: " +
              std::to_string(at<uint32_t>(SWORD_AT)) + ", " + std::to_string(kc::gd::g_applied.size()) + " in the code band");
    // two mods, one item: the write made last lies on top, whoever owns the item
    set(77, own_id(2), 41), set(78, own_id(2), 42);
    codefront::settle();
    check(stack(2) == 42, "two mods write one item: the later write wins: " + std::to_string(stack(2)));
    // (a mod's writes are one change: its next write of anything lifts its earlier ones above the other mod's, a game item's as well)
    const uint32_t wood = g_regs[KILN_CONTENT_ITEMS].entries[0].id;
    set(77, wood, 61), set(78, wood, 62);
    codefront::settle();
    const uint32_t before = at<uint32_t>(WOOD_AT);
    set(77, own_id(0), 43);
    codefront::settle();
    check(before == 62 && at<uint32_t>(WOOD_AT) == 61 && stack(2) == 41 && stack(0) == 43,
          "own and game items keep one order: " + std::to_string(at<uint32_t>(WOOD_AT)) + ", " + std::to_string(stack(2)));
    set(78, own_id(2), 50), set(77, own_id(2), 51), set(77, own_id(2), 52);
    codefront::settle();
    check(stack(2) == 52, "the other way round, and twice by one mod: " + std::to_string(stack(2)));
    std::string id;
    const uint8_t twin[16] = {0xD0, 1}, stranger[16] = {0xD0, 2};
    check(registry_live_entry_id("loot", "Twin", guid_text(twin), &id) && id == "game:twin~d001", "loot of the second of two items of one name: its own entry: " + id);
    check(!registry_live_entry_id("loot", "Twin", guid_text(stranger), &id), "loot the registry does not hold: never the entry of that name");
    codefront::forget(77), codefront::forget(78);
    g_generations.clear();
    g_stage_extra = {};
}

// Review of own-item-edits: a value the registry refuses in a turn that lands is the code band's, never nowhere.
void gd_gate_writes_left_out() {
    names_world({{"change.zone-0", "change", "Sword_T2"}, {"change.zone-1", "change", "Sword_T2"}});
    codefront::ojson rest;
    size_t n = 0;
    std::vector<std::string> kept;
    codefront::apply(77, "change", codefront::ojson::parse(R"({"items": {"change.zone-0": {"@note": 1, "maxStackSize": 70}, "Nobody": {"@note": 2, "maxStackSize": 5}}})"),
                     &rest, &n, &kept);
    check(n == 1 && at<uint32_t>(OWN_AT) == 70 && rest.dump() == R"({"items":{"Nobody":{"@note":2,"maxStackSize":5}}})" && kept.size() == 1,
          "Content.Apply: a value its landed turn left out goes back into the document: " + rest.dump());
    std::string why;
    check(!codefront::set(77, "change", "items", "Nobody", "maxStackSize", 5, &why) && why.find("no entry") != std::string::npos && at<uint32_t>(OWN_AT) == 70,
          "a single write a landed turn left out is reported refused: " + why);
    rest = {}, n = 0, kept.clear();
    codefront::apply(77, "change", codefront::ojson::parse(R"({"items": {"change.zone-*": {"maxStackSize": 80}, "Material_*": {"maxStackSize": 90}}})"), &rest, &n, &kept);
    check(n == 1 && rest.dump() == R"({"items":{"change.zone-*":{"maxStackSize":80}}})" && kept.size() == 1 && at<uint32_t>(STONE_AT) == 90,
          "a pattern that reaches only items mods made stays the code band, one of game items is an edit: " + rest.dump());
    codefront::forget(77);
    g_generations.clear();
    g_stage_extra = {};
}

// KILN_GD_COST_N="300,1000,3000" (gate_writes_cost_test.sh, -O2): n writes alone, the numbers; no checks.
void gd_gate_writes_cost() {
    const char* list = std::getenv("KILN_GD_COST_N");
    const std::string ns = list && *list ? list : "300";
    for (size_t at_ = 0; at_ < ns.size();) {
        const size_t comma = ns.find(',', at_);
        const size_t n = std::stoul(ns.substr(at_, comma - at_));
        at_ = comma == std::string::npos ? ns.size() : comma + 1;
        gd_bench(n);
        GateCost cost;
        const auto t0 = std::chrono::steady_clock::now();
        for (size_t i = 0; i < n; ++i) {
            gd_set(77, i, std::to_string(100 + i % 50));
            cost.look(77);
        }
        const double write_ms = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - t0).count();
        codefront::settle();  // the step's Post
        cost.look(77);
        const double ms = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - t0).count();
        size_t landed = 0;
        for (size_t i = 0; i < n; ++i) landed += bench_at(i) == 100 + i % 50;
        std::printf("gamedata writes n=%zu: %.1f ms (writes %.1f ms, landing %.1f ms), %zu registry turn(s), %zu edit(s) serialized, %zu to the code "
                    "band, %zu landed\n", n, ms, write_ms, ms - write_ms, cost.turns, cost.edits, kc::gd::g_applied.size(), landed);
        codefront::forget(77);
    }
    g_generations.clear();
    g_stage_extra = {};
}
}  // namespace

#ifndef KILN_GATE_WRITES_NO_MAIN  // sync_over_edits_test.cpp takes the worlds above
int main() {
    std::vector<std::string> errs;
    g_regmap = std::make_shared<registry::map::RegMap>();
    if (!registry::map::load_dir(KILN_REGMAP_DIR, "server", "f0d824be7fcd48ebfe2458ff5c28da26060c2074e3ec1fcac587e5a1d508aeb2", g_regmap.get(), &errs)) return 2;
    kc::g_api = &g_fake_api;
    kc::gd_boot();
    if (!g_gd) return std::printf("gamedata-gate-writes: kiln.gamedata's table was not registered\n"), 2;
    const std::pair<const char*, void (*)()> tests[] = {
        {"gd_gate_writes_one_turn", gd_gate_writes_one_turn},
        {"gd_gate_writes_reads_see", gd_gate_writes_reads_see},
        {"gd_gate_writes_refusal", gd_gate_writes_refusal},
        {"gd_gate_writes_read_loop", gd_gate_writes_read_loop},
        {"gd_gate_writes_own_items", gd_gate_writes_own_items},
        {"gd_gate_writes_names", gd_gate_writes_names},
        {"gd_gate_writes_left_out", gd_gate_writes_left_out},
        {"gd_gate_writes_cost", gd_gate_writes_cost},
    };
    int failed = 0;
    const char* only = std::getenv("KILN_TEST_ONLY");
    for (auto& [name, fn] : tests) {
        if (only && *only && std::string(name) != only) continue;
        if ((!only || !*only) && std::string(name) == "gd_gate_writes_cost") continue;  // numbers only (gate_writes_cost_test.sh)
        try {
            fn();
            std::printf("ok   %s\n", name);
        } catch (const std::exception& e) {
            ++failed;
            std::printf("FAIL %s: %s\n", name, e.what());
        }
    }
    std::printf("gamedata gate writes: %d checks, %d failed tests\n", checks, failed);
    return failed ? 1 : 0;
}
#endif

// SPDX-License-Identifier: MIT
// kiln.content gamedata, host test: config adds of several owners to one list (gamedata_packs.cpp add_config) over the real
// store (store.cpp: one layer per owner, the flush, conflicts), the real walker and resolver (gamedata_walk.cpp) and the
// ability walk of the registry reader (gd_variant_slots, config_add_bytes). An ability event of the game with one config
// (its mana, 100) gets configs it lacks from the data packs of several mods, applied as content.cpp and packs.cpp apply them:
// gd_packs_begin, every pack owner's layers off, each mod's pack in load order (a document's paths resolve after a flush,
// as gd_pack_sections flushes first), gd_packs_end. What the game reads is the list the event's configs header points at.
//  - two mods, three mods: every mod's added configs reach the game, after the game's own, in pack load order;
//  - a mod unloading (its pack gone at the next application), a code owner going: only its adds come off;
//  - a pack reload with a changed file: the mod's adds are its file's now, in its place;
//  - the same config added twice: by one mod (one config, the later entry's value), by two mods (one config, the later mod's
//    value, a conflict of that value as for any field two owners set; the list itself is no conflict);
//  - the registry reader's walk reads every owner's added configs, and the content sync sends them all;
//  - the content sync's "match the server" ({"mul": 1} on an added config): the game's list with the sync's own adds, in either order;
//  - code resetting a config it set on another owner's add: its add comes off, the other owner's stays.
// gdundo_test.sh builds and runs it (with store.cpp as its own unit).
#include "../gamedata_walk.cpp"
#include "../gamedata_packs.cpp"
#include <array>
#include <cstdarg>
#include <cstdio>
#include <stdexcept>

namespace kc {
Engine E{};
bool rd(uintptr_t p, void* out, size_t n) { if (!p) return false; std::memcpy(out, reinterpret_cast<void*>(p), n); return true; }
size_t write_batch(std::vector<Write>& writes, uintptr_t*) {
    for (const Write& w : writes) std::memcpy(reinterpret_cast<void*>(w.addr), w.bytes, w.n);
    return writes.size();
}
bool patch_code_byte(uintptr_t, uint8_t, uint8_t) { return false; }
std::string lower(std::string s) { for (char& c : s) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c))); return s; }
uint32_t fnv1a(const void* p, size_t n) { uint32_t h = 2166136261u; for (size_t i = 0; i < n; ++i) h = (h ^ static_cast<const uint8_t*>(p)[i]) * 16777619u; return h; }
std::string ref_text(const uint8_t[16]) { return "none"; }
std::string read_blob_string(uintptr_t) { return {}; }
bool clones_registry_known(const uint8_t[16]) { return false; }
std::vector<std::string> g_test_log;
void logf(int, const char* fmt, ...) {
    char b[1024];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(b, sizeof b, fmt, ap);
    va_end(ap);
    g_test_log.emplace_back(b);
}
bool guid_parse(const std::string&, uint8_t[16]) { return false; }
KilnContentValue decode(const Field& f, const uint8_t* b) {  // whole numbers (the costs' Sint32 configs), else none
    KilnContentValue v{};
    if (f.vt != KILN_CV_INT || f.bytes > 8) return v;
    int64_t i = 0;
    std::memcpy(&i, b, f.bytes);
    if (f.is_signed && f.bytes == 4) i = static_cast<int32_t>(i);
    v.type = f.vt, v.i = i, v.f = static_cast<double>(i);
    return v;
}
std::string show(const Field&, const KilnContentValue& v) { return std::to_string(v.i); }
bool encode(const Field& f, const KilnContentValue& v, uint8_t* bytes, std::string*) {
    const int64_t i = v.i;
    std::memcpy(bytes, &i, f.bytes);
    return true;
}
double as_double(const KilnContentValue& v) { return v.f; }
// Kiln's near memory: the arena past the resource
uint8_t* near_next = nullptr;
uint8_t* near_end = nullptr;
void* near_alloc(uintptr_t, size_t n) {
    n = (n + 15) & ~size_t(15);
    if (!near_next || n > static_cast<size_t>(near_end - near_next)) return nullptr;
    void* p = near_next;
    near_next += n;
    return std::memset(p, 0, n);
}
const KilnApi* g_api = nullptr;
Registry no_items;
Registry& reg(uint32_t) { return no_items; }
const Entry* Registry::get(uint32_t) const { return nullptr; }
const Entry* Registry::lookup(const std::string&) const { return nullptr; }
const Field* Schema::find(const std::string&) const { return nullptr; }
std::string guid_text(const uint8_t[16]) { return {}; }
bool nc_is_new(uint32_t, uint32_t) { return false; }
namespace gd {
std::map<uint32_t, const TType*> types;
GRegistry fixture_registry;
const TType* entry_type = nullptr;  // the section's entries here: the event itself
uintptr_t resource = 0;
uint64_t resource_size = 0;
GRegistry& greg(uint32_t) { return fixture_registry; }
const GEntry* GRegistry::get(uint32_t) const { return entries.empty() ? nullptr : &entries[0]; }
const GEntry* GRegistry::lookup(const std::string&) const { return nullptr; }
Node root_of(uint32_t, const GEntry& e) { return Node{entry_type, e.addr}; }
void buff_guid_note(const uint8_t[16]) {}
bool buff_guid(uint32_t, uint8_t[16]) { return false; }
const TType* TType::resolved() const { return this; }
const TType* TType::inner() const { return reinterpret_cast<const TType*>(inner_rec); }
const TType* TField::type() const { return reinterpret_cast<const TType*>(type_rec); }
const TField* TType::field(const std::string& n) const { for (const auto& f : fields) if (f.name == n) return &f; return nullptr; }
const TType* type_hash(uint32_t h) { const auto it = types.find(h); return it == types.end() ? nullptr : it->second; }
const TType* type_named(const std::string& n) { for (const auto& [_, t] : types) if (t->name == n) return t; return nullptr; }
bool res_list(uint32_t, std::vector<std::array<uint8_t, 16>>*) { return false; }
uintptr_t res_data(const uint8_t[16], uint32_t, uint64_t* size) { if (size) *size = resource_size; return resource; }
bool valid_section(uint32_t s) { return s == KILN_GD_SEQUENCES; }
const char* section_name(uint32_t) { return "sequences"; }
uint32_t section_of(const std::string&) { return 0; }
// gd_packs_begin / gd_packs_end's parts for the clones: none here
void clones_packs_begin() {}
gjson clones_export(uint32_t) { return gjson::object(); }  // the content sync's clone definitions: none here
std::string entry_key(uint32_t, const GEntry& e) { return "0x" + std::to_string(e.id); }
void clones_packs_end() {}
void buffs_sync() {}
}  // namespace gd
}  // namespace kc

namespace {
using namespace kc;
using namespace kc::gd;
int checks = 0;
void check(bool ok, const std::string& why) {
    ++checks;
    if (!ok) throw std::runtime_error(why);
}
uintptr_t rec(const TType& t) { return reinterpret_cast<uintptr_t>(&t); }
template <class T> void put_at(std::vector<uint8_t>& b, size_t at, T v) { std::memcpy(b.data() + at, &v, sizeof v); }

constexpr uint32_t MANA = 0xaf236eceu, STAMINA = 0x727d7f78u, SPECIAL = 0x2de5f1f5u, THIRD = 0x5ac0a11fu, FOURTH = 0x6b1d0c2au;
TType scalar, time_type, variant, array, configs, event, part, parts, sequence, u32, s32, whole;
std::vector<uint8_t> arena;
GEntry ge;     // the event, as kiln.gamedata's sequences section names it here
uintptr_t header = 0;  // the event's simple configs header (what the game reads)

void setup() {
    scalar = {.name = "keen::sint64", .size = 8, .kind = K_S64};
    time_type = {.name = "keen::Time", .size = 8, .kind = K_STRUCT};
    time_type.fields = {{"value", rec(scalar), 0}};
    variant = {.name = "variant", .size = 12, .kind = K_BLOBVAR};
    array = {.name = "variants", .size = 8, .kind = K_BLOBARRAY, .inner_rec = rec(variant)};
    configs = {.name = "keen::impact::Configurations", .size = 16, .kind = K_STRUCT};
    configs.fields = {{"simple", rec(array), 0}, {"scaled", rec(array), 8}};
    event = {.name = "keen::actor::PayUsageCost", .brief = "PayUsageCost", .hash = 1, .size = 24, .kind = K_STRUCT};
    event.fields = {{"time", rec(time_type), 0}, {"impactValues", rec(configs), 8}};
    part = {.name = "part", .size = 8, .kind = K_STRUCT};
    part.fields = {{"events", rec(array), 0}};
    parts = {.name = "parts", .size = 8, .kind = K_BLOBARRAY, .inner_rec = rec(part)};
    sequence = {.name = "keen::actor::ActorSequenceResource", .hash = 2, .size = 8, .kind = K_STRUCT};
    sequence.fields = {{"subSequences", rec(parts), 0}};
    u32 = {.name = "keen::uint32", .size = 4, .kind = K_U32};
    s32 = {.name = "keen::sint32", .size = 4, .kind = K_S32};
    whole = {.name = "keen::impact::Sint32ImpactConfig", .brief = "Sint32ImpactConfig", .hash = 11, .size = 8, .kind = K_STRUCT};
    whole.fields = {{"configId", rec(u32), 0}, {"value", rec(s32), 4}};
    types = {{1, &event}, {2, &sequence}, {3, &configs}, {11, &whole}};
    fixture_registry.type = &part, fixture_registry.available = true;
    entry_type = &event;
    // the resource (80 bytes): parts header +0, the part's events header +8, one PayUsageCost variant +16 with its payload at
    // +32 (time +32, impactValues +40: simple +40 with one variant at +56, scaled +48 none), the event's mana config at +72
    // (100). Kiln's near memory: the arena from +256 on.
    arena.assign(1 << 16, 0);
    resource = reinterpret_cast<uintptr_t>(arena.data()), resource_size = 80;
    near_next = arena.data() + 256, near_end = arena.data() + arena.size();
    put_at<int32_t>(arena, 0, 8), put_at<uint32_t>(arena, 4, 1);
    put_at<int32_t>(arena, 8, 8), put_at<uint32_t>(arena, 12, 1);
    put_at<uint32_t>(arena, 16, 1), put_at<int32_t>(arena, 20, 12), put_at<uint32_t>(arena, 24, 24);
    put_at<int32_t>(arena, 40, 16), put_at<uint32_t>(arena, 44, 1);
    put_at<uint32_t>(arena, 56, 11), put_at<int32_t>(arena, 60, 12), put_at<uint32_t>(arena, 64, 8);
    put_at<uint32_t>(arena, 72, MANA), put_at<int32_t>(arena, 76, 100);
    header = resource + 40;
    ge.id = 7, ge.name = "Movement_Tool_HangGlider_Updraft_Skill", ge.addr = resource + 32;
    fixture_registry.entries = {};
    for (const auto& [o, mod] : std::vector<std::pair<KilnOwner, const char*>>{{21, "a"}, {22, "b"}, {23, "c"}})
        set_owner_label(o, std::string("pack ") + mod);  // as packs.cpp names a mod's pack owner
    // the exemplars of the configs the event lacks (an item's stamina cost 46, and so on)
    g_ex_scanned = true;
    for (const auto& [id, v] : std::vector<std::pair<uint32_t, int32_t>>{{STAMINA, 46}, {SPECIAL, 1}, {THIRD, 2}, {FOURTH, 3}}) {
        Exemplar ex;
        ex.hash = 11, ex.size = 8, ex.bytes.assign(8, 0);
        std::memcpy(ex.bytes.data(), &id, 4), std::memcpy(ex.bytes.data() + 4, &v, 4);
        g_ex[id] = ex;
    }
}

// What the game reads: the configs the event's header points at, (config id, value) in the list's order.
using List = std::vector<std::pair<uint32_t, int32_t>>;
List game_list() {
    int32_t rel = 0;
    uint32_t n = 0;
    std::memcpy(&rel, reinterpret_cast<const void*>(header), 4), std::memcpy(&n, reinterpret_cast<const void*>(header + 4), 4);
    List out;
    const uintptr_t data = rel ? header + static_cast<intptr_t>(rel) : 0;
    for (uint32_t i = 0; data && i < n; ++i) {
        const uintptr_t el = data + i * 12;
        uint32_t hash = 0;
        int32_t r = 0;
        std::memcpy(&hash, reinterpret_cast<const void*>(el), 4), std::memcpy(&r, reinterpret_cast<const void*>(el + 4), 4);
        if (hash != 11) {
            out.push_back({0, 0});
            continue;
        }
        const uintptr_t d = el + 4 + static_cast<intptr_t>(r);
        uint32_t id = 0;
        int32_t v = 0;
        std::memcpy(&id, reinterpret_cast<const void*>(d), 4), std::memcpy(&v, reinterpret_cast<const void*>(d + 4), 4);
        out.push_back({id, v});
    }
    return out;
}
std::string text(const List& l) {
    std::string s = "[";
    for (const auto& [id, v] : l) {
        char b[32];
        std::snprintf(b, sizeof b, "%s%08x=%d", s.size() > 1 ? " " : "", id, v);
        s += b;
    }
    return s + "]";
}
void expect(const List& want, const std::string& what) {
    const List now = game_list();
    check(now == want, what + ": the game reads " + text(now) + ", want " + text(want));
}

// ---- the data packs, applied as content.cpp's apply_packs applies them
struct Pack {
    std::string mod;
    KilnOwner owner;
    std::vector<std::pair<std::string, gjson>> values;  // event paths and values, in the pack's order
    uint32_t file = 1;
};
std::string path(uint32_t id) {
    char b[32];
    std::snprintf(b, sizeof b, "impactValues.0x%08x", id);
    return b;
}
std::string source(const Pack& p) { return p.mod + "/content/costs.json: sequences " + ge.name; }
uint64_t pack_seq(uint64_t mod_index, uint32_t file) { return ((mod_index + 1) << 44) | (static_cast<uint64_t>(file & 0xFFF) << 32); }  // packs.cpp pack_base
uint32_t g_n = 0;
const std::vector<KilnOwner> kPackOwners = {21, 22, 23};
const Pack A{"a", 21, {}}, B{"b", 22, {}}, C{"c", 23, {}};
Pack with(Pack p, std::vector<std::pair<std::string, gjson>> values, uint32_t file = 1) {
    p.values = std::move(values), p.file = file;
    return p;
}
void apply_packs(const std::vector<Pack>& packs) {
    std::vector<std::string> order;
    for (const Pack& p : packs)
        if (std::find(order.begin(), order.end(), p.mod) == order.end()) order.push_back(p.mod);
    gd_packs_begin();
    {
        std::lock_guard lock(store_mutex());
        for (KilnOwner o : kPackOwners) store_drop_owner(o);
        for (const Pack& p : packs) {
            std::string err;
            store_flush(&err);  // gd_pack_sections: a document's paths resolve over the effective layers
            const uint64_t mi = static_cast<uint64_t>(std::find(order.begin(), order.end(), p.mod) - order.begin());
            for (const auto& [at, v] : p.values) {
                std::vector<std::string> errs;
                const uint32_t n = apply_value(p.owner, pack_seq(mi, p.file) + (++g_n), KILN_GD_SEQUENCES, ge, at, v, source(p), &errs);
                check(n == 1 && errs.empty(), "pack " + p.mod + " applies " + at + (errs.empty() ? "" : ": " + errs[0]));
            }
        }
    }
    gd_packs_end();
}
void world_reset() {
    std::lock_guard lock(store_mutex());
    std::string err;
    store_reset(true, &err);
    changes_world_reset();
    check(game_list() == List{{MANA, 100}}, "a world reset gives the game's list back: " + text(game_list()));
}
size_t list_conflicts() {
    size_t n = 0;
    for (const Conflict& c : store_conflicts())
        if (c.what.find("(added configs)") != std::string::npos) ++n;
    return n;
}
std::vector<Conflict> value_conflicts(uint32_t id) {
    std::vector<Conflict> out;
    const std::string want = "." + config_name(id);  // the config's path as kiln.gamedata names it
    for (const Conflict& c : store_conflicts())
        if (c.what.find("(added configs)") == std::string::npos && c.what.size() >= want.size() &&
            c.what.compare(c.what.size() - want.size(), want.size(), want) == 0)
            out.push_back(c);
    return out;
}
// The registry reader's walk of the event (gd_variant_slots, bounded to the resource and the blocks Kiln made for its header)
std::vector<int32_t> walk(const std::vector<uint32_t>& ids) {
    Entry e;
    e.id = 7, e.addr = resource;
    std::vector<std::string> paths;
    for (uint32_t id : ids) paths.push_back(path(id));
    std::vector<std::vector<GdValueSlot>> slots;
    std::string why;
    check(gd_variant_slots(KILN_GD_SEQUENCES, e, "subSequences[0].events", event.name, paths, &slots, &why) && slots.size() == 1,
          "the registry reader walks the event: " + why);
    std::vector<int32_t> out;
    for (const GdValueSlot& s : slots[0]) {
        int32_t v = INT32_MIN;
        if (!s.absent) std::memcpy(&v, reinterpret_cast<const void*>(s.addr), 4);
        out.push_back(v);
    }
    return out;
}

void two_and_three_mods() {
    apply_packs({with(A, {{path(STAMINA), 11}}), with(B, {{path(SPECIAL), 7}})});
    expect({{MANA, 100}, {STAMINA, 11}, {SPECIAL, 7}}, "two mods add a config each to one event: both reach the game, a's then b's");
    check(list_conflicts() == 0, "two mods' adds to one list are no conflict (both reach the game)");
    check(walk({MANA, STAMINA, SPECIAL}) == std::vector<int32_t>{100, 11, 7}, "the registry reader reads the game's config and both mods' adds");
    gjson doc = gjson::object();
    gd_export(doc, KILN_CONTENT_EXPORT_GAMEDATA);
    const gjson body = doc.value("sequences", gjson::object()).value(entry_key(KILN_GD_SEQUENCES, ge), gjson::object());
    check(body.value("impactValues." + config_name(STAMINA), 0) == 11 && body.value("impactValues." + config_name(SPECIAL), 0) == 7,
          "the content sync sends both mods' added configs: " + doc.dump());
    apply_packs({with(A, {{path(STAMINA), 11}}), with(B, {{path(SPECIAL), 7}}), with(C, {{path(THIRD), 5}})});
    expect({{MANA, 100}, {STAMINA, 11}, {SPECIAL, 7}, {THIRD, 5}}, "three mods: every mod's add, in pack load order");
    check(list_conflicts() == 0, "three mods' adds to one list are no conflict");
    // b, loaded later than c (a mod's place in the data-pack order decides): c's add before b's
    apply_packs({with(A, {{path(STAMINA), 11}}), with(C, {{path(THIRD), 5}}), with(B, {{path(SPECIAL), 7}})});
    expect({{MANA, 100}, {STAMINA, 11}, {THIRD, 5}, {SPECIAL, 7}}, "the load order decides the order of the adds");
}

void unloading() {
    apply_packs({with(A, {{path(STAMINA), 11}}), with(B, {{path(SPECIAL), 7}}), with(C, {{path(THIRD), 5}})});
    apply_packs({with(A, {{path(STAMINA), 11}}), with(C, {{path(THIRD), 5}})});
    expect({{MANA, 100}, {STAMINA, 11}, {THIRD, 5}}, "b unloads: only b's add comes off");
    apply_packs({with(C, {{path(THIRD), 5}})});
    expect({{MANA, 100}, {THIRD, 5}}, "a unloads too: only a's add comes off");
    apply_packs({with(A, {{path(STAMINA), 11}}), with(B, {{path(SPECIAL), 7}}), with(C, {{path(THIRD), 5}})});
    expect({{MANA, 100}, {STAMINA, 11}, {SPECIAL, 7}, {THIRD, 5}}, "a and b load again: their adds come back in their places");
    // a code owner (Content.Apply, GameDataEntry.Set) adds one more, then goes (revert_owner_locked's order)
    const KilnOwner K = 40;
    set_owner_label(K, "mod k");
    {
        std::lock_guard lock(store_mutex());
        std::vector<std::string> errs;
        check(apply_value(K, next_code_seq(), KILN_GD_SEQUENCES, ge, path(FOURTH), 3, "k: code", &errs) == 1 && errs.empty(), "code adds a config");
        std::string err;
        store_flush(&err);
    }
    expect({{MANA, 100}, {STAMINA, 11}, {SPECIAL, 7}, {THIRD, 5}, {FOURTH, 3}}, "code's add comes after every pack's");
    apply_packs({with(A, {{path(STAMINA), 11}}), with(C, {{path(THIRD), 5}})});
    expect({{MANA, 100}, {STAMINA, 11}, {THIRD, 5}, {FOURTH, 3}}, "b unloads while code has an add: b's add alone comes off");
    {
        std::lock_guard lock(store_mutex());
        store_drop_owner(K);
        gd_owner_gone(K);
    }
    expect({{MANA, 100}, {STAMINA, 11}, {THIRD, 5}}, "the code owner goes: its add alone comes off");
    apply_packs({});
    expect({{MANA, 100}}, "every mod unloads: the game's own list");
}

void reloads() {
    apply_packs({with(A, {{path(STAMINA), 11}}), with(B, {{path(SPECIAL), 7}}), with(C, {{path(THIRD), 5}})});
    apply_packs({with(A, {{path(STAMINA), 11}}), with(B, {{path(SPECIAL), 9}}), with(C, {{path(THIRD), 5}})});
    expect({{MANA, 100}, {STAMINA, 11}, {SPECIAL, 9}, {THIRD, 5}}, "b's file changes its value: b's add, in its place, with the new value");
    apply_packs({with(A, {{path(STAMINA), 11}}), with(B, {{path(FOURTH), 4}}), with(C, {{path(THIRD), 5}})});
    expect({{MANA, 100}, {STAMINA, 11}, {FOURTH, 4}, {THIRD, 5}}, "b's file adds another config instead: the old one comes off, the new one is b's");
    apply_packs({with(A, {}), with(B, {{path(FOURTH), 4}}), with(C, {{path(THIRD), 5}})});
    expect({{MANA, 100}, {FOURTH, 4}, {THIRD, 5}}, "a's file no longer adds: a's add comes off, the others stay");
    apply_packs({with(A, {{path(STAMINA), 11}}), with(B, {{path(FOURTH), 4}}), with(C, {{path(THIRD), 5}})});
    apply_packs({with(A, {{path(STAMINA), 11}}), with(B, {{path(FOURTH), 4}}), with(C, {{path(THIRD), 5}})});
    expect({{MANA, 100}, {STAMINA, 11}, {FOURTH, 4}, {THIRD, 5}}, "the same packs applied again: the same list");
    check(list_conflicts() == 0, "no conflict on the list after reloads");
}

void same_config_twice() {
    // one mod: twice in one file (the later entry wins), then in a second file of the mod
    apply_packs({with(A, {{path(STAMINA), 11}, {path(STAMINA), 12}})});
    expect({{MANA, 100}, {STAMINA, 12}}, "one mod adds a config twice in a file: one config, the later entry's value");
    apply_packs({with(A, {{path(STAMINA), 11}}), with(A, {{path(STAMINA), 13}}, 2)});
    expect({{MANA, 100}, {STAMINA, 13}}, "one mod adds a config in two files: one config, the later file's value");
    // two mods: one config, the later mod's value (a conflict of that value, as for any field two owners set)
    apply_packs({with(A, {{path(STAMINA), 11}}), with(B, {{path(SPECIAL), 7}}), with(C, {{path(STAMINA), 20}})});
    expect({{MANA, 100}, {STAMINA, 20}, {SPECIAL, 7}}, "two mods add the same config: one config, in the first mod's place, the later mod's value");
    const std::vector<Conflict> cs = value_conflicts(STAMINA);
    check(cs.size() == 1 && cs[0].winner == source(C) && cs[0].loser == source(A) && cs[0].winner_value == "20" && cs[0].loser_value == "11",
          "the two values of the one config are a conflict, the later mod's wins (" + std::to_string(cs.size()) + " conflict(s))");
    check(list_conflicts() == 0, "the list itself is no conflict");
    check(walk({MANA, STAMINA, SPECIAL}) == std::vector<int32_t>{100, 20, 7}, "the registry reader reads the one config with the later mod's value");
    apply_packs({with(B, {{path(SPECIAL), 7}}), with(C, {{path(STAMINA), 20}})});
    expect({{MANA, 100}, {SPECIAL, 7}, {STAMINA, 20}}, "the first of the two unloads: the config stays, the other mod's, in its place");
    check(value_conflicts(STAMINA).empty(), "no conflict once one mod sets it");
    apply_packs({with(A, {{path(STAMINA), 11}}), with(B, {{path(SPECIAL), 7}})});
    expect({{MANA, 100}, {STAMINA, 11}, {SPECIAL, 7}}, "the later of the two unloads instead: the first mod's value");
}

// The content sync's "match the server" (the "sync" owner, above every pack): {"mul": 1} on a config the server's data lacks puts
// the game's own list back for this owner, with the configs the server adds; in either order of the two.
void match_the_server() {
    const KilnOwner Z = 41;
    set_owner_label(Z, "sync");
    auto sync = [&](std::vector<std::pair<std::string, gjson>> values) {
        std::lock_guard lock(store_mutex());
        for (const auto& [at, v] : values) {
            std::vector<std::string> errs;
            check(apply_value(Z, next_code_seq(), KILN_GD_SEQUENCES, ge, at, v, "sync", &errs) == 1 && errs.empty(),
                  "the sync applies " + at + (errs.empty() ? "" : ": " + errs[0]));
        }
        std::string err;
        store_flush(&err);
    };
    const gjson same = {{"mul", 1}};
    for (int order = 0; order < 2; ++order) {
        apply_packs({with(A, {{path(STAMINA), 11}}), with(B, {{path(SPECIAL), 7}})});
        if (order == 0) sync({{path(STAMINA), same}, {path(THIRD), 5}});
        else sync({{path(THIRD), 5}, {path(STAMINA), same}});
        expect({{MANA, 100}, {THIRD, 5}}, std::string("the sync matches the server (") + (order ? "its add first" : "its reset first") +
                                              "): the game's list with the server's add, the mods' adds below it hidden");
        {
            std::lock_guard lock(store_mutex());
            store_drop_owner(Z);
            gd_owner_gone(Z);
        }
        apply_packs({with(A, {{path(STAMINA), 11}}), with(B, {{path(SPECIAL), 7}})});
        expect({{MANA, 100}, {STAMINA, 11}, {SPECIAL, 7}}, "the sync goes: both mods' adds again");
    }
}

// Code sets a config another owner added (Content.Apply over a pack's add), then resets it: its add comes off, the pack's stays.
void code_reset() {
    apply_packs({with(A, {{path(STAMINA), 11}}), with(B, {{path(SPECIAL), 7}})});
    const KilnOwner K = 42;
    set_owner_label(K, "mod k");
    auto code = [&](const gjson& v) {
        std::lock_guard lock(store_mutex());
        std::vector<std::string> errs;
        check(apply_value(K, next_code_seq(), KILN_GD_SEQUENCES, ge, path(STAMINA), v, "k: code", &errs) == 1 && errs.empty(),
              "code sets the config" + (errs.empty() ? "" : ": " + errs[0]));
        std::string err;
        store_flush(&err);
    };
    code(30);
    expect({{MANA, 100}, {STAMINA, 30}, {SPECIAL, 7}}, "code sets a's added config: one config, code's value, in a's place");
    apply_packs({with(B, {{path(SPECIAL), 7}})});
    expect({{MANA, 100}, {SPECIAL, 7}, {STAMINA, 30}}, "a unloads: code's add of it stays, after b's");
    apply_packs({with(A, {{path(STAMINA), 11}}), with(B, {{path(SPECIAL), 7}})});
    code(gjson{{"reset", true}});
    expect({{MANA, 100}, {STAMINA, 11}, {SPECIAL, 7}}, "code resets it: its add comes off, a's stays with a's value");
    apply_packs({with(B, {{path(SPECIAL), 7}})});
    expect({{MANA, 100}, {SPECIAL, 7}}, "a unloads after code's reset: the config is gone");
    {
        std::lock_guard lock(store_mutex());
        store_drop_owner(K);
        gd_owner_gone(K);
    }
}
}  // namespace

int main() {
    setup();
    int failed = 0;
    for (const auto& [name, run] : std::vector<std::pair<const char*, void (*)()>>{
             {"two and three mods", two_and_three_mods}, {"unloading", unloading}, {"reloads", reloads}, {"same config twice", same_config_twice},
             {"match the server", match_the_server}, {"code reset", code_reset}}) {
        try {
            run();
        } catch (const std::exception& e) {
            std::printf("gd-config-adds-test: FAIL (%s): %s\n", name, e.what());
            ++failed;
        }
        try {
            world_reset();
        } catch (const std::exception& e) {
            std::printf("gd-config-adds-test: FAIL (%s, world reset): %s\n", name, e.what());
            return 1;
        }
    }
    if (failed) return 1;
    std::printf("gd-config-adds-test: %d checks passed\n", checks);
    return 0;
}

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
//  - code resetting a config it set on another owner's add: its add comes off, the other owner's stays;
//  - Conflicts on a list: only where an owner's added config is not the one the game binds (another layer's copy of its id after
//    it, or a list put back above it); two owners' adds of different configs, the registry's among them, are none (R2);
//  - on the real near allocator (near_real.h), with Kiln's pieces 3.5 GB apart: a new config list lands where it reaches its
//    header and every element, and rows written whole where the record's header and the one in Kiln's copy of the record both
//    reach them; an item clone's own lists reach the base's strings, a sequence's sorted events list every event, and an order
//    no list can hold is tried and said once;
//  - an added config whose value is a reference Kiln cannot confirm: written, said once.
// gdundo_test.sh builds and runs it (with store.cpp as its own unit).
#include "../gamedata_walk.cpp"
#include "../gamedata_packs.cpp"
#include <array>
#include <cstdarg>
#include <cstdio>
#include <stdexcept>
#include "near_real.h"

namespace kc {
fake::RealNear* g_near_real = nullptr;  // set where a test is about where memory lands: the real allocator
uint32_t fnv1a(const void* p, size_t n);
static const uint32_t kThing = fnv1a("keen::Thing", 11);  // a resource type with one resource, never the one asked for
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
bool path_exists(const std::string&) { return false; }  // a reference's GUID now parses: its checks are linked
std::string data_dir() { return "/nonexistent"; }
std::vector<std::string> g_test_log;
void logf(int, const char* fmt, ...) {
    char b[1024];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(b, sizeof b, fmt, ap);
    va_end(ap);
    g_test_log.emplace_back(b);
}
bool guid_parse(const std::string& s, uint8_t out[16]) {
    if (s.size() != 36) return false;
    int n = 0;
    for (size_t i = 0; i + 1 < s.size() && n < 16; ++i) {
        if (s[i] == '-') continue;
        unsigned v = 0;
        if (std::sscanf(s.substr(i, 2).c_str(), "%2x", &v) != 1) return false;
        out[n++] = static_cast<uint8_t>(v);
        ++i;
    }
    return n == 16;
}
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
void* near_alloc(uintptr_t target, size_t n) {
    if (g_near_real) return g_near_real->alloc(target, n);
    n = (n + 15) & ~size_t(15);
    if (!near_next || n > static_cast<size_t>(near_end - near_next)) return nullptr;
    void* p = near_next;
    near_next += n;
    return std::memset(p, 0, n);
}
int g_near_asked = 0;  // how often memory was asked for
void* near_alloc_between(uintptr_t target, uintptr_t lo, uintptr_t hi, size_t n) {
    ++g_near_asked;
    return g_near_real ? g_near_real->between(target, lo, hi, n) : near_alloc(target, n);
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
std::vector<const GEntry*> GRegistry::select(const std::string&) const { return {}; }
Node root_of(uint32_t, const GEntry& e) { return Node{entry_type, e.addr}; }
void buff_guid_note(const uint8_t[16]) {}
bool buff_guid(uint32_t, uint8_t[16]) { return false; }
const TType* TType::resolved() const { return this; }
const TType* TType::inner() const { return reinterpret_cast<const TType*>(inner_rec); }
const TType* TField::type() const { return reinterpret_cast<const TType*>(type_rec); }
const TField* TType::field(const std::string& n) const { for (const auto& f : fields) if (f.name == n) return &f; return nullptr; }
const TType* type_hash(uint32_t h) { const auto it = types.find(h); return it == types.end() ? nullptr : it->second; }
const TType* type_named(const std::string& n) { for (const auto& [_, t] : types) if (t->name == n) return t; return nullptr; }
bool res_list(uint32_t type, std::vector<std::array<uint8_t, 16>>* guids) {
    if (type != kThing) return false;
    guids->assign(1, {});
    return true;
}
uintptr_t res_data(const uint8_t[16], uint32_t type, uint64_t* size) { if (size) *size = resource_size; return type == kThing ? 0 : resource; }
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

constexpr uint32_t MANA = 0xaf236eceu, STAMINA = 0x727d7f78u, SPECIAL = 0x2de5f1f5u, THIRD = 0x5ac0a11fu, FOURTH = 0x6b1d0c2au,
                   FIFTH = 0x7c2e9d31u, SIXTH = 0x7c2e1d3bu;
TType scalar, time_type, variant, array, configs, event, part, parts, sequence, u32, s32, whole, factor, thing, thing_config;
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
    // a config with a field besides its value (a scaled config's scaleFactor)
    factor = {.name = "keen::impact::ScaledSint32ImpactConfig", .brief = "ScaledSint32ImpactConfig", .hash = 12, .size = 12, .kind = K_STRUCT};
    factor.fields = {{"configId", rec(u32), 0}, {"value", rec(s32), 4}, {"scaleFactor", rec(s32), 8}};
    thing = {.name = "keen::ObjectReference<keen::Thing>", .hash = 14, .size = 16, .kind = K_REF};
    thing_config = {.name = "keen::impact::ThingImpactConfig", .brief = "ThingImpactConfig", .hash = 15, .size = 20, .kind = K_STRUCT};
    thing_config.fields = {{"configId", rec(u32), 0}, {"value", rec(thing), 4}};
    types = {{1, &event}, {2, &sequence}, {3, &configs}, {11, &whole}, {12, &factor}, {14, &thing}, {15, &thing_config}};
    fixture_registry.type = &part, fixture_registry.available = true;
    entry_type = &event;
    // the resource (80 bytes): parts header +0, the part's events header +8, one PayUsageCost variant +16 with its payload at
    // +32 (time +32, impactValues +40: simple +40 with one variant at +56, scaled +48 none), the event's mana config at +72
    // (100). Kiln's near memory: the arena from +256 on.
    arena.assign(1 << 18, 0);  // room for join_sync_flushes' items and their lists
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
    Exemplar fx;  // FIFTH: 9, its scaleFactor 1
    fx.hash = 12, fx.size = 12, fx.bytes.assign(12, 0);
    const uint32_t fid = FIFTH;
    const int32_t fv = 9, ff = 1;
    std::memcpy(fx.bytes.data(), &fid, 4), std::memcpy(fx.bytes.data() + 4, &fv, 4), std::memcpy(fx.bytes.data() + 8, &ff, 4);
    g_ex[FIFTH] = fx;
    Exemplar ex;  // a config whose value is a reference
    ex.hash = 15, ex.size = 20, ex.bytes.assign(20, 0x22);
    std::memcpy(ex.bytes.data(), &SIXTH, 4);
    g_ex[SIXTH] = ex;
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
        if (hash != 11 && hash != 12) {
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
    const uint32_t fields = gd_export(doc, KILN_CONTENT_EXPORT_GAMEDATA);
    const gjson body = doc.value("sequences", gjson::object()).value(entry_key(KILN_GD_SEQUENCES, ge), gjson::object());
    check(body.value("impactValues." + config_name(STAMINA), 0) == 11 && body.value("impactValues." + config_name(SPECIAL), 0) == 7,
          "the content sync sends both mods' added configs: " + doc.dump());
    check(fields == 2, "the content sync counts each added config once (its value goes with the list): " + std::to_string(fields));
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

void drop_owner(KilnOwner o) {
    std::lock_guard lock(store_mutex());
    store_drop_owner(o);
    gd_owner_gone(o);
}
bool code_value(KilnOwner o, uint32_t id, const gjson& v, std::string* err = nullptr) {
    std::vector<std::string> errs;
    const bool ok = apply_value(o, next_code_seq(), KILN_GD_SEQUENCES, ge, path(id), v, "code", &errs) == 1 && errs.empty();
    if (err && !errs.empty()) *err = errs[0];
    return ok;
}

// R1. The content sync's value of a config a mod added (a joining game's state carries one for every config every mod added), and
// a mod's value of another owner's added config: a leaf value when the list the game reads keeps its configs as they are, so an item
// path after it needs no flush (EMBER #3: gd_item_path flushes before it resolves only after a put that may move a path). A value
// that moves the list (the config comes to an earlier place) is not one.
void values_of_added_configs_are_leaves() {
    apply_packs({with(A, {{path(STAMINA), 11}}), with(B, {{path(SPECIAL), 7}})});
    const KilnOwner Z = 44;
    set_owner_label(Z, "sync");
    {
        std::lock_guard lock(store_mutex());
        check(!store_layout_pending(), "after the packs nothing waits for a flush");
        for (const auto& [id, v] : List{{STAMINA, 11}, {SPECIAL, 7}}) {
            std::string err;
            check(code_value(Z, id, v, &err), "the sync sets an added config: " + err);
            check(!store_layout_pending(), "the sync's value of " + config_name(id) + ", a config a mod added, moves no path (the list keeps its configs)");
        }
        std::string err;
        store_flush(&err);
    }
    expect({{MANA, 100}, {STAMINA, 11}, {SPECIAL, 7}}, "the sync's values of both mods' adds: the same list");
    apply_packs({with(B, {{path(SPECIAL), 7}})});
    expect({{MANA, 100}, {SPECIAL, 7}, {STAMINA, 11}}, "a unloads: the sync's add of a's config keeps it, after b's");
    drop_owner(Z);
    // pack a sets a config code added above the packs: the config comes to a's place, so a path may move
    apply_packs({with(A, {{path(STAMINA), 11}}), with(B, {{path(SPECIAL), 7}})});
    const KilnOwner K = 45;
    set_owner_label(K, "mod k");
    {
        std::lock_guard lock(store_mutex());
        std::string err;
        check(code_value(K, FOURTH, 3, &err), "code adds a config: " + err);
        store_flush(&err);
        check(game_list() == List{{MANA, 100}, {STAMINA, 11}, {SPECIAL, 7}, {FOURTH, 3}}, "code's add after the packs': " + text(game_list()));
        std::vector<std::string> errs;
        check(apply_value(A.owner, pack_seq(0, 1) + (++g_n), KILN_GD_SEQUENCES, ge, path(FOURTH), 4, source(A), &errs) == 1 && errs.empty(),
              "a sets code's added config");
        check(store_layout_pending(), "a's value of code's config moves it to a's place: not a leaf value");
        store_flush(&err);
    }
    expect({{MANA, 100}, {STAMINA, 11}, {FOURTH, 3}, {SPECIAL, 7}}, "code's config in a's place, with code's value (code is above a)");
    drop_owner(K);
}

// R2. The registry's own copy of config `id` with value `v` after the list below (registry_live.cpp cfg_list_eval), as one layer.
LayerEval registry_copy(uint32_t id, int32_t v) {
    auto* el = static_cast<uint8_t*>(near_alloc(header, 8));
    std::memcpy(el, &id, 4), std::memcpy(el + 4, &v, 4);
    const uintptr_t data = reinterpret_cast<uintptr_t>(el);
    std::map<uint64_t, uintptr_t> made;  // the registry's lists, by the list below
    return [data, made](const uint8_t* below, uint8_t, uint8_t* out, std::string*) mutable {
        uint64_t b8 = 0;
        std::memcpy(&b8, below, 8);
        int32_t rel = 0;
        uint32_t n = 0;
        std::memcpy(&rel, below, 4), std::memcpy(&n, below + 4, 4);
        uintptr_t& arr = made[b8];
        if (!arr) {
            arr = reinterpret_cast<uintptr_t>(near_alloc(header, (n + 1) * 12));
            for (uint32_t i = 0; i <= n; ++i) {
                uint32_t hash = 11, size = 8;
                uintptr_t d = data;
                if (i < n) blob_variant(header + rel + i * 12, &hash, &d, &size);
                const int32_t r = static_cast<int32_t>(static_cast<int64_t>(d) - static_cast<int64_t>(arr + i * 12 + 4));
                std::memcpy(reinterpret_cast<void*>(arr + i * 12), &hash, 4), std::memcpy(reinterpret_cast<void*>(arr + i * 12 + 4), &r, 4);
                std::memcpy(reinterpret_cast<void*>(arr + i * 12 + 8), &size, 4);
            }
        }
        const int32_t h32 = static_cast<int32_t>(static_cast<int64_t>(arr) - static_cast<int64_t>(header));
        const uint32_t total = n + 1;
        std::memcpy(out, &h32, 4), std::memcpy(out + 4, &total, 4);
        return true;
    };
}

// R1. The registry adds its own copy of a config to an item (registry_live.cpp cfg_list_eval, after the list below). A mod's add of the
// same config is set aside there: the game binds the last copy of an id. The list stays a conflict under the registry's copy of the same
// config, as in 33.22; under other owners' config adds it is none (two mods: one element, both kept).
void registry_copy_of_a_config() {
    apply_packs({with(A, {{path(STAMINA), 11}}), with(B, {{path(SPECIAL), 7}})});
    check(list_conflicts() == 0, "two mods' adds: no conflict on the list");
    LayerEval reg = registry_copy(STAMINA, 50);
    const KilnOwner R = 47;
    set_owner_label(R, "registry");
    {
        std::lock_guard lock(store_mutex());
        check(store_put_eval(R, registry_seq(1), GD_KIND_BASE + KILN_GD_SEQUENCES, ge.id, path_index("impactValues.simple"), kGdSubAdd, header, 8,
                             std::move(reg), "registry: StaminaCost"),
              "the registry's layer on the list");
        std::string err;
        store_flush(&err);
    }
    expect({{MANA, 100}, {STAMINA, 11}, {SPECIAL, 7}, {STAMINA, 50}}, "the registry's copy of a's config after the list below");
    check(list_conflicts() >= 1, "a's add under the registry's copy of the same config (set aside: the game reads the last) is a conflict");
    drop_owner(R);
    check(list_conflicts() == 0, "the registry's layer off: no conflict on the list");
}

// R2. Conflicts on a configs list (1.0): a list is listed only where an owner's added config has no effect there. The registry adding a
// config of its own next to two mods' adds of others: all three reach the game, no conflict (before, both mods' lists were listed under
// the registry's layer). The registry's copy of a config a mod adds: that mod's add is set aside (the game binds the last copy), a
// conflict; the other mod's is not. The content sync's "match the server" over both mods' adds: both set aside, both listed.
void conflicts_only_where_an_add_is_lost() {
    apply_packs({with(A, {{path(STAMINA), 11}}), with(B, {{path(SPECIAL), 7}})});
    const KilnOwner R = 49;
    set_owner_label(R, "registry");
    auto registry = [&](uint32_t id) {
        std::lock_guard lock(store_mutex());
        check(store_put_eval(R, registry_seq(1), GD_KIND_BASE + KILN_GD_SEQUENCES, ge.id, path_index("impactValues.simple"), kGdSubAdd, header, 8,
                             registry_copy(id, 50), "registry: " + config_name(id)),
              "the registry's layer on the list");
        std::string err;
        store_flush(&err);
    };
    registry(FOURTH);
    expect({{MANA, 100}, {STAMINA, 11}, {SPECIAL, 7}, {FOURTH, 50}}, "the registry adds a config of its own after both mods' adds");
    check(list_conflicts() == 0, "the registry's add of another config: every add reaches the game, no conflict on the list (" +
                                     std::to_string(list_conflicts()) + ")");
    registry(STAMINA);
    expect({{MANA, 100}, {STAMINA, 11}, {SPECIAL, 7}, {STAMINA, 50}}, "the registry's copy of a's config after the list below");
    std::vector<Conflict> cs;
    for (const Conflict& c : store_conflicts())
        if (c.what.find("(added configs)") != std::string::npos) cs.push_back(c);
    check(cs.size() == 1 && cs[0].loser == source(A), "a's add under the registry's copy of it is the one conflict (b's add is kept): " +
                                                         std::to_string(cs.size()) + (cs.empty() ? "" : ", " + cs[0].loser));
    drop_owner(R);
    check(list_conflicts() == 0, "the registry's layer off: no conflict on the list");
    const KilnOwner Z = 50;
    set_owner_label(Z, "sync");
    {
        std::lock_guard lock(store_mutex());
        std::string err;
        check(code_value(Z, STAMINA, gjson{{"mul", 1}}, &err), "the sync matches the server: " + err);
        store_flush(&err);
    }
    expect({{MANA, 100}}, "the sync puts the game's list back over both mods' adds");
    check(list_conflicts() == 2, "both mods' adds set aside by the sync's list: both listed (" + std::to_string(list_conflicts()) + ")");
    drop_owner(Z);
    // Batch 2A. Two mods add the same config (one element: c's list has it from a's already) and the registry then adds its own copy
    // of it (code set the item's staminaCost after the packs applied): both mods' adds are set aside, so both are listed, c's too
    apply_packs({with(A, {{path(STAMINA), 11}}), with(C, {{path(STAMINA), 20}})});
    registry(STAMINA);
    expect({{MANA, 100}, {STAMINA, 20}, {STAMINA, 50}}, "the registry's copy after the one config both mods add");
    std::set<std::string> losers;
    for (const Conflict& c : store_conflicts())
        if (c.what.find("(added configs)") != std::string::npos) losers.insert(c.loser);
    check(losers == std::set<std::string>{source(A), source(C)}, "both mods' adds of the config the registry copies are listed, not a's alone (" +
                                                                     std::to_string(losers.size()) + " listed)");
    drop_owner(R);
    check(list_conflicts() == 0, "the registry's layer off: the two mods' adds of one config are no conflict on the list");
}

// R2. {"reset": true} on a field of an added config (not its value): that value comes off, and when the owner sets nothing else of the
// config, its add of it too, so the config does not stay in the list for an owner that sets none of it (after a flush: another owner's
// config; before one: its own add). With its value still set, the add stays.
void reset_of_a_field() {
    const std::string factor_path = path(FIFTH) + ".scaleFactor";
    apply_packs({with(A, {{path(FIFTH), 4}})});
    expect({{MANA, 100}, {FIFTH, 4}}, "a adds a config with a scaleFactor");
    const KilnOwner K = 51;
    set_owner_label(K, "mod k");
    auto code = [&](const std::string& at, const gjson& v) {
        std::vector<std::string> errs;
        check(apply_value(K, next_code_seq(), KILN_GD_SEQUENCES, ge, at, v, "k: code", &errs) == 1 && errs.empty(),
              "code applies " + at + (errs.empty() ? "" : ": " + errs[0]));
    };
    {
        std::lock_guard lock(store_mutex());
        code(factor_path, 2);
        std::string err;
        store_flush(&err);
        code(factor_path, gjson{{"reset", true}});
        store_flush(&err);
    }
    apply_packs({});
    expect({{MANA, 100}}, "code set a's scaleFactor and reset it: once a unloads the config is gone (code sets none of it)");
    {
        std::lock_guard lock(store_mutex());
        code(factor_path, 2);
        code(factor_path, gjson{{"reset", true}});
        std::string err;
        store_flush(&err);
    }
    expect({{MANA, 100}}, "code adds a config by its scaleFactor and resets that before a flush: no add stays");
    {
        std::lock_guard lock(store_mutex());
        code(path(FIFTH), 6);
        code(factor_path, 2);
        std::string err;
        store_flush(&err);
        code(factor_path, gjson{{"reset", true}});
        store_flush(&err);
    }
    expect({{MANA, 100}, {FIFTH, 6}}, "code resets the scaleFactor of a config whose value it sets: the add stays");
    drop_owner(K);
}

// sync-over-edits: matchServer's put-back is the content sync's code layer, what the server sent its layer in the sync band above every
// other. One list may hold both: the server's adds go after what the client has there, its value of a config wins over the client's
// own, and each comes off with the sync's owner.
void match_the_server_under_what_it_sent() {
    const KilnOwner Z = 49, M = 50;
    set_owner_label(Z, "server sync"), set_owner_label(M, "registry");
    auto put_values = [&](KilnOwner o, uint64_t base, std::vector<std::pair<std::string, gjson>> values) {
        std::lock_guard lock(store_mutex());
        for (const auto& [at, v] : values) {
            std::vector<std::string> errs;
            const uint64_t seq = base ? base + (++g_n) : next_code_seq();
            check(apply_value(o, seq, KILN_GD_SEQUENCES, ge, at, v, "sync", &errs) == 1 && errs.empty(), "applies " + at + (errs.empty() ? "" : ": " + errs[0]));
        }
        std::string err;
        store_flush(&err);
    };
    check(sync_seq_base(Z, "server sync") == kSyncSeq && sync_seq_base(Z, kSyncPutBack) == 0 && sync_seq_base(M, "server sync") == 0,
          "the sync's owner alone, and not its put-backs, has the sync band");
    apply_packs({with(A, {{path(STAMINA), 11}}), with(B, {{path(SPECIAL), 7}})});
    put_values(M, stack_seq(1), {{path(FOURTH), 3}, {path(MANA), 200}});  // a registry edit of the client's own, in the stack band
    put_values(Z, sync_seq_base(Z, kSyncPutBack), {{path(STAMINA), {{"mul", 1}}}});
    expect({{MANA, 200}, {FOURTH, 3}}, "put back: the packs' adds hidden, the registry's stays (it lies above, as before)");
    put_values(Z, sync_seq_base(Z, "server sync"), {{path(THIRD), 5}, {path(MANA), 150}});
    expect({{MANA, 150}, {FOURTH, 3}, {THIRD, 5}}, "the server's add after the client's, its value over the client's");
    put_values(M, stack_seq(1), {{path(MANA), 400}});
    expect({{MANA, 150}, {FOURTH, 3}, {THIRD, 5}}, "the client's mod writes again: the server's value stays");
    drop_owner(Z);
    expect({{MANA, 400}, {STAMINA, 11}, {SPECIAL, 7}, {FOURTH, 3}}, "left: the client's own again");
    drop_owner(M);
}

// R1. {"reset": true} on a config this owner added, before a flush (one Content.Apply: the config is not in memory yet): its add
// alone comes off, as after a flush; a reset of a config it never added takes none of its adds.
void reset_before_a_flush() {
    apply_packs({with(A, {{path(STAMINA), 11}})});
    const KilnOwner K = 46;
    set_owner_label(K, "mod k");
    {
        std::lock_guard lock(store_mutex());
        std::string err;
        check(code_value(K, THIRD, 5, &err) && code_value(K, FOURTH, 3, &err) && code_value(K, THIRD, gjson{{"reset", true}}, &err),
              "code adds two configs and resets one: " + err);
        store_flush(&err);
    }
    expect({{MANA, 100}, {STAMINA, 11}, {FOURTH, 3}}, "code resets one of its two adds before a flush: that add alone comes off");
    {
        std::lock_guard lock(store_mutex());
        std::string err;
        const uint8_t* near_was = near_next;
        check(code_value(K, SPECIAL, gjson{{"reset", true}}, &err), "code resets a config nobody added: " + err);
        check(near_next == near_was && !g_shared.count({header, SPECIAL}), "a reset of a config nobody added makes no element for it (R2)");
        store_flush(&err);
    }
    expect({{MANA, 100}, {STAMINA, 11}, {FOURTH, 3}}, "a reset of a config code never added takes none of its adds");
    drop_owner(K);
}

// R1. A content transaction of a code owner with an add (Kiln.Blocks' routed weapons). The packs below change while it is open; its
// rollback puts its layers back, the list evaluated over what is below now, and reads back as restored: an evaluated layer is the one
// it had, whatever the value below gives it now (not revoked for bytes the layers below changed).
void transaction_rollback() {
    apply_packs({with(A, {{path(STAMINA), 11}}), with(B, {{path(SPECIAL), 7}})});
    const KilnOwner K = 48;
    set_owner_label(K, "mod k");
    uint64_t txn = 0;
    {
        std::lock_guard lock(store_mutex());
        std::string err;
        check(code_value(K, FOURTH, 3, &err), "code adds a config: " + err);
        store_flush(&err);
        check(store_txn_begin(K, &txn), "code's transaction begins");
    }
    apply_packs({with(B, {{path(SPECIAL), 7}})});
    expect({{MANA, 100}, {SPECIAL, 7}, {FOURTH, 3}}, "a unloads while code's transaction is open");
    {
        std::lock_guard lock(store_mutex());
        KilnOwner o = 0;
        uint32_t n = 0;
        std::string why;
        const TxnOutcome out = store_txn_rollback(txn, [] { after_changes(); }, &o, &n, &why);
        check(out == TxnOutcome::Restored, "code's rollback reads back as restored: " + why);
    }
    expect({{MANA, 100}, {SPECIAL, 7}, {FOURTH, 3}}, "after the rollback: code's add after b's");
    drop_owner(K);
}
// Batch 2A. The documented limit (gamedata.md, "Limit (1.0): content transactions"): a rollback puts the owner's list and values back,
// not Kiln's note of its adds. A config taken off inside the transaction is in the list again after the rollback; a reset of it then
// takes the owner's value off but leaves the config, with its default value, until the owner's next add to the list takes it off.
void transaction_rollback_limit() {
    apply_packs({with(A, {{path(STAMINA), 11}})});
    const KilnOwner K = 53;
    set_owner_label(K, "mod k");
    uint64_t txn = 0;
    {
        std::lock_guard lock(store_mutex());
        std::string err;
        check(code_value(K, FOURTH, 8, &err), "code adds a config: " + err);
        store_flush(&err);
        check(store_txn_begin(K, &txn), "code's transaction begins");
        check(code_value(K, FOURTH, gjson{{"reset", true}}, &err), "code takes its add off inside the transaction: " + err);
        store_flush(&err);
        check(game_list() == List{{MANA, 100}, {STAMINA, 11}}, "inside the transaction the add is off: " + text(game_list()));
        KilnOwner o = 0;
        uint32_t n = 0;
        std::string why;
        check(store_txn_rollback(txn, [] { after_changes(); }, &o, &n, &why) == TxnOutcome::Restored, "the rollback reads back as restored: " + why);
    }
    expect({{MANA, 100}, {STAMINA, 11}, {FOURTH, 8}}, "the rollback puts code's list and its value back");
    {
        std::lock_guard lock(store_mutex());
        std::string err;
        check(code_value(K, FOURTH, gjson{{"reset", true}}, &err), "code resets the config again: " + err);
        store_flush(&err);
    }
    expect({{MANA, 100}, {STAMINA, 11}, {FOURTH, 3}}, "the limit: the reset takes code's value off, the config stays with its default value");
    {
        std::lock_guard lock(store_mutex());
        std::string err;
        check(code_value(K, THIRD, 5, &err), "code adds another config to the list: " + err);
        store_flush(&err);
    }
    expect({{MANA, 100}, {STAMINA, 11}, {THIRD, 5}}, "code's next add to the list takes the config off");
    drop_owner(K);
    // the same through a reset of a path above the config (the entry's configs)
    {
        std::lock_guard lock(store_mutex());
        std::string err;
        check(code_value(K, FOURTH, 8, &err), "code adds the config again: " + err);
        store_flush(&err);
        check(store_txn_begin(K, &txn), "a second transaction begins");
        check(code_value(K, FOURTH, gjson{{"reset", true}}, &err), "code takes its add off inside it: " + err);
        store_flush(&err);
        KilnOwner o = 0;
        uint32_t n = 0;
        std::string why;
        check(store_txn_rollback(txn, [] { after_changes(); }, &o, &n, &why) == TxnOutcome::Restored, "the second rollback: " + why);
        check(reset_path(K, KILN_GD_SEQUENCES, ge, "impactValues"), "code resets the event's configs");
        store_flush(&err);
    }
    expect({{MANA, 100}, {STAMINA, 11}, {FOURTH, 3}}, "the limit, by a path above it: code's value off, the config stays with its default value");
    drop_owner(K);
    expect({{MANA, 100}, {STAMINA, 11}}, "code goes: its list goes with it");
}

// Batch 2A. A joining game on a modded server: two mods add a config each to many items (their packs, one item path at a time as
// packs.cpp applies an "items" section through gd_item_path), then the content sync applies the server's state, a value for every
// config the mods added to every item. Each of those configs is in the item's list already, so the sync's values move no path: the
// whole state is one flush at its end, not one per item (EMBER #3; R1's F1). Every item's list keeps both mods' configs.
void join_sync_flushes() {
    constexpr int kItems = 48;
    struct Guard {  // gd_item_path resolves an item path from the items registry's type: the event's layout here
        const TType* was = fixture_registry.type;
        Guard() { fixture_registry.type = &event; }
        ~Guard() { fixture_registry.type = was; }
    } guard;
    // each item: the event's layout (time +0, simple configs header +8, scaled +16), one variant at +24, its mana config at +40
    std::vector<Entry> items(kItems);
    for (int i = 0; i < kItems; ++i) {
        auto* p = static_cast<uint8_t*>(near_alloc(0, 48));
        check(p != nullptr, "room for the items");
        const int32_t list_rel = 16, el_rel = 12, mana = 100 + i;
        const uint32_t one = 1, hash = 11, size = 8, id = MANA;
        std::memcpy(p + 8, &list_rel, 4), std::memcpy(p + 12, &one, 4);
        std::memcpy(p + 24, &hash, 4), std::memcpy(p + 28, &el_rel, 4), std::memcpy(p + 32, &size, 4);
        std::memcpy(p + 40, &id, 4), std::memcpy(p + 44, &mana, 4);
        items[i].id = 1000u + static_cast<uint32_t>(i), items[i].name = "Item_" + std::to_string(i), items[i].addr = reinterpret_cast<uintptr_t>(p);
    }
    auto item_list = [](const Entry& it) {
        List out;
        int32_t rel = 0;
        uint32_t n = 0;
        const uintptr_t h = it.addr + 8;
        std::memcpy(&rel, reinterpret_cast<const void*>(h), 4), std::memcpy(&n, reinterpret_cast<const void*>(h + 4), 4);
        for (uint32_t k = 0; rel && k < n; ++k) {
            uint32_t hh = 0, sz = 0;
            uintptr_t d = 0;
            if (!blob_variant(h + rel + k * 12, &hh, &d, &sz)) return List{{0, 0}};
            uint32_t id = 0;
            int32_t v = 0;
            std::memcpy(&id, reinterpret_cast<const void*>(d), 4), std::memcpy(&v, reinterpret_cast<const void*>(d + 4), 4);
            out.push_back({id, v});
        }
        return out;
    };
    auto item_paths = [&](KilnOwner o, uint64_t seq, const std::vector<std::pair<uint32_t, int32_t>>& values, const std::string& src) {
        for (const Entry& it : items)
            for (const auto& [id, v] : values) {
                std::string err;
                check(gd_item_path(o, seq, it, path(id), v, src, &err) == 1, it.name + ": " + path(id) + ": " + err);
            }
    };
    // the mods' packs (as content.cpp applies them: every pack owner's layers off, each pack in load order, a flush per document)
    gd_packs_begin();
    {
        std::lock_guard lock(store_mutex());
        for (KilnOwner o : kPackOwners) store_drop_owner(o);
        std::string err;
        store_flush(&err);
        item_paths(A.owner, pack_seq(0, 1) + (++g_n), {{STAMINA, 11}}, source(A));
        store_flush(&err);
        item_paths(B.owner, pack_seq(1, 1) + (++g_n), {{SPECIAL, 7}}, source(B));
    }
    gd_packs_end();
    for (int i = 0; i < kItems; ++i)
        check(item_list(items[i]) == List{{MANA, 100 + i}, {STAMINA, 11}, {SPECIAL, 7}}, items[i].name + ": both mods' adds: " + text(item_list(items[i])));
    // the content sync: the server's state, a value of both mods' configs on every item (the same values: both run the mods)
    const KilnOwner Z = 52;
    set_owner_label(Z, "sync");
    {
        std::lock_guard lock(store_mutex());
        check(!store_layout_pending(), "after the packs nothing waits for a flush");
        const uint64_t before = store_flush_count();
        item_paths(Z, next_code_seq(), {{STAMINA, 11}, {SPECIAL, 7}}, "sync");
        check(store_flush_count() == before, "the sync's " + std::to_string(2 * kItems) + " values of configs the mods added flush nothing per item (" +
                                                 std::to_string(store_flush_count() - before) + " flushes)");
        check(!store_layout_pending(), "nothing waits for a flush that moves a path");
        std::string err;
        store_flush(&err);
        check(store_flush_count() == before + 1 && err.empty(), "the whole state is one flush at its end: " + err);
    }
    for (int i = 0; i < kItems; ++i)
        check(item_list(items[i]) == List{{MANA, 100 + i}, {STAMINA, 11}, {SPECIAL, 7}}, items[i].name + ": after the sync: " + text(item_list(items[i])));
    check(list_conflicts() == 0, "the sync's values over both mods' adds are no conflict on any list");
    // b unloads (the server's state still holds b's config): the sync's add keeps it on every item, after a's
    gd_packs_begin();
    {
        std::lock_guard lock(store_mutex());
        for (KilnOwner o : kPackOwners) store_drop_owner(o);
        std::string err;
        store_flush(&err);
        item_paths(A.owner, pack_seq(0, 1) + (++g_n), {{STAMINA, 11}}, source(A));
    }
    gd_packs_end();
    for (int i = 0; i < kItems; ++i)
        check(item_list(items[i]) == List{{MANA, 100 + i}, {STAMINA, 11}, {SPECIAL, 7}}, items[i].name + ": b gone, the sync's add of b's config stays: " +
                                                                                       text(item_list(items[i])));
    drop_owner(Z);
    apply_packs({});
    for (int i = 0; i < kItems; ++i)
        check(item_list(items[i]) == List{{MANA, 100 + i}}, items[i].name + ": every owner gone: the item's own list: " + text(item_list(items[i])));
}

// Kiln's pieces can lie 3.5 GB apart: a new list goes where it reaches its header (for a buff record the header in Kiln's
// copy too) and every config it lists, not where it is merely near the header.
uintptr_t g_copy_header = 0;
void a_list_reaches_what_it_points_at() {
    fake::RealNear real;
    const uintptr_t g = fake::kGameData, above = g + fake::kAbove, below = g - fake::kBelow;
    if (!(real.map(g, 1 << 16) && real.map(above, 1 << 17) && real.map_piece(below, 1 << 16))) return;
    real.piece(above + 0x10000, 1 << 16);  // Kiln's own data lies in the first 64 KB
    const uint8_t empty[8] = {};
    uint8_t out[8] = {};
    std::string why, why2;
    g_near_real = &real;
    const bool far_element = list_with(g + 8, {SharedConfig{above + 64, 11, 8}}, empty, out, &why);
    g_copy_header = above + 128;
    kc::g_buff_copy_of = [](uintptr_t) { return g_copy_header; };
    const bool copied = list_with(g + 24, {SharedConfig{g + 64, 11, 8}}, empty, out, &why2);
    kc::g_buff_copy_of = nullptr;
    g_near_real = nullptr;
    check(far_element, "a list with a config far from the header: " + why);
    int32_t rel = 0;
    std::memcpy(&rel, out, 4);
    check(copied && fake::rel32_holds(g_copy_header, g + 24 + static_cast<intptr_t>(rel)),
          "a buff's list reaches the header in Kiln's copy of the record too: " + why2);
}

// The config itself, made for a buff record: the list has to reach it and both headers, so it lies where a list can.
void an_added_config_lies_where_a_buffs_list_can_reach_it() {
    fake::RealNear real;
    const uintptr_t g = fake::kGameData, above = g + fake::kAbove, below = g - fake::kBelow;
    if (!(real.map(g, 1 << 16) && real.map(above, 1 << 17) && real.map_piece(below, 1 << 16))) return;
    real.piece(above + 0x10000, 1 << 16);
    Exemplar ex;
    ex.hash = 11, ex.size = 8, ex.bytes.assign(8, 0);
    const uint8_t empty[8] = {};
    uint8_t out[8] = {};
    std::string err, why;
    g_copy_header = above + 128;
    kc::g_buff_copy_of = [](uintptr_t) { return g_copy_header; };
    g_near_real = &real;
    const SharedConfig* c = shared_config(g + 40, THIRD, ex, &whole, &err);
    const bool listed = c && list_with(g + 40, {*c}, empty, out, &why);
    g_near_real = nullptr;
    kc::g_buff_copy_of = nullptr;
    int32_t rel = 0;
    std::memcpy(&rel, out, 4);
    check(listed && fake::rel32_holds(g_copy_header, g + 40 + static_cast<intptr_t>(rel)), "a buff's list reaches an added config and both headers: " + err + why);
}

uint32_t get32(uintptr_t at) { uint32_t v = 0; std::memcpy(&v, reinterpret_cast<const void*>(at), 4); return v; }
uintptr_t follow(uintptr_t field) { return field + static_cast<intptr_t>(static_cast<int32_t>(get32(field))); }

// A list of rows written whole ("uiValues"): the header points at the rows, and for a buff record so does the header in
// Kiln's copy of the record.
void written_rows_reach_both_headers() {
    static TType row_t, rows_t;
    row_t = {.name = "keen::ImpactUiValue", .size = 4, .kind = K_STRUCT};
    row_t.fields = {{"value", rec(s32), 0}};
    rows_t = {.name = "rows", .size = 8, .kind = K_BLOBARRAY, .inner_rec = rec(row_t)};
    fake::RealNear real;
    const uintptr_t g = fake::kGameData, above = g + fake::kAbove, below = g - fake::kBelow, at = g + 64;
    if (!(real.map(g, 1 << 16) && real.map(above, 1 << 17) && real.map_piece(below, 1 << 16))) return;
    real.piece(above + 0x10000, 1 << 16);
    Resolved r;
    r.node = Node{&rows_t, at};
    r.path = "uiValues";
    std::string err, flush_err;
    g_copy_header = above + 128;
    kc::g_buff_copy_of = [](uintptr_t) { return g_copy_header; };
    g_near_real = &real;
    bool wrote = false;
    {
        std::lock_guard lock(store_mutex());
        wrote = rewrite_ui_values(21, pack_seq(0, 1), KILN_GD_SEQUENCES, ge, r, gjson::parse(R"([{"value":7}])"), "a/rows.json", &err);
        store_flush(&flush_err);
    }
    g_near_real = nullptr;
    kc::g_buff_copy_of = nullptr;
    const uintptr_t rows = wrote && get32(at + 4) == 1 ? follow(at) : 0;
    const uint32_t value = rows ? get32(rows) : 0;
    {
        std::lock_guard lock(store_mutex());
        store_reset(true, &flush_err);  // the header goes back while its memory is still mapped
    }
    g_ui_lists.clear();
    check(value == 7 && fake::rel32_holds(g_copy_header, rows), "the rows reach the header and the one in Kiln's copy of the record: " + err);
}

// Reordering a sequence's events (reorder): the header points at the new variant array and each entry points at its event,
// wherever that event sits.
void reordered_events_reach_every_event() {
    fake::RealNear real;
    const uintptr_t g = fake::kGameData, above = g + fake::kAbove, below = g - fake::kBelow;
    if (!(real.map(g, 1 << 16) && real.map(above, 1 << 17) && real.map_piece(below, 1 << 16))) return;
    real.piece(above + 0x10000, 1 << 16);
    const uintptr_t hdr = g + 64, orig = g + 128, ev0 = g + 256, ev1 = above + 64;
    const int64_t t0 = 200, t1 = 100;
    std::memcpy(reinterpret_cast<void*>(ev0), &t0, 8);
    std::memcpy(reinterpret_cast<void*>(ev1), &t1, 8);
    const auto put_var = [](uintptr_t at, uint32_t hash, uintptr_t target, uint32_t sz) {
        const int32_t rel = static_cast<int32_t>(static_cast<int64_t>(target) - static_cast<int64_t>(at + 4));
        std::memcpy(reinterpret_cast<void*>(at), &hash, 4);
        std::memcpy(reinterpret_cast<void*>(at + 4), &rel, 4);
        std::memcpy(reinterpret_cast<void*>(at + 8), &sz, 4);
    };
    put_var(orig, 1, ev0, 24);
    put_var(orig + 12, 1, ev1, 24);
    const int32_t hrel = static_cast<int32_t>(orig - hdr);
    const uint32_t cnt = 2;
    std::memcpy(reinterpret_cast<void*>(hdr), &hrel, 4);
    std::memcpy(reinterpret_cast<void*>(hdr + 4), &cnt, 4);
    const auto saved_entries = fixture_registry.entries;
    const KilnOwner saved_internal = g_internal;
    fixture_registry.entries = {ge};
    if (!g_internal) g_internal = 99;
    std::string flush_err;
    g_near_real = &real;
    {
        std::lock_guard lock(store_mutex());
        reorder(hdr, ge.id);
        store_flush(&flush_err);
    }
    g_near_real = nullptr;
    const uintptr_t moved = get32(hdr + 4) == 2 ? follow(hdr) : 0;
    const uintptr_t first = moved ? follow(moved + 4) : 0;
    const uintptr_t second = moved ? follow(moved + 16) : 0;
    {
        std::lock_guard lock(store_mutex());
        store_reset(true, &flush_err);
    }
    fixture_registry.entries = saved_entries;
    g_internal = saved_internal;
    check(moved != 0 && moved != orig && first == ev1 && second == ev0, "reordered event list reaches every event");
}

// Cloning an item's lists (gd_own_lists): shared strings stay in the base item's blob, so the copied list has to reach both
// its header in the clone and every shared string inside its elements.
void owned_lists_reach_shared_strings() {
    static TType str_t, row_t, list_t, item_t;
    str_t = {.name = "keen::BlobString", .size = 4, .kind = K_BLOBSTRING};
    row_t = {.name = "RowWithName", .size = 4, .kind = K_STRUCT};
    row_t.fields = {{"name", rec(str_t), 0}};
    list_t = {.name = "RowList", .size = 8, .kind = K_BLOBARRAY, .inner_rec = rec(row_t)};
    item_t = {.name = "keen::ItemInfo", .hash = 999, .size = 8, .kind = K_STRUCT};
    item_t.fields = {{"rows", rec(list_t), 0}};
    fake::RealNear real;
    const uintptr_t g = fake::kGameData, above = g + fake::kAbove, below = g - fake::kBelow;
    if (!(real.map(g, 1 << 16) && real.map(above, 1 << 17) && real.map_piece(below, 1 << 16))) return;
    real.piece(above + 0x10000, 1 << 16);
    const uintptr_t item = g + 64, base_arr = above + 64, str = above + 128;
    std::memcpy(reinterpret_cast<void*>(str), "hi", 3);
    const int32_t srel = static_cast<int32_t>(str - base_arr);
    std::memcpy(reinterpret_cast<void*>(base_arr), &srel, 4);
    const int32_t arel = static_cast<int32_t>(static_cast<int64_t>(base_arr) - static_cast<int64_t>(item));
    const uint32_t cnt = 1;
    std::memcpy(reinterpret_cast<void*>(item), &arel, 4);
    std::memcpy(reinterpret_cast<void*>(item + 4), &cnt, 4);
    types[item_t.hash] = &item_t;
    std::string err;
    g_near_real = &real;
    const bool ok = gd_own_lists(item, false, &err);
    g_near_real = nullptr;
    types.erase(item_t.hash);
    const uintptr_t moved = ok ? follow(item) : 0;
    const uintptr_t target = moved ? follow(moved) : 0;
    check(ok && moved != base_arr && target == str, "owned list reaches both its header and its shared strings: " + err);
}

// The strings of every kind of list an item can have, all in the upper place: an array of strings in a list's rows, an optional, a
// variant (its offset counts from +4). A list inside the rows gets a copy of its own, so where the base has it (the lower place) asks
// nothing of the outer copy: counted in, no place would reach both.
void owned_lists_of_every_kind_reach_their_strings() {
    static TType str_t, two_t, num_t, inner_t, row_t, list_t, one_t, opt_t, var_t, item_t;
    str_t = {.name = "keen::BlobString", .size = 4, .kind = K_BLOBSTRING};
    two_t = {.name = "TwoStrings", .size = 8, .count = 2, .kind = K_ARRAY, .inner_rec = rec(str_t)};
    num_t = {.name = "keen::uint32", .size = 4, .kind = K_U32};
    inner_t = {.name = "NumberList", .size = 8, .kind = K_BLOBARRAY, .inner_rec = rec(num_t)};
    row_t = {.name = "Row", .size = 16, .kind = K_STRUCT};
    row_t.fields = {{"names", rec(two_t), 0}, {"numbers", rec(inner_t), 8}};
    list_t = {.name = "RowList", .size = 8, .kind = K_BLOBARRAY, .inner_rec = rec(row_t)};
    one_t = {.name = "OneString", .hash = 998, .size = 4, .kind = K_STRUCT};
    one_t.fields = {{"name", rec(str_t), 0}};
    opt_t = {.name = "OptionalString", .size = 4, .kind = K_BLOBOPT, .inner_rec = rec(one_t)};
    var_t = {.name = "VariantString", .size = 12, .kind = K_BLOBVAR};
    item_t = {.name = "keen::ItemInfo", .hash = 999, .size = 24, .kind = K_STRUCT};
    item_t.fields = {{"rows", rec(list_t), 0}, {"opt", rec(opt_t), 8}, {"var", rec(var_t), 12}};
    fake::RealNear real;
    const uintptr_t g = fake::kGameData, above = g + fake::kAbove, below = g - fake::kBelow;
    if (!(real.map(g, 1 << 16) && real.map(above, 1 << 17) && real.map(below, 1 << 17))) return;
    real.piece(below + 0x10000, 1 << 16), real.piece(above + 0x10000, 1 << 16);
    const auto put32 = [](uintptr_t at, uint32_t v) { std::memcpy(reinterpret_cast<void*>(at), &v, 4); };
    const auto aim = [&](uintptr_t field, uintptr_t at) {
        check(fake::rel32_holds(field, at), "the case's own data is as the game could have it");
        put32(field, static_cast<uint32_t>(static_cast<int32_t>(static_cast<int64_t>(at) - static_cast<int64_t>(field))));
    };
    const uintptr_t item = g + 64, rows = g + 256, opt = g + 512, var = g + 768, numbers = below + 64, str = above + 64;
    aim(item, rows), put32(item + 4, 2);
    for (uint32_t i = 0; i < 2; ++i) {
        aim(rows + i * 16, str + i * 8), aim(rows + i * 16 + 4, str + i * 8 + 4);
        aim(rows + i * 16 + 8, numbers + i * 4), put32(rows + i * 16 + 12, 1), put32(numbers + i * 4, 70 + i);
    }
    aim(item + 8, opt), aim(opt, str + 32);
    put32(item + 12, one_t.hash), aim(item + 16, var), put32(item + 20, one_t.size), aim(var, str + 48);
    types[item_t.hash] = &item_t, types[one_t.hash] = &one_t;
    std::string err;
    g_near_real = &real;
    const bool ok = gd_own_lists(item, false, &err);
    g_near_real = nullptr;
    types.erase(item_t.hash), types.erase(one_t.hash);
    check(ok, "an item's lists of every kind become its own: " + err);
    const uintptr_t r = follow(item), o = follow(item + 8), v = follow(item + 16);
    check(r != rows && o != opt && v != var, "each is a copy");
    for (uint32_t i = 0; i < 2; ++i) {
        const uintptr_t at = r + i * 16, n = follow(at + 8);
        check(follow(at) == str + i * 8 && follow(at + 4) == str + i * 8 + 4, "both strings of a row are the base's");
        check(n != numbers + i * 4 && get32(n) == 70 + i, "a row's own list is a copy too");
    }
    check(follow(o) == str + 32 && follow(v) == str + 48, "the optional's and the variant's strings are the base's");
}

// Events in two places that no list reaches both of: the game's order stays, kiln.log says so once, and the next changes_tick
// (every 25 steps) takes no more memory for it. Another order is tried again.
void an_order_out_of_reach_is_tried_once() {
    fake::RealNear real;
    const uintptr_t g = fake::kGameData, above = g + fake::kAbove, below = g - fake::kBelow;
    if (!(real.map(g, 1 << 16) && real.map(above, 1 << 17) && real.map(below, 1 << 17))) return;
    real.piece(below + 0x10000, 1 << 16), real.piece(above + 0x10000, 1 << 16);
    const uintptr_t hdr = g + 64, orig = g + 128;
    const uintptr_t at[3] = {above + 64, below + 64, below + 128};
    const auto put32 = [](uintptr_t to, uint32_t v) { std::memcpy(reinterpret_cast<void*>(to), &v, 4); };
    const auto time = [](uintptr_t ev, int64_t t) { std::memcpy(reinterpret_cast<void*>(ev), &t, 8); };
    time(at[0], 300), time(at[1], 200), time(at[2], 100);
    for (uint32_t i = 0; i < 3; ++i) {
        const uintptr_t v = orig + i * 12;
        put32(v, 1), put32(v + 4, static_cast<uint32_t>(static_cast<int32_t>(static_cast<int64_t>(at[i]) - static_cast<int64_t>(v + 4)))), put32(v + 8, 24);
    }
    put32(hdr, static_cast<uint32_t>(orig - hdr)), put32(hdr + 4, 3);
    const auto saved_entries = fixture_registry.entries;
    const KilnOwner saved_internal = g_internal;
    fixture_registry.entries = {ge};
    if (!g_internal) g_internal = 99;
    const auto said = [] {
        return std::count_if(g_test_log.begin(), g_test_log.end(), [](const std::string& l) { return l.find("out of reach of its events") != std::string::npos; });
    };
    const auto tick = [&] {
        std::lock_guard lock(store_mutex());
        std::string err;
        reorder(hdr, ge.id);
        store_flush(&err);
    };
    const auto said0 = said();
    g_near_real = &real;
    const int asked0 = g_near_asked;
    for (int i = 0; i < 5; ++i) tick();
    const int asked1 = g_near_asked;
    const auto said1 = said();
    const bool stays = follow(hdr) == orig;
    time(at[1], 50);  // another order
    for (int i = 0; i < 5; ++i) tick();
    const int asked2 = g_near_asked;
    g_near_real = nullptr;
    {
        std::lock_guard lock(store_mutex());
        std::string err;
        store_reset(true, &err);
    }
    fixture_registry.entries = saved_entries;
    g_internal = saved_internal;
    check(stays, "the game's order stays where no list reaches every event");
    check(asked1 - asked0 == 1, "asked for memory once in five ticks, not " + std::to_string(asked1 - asked0) + " times");
    check(said1 - said0 == 1, "said once, not " + std::to_string(said1 - said0) + " times");
    check(asked2 - asked1 == 1, "another order is tried again, once");
}
}  // namespace

// A config a mod adds whose value is a reference: a target Kiln cannot confirm is written and said once, as for a config the
// struct already has (refused before dev.33.33).
void an_added_reference_is_written_and_said() {
    g_test_log.clear();
    apply_packs({with(A, {{path(SIXTH), "01010101-0101-0101-0101-010101010101"}})});  // apply_packs: applied, no error
    apply_packs({with(A, {{path(SIXTH), "01010101-0101-0101-0101-010101010101"}})});
    const auto said = std::count_if(g_test_log.begin(), g_test_log.end(),
                                    [](const std::string& l) { return l.find("nothing in the game or the mods has a") != std::string::npos; });
    check(said == 1, "one warning for the added reference, over two applications: " + std::to_string(said));
    int32_t rel = 0;
    uint32_t n = 0;
    std::memcpy(&rel, reinterpret_cast<const void*>(header), 4), std::memcpy(&n, reinterpret_cast<const void*>(header + 4), 4);
    int found = 0;
    for (uint32_t i = 0; i < n; ++i) {
        const uintptr_t el = header + rel + i * 12;
        uint32_t hash = 0;
        int32_t r = 0;
        std::memcpy(&hash, reinterpret_cast<const void*>(el), 4), std::memcpy(&r, reinterpret_cast<const void*>(el + 4), 4);
        if (hash != 15) continue;
        uint8_t got[16], want[16];
        std::memcpy(got, reinterpret_cast<const void*>(el + 4 + r + 4), 16), std::memset(want, 1, 16);
        found += std::memcmp(got, want, 16) == 0;
    }
    check(found == 1, "the added config holds the reference");
}

int main() {
    setup();
    int failed = 0;
    for (const auto& [name, run] : std::vector<std::pair<const char*, void (*)()>>{
             {"two and three mods", two_and_three_mods}, {"unloading", unloading}, {"reloads", reloads}, {"same config twice", same_config_twice},
             {"match the server", match_the_server},
             {"match the server under what it sent", match_the_server_under_what_it_sent}, {"code reset", code_reset},
             {"values of added configs are leaves", values_of_added_configs_are_leaves}, {"registry copy of a config", registry_copy_of_a_config},
             {"reset before a flush", reset_before_a_flush}, {"transaction rollback", transaction_rollback},
             {"conflicts only where an add is lost", conflicts_only_where_an_add_is_lost}, {"reset of a field", reset_of_a_field},
             {"join sync flushes", join_sync_flushes}, {"transaction rollback limit", transaction_rollback_limit},
             {"a list reaches what it points at", a_list_reaches_what_it_points_at},
             {"an added config lies where a buff's list can reach it", an_added_config_lies_where_a_buffs_list_can_reach_it},
             {"written rows reach both headers", written_rows_reach_both_headers},
             {"reordered events reach every event", reordered_events_reach_every_event},
             {"owned lists reach shared strings", owned_lists_reach_shared_strings},
             {"owned lists of every kind reach their strings", owned_lists_of_every_kind_reach_their_strings},
             {"an order out of reach is tried once", an_order_out_of_reach_is_tried_once},
             {"an added reference is written and said", an_added_reference_is_written_and_said}}) {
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

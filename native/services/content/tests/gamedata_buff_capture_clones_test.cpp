// SPDX-License-Identifier: MIT
// End-to-end host test over the real store.cpp, gamedata_clones.cpp, gamedata_bootstruct.cpp, gamedata_walk.cpp,
// gamedata_packs.cpp and gamedata_buff_capture.h:
//  - explicit isSaved:true in Def.fields (unsaved base and already-saved base) -> in capture header
//  - inherited isSaved:true from game base -> stays unsaved, excluded from capture header
//  - explicit isSaved:false on saved base -> unsaved
//  - FROM-1PO #1: registry-added clone (empty Def.fields) with registry_owner layer -> saved; without -> unsaved
//  - FROM-1PO #2 & #3: clone of an explicitly-saved clone (real apply_fields writes g_defs_owner layer) ->
//    inherited child stays unsaved; explicit child saves
//  - FROM-1PO #4: live edit taken back (store_drop / store_drop_owner + buffs_sync) -> flips back and updates header
//  - game buff edited both ways -> snapshotted separately from BM.array
//  - placeholder buff -> dress() clears isSaved/showAsTag/requiresSameGemForDisplay/color and sets hideInUi/hideDurationInUi/despawnOnDeath, excluded from capture header
//  - orphaned pack clone (clones_packs_end) -> excluded from capture header
//  - clones_json() reports "willSave" and updates cached listing when a live layer flips saveability
//  - clones_world_reset() clears global_swap() without breaking a concurrent save
#include <windows.h>

#include <algorithm>
#include <array>
#include <atomic>
#include <cctype>
#include <chrono>
#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <map>
#include <memory>
#include <mutex>
#include <set>
#include <stdexcept>
#include <string>
#include <unordered_map>
#include <unordered_set>
#include <vector>

#include "../gamedata.h"
#include "../gamedata_buff_slots.h"
#include "services/kiln_capacity_util.hpp"
#undef __try
#define __try if (true)
#define __except(x) else if (false)
inline long long _InterlockedOr64(volatile long long* p, long long v) {
    auto old = *p;
    *p = old | v;
    return old;
}
inline long long _InterlockedExchange64(volatile long long* p, long long v) {
    auto old = *p;
    *p = v;
    return old;
}
#include "../gamedata_clones.cpp"
#include "../gamedata_buff_slots.cpp"

namespace fake {
using namespace kc::gd;

constexpr uintptr_t kWorld = 0x7000;
uintptr_t world_ptr = 0;

alignas(64) uint8_t arena_mem[8u << 20];
size_t arena_used = 0;
uint8_t* arena(size_t n) {
    const size_t at = (arena_used + 15) & ~size_t(15);
    if (at + n > sizeof arena_mem) throw std::runtime_error("test arena full");
    arena_used = at + n;
    std::memset(arena_mem + at, 0, n);
    return arena_mem + at;
}

size_t slot_visits = 0, guid_hashes = 0;
std::map<KilnOwner, std::string> owner_labels = {
    {1, "kiln"}, {2, "gamedata definitions"}, {10, "pack mod_a"}, {20, "mod code_mod"}, {30, "registry"},
};

KilnAssetsApi assets = [] {
    KilnAssetsApi a{};
    a.header.size = sizeof a;
    return a;
}();

uintptr_t coll = 0;
uint8_t* buff_registry = nullptr;

uintptr_t KILN_CALL api_world(uint32_t kind) { return kind == KILN_WORLD_SERVER ? world_ptr : 0; }
bool KILN_CALL api_on_world_thread(uint32_t) { return true; }
uint32_t KILN_CALL api_side() { return KILN_SIDE_SERVER; }
const void* KILN_CALL api_service(KilnStr, uint32_t) { return nullptr; }
uintptr_t KILN_CALL api_singleton(uintptr_t world, KilnStr name) {
    return world == kWorld && std::string(name.ptr, name.len) == "BuffRegistry" ? reinterpret_cast<uintptr_t>(buff_registry) : 0;
}

// Reflected keen::BuffType matching the real 0xb8 offsets for the fields dress() / capture read.
uintptr_t rec(const TType& t) { return reinterpret_cast<uintptr_t>(&t); }
std::vector<const TType*> all_types;
TType t_u8, t_bool, t_u32, t_u64, t_u32_arr, t_u64_arr, t_buff, t_buff_arr, t_map, t_coll;

constexpr uint32_t kBuffSize = 0xB8;
constexpr uint32_t kSlotOff = 0x04;
constexpr uint32_t kHideUiOff = 0x31;
constexpr uint32_t kShowTagOff = 0x32;
constexpr uint32_t kSameGemOff = 0x33;
constexpr uint32_t kColorOff = 0x44;
constexpr uint32_t kHideDurOff = 0x48;
constexpr uint32_t kDespawnOff = 0x49;
constexpr uint32_t kSavedOff = 0x4A;

void init_types() {
    all_types.clear();
    auto named = [](TType& t, const char* name, const char* brief, uint32_t kind, uint32_t size) {
        t = TType{};
        t.name = name, t.brief = brief, t.kind = kind, t.size = size, t.hash = kc::fnv1a(t.name);
        all_types.push_back(&t);
    };
    named(t_u8, "keen::uint8", "uint8", K_U8, 1);
    t_u8.en = std::make_shared<kc::EnumInfo>();
    t_u8.en->values = {{"Buff", 1}, {"Debuff", 2}};
    named(t_bool, "bool", "bool", K_BOOL, 1);
    named(t_u32, "keen::uint32", "uint32", K_U32, 4);
    named(t_u64, "keen::uint64", "uint64", K_U64, 8);
    named(t_u32_arr, "keen::BlobArray<keen::uint32>", "BlobArray<uint32>", K_BLOBARRAY, 8);
    t_u32_arr.inner_rec = rec(t_u32);
    named(t_u64_arr, "keen::BlobArray<keen::uint64>", "BlobArray<uint64>", K_BLOBARRAY, 8);
    t_u64_arr.inner_rec = rec(t_u64);
    named(t_buff, "keen::BuffType", "BuffType", K_STRUCT, kBuffSize);
    t_buff.fields = {
        {"buffTypeId", rec(t_u32), 0x00},
        {"slot", rec(t_u8), kSlotOff},
        {"hideInUi", rec(t_bool), kHideUiOff},
        {"showAsTag", rec(t_bool), kShowTagOff},
        {"requiresSameGemForDisplay", rec(t_bool), kSameGemOff},
        {"color", rec(t_u32), kColorOff},
        {"hideDurationInUi", rec(t_bool), kHideDurOff},
        {"despawnOnDeath", rec(t_bool), kDespawnOff},
        {"isSaved", rec(t_bool), kSavedOff},
    };
    named(t_buff_arr, "keen::BlobArray<keen::BuffType>", "BlobArray<BuffType>", K_BLOBARRAY, 8);
    t_buff_arr.inner_rec = rec(t_buff);
    named(t_map, "keen::StaticHashMap<keen::BuffTypeId,keen::uint32>", "StaticHashMap", K_STRUCT, 0x18);
    t_map.fields = {{"entries", rec(t_u64_arr), 0}, {"keys", rec(t_u32_arr), 8}, {"values", rec(t_u32_arr), 0x10}};
    named(t_coll, "keen::BuffTypeCollectionResource", "BuffTypeCollectionResource", K_STRUCT, 0x20);
    t_coll.fields = {{"buffMap", rec(t_map), 0}, {"buffs", rec(t_buff_arr), 0x18}};
}
}  // namespace fake

namespace kc {
KilnApi g_fake_api = [] {
    KilnApi a{};
    a.size = sizeof a;
    a.world = &fake::api_world;
    a.on_world_thread = &fake::api_on_world_thread;
    a.side = &fake::api_side;
    a.service = &fake::api_service;
    a.singleton = &fake::api_singleton;
    return a;
}();
const KilnApi* g_api = &g_fake_api;
KilnOwner g_owner = 1;
Engine E{};
size_t write_batch(std::vector<Write>& ws, uintptr_t* failed) {
    if (failed) *failed = 0;
    for (const Write& w : ws) std::memcpy(reinterpret_cast<void*>(w.addr), w.bytes, w.n);
    return ws.size();
}
bool patch_code_byte(uintptr_t, uint8_t, uint8_t) { return false; }

bool rd(uintptr_t p, void* out, size_t n) {
    if (!p) return false;
    std::memcpy(out, reinterpret_cast<const void*>(p), n);
    return true;
}
std::string read_blob_string(uintptr_t) { return {}; }
std::string data_dir() { return "/nonexistent/kiln/data"; }
bool path_exists(const std::string&) { return false; }
std::string lower(std::string s) {
    for (char& c : s) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
    return s;
}
bool guid_parse(const std::string& s, uint8_t out[16]) {
    unsigned a, b, c, d[8];
    if (s.size() != 36 || std::sscanf(s.c_str(), "%8x-%4x-%4x-%2x%2x-%2x%2x%2x%2x%2x%2x",
                                      &a, &b, &c, &d[0], &d[1], &d[2], &d[3], &d[4], &d[5], &d[6], &d[7]) != 11)
        return false;
    const uint32_t aa = a;
    const uint16_t bb = static_cast<uint16_t>(b), cc = static_cast<uint16_t>(c);
    std::memcpy(out, &aa, 4);
    std::memcpy(out + 4, &bb, 2);
    std::memcpy(out + 6, &cc, 2);
    for (int i = 0; i < 8; ++i) out[8 + i] = static_cast<uint8_t>(d[i]);
    return true;
}
std::string guid_text(const uint8_t g[16]) {
    uint32_t a = 0;
    uint16_t b = 0, c = 0;
    std::memcpy(&a, g, 4);
    std::memcpy(&b, g + 4, 2);
    std::memcpy(&c, g + 6, 2);
    char t[40];
    std::snprintf(t, sizeof t, "%08x-%04x-%04x-%02x%02x-%02x%02x%02x%02x%02x%02x",
                  a, b, c, g[8], g[9], g[10], g[11], g[12], g[13], g[14], g[15]);
    return t;
}
std::string ref_text(const uint8_t g[16]) { return guid_text(g); }
uint32_t fnv1a(const void* data, size_t n) {
    if (n == 16) ++fake::guid_hashes;
    uint32_t h = 2166136261u;
    for (size_t i = 0; i < n; ++i) h = (h ^ static_cast<const uint8_t*>(data)[i]) * 16777619u;
    return h;
}
void logf(int, const char*, ...) {}
const KilnAssetsApi* assets_api() { return &fake::assets; }
uintptr_t active_world() { return fake::world_ptr; }
uint32_t active_kind() { return KILN_WORLD_SERVER; }
bool map_read(uintptr_t, std::vector<uint32_t>*, std::vector<uint64_t>*) { return false; }
void* near_alloc(uintptr_t, size_t n) { return fake::arena(n); }
void* near_alloc_between(uintptr_t, uintptr_t, uintptr_t, size_t n) { return fake::arena(n); }
void near_alloc_add(uintptr_t, size_t) {}
bool nc_is_new(uint32_t, uint32_t) { return false; }

KilnContentValue decode(const Field& f, const uint8_t* p) {
    KilnContentValue v{};
    v.type = f.vt;
    if (f.vt == KILN_CV_BOOL) { v.i = p[0] ? 1 : 0; v.f = static_cast<double>(v.i); }
    else if (f.vt == KILN_CV_INT) {
        if (f.bytes == 1) v.i = p[0];
        else if (f.bytes == 4) { uint32_t x; std::memcpy(&x, p, 4); v.i = x; }
        v.f = static_cast<double>(v.i);
    }
    return v;
}
bool encode(const Field& f, const KilnContentValue& v, uint8_t* out, std::string* why) {
    if (f.vt == KILN_CV_BOOL) { out[0] = v.i ? 1 : 0; return true; }
    if (f.vt == KILN_CV_INT) {
        if (f.bytes == 1) { out[0] = static_cast<uint8_t>(v.i); return true; }
        if (f.bytes == 4) { uint32_t x = static_cast<uint32_t>(v.i); std::memcpy(out, &x, 4); return true; }
    }
    if (why) *why = "unsupported scalar in test";
    return false;
}
double as_double(const KilnContentValue& v) { return v.type == KILN_CV_FLOAT ? v.f : static_cast<double>(v.i); }

const Field* Schema::find(const std::string& name) const {
    for (const Field& f : fields) if (f.path == name) return &f;
    return nullptr;
}
const Entry* Registry::lookup(const std::string& key) const {
    for (const Entry& e : entries) if (e.name == key) return &e;
    return nullptr;
}
Registry& reg(uint32_t kind) {
    static std::map<uint32_t, Registry> regs;
    return regs[kind];
}

extern "C" void kc_nc_set_texts(uint32_t, const char*, size_t) {}
extern "C" void kc_nc_set_text_fallback(uint32_t, uint32_t) {}

namespace gd {
const TType* TType::inner() const { return reinterpret_cast<const TType*>(inner_rec); }
const TType* TType::resolved() const { return this; }
const TType* TField::type() const { return reinterpret_cast<const TType*>(type_rec); }
const TField* TType::field(const std::string& n) const {
    for (const TField& f : fields) if (f.name == n) return &f;
    const std::string ln = lower(n);
    for (const TField& f : fields) if (lower(f.name) == ln) return &f;
    return nullptr;
}
const TType* type_at(uintptr_t r) { return reinterpret_cast<const TType*>(r); }
const TType* type_hash(uint32_t h) {
    for (const TType* t : fake::all_types) if (t->hash && t->hash == h) return t;
    return nullptr;
}
const TType* type_named(const std::string& qname) {
    for (const TType* t : fake::all_types) if (t->name == qname) return t;
    return nullptr;
}
bool res_ready() { return true; }
bool res_list(uint32_t type, std::vector<std::array<uint8_t, 16>>* out) {
    out->clear();
    if (type == fake::t_coll.hash && fake::coll) out->push_back(std::array<uint8_t, 16>{1});
    return true;
}
uintptr_t res_data(const uint8_t[16], uint32_t type, uint64_t* size) {
    if (type != fake::t_coll.hash) return 0;
    if (size) *size = fake::arena_used;
    return fake::coll;
}
void GRegistry::clear() { entries.clear(); by_id.clear(); by_name.clear(); by_lower.clear(); }
void GRegistry::add(GEntry e) {
    const uint32_t idx = static_cast<uint32_t>(entries.size());
    by_id[e.id] = idx;
    by_name.emplace(e.name, idx);
    by_lower.emplace(lower(e.name), idx);
    entries.push_back(std::move(e));
}
void GRegistry::rename(uint32_t id, const std::string& name) {  // gamedata_res.cpp's (1.0)
    const auto it = by_id.find(id);
    if (it == by_id.end()) return;
    GEntry& e = entries[it->second];
    if (const auto n = by_name.find(e.name); n != by_name.end() && n->second == it->second) by_name.erase(n);
    if (const auto n = by_lower.find(lower(e.name)); n != by_lower.end() && n->second == it->second) by_lower.erase(n);
    e.name = name;
    by_name.emplace(name, it->second);
    by_lower.emplace(lower(name), it->second);
}
const GEntry* GRegistry::get(uint32_t id) const {
    auto it = by_id.find(id);
    return it == by_id.end() ? nullptr : &entries[it->second];
}
const GEntry* GRegistry::lookup(const std::string& key) const {
    if (auto it = by_name.find(key); it != by_name.end()) return &entries[it->second];
    if (auto it = by_lower.find(lower(key)); it != by_lower.end()) return &entries[it->second];
    uint8_t g[16]{};
    if (key.size() == 36 && guid_parse(key, g)) return get(fnv1a(g, 16));
    if (key.size() > 2 && key[0] == '0' && (key[1] == 'x' || key[1] == 'X'))
        return get(static_cast<uint32_t>(std::strtoul(key.c_str() + 2, nullptr, 16)));
    return nullptr;
}
std::vector<const GEntry*> GRegistry::select(const std::string& sel) const {
    if (const GEntry* e = lookup(sel)) return {e};
    return {};
}
GRegistry& greg(uint32_t sec) {
    static std::map<uint32_t, GRegistry> rs;
    return rs[sec];
}
bool valid_section(uint32_t s) { return s >= KILN_GD_TEMPLATES && s <= KILN_GD_ITEMS; }
const char* section_name(uint32_t s) {
    return s == KILN_GD_BUFFS ? "buffs" : s == KILN_GD_PERKS ? "perks" : "templates";
}
uint32_t section_of(const std::string& n) { return n == "buffs" ? KILN_GD_BUFFS : 0; }
Node root_of(uint32_t section, const GEntry& e) { return Node{greg(section).type, e.addr}; }
std::string entry_key(uint32_t, const GEntry& e) { return guid_text(e.guid); }
uint64_t generation() { return 1; }
void sequence_clone_entries(GRegistry&, const uint8_t[16], const std::string&, uintptr_t, uint32_t, size_t) {}
}  // namespace gd
}  // namespace kc

namespace {
using namespace kc;
using namespace kc::gd;
namespace bc = kc::gd::buff_capture;
namespace bs = kc::gd::buff_slots;

int g_pass = 0, g_fail = 0;
void check(bool ok, const std::string& what) {
    if (ok) ++g_pass;
    else { ++g_fail; std::fprintf(stderr, "FAIL: %s\n", what.c_str()); }
}

constexpr uint32_t kGameBuffs = 4, kBuckets = 16;
constexpr uint32_t kGameUnsavedId = 0x11000001u;
constexpr uint32_t kGameSavedId = 0x11000002u;
constexpr uint32_t kGameDebuffUnsavedId = 0x11000003u;
constexpr uint32_t kGameDebuffSavedId = 0x11000004u;

bs::Layout make_bs_layout() {
    bs::Layout l{};
    l.container_size = 472;
    l.food_off = 0x00; l.buffs_off = 0x30; l.debuffs_off = 0xF0; l.rested_off = 0x1B0;
    l.terrain_off = 0x1BC; l.extended_food_off = 0x1D0;
    l.row_stride = 12; l.row_type_off = 4; l.row_cleansed_off = 8; l.window_count = 16; l.window_bytes = 192;
    l.buff_type_size = fake::kBuffSize;
    l.bt_id_off = 0; l.bt_slot_off = fake::kSlotOff; l.bt_hide_ui_off = fake::kHideUiOff;
    l.bt_show_tag_off = fake::kShowTagOff; l.bt_same_gem_off = fake::kSameGemOff;
    l.bt_color_off = fake::kColorOff; l.bt_hide_dur_off = fake::kHideDurOff; l.bt_saved_off = fake::kSavedOff;
    l.group_buff = 1;
    l.coll_entries_off = 0x00; l.coll_keys_off = 0x08; l.coll_values_off = 0x10; l.coll_buffs_off = 0x18;
    l.world_storage = 0x100; l.storage_kind = 0x10;
    return l;
}

void make_game() {
    fake::arena_used = 0;
    BM.~BuffMirror();
    new (&BM) BuffMirror();
    bc::global_swap().clear();
    bc::hook_armed_flag().store(true);
    bc::buff_revision_fn().store(&store_buff_revision);
    bc::slot_copy_fn().store([](uintptr_t a, Slot* s) {
        ++fake::slot_visits;
        return store_slot_copy(a, s);
    });
    g_defs.clear();
    g_def_at.clear();
    g_defs_layered.clear();
    g_defs_owner = 2;
    store_reset(false, nullptr);
    for (const auto& [owner, name] : fake::owner_labels) set_owner_label(owner, name);

    GRegistry& B = greg(KILN_GD_BUFFS);
    B = GRegistry{};
    B.section = KILN_GD_BUFFS, B.type = &fake::t_buff, B.available = true;

    uint8_t* coll = fake::arena(0x20);
    uint8_t* recs = fake::arena(size_t{kGameBuffs} * fake::kBuffSize);
    uint8_t* entries = fake::arena(size_t{kBuckets} * 8);
    uint8_t* keys = fake::arena(size_t{kGameBuffs} * 4);
    uint8_t* vals = fake::arena(size_t{kGameBuffs} * 4);

    auto blob = [](uint8_t* field, const uint8_t* data, uint32_t n) {
        const int32_t r = static_cast<int32_t>(data - field);
        std::memcpy(field, &r, 4);
        std::memcpy(field + 4, &n, 4);
    };
    blob(coll + 0x00, entries, kBuckets);
    blob(coll + 0x08, keys, kGameBuffs);
    blob(coll + 0x10, vals, kGameBuffs);
    blob(coll + 0x18, recs, kGameBuffs);

    const struct { uint32_t id; uint8_t slot; uint8_t saved; } init[kGameBuffs] = {
        {kGameUnsavedId, 1, 0},
        {kGameSavedId, 1, 1},
        {kGameDebuffUnsavedId, 2, 0},
        {kGameDebuffSavedId, 2, 1},
    };
    for (uint32_t i = 0; i < kGameBuffs; ++i) {
        uint8_t* r = recs + size_t{i} * fake::kBuffSize;
        std::memcpy(r, &init[i].id, 4);
        r[fake::kSlotOff] = init[i].slot;
        r[fake::kSavedOff] = init[i].saved;
        r[fake::kShowTagOff] = 1;
        r[fake::kSameGemOff] = 1;
        const uint32_t col = 0xAABBCCDDu;
        std::memcpy(r + fake::kColorOff, &col, 4);
        r[fake::kDespawnOff] = 0;
        GEntry e;
        e.id = init[i].id;
        char b[24];
        std::snprintf(b, sizeof b, "buff_%08x", e.id);
        e.name = b, e.addr = reinterpret_cast<uintptr_t>(r);
        B.add(std::move(e));
    }
    fake::coll = reinterpret_cast<uintptr_t>(coll);
    fake::buff_registry = fake::arena(0x40);
    std::memcpy(fake::buff_registry + 0x20, &fake::coll, 8);
    fake::world_ptr = fake::kWorld;
}

uint32_t id_of_guid(const char* guid_str) {
    uint8_t g[16]{};
    guid_parse(guid_str, g);
    return fnv1a(g, 16);
}

gjson find_listing(const char* name) {
    const gjson all = gjson::parse(clones_json());
    for (const auto& x : all)
        if (x.value("name", "") == name) return x;
    return gjson();
}

bool policy_saves(uint32_t id) {
    const auto snap = bs::build_policy_snapshot(make_bs_layout(), {});
    return snap->valid && snap->by_id.at(id).is_saved;
}

void test_end_to_end_clones_and_store() {
    make_game();
    const auto bs_lay = make_bs_layout();
    const auto mem = bs::default_memory_ops();
    std::string rep;

    // 1. Inherited-only clone of saved game buff -> NOT saved, capture header stays 0 (original pointer kept!).
    const char* g_inh = "aaaa0001-0000-4000-8000-000000000001";
    const uint32_t id_inh = id_of_guid(g_inh);
    check(clones_define(10, KILN_GD_BUFFS,
                        std::string(R"({"guid":")") + g_inh + R"(","name":"InhSaved","base":"0x11000002","fields":{}})",
                        false, "pack.json", &rep) == KILN_OK,
          "define inherited-only clone of saved base");
    check(!policy_saves(id_inh), "inherited-only clone: policy_saves is false");
    check(bc::global_swap().header() == 0, "0 explicitly-saved clones -> capture header stays 0 (original table kept)");
    check(BM.capture_header_bytes == 0, "0 explicitly-saved clones -> zero capture headers allocated");
    check(find_listing("InhSaved").value("willSave", true) == false, "definitions JSON willSave=false for inherited clone");

    // 2. Explicit isSaved:true Debuff clone (unsaved base) + explicit isSaved:true Buff clone (saved base).
    const char* g_deb = "aaaa0001-0000-4000-8000-000000000002";
    const char* g_buf = "aaaa0001-0000-4000-8000-000000000003";
    const uint32_t id_deb = id_of_guid(g_deb);
    const uint32_t id_buf = id_of_guid(g_buf);
    check(clones_define(10, KILN_GD_BUFFS,
                        std::string(R"({"guid":")") + g_deb + R"(","name":"ExpDebuff","base":"0x11000003","fields":{"isSaved":true}})",
                        false, "pack.json", &rep) == KILN_OK,
          "define explicit Debuff clone");
    check(clones_define(10, KILN_GD_BUFFS,
                        std::string(R"({"guid":")") + g_buf + R"(","name":"ExpBuff","base":"0x11000002","fields":{"isSaved":true}})",
                        false, "pack.json", &rep) == KILN_OK,
          "define explicit Buff clone on already-saved base");
    check(policy_saves(id_deb) && policy_saves(id_buf), "both explicit clones report willSave=true");
    check(find_listing("ExpDebuff").value("willSave", false) == true, "definitions JSON willSave=true for ExpDebuff");

    uintptr_t hdr = bc::global_swap().header();
    check(hdr != 0 && bc::global_swap().orig() == fake::coll, "capture header published for explicit clones");
    check(bs::capture_type_is_saved(hdr, id_deb, bs_lay, mem), "CaptureOne sees ExpDebuff as saved");
    check(bs::capture_type_is_saved(hdr, id_buf, bs_lay, mem), "CaptureOne sees ExpBuff as saved");
    check(!bs::capture_type_is_saved(hdr, id_inh, bs_lay, mem), "CaptureOne skips InhSaved");

    // 3. FROM-1PO #2 & #3: Clone of ExpDebuff (real apply_fields writes g_defs_owner layer isSaved=1 onto child!).
    const char* g_child_inh = "aaaa0001-0000-4000-8000-000000000004";
    const char* g_child_exp = "aaaa0001-0000-4000-8000-000000000005";
    const uint32_t id_child_inh = id_of_guid(g_child_inh);
    const uint32_t id_child_exp = id_of_guid(g_child_exp);
    check(clones_define(10, KILN_GD_BUFFS,
                        std::string(R"({"guid":")") + g_child_inh + R"(","name":"ChildInh","base":"ExpDebuff","fields":{}})",
                        false, "pack.json", &rep) == KILN_OK,
          "define ChildInh cloning ExpDebuff with empty fields");
    check(clones_define(10, KILN_GD_BUFFS,
                        std::string(R"({"guid":")") + g_child_exp + R"(","name":"ChildExp","base":"ExpDebuff","fields":{"isSaved":true}})",
                        false, "pack.json", &rep) == KILN_OK,
          "define ChildExp cloning ExpDebuff with explicit isSaved:true");
    // Verify real apply_fields actually wrote isSaved=1 to ChildInh's record byte via g_defs_owner!
    const GEntry* e_child_inh = greg(KILN_GD_BUFFS).get(id_child_inh);
    uint8_t child_inh_byte = 0;
    rdv(e_child_inh->addr + fake::kSavedOff, child_inh_byte);
    check(child_inh_byte == 1, "real apply_fields wrote inherited isSaved=1 byte onto ChildInh via g_defs_owner");
    check(!policy_saves(id_child_inh), "FROM-1PO #2 (real apply_fields): ChildInh does NOT save");
    check(policy_saves(id_child_exp), "FROM-1PO #3 (real apply_fields): ChildExp DOES save");
    hdr = bc::global_swap().header();
    check(!bs::capture_type_is_saved(hdr, id_child_inh, bs_lay, mem), "CaptureOne skips ChildInh");
    check(bs::capture_type_is_saved(hdr, id_child_exp, bs_lay, mem), "CaptureOne saves ChildExp");

    // 4. FROM-1PO #1 & #4: Registry-added clone (empty Def.fields) + registry_owner layer, then withdraw it!
    const char* g_reg = "aaaa0001-0000-4000-8000-000000000006";
    const uint32_t id_reg = id_of_guid(g_reg);
    check(clones_define(30, KILN_GD_BUFFS,
                        std::string(R"({"guid":")") + g_reg + R"(","name":"RegClone","base":"0x11000002","fields":{}})",
                        false, "registry", &rep) == KILN_OK,
          "define registry clone with empty fields");
    check(!policy_saves(id_reg), "RegClone without registry layer does not save");
    const GEntry* e_reg = greg(KILN_GD_BUFFS).get(id_reg);
    const uint8_t one = 1;
    const auto defs_before = store_buff_revision(false), values_before = store_value_revision();
    store_put(30, kc::kRegistrySeq + 1, GD_KIND_BASE + KILN_GD_BUFFS, id_reg, 0, -1,
              e_reg->addr + fake::kSavedOff, 1, &one, "registry");
    store_flush(&rep);
    buffs_sync();
    check(store_buff_revision(false) == defs_before + 1 && store_value_revision() == values_before,
          "adding an equal-valued layer changes buff policy only");
    check(policy_saves(id_reg), "FROM-1PO #1 (real store): RegClone with registry layer saves");
    check(find_listing("RegClone").value("willSave", false) == true, "clones_json cache refreshed when live layer flipped willSave=true");
    hdr = bc::global_swap().header();
    check(bs::capture_type_is_saved(hdr, id_reg, bs_lay, mem), "CaptureOne saves RegClone");

    // Withdraw the registry layer -> flips back to unsaved (even though base original byte is still 1!).
    store_drop_owner(30);
    store_flush(&rep);
    buffs_sync();
    check(store_buff_revision(false) == defs_before + 2 && store_value_revision() == values_before,
          "removing an equal-valued layer changes buff policy only");
    check(!policy_saves(id_reg), "FROM-1PO #4 (real store): withdrawing registry layer returns RegClone to unsaved");
    check(find_listing("RegClone").value("willSave", true) == false, "clones_json cache refreshed when live layer withdrawn");
    hdr = bc::global_swap().header();
    check(!bs::capture_type_is_saved(hdr, id_reg, bs_lay, mem), "CaptureOne stops saving RegClone after withdrawal");

    // A capture already in progress must keep the flags it started with.
    KilnRegisters in_flight{};
    in_flight.r8 = in_flight.r12 = BM.coll;
    bc::CaptureSwapState::Pin lease;
    bc::global_swap().on_mid(&in_flight, lease);
    check(in_flight.r8 == hdr, "original game collection replaced only at the verified call");
    // 5. Game buff edited both ways.
    const GEntry* g_unsaved = greg(KILN_GD_BUFFS).get(kGameUnsavedId);
    const GEntry* g_saved = greg(KILN_GD_BUFFS).get(kGameSavedId);
    const uint8_t zero = 0;
    store_put(20, 200, GD_KIND_BASE + KILN_GD_BUFFS, kGameUnsavedId, 0, -1, g_unsaved->addr + fake::kSavedOff, 1, &one, "code");
    store_put(20, 201, GD_KIND_BASE + KILN_GD_BUFFS, kGameSavedId, 0, -1, g_saved->addr + fake::kSavedOff, 1, &zero, "code");
    store_flush(&rep);
    buffs_sync();
    check(bs::capture_type_is_saved(in_flight.r8, kGameSavedId, bs_lay, mem) &&
          !bs::capture_type_is_saved(in_flight.r8, kGameUnsavedId, bs_lay, mem),
          "in-flight capture keeps its original flags across concurrent edits");
    check(bc::global_swap().header() != in_flight.r8, "the next capture sees a separate snapshot");
    check(policy_saves(kGameUnsavedId), "game buff edited false->true reports willSave=true");
    check(!policy_saves(kGameSavedId), "game buff edited true->false reports willSave=false");
    check(bs::capture_type_is_saved(bc::global_swap().header(), kGameUnsavedId, bs_lay, mem), "CaptureOne saves game buff edited to true");
    check(!bs::capture_type_is_saved(bc::global_swap().header(), kGameSavedId, bs_lay, mem), "CaptureOne skips game buff edited to false");

    // 6. Missing mod placeholder: dress() hides, disarms, clears isSaved, sets despawnOnDeath=1, excluded from capture.
    const char* g_ph = "aaaa0001-0000-4000-8000-000000000007";
    const uint32_t id_ph = id_of_guid(g_ph);
    check(clones_define(1, KILN_GD_BUFFS,
                        std::string(R"({"guid":")") + g_ph + R"(","name":"MissingModBuff","base":"0x11000004","placeholder":{"mod":"gone","name":"MissingModBuff"}})",
                        false, "missing gamedata", &rep) == KILN_OK,
          "define missing-mod placeholder buff from saved visible death-surviving base");
    const GEntry* e_ph = greg(KILN_GD_BUFFS).get(id_ph);
    uint8_t ph_rec[fake::kBuffSize]{};
    rd(e_ph->addr, ph_rec, sizeof ph_rec);
    uint32_t ph_color = 0xFFFFFFFFu;
    std::memcpy(&ph_color, ph_rec + fake::kColorOff, 4);
    check(ph_rec[fake::kSavedOff] == 0 && ph_rec[fake::kHideUiOff] == 1 && ph_rec[fake::kShowTagOff] == 0 &&
              ph_rec[fake::kSameGemOff] == 0 && ph_rec[fake::kHideDurOff] == 1 && ph_rec[fake::kDespawnOff] == 1 &&
              ph_color == 0,
          "placeholder buff dress() clears isSaved/showAsTag/sameGem/color and sets hideInUi/hideDurationInUi/despawnOnDeath");
    check(!policy_saves(id_ph), "placeholder buff never saves");
    check(!bs::capture_type_is_saved(bc::global_swap().header(), id_ph, bs_lay, mem), "CaptureOne skips placeholder buff");

    const char* g_child_ph = "aaaa0001-0000-4000-8000-000000000009";
    check(clones_define(1, KILN_GD_BUFFS,
                        std::string(R"({"guid":")") + g_child_ph + R"(","name":"MissingChild","base":"ExpDebuff","placeholder":{"mod":"gone","name":"MissingChild"}})",
                        false, "placeholder", &rep) == KILN_OK,
          "define a placeholder whose base is a mod's effect");
    const auto* child_ph = greg(KILN_GD_BUFFS).get(id_of_guid(g_child_ph));
    uint8_t ph_saved = 1;
    check(child_ph && rdv(child_ph->addr + fake::kSavedOff, ph_saved) && ph_saved == 0,
          "an ancestor cannot reapply its definition over the inert placeholder");

    check(clones_status()["buffCopy"]["placeholders"] == 2, "join can cheaply skip worlds with no placeholders");

    // 7. Orphaned pack clone (clones_packs_end) drops out of capture table.
    clones_packs_begin();
    clones_packs_end();  // none of owner 10 ("pack mod_a") were seen -> ExpDebuff/ExpBuff/ChildExp become orphaned
    check(!policy_saves(id_deb) && !policy_saves(id_buf) && !policy_saves(id_child_exp),
          "orphaned pack clones stop saving after clones_packs_end");
    check(bc::global_swap().header() == 0, "when all saveable clones become orphaned, capture header reverts to 0");

    // 8. A new world registers its own table even if the previous save is still running.
    for (Def& d : g_defs)
        if (d.name == "ExpDebuff") d.orphan = false;
    ++g_export_changes;  // as in clones_packs_end
    buffs_sync();
    const uintptr_t h_before_reset = bc::global_swap().header();
    check(h_before_reset != 0, "capture header restored for ExpDebuff");
    clones_world_reset();
    check(bc::global_swap().header() == 0 && bc::global_swap().orig() == 0, "clones_world_reset clears global_swap");
    buffs_sync();
    check(!bc::global_swap().header(), "the old table stays unpublished until registration");
    check(clones_status()["buffCopy"]["placeholders"] == 0, "no active placeholders before registration");
    for (Def& d : g_defs)
        if (d.name == "ExpDebuff") register_def(d, fake::kWorld);
    check(bc::global_swap().header() && bc::global_swap().header() != in_flight.r8 &&
          bs::capture_type_is_saved(in_flight.r8, kGameSavedId, bs_lay, mem) &&
          bs::capture_type_is_saved(in_flight.r8, id_buf, bs_lay, mem),
          "old save still sees the previous world's game and clone flags");
    const std::weak_ptr old = lease.table;
    lease.after(in_flight.r8);
    check(!old.expired(), "later observers of the same call still have a valid pointer");
    in_flight.r8 = in_flight.r12 = BM.coll;
    bc::global_swap().on_mid(&in_flight, lease);
    check(old.expired(), "the next call releases the last pin on the previous world");
    lease.after(in_flight.r8);
    const gjson st = clones_status()["buffCapture"];
    check(st["active"] == true && st["saveableClones"] == 1 && st["headers"] == 1,
          "clones_status reports buffCapture telemetry accurately");
    bc::hook_armed_flag().store(false);
    buffs_sync();
    check(!find_listing("ExpDebuff").value("willSave", true), "definition follows disabled capture");
    bc::hook_armed_flag().store(true);
    buffs_sync();
    check(find_listing("ExpDebuff").value("willSave", false), "definition follows restored capture");
    clones_owner_revoked(10);
    check(!bc::global_swap().header() && !policy_saves(id_deb), "retiring the owner removes its reserved records from saves");
    g_gone.clear();
}

// A buff its character's save keeps, whose mod is here and which the world refused: its stand-in does nothing and is not seen, but
// goes on into the next save, or that save would be the one that loses it. The one of a mod that is gone does not (above).
void test_refused_buff_stays_in_the_save() {
    make_game();
    const auto bs_lay = make_bs_layout();
    const auto mem = bs::default_memory_ops();
    std::string rep;
    const char* g = "aaaa0001-0000-4000-8000-00000000000a";
    const uint32_t id = id_of_guid(g);
    const auto def = [&](const char* base, gjson more) {
        gjson d = {{"guid", g}, {"name", "Refused"}, {"base", base}};
        d.update(more);
        return d.dump();
    };
    const auto byte = [&](uint32_t off) {
        uint8_t v = 0xee;
        if (const GEntry* e = greg(KILN_GD_BUFFS).get(id)) rdv(e->addr + off, v);
        return v;
    };
    const auto saved = [&] { return bc::global_swap().header() && bs::capture_type_is_saved(bc::global_swap().header(), id, bs_lay, mem); };
    const gjson own = {{"fields", {{"isSaved", true}}}};
    const auto stand_in = [](gjson kept) { return gjson{{"placeholder", {{"mod", "mod_a"}, {"name", "Refused"}, {"kept", std::move(kept)}}}}; };

    check(clones_define(10, KILN_GD_BUFFS, def("No_Such_Buff", own), false, "pack.json", &rep) != KILN_OK && !saved(), "setup: the world refuses the mod's buff");
    check(clones_define(1, KILN_GD_BUFFS, def("0x11000001", stand_in({{"isSaved", true}})), false, "missing gamedata", &rep) == KILN_OK && saved() && policy_saves(id),
          "the stand-in of a refused buff is in the next save: " + rep);
    check(byte(fake::kSavedOff) == 1 && byte(fake::kHideUiOff) == 1 && byte(fake::kShowTagOff) == 0, "and is not seen");
    check(byte(fake::kDespawnOff) == 0, "it ends on death only if the buff did: here as its base");
    check(find_listing("Refused").value("willSave", false) && find_listing("Refused").value("placeholder", false), "the listing says both");
    // All 16 eligible active effects should still fit if the 17th is a saved stand-in. Capture can precede cleanup.
    {
        std::array<bs::BuffRow, bs::kWindow> rows{};
        rows[0] = {1, id, 0};
        for (unsigned i = 1; i < rows.size(); ++i) {
            char body[200];
            std::snprintf(body, sizeof body,
                          R"({"guid":"aaaa0011-0000-4000-8000-%012u","name":"Active%u","base":"0x11000001","fields":{"isSaved":true}})", i, i);
            if (clones_define(10, KILN_GD_BUFFS, body, false, "pack.json", &rep) != KILN_OK) break;
            rows[i] = {i + 1, BM.ids.back(), 0};
        }
        bs::Manager mgr(bs_lay);
        mgr.begin_world(fake::kWorld, 0x8000);
        mgr.set_policy(bs::build_policy_snapshot(bs_lay, {}));
        mgr.set_active(true);
        const uintptr_t win = reinterpret_cast<uintptr_t>(rows.data()), container = win - bs_lay.buffs_off;
        const bs::PlayerRecord pr{1, 0x11, 1, container};
        mgr.sync_players(fake::kWorld, &pr, 1);
        auto* owner = mgr.find_by_entity(1);
        if (owner) {
            owner->bank_active = true;
            owner->hwm = bs::kBank;
            owner->bank.back() = {17, kGameSavedId, 0};
        }
        const auto capture = mgr.on_capture_buffs(fake::kWorld, 1, container, win, bc::global_swap().header(), 0, 0x9000, 1, 0x9000);
        check(capture.saved_total == 17 && capture.saved_over == 1, "the stand-in counts against the same 16 saved rows");
        check(capture.redirect && capture.first_omitted_saved == id && capture.scratch_ptr[0].type == kGameSavedId &&
                  rows[0].type == id && owner && owner->bank.back().type == kGameSavedId,
              "a kept stand-in cannot displace a real effect from the last bank row or change live rows");
        KilnBuffRoomBudget budget{};
        budget.size = sizeof budget;
        check(mgr.service_budget(1, container, true, true, &budget) == KILN_OK && budget.capacity == 128 &&
                  budget.saved == 17 && budget.saved_over == 1, "the 128-row budget counts the kept effect before the save limit");
        mgr.on_capture_after(fake::kWorld, 1, 0x9000);
        rows[1].clear();
        const auto fit = mgr.on_capture_buffs(fake::kWorld, 1, container, win, bc::global_swap().header(), 0, 0x9000, 1, 0x9000);
        check(fit.redirect && fit.saved_total == 16 && !fit.saved_over && fit.scratch_ptr[0].type == id &&
                  fit.scratch_ptr[1].type == kGameSavedId, "both stay in the save when there is room");
    }
    check(clones_define(10, KILN_GD_BUFFS, def("No_Such_Buff", own), false, "pack.json", &rep) != KILN_OK && saved(), "the same mistake again changes nothing");
    check(clones_define(10, KILN_GD_BUFFS, def("0x11000001", own), false, "pack.json", &rep) == KILN_OK && saved() && byte(fake::kHideUiOff) == 0,
          "the repaired buff takes its place back and saves as before: " + rep);
    check(clones_define(10, KILN_GD_BUFFS, def("0x11000001", {{"fields", gjson::object()}}), false, "pack.json", &rep) == KILN_OK && !saved(),
          "and then its own definition decides again: " + rep);

    make_game();
    check(clones_define(1, KILN_GD_BUFFS, def("0x11000002", stand_in({{"isSaved", true}, {"despawnOnDeath", true}})), false, "missing gamedata", &rep) == KILN_OK &&
              saved() && byte(fake::kDespawnOff) == 1, "one that ended on death still does: " + rep);
    make_game();
    check(clones_define(1, KILN_GD_BUFFS, def("0x11000002", stand_in({{"isSaved", false}})), false, "missing gamedata", &rep) == KILN_OK && !saved() &&
              byte(fake::kSavedOff) == 0, "one the mod did not save is not saved now either: " + rep);

    const auto kept = def("0x11000002", stand_in({{"isSaved", true}, {"slot", "Debuff"}, {"despawnOnDeath", false}}));
    const auto missing = def("0x11000002", {{"placeholder", {{"mod", "mod_a"}, {"name", "Refused"}}}});
    check(clones_define(1, KILN_GD_BUFFS, kept, false, "missing gamedata", &rep) == KILN_OK && saved() &&
              byte(fake::kDespawnOff) == 0, "replacing a missing placeholder with a kept one rebuilds the record");
    check(byte(fake::kSlotOff) == 2, "the saved Debuff stays out of the Buff window even on a Buff base");
    check(clones_define(1, KILN_GD_BUFFS, missing, false, "missing gamedata", &rep) == KILN_OK &&
              !saved() && byte(fake::kSavedOff) == 0 && byte(fake::kDespawnOff) == 1, "the missing one's cleanup flags return");

    make_game();
    set_owner_label(40, "server sync");
    check(clones_define(10, KILN_GD_BUFFS, def("No_Such_Buff", own), false, "pack.json", &rep) != KILN_OK, "local refusal before sync");
    ApplyResult synced{};
    gd_pack_add(40, KILN_GD_BUFFS, gjson::array({gjson::parse(kept)}), "server sync", &synced);
    check(synced.errors.empty() && saved() && g_defs.back().placeholder && g_defs.back().owner == 40, "server stand-in fills a refused local definition");
    check(clones_define(40, KILN_GD_BUFFS, def("0x11000002", own), false, "server sync", &rep) == KILN_OK &&
              !g_defs.back().placeholder && saved(), "a later server repair replaces its stand-in");
    check(clones_define(10, KILN_GD_BUFFS, def("0x11000002", own), false, "pack.json", &rep) == KILN_OK &&
              clones_define(40, KILN_GD_BUFFS, kept, false, "server sync", &rep) == KILN_OK &&
              !g_defs.back().placeholder && g_defs.back().owner == 10, "a working local definition still wins");

    make_game();
    check(clones_define(1, KILN_GD_BUFFS, kept, false, "missing gamedata", &rep) == KILN_OK && saved() &&
              byte(fake::kSlotOff) == 2, "cold placeholder uses the recorded group");
    check(find_listing("Refused").value("savedSlot", 255) == 2, "the registered group is available for the world record");
    const auto before = clones_export_fingerprint();
    clones_pack_mark(10);
    const auto edit = def("0x11000002", {{"fields", {{"isSaved", false}, {"despawnOnDeath", true}}}});
    check(clones_define(10, KILN_GD_BUFFS, edit, true, "pack.json", &rep) == KILN_OK && !saved(), "a repair can turn saving off");
    check(clones_pack_rollback(10) == 1 && clones_export_fingerprint() == before && g_defs.back().owner == 1 &&
              g_defs.back().placeholder && saved() && byte(fake::kDespawnOff) == 0, "pack rollback must restore the stand-in and capture");
    clones_pack_unmark();
    clones_world_reset();
    check(!g_defs.back().keeps && !g_defs.back().body["placeholder"].contains("kept"),
          "a different world does not inherit permission to save a hidden effect");
    for (bool unload : {false, true}) {
        make_game();
        check(clones_define(10, KILN_GD_BUFFS, def("No_Such_Buff", own), true, "pack.json", &rep) != KILN_OK &&
                  clones_define(1, KILN_GD_BUFFS, kept, true, "missing gamedata", &rep) == KILN_OK && saved(),
              "a refused pack's stand-in saves before removal");
        if (unload) {
            on_owner_retiring(10, nullptr);
            publish_budget();
        } else {
            clones_packs_begin();
            clones_packs_end();
        }
        check(!saved() && !policy_saves(id) && !find_listing("Refused").value("willSave", true),
              unload ? "retiring the refused owner ends capture" : "dropping the refused definition from a pack ends capture");
        g_gone.clear();
    }

    make_game();
    check(clones_define(10, KILN_GD_BUFFS, def("No_Such_Buff", own), true, "pack.json", &rep) != KILN_OK &&
              clones_define(1, KILN_GD_BUFFS, kept, true, "missing gamedata", &rep) == KILN_OK && saved(), "setup for a second world");
    const auto slot = g_defs.back().slot;
    const auto version = g_defs.back().version;
    clones_world_reset();
    check(!g_defs.back().placeholder && g_defs.back().owner == 10 && g_defs.back().base == "No_Such_Buff" &&
              g_defs.back().slot == slot && g_defs.back().version > version,
          "a new world retries the mod's original definition with the same reservation");
    check(clones_define(1, KILN_GD_BUFFS, kept, true, "missing gamedata", &rep) == KILN_OK && saved() && BM.used == 1,
          "the same world can request its stand-in again without losing the effect or reserving a second record");

    make_game();
    const auto overridden = def("0x11000001", stand_in({{"isSaved", true}, {"despawnOnDeath", true}}));
    check(clones_define(1, KILN_GD_BUFFS, overridden, false, "missing gamedata", &rep) == KILN_OK && saved(),
          "setup: the recorded effect saves even on an unsaved base");
    clones_pack_mark(10);
    check(clones_define(10, KILN_GD_BUFFS, def("0x11000001", own), true, "pack.json", &rep) == KILN_OK && saved(),
          "setup: the repair writes a real saved layer");
    check(clones_pack_rollback(10) == 1 && g_defs.back().placeholder && byte(fake::kSavedOff) == 1 && saved(),
          "dropping the repair's layer cannot put the unsaved base byte back over the stand-in");
    clones_pack_unmark();

    make_game();
    const auto bad = stand_in({{"isSaved", true}, {"despawnOnDeath", {{"reset", "invalid"}}}});
    check(clones_define(1, KILN_GD_BUFFS, def("0x11000001", bad), false, "missing gamedata", &rep) == KILN_OK && saved(),
          "a malformed legacy death edit must not terminate a world load");

}

void test_sync_work() {
    make_game();
    std::string rep;
    g_batch = true;
    for (unsigned i = 0; i < 1000; ++i) {
        char body[200];
        std::snprintf(body, sizeof body,
                      R"({"guid":"aaaa0010-0000-4000-8000-%012u","name":"Test%u","base":"0x11000002","fields":{}})", i, i);
        if (clones_define(10, KILN_GD_BUFFS, body, false, "pack.json", &rep) != KILN_OK) break;
    }
    batch_finish(fake::kWorld);
    g_batch = false;
    check(BM.used == 1000 && g_defs.size() == 1000, "batch registered 1000 inherited clones");
    buffs_sync();
    fake::slot_visits = 0;
    for (unsigned i = 0; i < 100; ++i) buffs_sync();
    std::printf("100 idle syncs: %zu definition visits\n", fake::slot_visits);
    check(fake::slot_visits == 0, "idle capture does not revisit definitions with no explicit clones");

    const auto& entry = greg(KILN_GD_BUFFS).entries.back();
    const uint8_t one = 1;
    auto enable = [&] {
        store_put(30, kRegistrySeq + 1, GD_KIND_BASE + KILN_GD_BUFFS, entry.id, 0, -1,
                  entry.addr + fake::kSavedOff, 1, &one, "registry");
        store_flush(&rep);
        buffs_sync();
    };
    fake::slot_visits = 0;
    enable();
    std::printf("one capture rebuild: %zu definition visits\n", fake::slot_visits);
    check(BM.capture_clones == 1 && fake::slot_visits <= 1000, "one pass picks up equal-valued layer");
    fake::slot_visits = 0;
    enable();
    for (unsigned i = 0; i < 100; ++i) buffs_sync();
    check(fake::slot_visits == 0, "same layer and 100 idle syncs leave active capture alone");

    fake::slot_visits = fake::guid_hashes = 0;
    const auto snap = bs::build_policy_snapshot(make_bs_layout(), {});
    std::printf("one policy rebuild: %zu GUID hashes, %zu slot visits\n", fake::guid_hashes, fake::slot_visits);
    check(fake::guid_hashes <= 1000 && fake::slot_visits <= 1000, "policy visits each definition at most once");
    check(snap->valid && snap->by_id.size() == 1000 + kGameBuffs && snap->by_id.at(entry.id).is_saved &&
          snap->by_id.at(kGameSavedId).is_saved && !snap->by_id.at(kGameUnsavedId).is_saved &&
          !snap->by_id.at(BM.ids[kGameBuffs]).is_saved, "policy distinguishes stock, explicit and inherited records");
    fake::slot_visits = fake::guid_hashes = 0;
    store_drop(30, entry.addr + fake::kSavedOff);
    store_flush(&rep);
    check(!bs::build_policy_snapshot(make_bs_layout(), {})->by_id.at(entry.id).is_saved,
          "policy sees equal-valued layer withdrawal before the next periodic sync");
    check(fake::guid_hashes <= 1000 && fake::slot_visits <= 1000, "cold policy rebuild walks definitions once");

    // A mod changing which subset it wants to save must not retain one table for every subset.
    for (unsigned i = 0; i < 48; ++i) {
        const auto& e = greg(KILN_GD_BUFFS).entries[kGameBuffs + i];
        store_put(30, kRegistrySeq + 1, GD_KIND_BASE + KILN_GD_BUFFS, e.id, 0, -1,
                  e.addr + fake::kSavedOff, 1, &one, "registry");
        store_flush(&rep);
        buffs_sync();
    }
    check(BM.capture_clones == 48 && clones_status()["buffCapture"]["headers"].get<size_t>() <= 2,
          "capture table retention is bounded across changing subsets");
    bc::hook_armed_flag().store(false);
    buffs_sync();
    check(!bc::global_swap().header() && !policy_saves(entry.id), "disabled hook keeps the original pointer and policy");
    bc::hook_armed_flag().store(true);
    buffs_sync();
    check(bc::global_swap().header(), "a ready hook rebuilds on the next sync");
    clones_world_reset();
    buffs_sync();
    check(!bc::global_swap().header(), "a periodic sync cannot republish the previous world's table");

}

}  // namespace

int main() {
    fake::init_types();
    test_end_to_end_clones_and_store();
    test_refused_buff_stays_in_the_save();
    test_sync_work();
    std::printf("gamedata_buff_capture_clones_test: %d passed, %d failed\n", g_pass, g_fail);
    return g_fail == 0 ? 0 : 1;
}

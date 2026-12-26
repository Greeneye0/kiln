// SPDX-License-Identifier: MIT
// kiln.content, host test: the registry's live back-end (registry_live.cpp, registry P1 S9) over the real store (store.cpp),
// the real IR / composition (registry/ir.cpp, compose.cpp), the real formulas and the committed regmap (regmap/common + the
// server record), on a made-up game memory: the fields of a composed stage written as evaluated layers above packs and below
// code, relative edits re-evaluated over a pack's new value, hot reload (a changed section recomposed, a removed one leaving
// nothing behind, a new field refused "RestartRequired: ..."), what a reload leaves for the next start (restart fields,
// new fields, new sections: RestartRequired rows and counts.restartRequired), loud refusals, compare-before-write in the report.
// registry_live_test.sh builds and runs it.
#include <windows.h>
#include <algorithm>
#include <chrono>
#include <cstdarg>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <map>
#include <set>
#include <stdexcept>
#include <string>
#include "../content.h"
#include "../../players/progression_internal.h"
#include "../../items/items_internal.h"
#include "services/kiln_caps.h"
#include "services/kiln_gamedata.h"
#include "../registry/formulas.h"
#include "../registry/report.h"
#include "../registry/schema_ir.h"
#include "../registry_live.h"
#include "../code_frontend.h"
#include "../registry/live_table.h"
#include "../drop_walk.h"
#include "../store.cpp"
#include "../registry_live.cpp"
#include "moved_lists.h"  // the lists the layers move into near memory, noted for their headers
#include "near_real.h"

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
std::map<std::string, std::string> g_files;  // pack file rel -> its text
std::vector<size_t> g_write_limits; // test-only: successful writes allowed in each next batch (empty: no injected failure)
std::function<void()> g_before_write; // test-only: one callback just before a real batch writes
std::function<void()> g_after_each_write; // test-only: after every single write lands (what a game thread could read between two)
std::set<uintptr_t> g_fail_addrs; // test-only: writes to these addresses fail; the batch goes on with the others (as write_batch does)
std::set<std::string> g_integer_impacts; // made-up per-entry Sint32 vs Float cost storage
}  // namespace
uintptr_t A(size_t off) { return reinterpret_cast<uintptr_t>(g_arena) + off; }
std::vector<std::string> g_log_lines;  // test-only: every kiln.log line, "<level> <text>" (KILN_LOG_DEBUG lines too)
void logf(int level, const char* fmt, ...) {
    char b[4096];
    va_list a;
    va_start(a, fmt);
    std::vsnprintf(b, sizeof b, fmt, a);
    va_end(a);
    std::fprintf(stderr, "%s\n", b);
    if (g_log_lines.size() < 100000) g_log_lines.push_back(std::to_string(level) + " " + b);
}
size_t g_rd_calls = 0;  // test-only: reads of game memory (what one tick of the later-writes look reads)
bool rd(uintptr_t address, void* out, size_t n) {
    ++g_rd_calls;
    if (address < A(0) || address + n > A(sizeof g_arena)) return false;
    std::memcpy(out, reinterpret_cast<const void*>(address), n);
    return true;
}
size_t g_write_batches = 0;  // test-only: write batches made (a flush that writes something is one)
size_t write_batch(std::vector<Write>& writes, uintptr_t* failed) {
    ++g_write_batches;
    if (g_before_write) { auto callback = std::move(g_before_write); g_before_write = {}; callback(); }
    size_t limit = writes.size();
    if (!g_write_limits.empty()) { limit = g_write_limits.front(); g_write_limits.erase(g_write_limits.begin()); }
    for (size_t i = 0; i < writes.size(); ++i) {
        const Write& w = writes[i];
        if (i >= limit) { if (failed) *failed = w.addr; return i; }
        if (g_fail_addrs.count(w.addr)) { if (failed && !*failed) *failed = w.addr; continue; }
        std::memcpy(reinterpret_cast<void*>(w.addr), w.bytes, w.n);
        if (g_after_each_write) g_after_each_write();
    }
    size_t done = writes.size();
    for (const Write& w : writes) done -= g_fail_addrs.count(w.addr);
    return done;
}
fake::RealNear* g_near_real = nullptr;  // set where a test is about where memory lands: the real allocator
void* near_alloc(uintptr_t target, size_t n) {
    if (g_near_real) return g_near_real->alloc(target, n);
    void* p = g_arena + g_near;
    g_near += (n + 15) & ~size_t(15);
    return p;
}
void* near_alloc_between(uintptr_t target, uintptr_t lo, uintptr_t hi, size_t n) {
    return g_near_real ? g_near_real->between(target, lo, hi, n) : near_alloc(target, n);
}
// a gamedata slot's kind (GD_KIND_BASE + section, registry_gd_live_test) is no kiln.content registry: kiln.gamedata names it in
// the real build (KC_GAMEDATA); here an empty registry
Registry& reg(uint32_t kind) {
    static Registry none;
    return kind < std::size(g_regs) ? g_regs[kind] : (none = Registry{});  // kinds 0..6 (loot rules, random loot since dev.32)
}
const Entry* Registry::get(uint32_t id) const {
    auto it = by_id.find(id);
    return it == by_id.end() ? nullptr : &entries[it->second];
}
const Entry* Registry::lookup(const std::string& key) const {
    for (const Entry& e : entries)
        if (lower(guid_text(e.guid)) == lower(key) || e.name == key) return &e;
    if (key.size() > 2 && key[0] == '0' && key[1] == 'x') return get(static_cast<uint32_t>(std::strtoul(key.c_str(), nullptr, 16)));  // the content sync's keys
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
size_t g_walk_drop_calls = 0;  // test-only: walk_drop_table calls
std::function<bool(uintptr_t, std::vector<DropStackRef>*)> g_walk_drop_hook;
bool walk_drop_table(uintptr_t resource, std::vector<DropStackRef>* out) {
    ++g_walk_drop_calls;
    out->clear();
    if (g_walk_drop_hook && g_walk_drop_hook(resource, out)) return true;
    if (resource == A(0x34000)) return drop_walk(resource, out), true;  // G6b: a table in the made-up memory, walked as registries.cpp walks it
    if (resource != A(0x30000)) return false;
    out->push_back({A(0x31000), 0});
    out->push_back({A(0x31040), 0});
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
// The made-up sword has mana/stamina configs and tooltip rows; each can use actual integer or float storage.
// dev.32 J1c: it is a gem and a food too: a scaled whole-number damage (0x5e34f09b, its value a Sint32 at +0xa0, tooltip
// +0xa4), a scaled time (0x3ff81f2b, the debuff's duration: nanoseconds at +0xa8, tooltip +0xb0) and a time (0xbee6d4a9, the
// buff's duration: +0xb8, tooltip +0xc0), the forms kiln.gamedata gives a scaled config's value and a time config's
// spells-registry-builder (32.37): a test's own item paths (registry_live_spells_test.cpp: an item's sequence entry, its debuff
// config), asked first; false and not absent: not one of the test's, the paths below answer
std::function<bool(const Entry&, const std::string&, GdValueSlot*, std::string*, bool*)> g_item_slot_hook;
bool gd_item_config_slot(const Entry& e, const std::string& path, GdValueSlot* out, std::string* why) {
    if (g_item_slot_hook) {
        bool mine = false;
        const bool ok = g_item_slot_hook(e, path, out, why, &mine);
        if (mine) return ok;
    }
    struct Cfg { const char* path; size_t at; uint32_t bytes; decltype(Field::vt) vt; int32_t field; };
    static const Cfg kJ1c[] = {{"impactValues.0x5e34f09b", 0xa0, 4, KILN_CV_INT, 9}, {"impactValues.0x3ff81f2b", 0xa8, 8, KILN_CV_TIME, 10},
                               {"impactValues.0xbee6d4a9", 0xb8, 8, KILN_CV_TIME, 11}};
    // an item without the config: kiln.gamedata's value_slot marks it absent (this item has none), as production does
    for (const Cfg& c : kJ1c) {
        if (path != c.path) continue;
        if (e.id != 0x222) return out->absent = true, *why = "the item has no such configuration (Kiln's live back-end does not add one)", false;
        out->addr = e.addr + c.at, out->kind = 1000, out->id = e.id, out->field = c.field;
        out->f.path = path + ".value", out->f.offset = 0, out->f.bytes = c.bytes, out->f.vt = c.vt, out->f.is_signed = true, out->f.writable = true;
        out->tip = e.addr + c.at + c.bytes, out->tip_format = 0;
        return true;
    }
    const bool mana = path == "impactValues.0xaf236ece", stamina = path == "impactValues.0x727d7f78";
    if (e.id != 0x222 || (!mana && !stamina)) return out->absent = true, *why = "the item has no such configuration (Kiln's live back-end does not add one)", false;
    const size_t offset = mana ? 0x40 : 0x48;
    const bool integer = g_integer_impacts.count(mana ? "manaCost" : "staminaCost") != 0;
    out->addr = e.addr + offset, out->kind = 1000, out->id = e.id, out->field = mana ? 7 : 8;
    out->f.path = path + ".value", out->f.offset = 0, out->f.bytes = 4;
    out->f.vt = integer ? KILN_CV_INT : KILN_CV_FLOAT, out->f.is_signed = integer, out->f.writable = true;
    out->tip = e.addr + offset + 4, out->tip_format = 0;
    return true;
}
// the real formats (gamedata_packs.cpp ui_scale): Normal x1, Percentage x100, Duration s -> ms, DurationMilliseconds x1, Float x100
bool gd_ui_scale(uint8_t format, double v, int64_t* out) {
    static const double k[] = {1, 100, 1000, 1, 100};
    if (format > 4) return false;
    return *out = std::llround(v * k[format]), true;
}
// attr-gear R1: every made-up item has configs lists (simple at +0xd0, scaled at +0xd8) and a list of tooltip rows (+0xe0; a row is
// 16 bytes: locaId +0, valueFormat +4 (one byte), value +8, isSigned +12), as kiln.gamedata gives them (gd_item_rows, gd_item_row_slot,
// gd_item_config_add: an element of 0x20 bytes, its configId +0, valueFormat +8, value +0x10, made once per list and config)
constexpr size_t kCfgSimple = 0xd0, kCfgScaled = 0xd8, kRowsAt = 0xe0, kRowSize = 16;
struct FakeExemplar {
    uint32_t hash;
    bool scaled;
    uint8_t vt;
    uint8_t format;
};
const std::map<uint32_t, FakeExemplar> kFakeExemplars = {
    {0x5e34f09b, {0xE5E1, false, KILN_CV_INT, 0}},    // gem.damage: a whole number
    {0x9d74c0c0, {0xE5E1, false, KILN_CV_INT, 0}},    // bonus.health
    {0xcdfaf8a5, {0xE5E1, false, KILN_CV_INT, 0}},    // bonus.mana
    {0x7a1297c6, {0xE5E2, false, KILN_CV_FLOAT, 1}},  // CritChance_Adder_Melee (a raw map key)
    {0xbc34a504, {0xE5E2, false, KILN_CV_FLOAT, 1}},  // overcharge
    {0x579b2657, {0xE5E2, false, KILN_CV_FLOAT, 2}},  // draw / charge time
    {0x41a7d373, {0xE5E2, false, KILN_CV_FLOAT, 2}},  // fire time
    {0x735fbce8, {0xE5E2, false, KILN_CV_FLOAT, 0}},  // parry power
    {0x1492386b, {0xE5E3, true, KILN_CV_FLOAT, 0}},   // Movement_Sprint: an exemplar in the scaled list
    {0x5adb2644, {0xE5E4, false, KILN_CV_GUID, 0}},   // spells-registry-builder: DebuffType (a BuffImpactConfig: a reference)
    {0x130a0ef2, {0xE5E5, false, KILN_CV_TIME, 2}},   // spells-registry-builder: DebuffDuration (a TimeImpactConfig)
};
std::map<std::pair<uintptr_t, uint32_t>, uintptr_t> g_fake_added;
int g_config_adds = 0;
bool fake_list(uintptr_t header, uintptr_t* data, uint32_t* n) {
    uint8_t hb[8] = {};
    if (!store_below_registry(header, 8, hb)) return false;
    int32_t rel = 0;
    std::memcpy(&rel, hb, 4), std::memcpy(n, hb + 4, 4);
    if (!rel) *n = 0;
    *data = *n ? header + static_cast<intptr_t>(rel) : 0;
    return true;
}
bool gd_item_rows(const Entry& e, GdItemRows* out, std::string*) {
    out->kind = 1000, out->id = e.id, out->header = e.addr + kRowsAt, out->field = 40, out->size = kRowSize;
    out->loca = 0, out->format = 4, out->format_bytes = 1, out->value = 8, out->is_signed = 12;
    return true;
}
bool gd_item_row_slot(const Entry& e, uint32_t loca, GdValueSlot* out, std::string* why) {
    uintptr_t data = 0;
    uint32_t n = 0;
    if (!fake_list(e.addr + kRowsAt, &data, &n)) return *why = "the item's tooltip rows are not readable", false;
    for (uint32_t i = 0; i < n; ++i) {
        uint32_t id = 0;
        std::memcpy(&id, reinterpret_cast<const void*>(data + i * kRowSize), 4);
        if (id != loca) continue;
        out->addr = data + i * kRowSize + 8, out->kind = 1000, out->id = e.id, out->field = 41 + static_cast<int32_t>(i), out->tip = 0;
        out->f = Field{}, out->f.bytes = 4, out->f.vt = KILN_CV_INT, out->f.is_signed = true, out->f.writable = true;
        return true;
    }
    out->absent = true;
    return *why = "the item has no such tooltip row", false;
}
bool gd_item_config_add(const Entry& e, const std::string& path, uint32_t, GdConfigAdd* out, std::string* why) {
    const uint32_t id = path.size() > 13 ? static_cast<uint32_t>(std::stoul(path.substr(path.rfind('.') + 1), nullptr, 16)) : 0;
    const auto ex = kFakeExemplars.find(id);
    if (ex == kFakeExemplars.end()) return *why = "the config is not set anywhere in the game data", false;
    const uintptr_t header = e.addr + (ex->second.scaled ? kCfgScaled : kCfgSimple);
    uintptr_t& el = g_fake_added[{header, id}];
    if (!el) {
        el = reinterpret_cast<uintptr_t>(near_alloc(header, 0x20));
        std::memset(reinterpret_cast<void*>(el), 0, 0x20);
        std::memcpy(reinterpret_cast<void*>(el), &id, 4);
        std::memcpy(reinterpret_cast<void*>(el + 8), &ex->second.format, 1);
    }
    ++g_config_adds;
    out->kind = 1000, out->id = e.id, out->header = header, out->header_field = 30, out->element = el, out->hash = ex->second.hash, out->size = 0x20;
    out->value = Field{}, out->value.bytes = ex->second.vt == KILN_CV_GUID ? 16 : ex->second.vt == KILN_CV_TIME ? 8 : 4;
    out->value.vt = ex->second.vt, out->value.is_signed = true, out->value.writable = true, out->value.ref = ex->second.vt == KILN_CV_GUID;
    out->value_addr = el + 0x10, out->value_field = 31, out->format = ex->second.format;
    return true;
}
// dev.32: a made-up kiln.gamedata world for the creatures, arsenals and perks registries (registry_gd_live_test.cpp fills it):
// entries by GUID, value slots by (entry id, path), the paths an entry lacks (a component it has none of), a perk's one value.
struct GdSectionFake {
    std::map<std::string, Entry> entries;                         // lower-case GUID -> the entry
    std::map<std::pair<uint32_t, std::string>, GdValueSlot> slots; // (entry id, path) -> its slot
    std::set<std::pair<uint32_t, std::string>> absent;             // (entry id, path): the entry has none of it
    std::map<uint32_t, std::string> shown;                         // entry id -> its one value's path, or "none" / "several"
    std::map<std::pair<uint32_t, std::string>, uint32_t> lists;    // (entry id, list path) -> its length
    // eventTime (gd_event_slots): (entry id, the selector's type) -> the moment's events, the first first
    std::map<std::pair<uint32_t, std::string>, std::vector<GdValueSlot>> events;
};
std::map<uint32_t, GdSectionFake> g_gd_sections;  // by section
// gd_value_slot records the game's per-leaf path for gd_export (gamedata_packs.cpp value_slot / SlotInfo).
std::map<uintptr_t, std::string> g_gd_slot_paths;
#ifdef KILN_REGISTRY_SYNC_GAMEDATA
bool sync_real_gd_section_entry(uint32_t, const std::string&, uint32_t, Entry*);
bool sync_real_gd_value_slot(uint32_t, const Entry&, const std::string&, GdValueSlot*, std::string*);
bool sync_real_gd_list_size(uint32_t, const Entry&, const std::string&, uint32_t*, std::string*);
#endif
bool gd_section_entry(uint32_t section, const std::string& guid, uint32_t num, Entry* out) {
#ifdef KILN_REGISTRY_SYNC_GAMEDATA
    if (section == KILN_GD_BALANCE) return sync_real_gd_section_entry(section, guid, num, out);
#endif
    const auto s = g_gd_sections.find(section);
    if (s == g_gd_sections.end()) return false;
    for (const auto& [g, e] : s->second.entries)
        if (guid.empty() ? (num && e.id == num) : g == guid) return *out = e, true;
    return false;
}
bool gd_value_slot(uint32_t section, const Entry& e, const std::string& path, GdValueSlot* out, std::string* why) {
#ifdef KILN_REGISTRY_SYNC_GAMEDATA
    if (section == KILN_GD_BALANCE) return sync_real_gd_value_slot(section, e, path, out, why);
#endif
    GdSectionFake& f = g_gd_sections[section];
    if (f.absent.count({e.id, path})) return out->absent = true, *why = "no component " + path, false;
    const auto it = f.slots.find({e.id, path});
    if (it == f.slots.end()) return *why = "the template has no member " + path, false;
    g_gd_slot_paths[it->second.addr] = path;
    return *out = it->second, true;
}
bool gd_shown_config(uint32_t section, const Entry& e, const std::string& configs, std::string* path, std::string* why) {
    const auto it = g_gd_sections[section].shown.find(e.id);
    if (it == g_gd_sections[section].shown.end()) return *why = "the perk has no " + configs, false;
    if (it->second == "none" || it->second == "several") return *why = it->second, false;
    return *path = it->second, true;
}
bool gd_list_size(uint32_t section, const Entry& e, const std::string& path, uint32_t* n, std::string* why) {
#ifdef KILN_REGISTRY_SYNC_GAMEDATA
    if (section == KILN_GD_BALANCE) return sync_real_gd_list_size(section, e, path, n, why);
#endif
    const auto it = g_gd_sections[section].lists.find({e.id, path});
    if (it == g_gd_sections[section].lists.end()) return *why = "the arsenal has no member " + path, false;
    return *n = it->second, true;
}
bool gd_event_slots(uint32_t section, const Entry& e, const std::string& path, std::vector<GdValueSlot>* out, std::string* why) {
    out->clear();
    const size_t open = path.rfind('['), hash = path.rfind("#0]");
    if (open == std::string::npos || hash == std::string::npos || hash < open) return *why = path + " names no first event of a kind", false;
    const auto it = g_gd_sections[section].events.find({e.id, path.substr(open + 1, hash - open - 1)});
    if (it == g_gd_sections[section].events.end() || it->second.empty()) return *why = "none", false;
    return *out = it->second, true;
}
// dev.32 reg-abilities 2a: all events of a kind in game order, with each requested leaf below the event.
bool gd_variant_slots(uint32_t section, const Entry& e, const std::string& list, const std::string& type,
                      const std::vector<std::string>& paths, std::vector<std::vector<GdValueSlot>>* out, std::string* why) {
    out->clear();
    const auto n = g_gd_sections[section].lists.find({e.id, list + "[" + type + "#*]"});
    if (n == g_gd_sections[section].lists.end()) return *why = "no such variant list", false;
    for (uint32_t i = 0; i < n->second; ++i) {
        std::vector<GdValueSlot> el;
        for (const std::string& path : paths) {
            GdValueSlot s;
            if (!gd_value_slot(section, e, list + "[" + type + "#" + std::to_string(i) + "]." + path, &s, why) && !s.absent) return false;
            el.push_back(s);
        }
        out->push_back(std::move(el));
    }
    return true;
}
int g_gd_written = 0;  // gd_section_written calls: kiln.gamedata is told after every flush
void gd_section_written() { ++g_gd_written; }
#if KC_GAMEDATA
// Reflection/path metadata is synthetic; effective-change detection in store.cpp and the internal table dispatch are real.
bool gd_balance_progression_field(int32_t field) {
    for (const auto& [key, slot] : g_gd_sections[KILN_GD_BALANCE].slots)
        if (slot.field == field) return kiln::progression::balance_cache_field(key.second);
    return false;
}
void gd_section_written(uint32_t section) {
    if (section == KILN_GD_BALANCE) kiln::progression::notify_balance_changed(g_api);
}
bool gd_balance_items_field(int32_t field) {
    for (const auto& [key, slot] : g_gd_sections[KILN_GD_BALANCE].slots)
        if (slot.field == field) return kitems::internal::balance_durability_field(key.second);
    return false;
}
void gd_balance_items_written() { kitems::internal::notify_balance_changed(g_api); }
std::string gd_slot_what(const Slot& s, std::string* field) {
    *field = std::to_string(s.field);
    return "synthetic gamedata " + std::to_string(s.id) + "." + *field;
}
std::string gd_layer_value(const Slot&, const uint8_t*) { return "synthetic gamedata value"; }
#endif
// The made-up skill tree (dev.32): two nodes' costs (u16) where kiln.gamedata's skills section has them, the regmap row's "costs",
// in the gamedata-section fake above (the one writer, R2a's): skill nodes have no GUID, so they are found by their 32-bit id.
constexpr uint32_t SKILL_NODE = 0x4475e8dd, ROOT_NODE = 0x8efcc472;
constexpr size_t SKILL_AT = 0x50000, ROOT_AT = 0x50100;
constexpr uint32_t SKILLS_KIND = 16 + KILN_GD_SKILLS;  // GD_KIND_BASE + the section: kiln.gamedata's store kind of a skills slot
void skill_tree() {
    GdSectionFake& S = g_gd_sections[KILN_GD_SKILLS];
    S = GdSectionFake{};
    for (const auto& [id, at] : {std::pair{SKILL_NODE, SKILL_AT}, std::pair{ROOT_NODE, ROOT_AT}}) {
        char key[24];
        std::snprintf(key, sizeof key, "node:%08x", static_cast<unsigned>(id));
        Entry e;
        e.id = id, e.name = key, e.addr = A(at);
        S.entries[key] = e;
        GdValueSlot s;
        s.addr = A(at), s.kind = SKILLS_KIND, s.id = id, s.field = 1, s.tip = 0;
        s.f.path = "costs", s.f.offset = 0, s.f.bytes = 2, s.f.vt = KILN_CV_INT, s.f.is_signed = false, s.f.writable = true;
        S.slots[{id, "costs"}] = s;
    }
}
const registry::Schema& registry_schema() {
    static const registry::Schema s = registry::generated_schema();
    return s;
}
std::vector<RegistrySection> registry_sections(const std::vector<PackFile>& files, const registry::Schema& schema) {
    std::vector<RegistrySection> out;
    for (const PackFile& f : files) {
        const registry::json doc = registry::json::parse(g_files[f.rel], nullptr, false, true);
        if (doc.is_discarded() || !doc.contains("registry")) continue;
        RegistrySection s;
        s.mod = f.mod, s.version = f.version, s.rel = f.rel, s.source = f.rel.substr(f.rel.find("/content/") + 1);
        s.hash = std::hash<std::string>{}(doc["registry"].dump());
        registry::lower_section(doc["registry"], f.mod, f.version, s.source, schema, &s.batches, &s.refused, &s.error);
        out.push_back(std::move(s));
    }
    return out;
}

void apply_registry_files(const std::vector<PackFile>& files) {
    const auto schema = registry_live_schema();
    const auto sections = registry_sections(files, *schema);
    {
        std::lock_guard lock(store_mutex());
        registry_live_apply(sections, schema.get());
    }
    registry_live_publish();
}
}  // namespace kc

namespace {
using namespace kc;
int checks = 0;
void check(bool yes, const std::string& name) {
    if (!yes) throw std::runtime_error(name);
    ++checks;
}

constexpr KilnOwner PACK = 11, CODE = 44;
constexpr uint64_t kPackSeq = (1ull << 44) | (1ull << 32) | 1;
const uint8_t G1[16] = {1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1}, G2[16] = {2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2},
              G3[16] = {3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3}, G4[16] = {4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4};
const uint8_t P1[16] = {9, 1, 9, 1, 9, 1, 9, 1, 9, 1, 9, 1, 9, 1, 9, 1}, P2[16] = {9, 2, 9, 2, 9, 2, 9, 2, 9, 2, 9, 2, 9, 2, 9, 2};
constexpr uint32_t WOOD = 0x111, SWORD = 0x222, PLANK = 0x333, STONE = 0x555;
constexpr size_t WOOD_AT = 0x10000, SWORD_AT = 0x10100, STONE_AT = 0x10200, PLANK_AT = 0x20000;

template <class T>
T at(size_t off) {
    T v{};
    std::memcpy(&v, g_arena + off, sizeof v);
    return v;
}
template <class T>
void mem(size_t off, T v) {
    std::memcpy(g_arena + off, &v, sizeof v);
}

Field fld(const char* path, uint32_t off, uint8_t bytes, uint8_t vt, bool f64 = false) {
    Field f;
    f.path = path, f.offset = off, f.bytes = bytes, f.vt = vt, f.f64 = f64, f.writable = true;
    return f;
}
void add_field(Schema& s, Field f) {
    s.by_path[f.path] = static_cast<uint32_t>(s.fields.size());
    s.by_lower[lower(f.path)] = static_cast<uint32_t>(s.fields.size());
    s.fields.push_back(std::move(f));
}
void add_entry(Registry& r, uint32_t id, const char* name, size_t at_off, const uint8_t g[16]) {
    Entry e;
    e.id = id, e.name = name, e.addr = A(at_off);
    std::memcpy(e.guid, g, 16);
    r.by_id[id] = static_cast<uint32_t>(r.entries.size());
    r.entries.push_back(e);
}

std::shared_ptr<registry::map::RegMap> g_regmap;
registry::Result g_last_report;
int g_reports = 0;
std::function<std::string(KilnOwner)> g_owner_name;  // stage(): RegistryLive::owner_name (the core's id of an owner)
std::vector<registry::RuntimeWrite> g_runtime;      // stage(): RegistryLive::runtime_writes (kiln.assets' records, placed)
int g_runtime_asked = 0;                            // how often the live back-end asked for them
std::function<void(RegistryLive&)> g_stage_extra;    // stage(): more base entries, ids and numbers (composed again after it)
std::map<std::string, uint8_t> g_generations;        // stage(): the Gate's generation of each mod (Kiln.Host's order rows)

void world() {
    g_owner_name = {};
    g_runtime.clear();
    g_runtime_asked = 0;
    g_stage_extra = {};
    g_generations.clear();
    g_gd_slot_paths.clear();
    g_write_limits.clear(); g_before_write = {}; g_after_each_write = {}; g_fail_addrs.clear(); g_integer_impacts.clear();
    g_fake_added.clear(), g_config_adds = 0, g_item_slot_hook = {}, g_walk_drop_hook = {}, g_walk_drop_calls = 0;
    g.list_copies.clear(), g.row_cells.clear(), g.row_lists.clear();  // attr-gear R1: the made-up memory starts over below
    g_registry_type_size = [](const char* q) -> uint32_t { return std::string(q) == "keen::KnowledgeQueryData" ? 12u : 0u; };
    std::string e;
    store_reset(false, &e);
    std::memset(g_arena, 0, sizeof g_arena);
    g_near = 1 << 19;
    for (Registry& r : g_regs) r = Registry{};
    Registry& I = g_regs[KILN_CONTENT_ITEMS];
    I.kind = KILN_CONTENT_ITEMS, I.label = "items", I.available = true;
    add_field(I.schema, fld("maxStackSize", 0x00, 4, KILN_CV_INT));
    Field rar = fld("rarity", 0x04, 4, KILN_CV_INT);
    rar.enum_kind = KILN_CONTENT_ENUM;
    rar.en = std::make_shared<EnumInfo>();
    rar.en->values = {{"Common", 0}, {"Uncommon", 1}, {"Rare", 2}, {"Epic", 3}, {"Legendary", 4}};
    add_field(I.schema, rar);
    add_field(I.schema, fld("damageSetup.dmgMod", 0x08, 4, KILN_CV_FLOAT));
    add_field(I.schema, fld("damageSetup.speedMod", 0x0C, 4, KILN_CV_FLOAT));
    add_field(I.schema, fld("armorSetup.distribution.physical", 0x90, 4, KILN_CV_FLOAT));
    Field socket = fld("gemSlotOverride", 0x98, 1, KILN_CV_BOOL); socket.type_name = "keen::GemSlotOverride";
    add_field(I.schema, socket); // refl.cpp single_scalar flattens {isSet} to the parent path
    add_field(I.schema, fld("itemLevelRange.minLevel", 0x10, 4, KILN_CV_INT));
    add_field(I.schema, fld("equipment.placedEntityLocalSpawnVelocity.z", 0xf0, 4, KILN_CV_FLOAT));  // attr-gear: launch.speed, arrowSpeed
    add_field(I.schema, fld("itemLevelRange.maxLevel", 0x14, 4, KILN_CV_INT));
    for (int i = 0; i < 5; ++i) {
        Field pr = fld(("perkReferences[" + std::to_string(i) + "]").c_str(), 0x30 + 16 * i, 16, KILN_CV_GUID);
        pr.ref = true;
        add_field(I.schema, pr);
        add_field(I.schema, fld(("perkIds[" + std::to_string(i) + "]").c_str(), 0x80 + 4 * i, 4, KILN_CV_INT));
    }
    add_entry(I, WOOD, "Material_T1_Wood_Logs", WOOD_AT, G1);
    add_entry(I, SWORD, "Sword_T2", SWORD_AT, G2);
    add_entry(I, STONE, "Material_Stone", STONE_AT, G4);
    mem<uint32_t>(WOOD_AT, 10);
    std::memcpy(g_arena + WOOD_AT + 0x30, P1, 16), mem<uint32_t>(WOOD_AT + 0x80, 0x901);  // perk slot 0: perk_a
    mem<float>(SWORD_AT + 0x40, 10.0f), mem<int32_t>(SWORD_AT + 0x44, 10);            // ManaCost 10, its tooltip 10
    mem<float>(SWORD_AT + 0x48, 10.0f), mem<int32_t>(SWORD_AT + 0x4C, 10);            // StaminaCost 10, its tooltip 10
    Registry& L = g_regs[KILN_CONTENT_LOOT];
    L.kind = KILN_CONTENT_LOOT, L.label = "loot", L.available = true;
    add_field(L.schema, fld("stackSizeMin", 0x00, 4, KILN_CV_INT));
    add_field(L.schema, fld("stackSizeMax", 0x04, 4, KILN_CV_INT));
    // the game's LootableItemInfo: a Bitmask8<ItemRarity>, the fixed rarity's switch and the fixed rarity (an enum)
    Field mask = fld("rarities", 0x08, 1, KILN_CV_INT);
    mask.enum_kind = KILN_CONTENT_FLAGS;
    mask.en = rar.en;
    add_field(L.schema, mask);
    add_field(L.schema, fld("useUiRarity", 0x09, 1, KILN_CV_BOOL));
    Field fixed = fld("uiRarity", 0x0A, 1, KILN_CV_INT);
    fixed.enum_kind = KILN_CONTENT_ENUM;
    fixed.en = rar.en;
    add_field(L.schema, fixed);
    add_entry(L, WOOD, "Material_T1_Wood_Logs", 0x40000, G1);
    mem<uint32_t>(0x40000, 1), mem<uint32_t>(0x40004, 5);
    mem<uint8_t>(0x40008, 0x07), mem<uint8_t>(0x40009, 0), mem<uint8_t>(0x4000A, 2);  // common, uncommon, rare; no fixed rarity (rare below)
    mem<uint32_t>(STONE_AT, 50);
    mem<float>(SWORD_AT + 0x08, 1.0f), mem<float>(SWORD_AT + 0x0C, 1.0f), mem<uint32_t>(SWORD_AT + 0x10, 10), mem<uint32_t>(SWORD_AT + 0x14, 15);
    mem<float>(SWORD_AT + 0x90, 1.0f);
    Registry& R = g_regs[KILN_CONTENT_RECIPES];
    R.kind = KILN_CONTENT_RECIPES, R.label = "recipes", R.available = true;
    add_field(R.schema, fld("craftingDuration", 0x00, 8, KILN_CV_TIME));
    R.schema.special["knowledgeRequirement"] = 0x50;
    add_entry(R, PLANK, "Plank_Recipe", PLANK_AT, G3);
    mem<uint32_t>(PLANK_AT + 0x50, 0x12345678), mem<uint32_t>(PLANK_AT + 0x58, 7);  // a knowledge requirement
    RL.input = 0x40, RL.output = 0x48;
    mem<int64_t>(PLANK_AT, 3'000'000'000ll);  // 3 s
    // inputs: 2 wood (one stack of 48 bytes at +0x100), outputs: 1 sword
    const size_t in_list = PLANK_AT + 0x100, out_list = PLANK_AT + 0x200;
    mem<int32_t>(PLANK_AT + 0x40, static_cast<int32_t>(in_list - (PLANK_AT + 0x40))), mem<uint32_t>(PLANK_AT + 0x44, 1);
    std::memcpy(g_arena + in_list + RL.in_item_ref, G1, 16), mem<uint32_t>(in_list + RL.in_item, WOOD), mem<uint32_t>(in_list + RL.in_count, 2);
    mem<int32_t>(PLANK_AT + 0x48, static_cast<int32_t>(out_list - (PLANK_AT + 0x48))), mem<uint32_t>(PLANK_AT + 0x4C, 1);
    std::memcpy(g_arena + out_list + RL.out_item_ref, G2, 16), mem<uint32_t>(out_list + RL.out_item, SWORD), mem<uint32_t>(out_list + RL.out_count, 1);
    Registry& D = g_regs[KILN_CONTENT_DROPS];
    D.kind = KILN_CONTENT_DROPS, D.label = "drops", D.available = true;
    add_field(D.schema, fld("countMin", 0x14, 4, KILN_CV_INT));
    add_field(D.schema, fld("countMax", 0x18, 4, KILN_CV_INT));
    add_field(D.schema, fld("spawnProbability", 0x1C, 4, KILN_CV_FLOAT));
    add_field(D.schema, fld("weight", 0x20, 4, KILN_CV_FLOAT));
    for (size_t s : {size_t(0x31000), size_t(0x31040)}) {
        mem<uint32_t>(s + 0x10, WOOD), mem<uint32_t>(s + 0x14, 1), mem<uint32_t>(s + 0x18, 3), mem<float>(s + 0x1C, 0.5f), mem<float>(s + 0x20, 1.0f);
    }
    mem<uint16_t>(SKILL_AT, 3), mem<uint16_t>(ROOT_AT, 1);  // the skill nodes' costs
    skill_tree();
    // attr-gear R1: the wood's own configs (one, 0xc0ffee01 = 7, in its simple list) and tooltip rows (one, 0x00aaaa01 = 7)
    const size_t own_el = 0x5E000, entries = 0x5E040, rows = 0x5E100;
    mem<uint32_t>(own_el, 0xc0ffee01), mem<int32_t>(own_el + 0x10, 7);
    mem<uint32_t>(entries, 0xE5E1), mem<int32_t>(entries + 4, static_cast<int32_t>(own_el - (entries + 4))), mem<uint32_t>(entries + 8, 0x20);
    mem<int32_t>(WOOD_AT + kCfgSimple, static_cast<int32_t>(entries - (WOOD_AT + kCfgSimple))), mem<uint32_t>(WOOD_AT + kCfgSimple + 4, 1);
    mem<uint32_t>(rows, 0x00aaaa01), mem<int32_t>(rows + 8, 7), mem<uint8_t>(rows + 12, 1);
    mem<int32_t>(WOOD_AT + kRowsAt, static_cast<int32_t>(rows - (WOOD_AT + kRowsAt))), mem<uint32_t>(WOOD_AT + kRowsAt + 4, 1);
}
void add_drop_table() { add_entry(g_regs[KILN_CONTENT_DROPS], 0x444, "DT_Wolf", 0x30000, G3); }

registry::BaseModel base() {
    registry::BaseModel b;
    auto& items = b.registries["items"];
    registry::BaseModel::Entry w;
    w.id = "game:material_t1_wood_logs";
    w.fields["maxStack"] = registry::Value::integer(10);
    w.fields["socket"] = registry::Value::boolean(false);
    w.fields["rarity"] = registry::Value::text("common");
    w.fields["perks"] = registry::Value::of_list({registry::Value::text("game:perk_a")});
    items.push_back(w);
    registry::BaseModel::Entry s;
    s.id = "game:sword_t2";
    double power = 0;
    registry::formulas::read("gear.power", {1.0, 1.0, 10}, registry::formulas::constants_of({}), &power);
    s.fields["power"] = registry::Value::integer(std::llround(power));
    s.fields["armor.physical"] = registry::Value::integer(
        registry::formulas::armor_read(1, 10, registry::formulas::constants_of({})));
    s.fields["maxStack"] = registry::Value::integer(1);
    s.fields["manaCost"] = registry::Value::number(10);
    s.fields["staminaCost"] = registry::Value::number(10);
    // dev.32 J1c: the sword's gem and food configs (gd_item_config_slot above)
    s.fields["gem.damage"] = registry::Value::number(8), s.fields["gem.debuffDuration"] = registry::Value::number(6);
    s.fields["buff.duration"] = registry::Value::number(600);
    items.push_back(s);
    registry::BaseModel::Entry st;
    st.id = "game:material_stone";
    st.fields["maxStack"] = registry::Value::integer(50);
    items.push_back(st);
    registry::BaseModel::Entry rc;
    rc.id = "game:plank_recipe";
    rc.fields["duration"] = registry::Value::number(3);
    rc.fields["unlock"] = registry::Value::text("game");
    auto stru = [](std::vector<std::pair<std::string, registry::Value>> kv) {
        registry::Value x;
        x.kind = registry::Value::Struct;
        std::sort(kv.begin(), kv.end(), [](auto& a, auto& b) { return a.first < b.first; });
        for (auto& [k, v] : kv) x.keys.push_back(k), x.list.push_back(v);
        return x;
    };
    rc.fields["inputs"] = registry::Value::of_list({stru({{"count", registry::Value::integer(2)}, {"item", registry::Value::text("game:material_t1_wood_logs")}})});
    rc.fields["outputs"] = registry::Value::of_list({stru({{"count", registry::Value::integer(1)}, {"item", registry::Value::text("game:sword_t2")}})});
    b.registries["recipes"].push_back(rc);
    registry::BaseModel::Entry dt;
    dt.id = "game:dt_wolf";
    std::vector<registry::Value> st2;
    for (int i = 0; i < 2; ++i)
        st2.push_back(stru({{"chance", registry::Value::number(0.5)}, {"count.max", registry::Value::integer(3)}, {"count.min", registry::Value::integer(1)},
                            {"item", registry::Value::text("game:material_t1_wood_logs")}, {"weight", registry::Value::number(1)}}));
    dt.fields["entries"] = registry::Value::of_list(st2);
    b.registries["drops"].push_back(dt);
    registry::BaseModel::Entry lt;
    lt.id = "game:material_t1_wood_logs";
    lt.fields["stack.min"] = registry::Value::integer(1);
    lt.fields["stack.max"] = registry::Value::integer(5);
    lt.fields["rarities"] = registry::Value::of_list({registry::Value::text("common"), registry::Value::text("uncommon"), registry::Value::text("rare")});
    lt.fields["fixedRarity"] = registry::Value::text("none");
    b.registries["loot"].push_back(lt);
    for (const auto& [id, cost] : std::vector<std::pair<const char*, int>>{{"game:skill_4475e8dd", 3}, {"game:skill_8efcc472", 1}}) {
        registry::BaseModel::Entry node;
        node.id = id;
        node.fields["cost"] = registry::Value::integer(cost);
        b.registries["skills"].push_back(node);
    }
    registry::BaseModel::Entry bal;  // a restart field's entry (the boot back-end's): a reload changes it at the next start
    bal.id = "game:balance";
    bal.fields["levelCap"] = registry::Value::integer(25);
    b.registries["balance"].push_back(bal);
    return b;
}

std::vector<PackFile> files_of(const std::vector<std::pair<std::string, std::string>>& mods_files) {
    std::vector<PackFile> out;
    for (auto& [mod, rel] : mods_files) {
        PackFile f;
        f.mod = mod, f.rel = rel, f.version = "1.0.0";
        out.push_back(f);
    }
    return out;
}

// What S11 does at resources-ready: lower the sections, compose, install.
void stage(const std::vector<PackFile>& files, const std::vector<registry::Batch>& code = {}, const std::string& rollback = "",
           const std::vector<std::string>& left_out = {}, const std::vector<registry::OldWrite>& old = {}) {
    const registry::Schema& sc = registry_schema();
    std::vector<registry::ModInput> mods;
    for (const RegistrySection& s : registry_sections(files, sc)) {
        auto it = std::find_if(mods.begin(), mods.end(), [&](const registry::ModInput& m) { return m.id == s.mod; });
        if (it == mods.end()) mods.push_back({}), it = mods.end() - 1, it->id = s.mod;
        for (auto& b : s.batches) it->batches.push_back(b);
        for (auto& r : s.refused) it->refused.push_back(r);
    }
    // Runner hands over data first, queued code next, and recorded callback turns last.
    for (const auto& batch : code) {
        auto it = std::find_if(mods.begin(), mods.end(), [&](const auto& m) { return m.id == batch.mod; });
        if (it == mods.end()) mods.push_back({}), it = mods.end() - 1, it->id = batch.mod;
        it->batches.push_back(batch);
    }
    for (auto& m : mods) m.generation = g_generations.count(m.id) ? g_generations.at(m.id) : 0;
    RegistryLive in;
    in.generations = g_generations;
    in.schema = std::make_shared<const registry::Schema>(sc);
    in.on_world_thread = [](uint32_t) { return true; };
    in.regmap = g_regmap;
    in.base = base();
    in.mods = mods;
    in.old = old;
    in.result = registry::compose(sc, in.base, old, mods);
    in.ids = {{"items|game:material_t1_wood_logs", guid_text(G1)}, {"items|game:sword_t2", guid_text(G2)}, {"items|game:material_stone", guid_text(G4)},
              {"recipes|game:plank_recipe", guid_text(G3)}, {"drops|game:dt_wolf", guid_text(G3)},
              {"loot|game:material_t1_wood_logs", guid_text(G1)}, {"perks|game:perk_a", guid_text(P1)}, {"perks|game:perk_b", guid_text(P2)}};
    in.nums = {{"items|game:material_t1_wood_logs", WOOD}, {"items|game:sword_t2", SWORD}, {"items|game:material_stone", STONE},
               {"recipes|game:plank_recipe", PLANK}, {"drops|game:dt_wolf", 0x444},
               {"loot|game:material_t1_wood_logs", WOOD}, {"perks|game:perk_a", 0x901}, {"perks|game:perk_b", 0x902},
               {"skills|game:skill_4475e8dd", SKILL_NODE}, {"skills|game:skill_8efcc472", ROOT_NODE}};
    if (g_stage_extra) {
        g_stage_extra(in);
        in.result = registry::compose(sc, in.base, old, mods);
    }
    in.decoded.insert({"skills.cost", "items.socket", "items.perks", "items.manaCost", "items.staminaCost", "items.gem.damage", "items.gem.debuffDuration", "items.buff.duration", "recipes.unlock", "loot.stack.max", "loot.rarities", "loot.fixedRarity", "items.maxStack", "items.rarity", "items.power", "recipes.duration", "recipes.inputs", "recipes.outputs", "drops.entries",
                       "items.bonus.health", "items.bonus.mana", "items.configs", "items.overcharge", "items.drawTime", "items.chargeTime",
                       "items.fireTime", "items.parryPower", "items.attackSpeedShown", "items.attackSpeed", "items.launch.speed", "items.arrowSpeed"});
    in.report = [](const registry::Result& r, bool) {
        g_last_report = r;
        ++g_reports;
    };
    // the restart fields as the boot back-end wrote them at the start (stage.cpp hands these over): a reload changes them
    // only at the next start
    for (const auto& [ref, field] : in.result.fields) {
        const registry::RegistrySpec* rs = sc.registry(ref.registry);
        const registry::FieldSpec* sp = registry::is_raw_field(ref.field) ? field.raw_spec.get() : rs ? rs->field(ref.field) : nullptr;
        if (sp && sp->applies == registry::Applies::Restart) in.boot_fields[ref] = field;
    }
    in.rollback = rollback, in.left_out = left_out;  // a rolled-back start (stage.h LiveHandoff::rollback, left_out)
    in.owner_name = g_owner_name;
    in.runtime_writes = [] {
        ++g_runtime_asked;
        return g_runtime;
    };
    registry_live_install(std::move(in));
}

bool reported(const std::string& needle) {
    for (const registry::Refusal& r : g_last_report.refused)
        if (r.reason.find(needle) != std::string::npos) return true;
    return false;
}

void put_pack(size_t off, uint32_t v) {
    uint8_t b[4];
    std::memcpy(b, &v, 4);
    set_owner_label(PACK, "pack oldstacks");
    store_put(PACK, kPackSeq, KILN_CONTENT_ITEMS, WOOD, 0, -1, A(off), 4, b, "oldstacks: content/a.json");
}

registry::json json_field(const registry::FieldRef& ref) {
    const auto doc = registry::report_json(registry_schema(), g_last_report, {});
    for (const auto& row : doc.at("fields"))
        if (row.at("registry") == ref.registry && row.at("id") == ref.id && row.at("field") == ref.field) return row;
    throw std::runtime_error("missing report row for " + ref.text());
}

bool conflict(const registry::FieldRef& ref, registry::LineKind kind, const std::string& pack) {
    return std::any_of(g_last_report.lines.begin(), g_last_report.lines.end(), [&](const registry::Line& line) {
        return line.field == ref && line.kind == kind && line.winner == "m" && line.loser == pack;
    });
}

void callback_order_survives_reloads() {
    for (bool queued : {false, true}) {
        world();
        g_files = {{"a/content/a.json", R"({"registry":{"alter":[{"registry":"items","select":"game:material_t1_wood_logs","field":"maxStack","op":{"mul":4}}]}})"},
                   {"b/content/b.json", R"({"registry":{"alter":[{"registry":"items","select":"game:material_stone","field":"maxStack","op":{"mul":2}}]}})"}};
        const auto files = files_of({{"a", "a/content/a.json"}, {"b", "b/content/b.json"}});
        std::vector<registry::Batch> code;
        auto record = [&](const char* op, const char* source) {
            registry::Batch batch; std::vector<registry::Refusal> refused; std::string why;
            const std::string ir = std::string(R"({"ir":1,"mod":"a","stage":"alter","edits":[{"registry":"items","select":"game:material_t1_wood_logs","field":"maxStack","op":)") + op + "}]}";
            check(registry::parse_batch(ir, registry_schema(), &batch, &refused, &why) && refused.empty(), "parse recorded code batch");
            batch.source = source; code.push_back(std::move(batch));
        };
        if (queued) record(R"({"mul":2})", "code:a");
        record(R"({"add":5})", "code");
        stage(files, code); apply_registry_files(files);
        const uint32_t factor = queued ? 2 : 1;
        check(at<uint32_t>(WOOD_AT) == 40 * factor + 5, "start applies data, queued code, then the callback");
        g_files["b/content/b.json"] = R"({"registry":{"alter":[{"registry":"items","select":"game:material_stone","field":"maxStack","op":{"mul":3}}]}})";
        apply_registry_files(files);
        check(at<uint32_t>(WOOD_AT) == 40 * factor + 5, "an unrelated section reload keeps data before recorded code");
        g_files["a/content/a.json"] = R"({"registry":{"alter":[{"registry":"items","select":"game:material_t1_wood_logs","field":"maxStack","op":{"mul":6}}]}})";
        apply_registry_files(files);
        check(at<uint32_t>(WOOD_AT) == 60 * factor + 5, "a same-mod reload also keeps the callback last, exactly once");
        g_files["a/content/a.json"] = "{}"; apply_registry_files(files);
        check(at<uint32_t>(WOOD_AT) == 10 * factor + 5, "removing data leaves queued code and the callback exactly once");
        registry_live_owner_gone(77); registry_live_publish();
        check(at<uint32_t>(WOOD_AT) == 10 * factor + 5, "owner retirement does not discard already-taken start edits");
    }
}

void live_recipe_report() {
    world();
    g_files = {{"m/content/a.json", R"({"registry": {"alter": [
        {"registry": "recipes", "select": {"id": "game:plank_recipe"}, "field": "inputs[0].count", "op": {"add": 1}},
        {"registry": "recipes", "select": {"id": "game:plank_recipe"}, "field": "outputs", "list": {"replace": [{"item": "game:sword_t2", "count": 3}]}}
    ]}})"}};
    const auto files = files_of({{"m", "m/content/a.json"}});
    stage(files);
    const Entry& recipe = *reg(KILN_CONTENT_RECIPES).get(PLANK);
    const std::string source = "oldrecipes: content/a.json";
    set_owner_label(PACK, "pack oldrecipes");
    auto pack_lists = [&](uint32_t count) {
        std::string why;
        KilnContentStack input{}, output{};
        input.item = WOOD, input.count = count;
        output.item = SWORD, output.count = 7;
        check(set_recipe_stacks(PACK, kPackSeq, recipe, KILN_CONTENT_INPUTS, {input}, source, &why) == KILN_OK, "old recipe inputs: " + why);
        check(set_recipe_stacks(PACK, kPackSeq, recipe, KILN_CONTENT_OUTPUTS, {output}, source, &why) == KILN_OK, "old recipe outputs: " + why);
    };
    const registry::FieldRef inputs{"recipes", "game:plank_recipe", "inputs"}, outputs{"recipes", "game:plank_recipe", "outputs"};
    pack_lists(5);
    apply_registry_files(files);
    auto row = json_field(inputs);
    check(row["result"].at(0)["count"] == 6, "recipe input report uses the old pack's live count");
    check(row["writers"].size() == 2 && row["writers"][0]["kind"] == "oldPack" &&
              row["writers"][0]["who"] == source && row["writers"][0]["list"]["replace"][0]["count"] == 5 &&
              row["writers"][1]["value"][0]["count"] == 6, "recipe input writers use the live list");
    check(conflict(inputs, registry::LineKind::ComposedOn, source), "recipe input composedOn names the old pack");
    row = json_field(outputs);
    check(row["result"][0]["count"] == 3 && row["writers"][0]["value"][0]["count"] == 7, "recipe output replacement shows both lists");
    check(conflict(outputs, registry::LineKind::Overridden, source), "recipe output overridden names the old pack");
    store_drop_owner(PACK);
    pack_lists(9);
    apply_registry_files(files);
    check(json_field(inputs)["result"][0]["count"] == 10, "recipe input report follows an old pack reload");
    KilnContentStack code{};
    code.item = WOOD, code.count = 12;
    std::string why;
    check(set_recipe_stacks(CODE, next_code_seq(), recipe, KILN_CONTENT_INPUTS, {code}, "code recipe", &why) == KILN_OK,
          "code recipe input writer: " + why);
    apply_registry_files(files);
    row = json_field(inputs);
    check(row["result"][0]["count"] == 12 && row["winner"] == "code recipe" && row["writers"].back()["kind"] == "code" &&
              row["writers"][1]["value"][0]["count"] == 10, "code above the registry wins and both live list values are shown");
    check(!row.contains("resultEntriesLeftOut"), "a short result list has no omission count");
}

void live_formula_report() {
    world();
    g_files = {{"m/content/a.json", R"({"registry": {"alter": [
        {"registry": "items", "select": {"id": "game:sword_t2"}, "field": "power", "op": {"mul": 2}},
        {"registry": "items", "select": {"id": "game:sword_t2"}, "field": "armor.physical", "op": {"add": 4}}
    ]}})"}};
    const auto files = files_of({{"m", "m/content/a.json"}});
    stage(files);
    const std::string source = "oldgear: content/a.json";
    set_owner_label(PACK, "pack oldgear");
    const uint32_t level = 20;
    store_put(PACK, kPackSeq, KILN_CONTENT_ITEMS, SWORD, -1, -1, A(SWORD_AT + 0x10), 4,
              reinterpret_cast<const uint8_t*>(&level), source);
    apply_registry_files(files);
    const auto c = registry::formulas::constants_of({});
    for (const auto& field : {"power", "armor.physical"}) {
        const bool power = std::string(field) == "power";
        const registry::FieldRef ref{"items", "game:sword_t2", field};
        const auto row = json_field(ref);
        const int below = power ? registry::formulas::power_read(1, 1, level, c) : registry::formulas::armor_read(1, level, c);
        const int expected = power ? below * 2 : below + 4;
        check(row["result"] == expected, std::string(field) + " report uses the live formula result");
        const registry::json inputs = power ? registry::json::array({at<float>(SWORD_AT + 8), 1, level})
                                            : registry::json::array({at<float>(SWORD_AT + 0x90), level});
        check(row["formulaInputs"] == inputs, std::string(field) + " report includes the effective inputs");
        check(row["writers"].size() == 2 && row["writers"][0]["who"] == source && row["writers"][0]["value"] == below &&
                  row["writers"][1]["value"] == expected, std::string(field) + " writers use live formula values");
        check(conflict(ref, registry::LineKind::ComposedOn, source), std::string(field) + " composedOn names the old pack");
    }
}

void report_caps_lists() {
    registry::Result result;
    auto& field = result.fields[{"drops", "game:dt_wolf", "entries"}];
    std::vector<registry::Value> entries;
    for (int i = 0; i < 70; ++i) entries.push_back(registry::Value::integer(i));
    field.base = field.result = registry::Value::of_list(entries);
    auto& writer = field.chain.emplace_back();
    writer.after = field.result;
    writer.list = registry::ListOp::Replace;
    writer.list_values = entries;
    auto& set_writer = field.chain.emplace_back();
    set_writer.after = field.result;
    set_writer.op.set = true;
    set_writer.op.value = field.result;
    const auto doc = registry::report_json(registry_schema(), result, {});
    const auto& row = doc["fields"][0];
    check(row["result"].size() == 64 && row["result"][63] == 63 && row["resultEntriesLeftOut"] == 6,
          "long result list keeps its first 64 entries and counts the rest");
    check(row["base"]["value"].size() == 64 && row["base"]["entriesLeftOut"] == 6, "long base list is capped");
    check(row["writers"][0]["value"].size() == 64 && row["writers"][0]["valueEntriesLeftOut"] == 6, "long writer value is capped");
    check(row["writers"][0]["list"]["replace"].size() == 64 && row["writers"][0]["listEntriesLeftOut"] == 6, "long list operand is capped");
    check(row["writers"][1]["op"].size() == 64 && row["writers"][1]["opEntriesLeftOut"] == 6, "long list passed to op is capped");
}

void overflowing_live_operation_is_refused() {
    for (const auto& [mul, text] : std::vector<std::pair<const char*, const char*>>{
             {"1e18", "more than a whole-number field holds"}, {"1e308", "not a finite number"}}) {
        world();
        // The stage saw zero; the world's actual stack is ten. The edit fits at composition, not over the live value.
        g_stage_extra = [](RegistryLive& in) { in.base.registries["items"][0].fields["maxStack"] = registry::Value::integer(0); };
        g_files = {{"overflow/content/a.json", std::string(R"({"registry":{"alter":[{"registry":"items","select":{"id":"game:material_t1_wood_logs"},"field":"maxStack","op":{"mul":)") +
                     mul + R"(,"add":1}}]}})"}};
        const auto files = files_of({{"overflow", "overflow/content/a.json"}});
        stage(files);
        check(g.in->result.refused.empty(), "the overflow edit fits over the composition base");
        apply_registry_files(files);
        const auto refused = std::find_if(g_last_report.refused.begin(), g_last_report.refused.end(), [&](const auto& r) {
            return r.mod == "overflow" && r.id == "game:material_t1_wood_logs" && r.field == "maxStack" &&
                   r.reason.find(text) != std::string::npos;
        });
        check(refused != g_last_report.refused.end(), std::string("live overflow is refused with its reason: ") + text);
        check(at<uint32_t>(WOOD_AT) == 10, "a refused overflow leaves the live value unchanged");
    }
}

// a relative registry edit over the game's value, over a pack's value, re-evaluated when the pack is applied again
void relative_over_packs_and_reload() {
    world();
    g_files = {{"bigstacks/content/a.json",
                R"({"registry": {"alter": [{"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "maxStack", "op": {"mul": 4}}]}})"}};
    const auto files = files_of({{"bigstacks", "bigstacks/content/a.json"}});
    stage(files);
    apply_registry_files(files);
    check(at<uint32_t>(WOOD_AT) == 40, "x4 over the game's 10: " + std::to_string(at<uint32_t>(WOOD_AT)));
    // world load with an old pack (apply_all_packs: packs first, then the registry)
    put_pack(WOOD_AT, 30);
    apply_registry_files(files);
    check(at<uint32_t>(WOOD_AT) == 120, "x4 over the pack's 30");
    {
        const registry::FieldOutcome& fo = g_last_report.fields.at({"items", "game:material_t1_wood_logs", "maxStack"});
        check(fo.result == registry::Value::integer(120), "registry.json at world load: the live result 120 (" + fo.result.text_of() + ")");
        check(fo.chain.size() == 2 && fo.chain[0].kind == registry::WriterKind::OldPack && fo.chain[0].who == "oldstacks: content/a.json" &&
                  fo.chain[0].after == registry::Value::integer(30),
              "registry.json at world load: the old pack is a writer below the registry");
        bool line = false;
        for (const registry::Line& l : g_last_report.lines)
            line = line || (l.kind == registry::LineKind::ComposedOn && l.winner == "bigstacks" && l.loser == "oldstacks: content/a.json");
        check(line, "registry.json at world load: composedOn names the old pack");
    }
    store_drop_owner(PACK);  // the pack edited: a reload
    put_pack(WOOD_AT, 50);
    apply_registry_files(files);
    check(at<uint32_t>(WOOD_AT) == 200, "x4 over the reloaded pack's 50");
    check(g_reports == 3 && g_last_report.refused.empty(), "registry.json written at every application, nothing refused");
    uint8_t b[4] = {7, 0, 0, 0};
    store_put(CODE, next_code_seq(), KILN_CONTENT_ITEMS, WOOD, 0, -1, A(WOOD_AT), 4, b, "code");
    store_flush(nullptr);
    check(at<uint32_t>(WOOD_AT) == 7, "code wins over the registry");
    const auto cs = store_conflicts();
    bool named = false;
    for (const Conflict& c : cs) named = named || c.loser.find("bigstacks: content/a.json (registry items[game:material_t1_wood_logs].maxStack)") == 0;
    check(named, "conflicts name the registry layer's mod, file and field");
}

// review-registry-r3a (P45): a value the game's enum of this build lacks is refused naming the Kiln field, never the game's name of
// the value (to_game named the game's enum value where it meant the field: "\"legendary\" is not a value of Legendary"). The
// gamedata-section binder (bind_section_scalar: creatures, arsenals, perks, skills) takes enum rows through the same code.
void enum_refusal_names_the_kiln_field() {
    world();
    for (Field& f : g_regs[KILN_CONTENT_ITEMS].schema.fields)
        if (f.path == "rarity") {
            auto en = std::make_shared<EnumInfo>(*f.en);
            std::erase_if(en->values, [](const auto& v) { return v.first == "Legendary"; });  // a build without the value
            f.en = en;
        }
    g_files = {{"m/content/a.json", R"({"registry": {"alter": [
        {"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "rarity", "op": "legendary"}]}})"}};
    const auto files = files_of({{"m", "m/content/a.json"}});
    stage(files);
    apply_registry_files(files);
    std::string reasons;
    for (const registry::Refusal& r : g_last_report.refused) reasons += r.reason + " | ";
    check(at<uint32_t>(WOOD_AT + 4) == 0 && reported("\"legendary\" is not a value of items.rarity on this game build"),
          "refused for the entry, naming the Kiln field: " + reasons);
    check(!reported("Legendary"), "the game's name of the value is not in the refusal: " + reasons);
}

// set values of every live kind: enum (Kiln name -> the game's), time, formula (power), recipe lists, drop-entry leaves
void every_live_kind() {
    world();
    const moved_lists::Recording moved;
    g_files = {{"m/content/a.json", R"({"registry": {"alter": [
        {"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "rarity", "op": "epic"},
        {"registry": "items", "select": {"id": "game:sword_t2"}, "field": "power", "op": {"mul": 2}},
        {"registry": "recipes", "select": {"id": "game:plank_recipe"}, "field": "duration", "op": 5},
        {"registry": "recipes", "select": {"id": "game:plank_recipe"}, "field": "inputs", "list": {"append": [{"item": "game:material_stone", "count": 3}]}},
        {"registry": "recipes", "select": {"id": "game:plank_recipe"}, "field": "outputs[0].count", "op": {"add": 1}},
        {"registry": "drops", "select": {"id": "game:dt_wolf"}, "field": "entries[*].count.max", "op": {"mul": 2}}
    ]}})"}};
    const auto files = files_of({{"m", "m/content/a.json"}});
    stage(files);
    apply_registry_files(files);
    check(at<uint32_t>(WOOD_AT + 4) == 3, "rarity epic -> the game's Epic (3)");
    check(at<int64_t>(PLANK_AT) == 5'000'000'000ll, "duration 5 s");
    const gear::Constants c = registry::formulas::constants_of({});
    double p0 = 0, p1 = 0;
    registry::formulas::read("gear.power", {1.0, 1.0, 10}, c, &p0);
    registry::formulas::read("gear.power", {at<float>(SWORD_AT + 8), at<float>(SWORD_AT + 0x0C), 10}, c, &p1);
    check(std::llround(p1) == 2 * std::llround(p0), "power x2 through the formula: " + std::to_string(p0) + " -> " + std::to_string(p1));
    // inputs: wood x2, stone x3
    const int32_t off = at<int32_t>(PLANK_AT + 0x40);
    const uint32_t n = at<uint32_t>(PLANK_AT + 0x44);
    check(n == 2, "two inputs now");
    check(moved_lists::covered(A(PLANK_AT + 0x40), RL.in_stride), "the new inputs list is noted for the recipe's inputs header (a view reads it)");
    const size_t list = PLANK_AT + 0x40 + off;
    check(at<uint32_t>(list + RL.in_item) == WOOD && at<uint32_t>(list + RL.in_count) == 2, "first input unchanged");
    check(at<uint32_t>(list + RL.in_stride + RL.in_item) == STONE && at<uint32_t>(list + RL.in_stride + RL.in_count) == 3, "stone x3 appended");
    check(std::memcmp(g_arena + list + RL.in_stride + RL.in_item_ref, G4, 16) == 0, "with the stone's GUID");
    const size_t olist = PLANK_AT + 0x48 + at<int32_t>(PLANK_AT + 0x48);
    check(at<uint32_t>(olist + RL.out_count) == 2, "outputs[0].count + 1");
    // the drop table is not loaded yet: its layers wait for it
    check(at<uint32_t>(0x31018) == 3, "no table yet");
    add_drop_table();
    registry_live_table(g_regs[KILN_CONTENT_DROPS].entries[0]);
    store_flush(nullptr);
    check(at<uint32_t>(0x31018) == 6 && at<uint32_t>(0x31058) == 6, "every stack's count.max x2 once the table appears");
    check(at<uint32_t>(0x31014) == 1, "count.min unchanged");
    check(g_last_report.refused.empty(), "nothing refused");
}

// perks (refList: references and ids in step), manaCost (impactConfig, its tooltip follows), unlock ("always" clears the
// knowledge requirement, "game" keeps it), loot stack sizes
void perks_costs_unlock_loot() {
    world();
    g_files = {{"m/content/a.json", R"({"registry": {"alter": [
        {"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "perks", "list": {"append": ["game:perk_b"]}},
        {"registry": "items", "select": {"id": "game:sword_t2"}, "field": "manaCost", "op": {"mul": 1.5}},
        {"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "staminaCost", "op": 3},
        {"registry": "recipes", "select": {"id": "game:plank_recipe"}, "field": "unlock", "op": "always"},
        {"registry": "loot", "select": {"id": "game:material_t1_wood_logs"}, "field": "stack.max", "op": {"mul": 2}}
    ]}})"}};
    const auto files = files_of({{"m", "m/content/a.json"}});
    stage(files);
    // recipes.unlock is a client-only field (side client, joinedClient localOnly): a server leaves it alone ("Unavailable"), so this
    // case runs as a game client, as registry_live_transactions_test's fresh_client_live (items and loot fields apply on both sides)
    auto client = std::make_shared<registry::map::RegMap>(*g.in->regmap);
    client->side = "client";
    g.in->regmap = std::move(client);
    const std::string source = "oldperks: content/a.json";
    set_owner_label(PACK, "pack oldperks");
    const uint8_t empty[16] = {};
    store_put(PACK, kPackSeq, KILN_CONTENT_ITEMS, WOOD, -1, -1, A(WOOD_AT + 0x30), 16, empty, source);
    store_put(PACK, kPackSeq, KILN_CONTENT_ITEMS, WOOD, -1, -1, A(WOOD_AT + 0x40), 16, P1, source);
    apply_registry_files(files);
    for (const auto& r : g_last_report.refused) std::fprintf(stderr, "  refused: %s\n", r.reason.c_str());
    check(std::memcmp(g_arena + WOOD_AT + 0x30, P1, 16) == 0 && at<uint32_t>(WOOD_AT + 0x80) == 0x901, "perk slot 0 kept");
    check(std::memcmp(g_arena + WOOD_AT + 0x40, P2, 16) == 0 && at<uint32_t>(WOOD_AT + 0x84) == 0x902, "perk_b appended into slot 1, its id with it");
    check(at<float>(SWORD_AT + 0x40) == 15.0f, "manaCost x1.5: 15");
    check(at<int32_t>(SWORD_AT + 0x44) == 15, "its tooltip row follows: 15");
    // attr-gear R1: an item without the config gets one where kiln.gamedata can build it; here no game data sets StaminaCost
    check(reported("items[game:material_t1_wood_logs].staminaCost: Kiln cannot add this config to the item"),
          "staminaCost on an item without the config, where Kiln cannot build one: refused alone, loud");
    check(at<uint32_t>(PLANK_AT + 0x50) == 0 && at<uint32_t>(PLANK_AT + 0x58) == 0, "unlock always: the knowledge requirement cleared");
    check(at<uint32_t>(0x40004) == 10, "loot stack.max x2: 10");
    const registry::FieldRef perks{"items", "game:material_t1_wood_logs", "perks"};
    const auto row = json_field(perks);
    check(row["result"] == registry::json::array({"game:perk_a", "game:perk_b"}) &&
              row["writers"].size() == 2 && row["writers"][0]["who"] == source &&
              row["writers"][0]["value"] == registry::json::array({"game:perk_a"}), "perk reference slots report one writer and one list");
    store_drop_owner(PACK);
    // back to the game's: the section removed on a reload
    g_files["m/content/a.json"] = R"({"registry": {"alter": [{"registry": "recipes", "select": {"id": "game:plank_recipe"}, "field": "unlock", "op": "game"}]}})";
    apply_registry_files(files);
    check(at<uint32_t>(PLANK_AT + 0x50) == 0x12345678 && at<uint32_t>(PLANK_AT + 0x58) == 7, "unlock game: the game's requirement again");
    check(std::memcmp(g_arena + WOOD_AT + 0x40, "\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0", 16) == 0 && at<uint32_t>(WOOD_AT + 0x84) == 0, "perk slot 1 back to none");
    check(at<float>(SWORD_AT + 0x40) == 10.0f && at<int32_t>(SWORD_AT + 0x44) == 10, "manaCost and its tooltip back");
    check(at<uint32_t>(0x40004) == 5, "loot back");
}

// dev.32 J1c: an item's impact configs as items fields: a gem's scaled damage (whole-number storage: a fraction refused with
// not_exact, never rounded) and its scaled debuff duration (a time: nanoseconds), a food's buff duration (a time); each one's
// tooltip row follows; an item without the config is refused alone, loud; a revert gives the game's values back
void item_impact_configs() {
    world();
    mem<int32_t>(SWORD_AT + 0xa0, 8), mem<int32_t>(SWORD_AT + 0xa4, 8);                    // damage 8, its tooltip 8
    mem<int64_t>(SWORD_AT + 0xa8, 6'000'000'000ll), mem<int32_t>(SWORD_AT + 0xb0, 6);      // debuff 6 s
    mem<int64_t>(SWORD_AT + 0xb8, 600'000'000'000ll), mem<int32_t>(SWORD_AT + 0xc0, 600);  // buff 600 s
    g_files = {{"m/content/a.json", R"({"registry": {"alter": [
        {"registry": "items", "select": {"id": "game:sword_t2"}, "field": "gem.damage", "op": 14},
        {"registry": "items", "select": {"id": "game:sword_t2"}, "field": "gem.debuffDuration", "op": {"mul": 1.5}},
        {"registry": "items", "select": {"id": "game:sword_t2"}, "field": "buff.duration", "op": 1800},
        {"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "gem.damage", "op": 3}
    ]}})"}};
    const auto files = files_of({{"m", "m/content/a.json"}});
    stage(files);
    apply_registry_files(files);
    check(at<int32_t>(SWORD_AT + 0xa0) == 14 && at<int32_t>(SWORD_AT + 0xa4) == 14, "gem.damage 14 on its whole-number storage, the tooltip 14");
    check(at<int64_t>(SWORD_AT + 0xa8) == 9'000'000'000ll && at<int32_t>(SWORD_AT + 0xb0) == 9, "gem.debuffDuration x1.5: 9 s in nanoseconds, the tooltip 9");
    check(at<int64_t>(SWORD_AT + 0xb8) == 1'800'000'000'000ll && at<int32_t>(SWORD_AT + 0xc0) == 1800, "buff.duration 1800 s");
    // attr-gear R1: an absolute value on an item without the config adds it (it was refused alone before)
    check(!reported("items[game:material_t1_wood_logs].gem.damage") && g_config_adds > 0, "gem.damage of an item without it: added");
    const auto row = json_field({"items", "game:sword_t2", "gem.damage"});
    check(row["result"] == 14, "registry.json reports the gem's damage as the field");
    // a fraction on the whole-number storage: refused with the stable token, the value kept
    g_files["m/content/a.json"] = R"({"registry": {"alter": [{"registry": "items", "select": {"id": "game:sword_t2"}, "field": "gem.damage", "op": 14.5}]}})";
    apply_registry_files(files);
    check(at<int32_t>(SWORD_AT + 0xa0) == 8, "14.5 is not written over the whole-number storage (the game's 8 back with the edit's removal)");
    check(reported("not_exact: items.gem.damage of game:sword_t2 is a whole number on this build"), "the fraction is refused with not_exact");
    // the section removed: the game's values back, the tooltips too
    g_files["m/content/a.json"] = R"({"registry": {"alter": []}})";
    apply_registry_files(files);
    check(at<int32_t>(SWORD_AT + 0xa0) == 8 && at<int32_t>(SWORD_AT + 0xa4) == 8 && at<int64_t>(SWORD_AT + 0xa8) == 6'000'000'000ll &&
              at<int32_t>(SWORD_AT + 0xb0) == 6 && at<int64_t>(SWORD_AT + 0xb8) == 600'000'000'000ll && at<int32_t>(SWORD_AT + 0xc0) == 600,
          "every config and tooltip back to the game's");
    // review of J1c (P52 for items' configs): in a world an item without the config reads null, as its base does before one, so
    // a runtime pass's typed read (view.Items[x].Gem.Damage over every item) is 0, never a failed author (UNAVAILABLE)
    world();
    mem<int32_t>(SWORD_AT + 0xa0, 8), mem<int32_t>(SWORD_AT + 0xa4, 8);
    g_files = {{"m/content/a.json", R"({"registry": {"alter": [{"registry": "items", "select": {"id": "game:sword_t2"}, "field": "gem.damage", "op": 14}]}})"}};
    stage(files);
    registry_live_world_begin();
    apply_registry_files(files);
    std::string text;
    KilnResult rc = registry_live_read("items", "game:material_t1_wood_logs", "gem.damage", &text);
    check(rc == KILN_OK && text == "null", "an item that is no gem reads gem.damage null in a world: rc " + std::to_string(rc) + " " + text);
    rc = registry_live_read("items", "game:material_t1_wood_logs", "manaCost", &text);
    check(rc == KILN_OK && text == "null", "an item without a mana cost reads manaCost null in a world: rc " + std::to_string(rc) + " " + text);
    rc = registry_live_read("items", "game:sword_t2", "gem.damage", &text);
    check(rc == KILN_OK && text != "null" && std::stod(text) == 14, "the gem's damage reads in a world: rc " + std::to_string(rc) + " " + text);
    check(registry_live_read("items", "game:no_such_item", "gem.damage", &text) == KILN_ERR_NOT_FOUND, "an id no world has stays NOT_FOUND");
}

// attr-gear R1: a config and its tooltip row added to an item that lacks them, as the registry's own layers of the two list headers
struct ListEl {
    uint32_t id;
    int32_t value;
    bool operator==(const ListEl&) const = default;
};
std::vector<ListEl> wood_configs(size_t header = WOOD_AT + kCfgSimple) {
    std::vector<ListEl> out;
    const int32_t rel = at<int32_t>(header);
    const uint32_t n = rel ? at<uint32_t>(header + 4) : 0;
    for (uint32_t i = 0; i < n; ++i) {
        const size_t e = header + rel + i * 12;
        const size_t data = e + 4 + at<int32_t>(e + 4);
        out.push_back({at<uint32_t>(data), at<int32_t>(data + 0x10)});
    }
    return out;
}
std::vector<ListEl> wood_rows(size_t header = WOOD_AT + kRowsAt) {
    std::vector<ListEl> out;
    const int32_t rel = at<int32_t>(header);
    const uint32_t n = rel ? at<uint32_t>(header + 4) : 0;
    for (uint32_t i = 0; i < n; ++i) out.push_back({at<uint32_t>(header + rel + i * kRowSize), at<int32_t>(header + rel + i * kRowSize + 8)});
    return out;
}
std::string list_text(const std::vector<ListEl>& l) {
    std::string t;
    for (const ListEl& x : l) t += (t.empty() ? "" : ", ") + std::to_string(x.id) + "=" + std::to_string(x.value);
    return "[" + t + "]";
}
void item_config_adds() {
    world();
    const moved_lists::Recording moved;
    const uint64_t simple0 = at<uint64_t>(WOOD_AT + kCfgSimple), rows0 = at<uint64_t>(WOOD_AT + kRowsAt);
    g_files = {{"m/content/a.json", R"({"registry": {"alter": [
        {"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "bonus.mana", "op": 20},
        {"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "bonus.health", "op": 25}
    ]}})"}};
    const auto files = files_of({{"m", "m/content/a.json"}});
    stage(files);
    registry_live_world_begin();  // reads below are a world's (the add path's own read)
    apply_registry_files(files);
    // the item's own config first, then the adds in a stable order (named fields by name: bonus.health before bonus.mana)
    const std::vector<ListEl> want_cfg = {{0xc0ffee01, 7}, {0x9d74c0c0, 25}, {0xcdfaf8a5, 20}};
    check(wood_configs() == want_cfg, "two configs added after the item's own, health then mana: " + list_text(wood_configs()));
    const std::vector<ListEl> want_rows = {{0x00aaaa01, 7}, {0xf38b388c, 25}, {0xda23cb46, 20}};
    check(wood_rows() == want_rows, "their tooltip rows added after the item's own, in the same order: " + list_text(wood_rows()));
    check(at<uint8_t>(WOOD_AT + kRowsAt + at<int32_t>(WOOD_AT + kRowsAt) + kRowSize + 12) == 1, "an added row takes the regmap row's isSigned");
    // a view of the item's resource reads both moved lists (config_add_bytes): each is noted for the header that points at it
    check(moved_lists::covered(A(WOOD_AT + kCfgSimple), 12), "the configs list the registry moved is noted for the item's configs header");
    check(moved_lists::covered(A(WOOD_AT + kRowsAt), kRowSize), "the tooltip rows the registry moved are noted for the item's rows header");
    check(json_field({"items", "game:material_t1_wood_logs", "bonus.health"})["result"] == 25, "registry.json reports the added value");
    check(g_fake_added.size() == 2, "one element per config");
    std::string text;
    KilnResult rc = registry_live_read("items", "game:material_t1_wood_logs", "bonus.health", &text);
    check(rc == KILN_OK && text != "null" && std::stod(text) == 25, "the added config reads its value: rc " + std::to_string(rc) + " " + text);
    rc = registry_live_read("items", "game:material_t1_wood_logs", "bonus.health", &text, "m");
    check(rc == KILN_OK && text == "null", "a pass read without the mod's own rows reads none, as before the add (P118): " + text);
    // a second pass: the same elements and list copies, the value and its row follow
    const uint64_t simple1 = at<uint64_t>(WOOD_AT + kCfgSimple);
    g_files["m/content/a.json"] = R"({"registry": {"alter": [
        {"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "bonus.mana", "op": 20},
        {"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "bonus.health", "op": 30}
    ]}})";
    apply_registry_files(files);
    check(wood_configs() == std::vector<ListEl>{{0xc0ffee01, 7}, {0x9d74c0c0, 30}, {0xcdfaf8a5, 20}} && g_fake_added.size() == 2,
          "a second pass: the same elements, the new value: " + list_text(wood_configs()));
    check(at<uint64_t>(WOOD_AT + kCfgSimple) == simple1, "the same list below and the same adds give the same list copy");
    check(wood_rows() == std::vector<ListEl>{{0x00aaaa01, 7}, {0xf38b388c, 30}, {0xda23cb46, 20}}, "the row follows: " + list_text(wood_rows()));
    // a relative edit has no number to change where the item has none: refused, nothing added
    g_files["m/content/a.json"] = R"({"registry": {"alter": [
        {"registry": "items", "select": {"id": "game:material_stone"}, "field": "bonus.health", "op": {"add": 5}}
    ]}})";
    apply_registry_files(files);
    check(reported("has no number to change here") && at<uint64_t>(STONE_AT + kCfgSimple) == 0 && at<uint64_t>(STONE_AT + kRowsAt) == 0,
          "a relative op on an item without the config is refused and adds nothing");
    // taking the registry's layer off puts the game's lists back
    check(at<uint64_t>(WOOD_AT + kCfgSimple) == simple0 && at<uint64_t>(WOOD_AT + kRowsAt) == rows0, "the edits gone: both lists are the game's again");
    rc = registry_live_read("items", "game:material_t1_wood_logs", "bonus.health", &text);
    check(rc == KILN_OK && text == "null", "and the field reads none again: " + text);
    // a list a pack put in place below (kiln.gamedata's whole uiValues list, a block item's rows): the registry's row after its rows
    const size_t pack_rows = 0x5E200;
    mem<uint32_t>(pack_rows, 0x00bbbb01), mem<int32_t>(pack_rows + 8, 3), mem<uint32_t>(pack_rows + kRowSize, 0x00bbbb02), mem<int32_t>(pack_rows + kRowSize + 8, 4);
    int32_t prel = static_cast<int32_t>(A(pack_rows) - A(WOOD_AT + kRowsAt));
    uint8_t ph[8];
    const uint32_t two = 2;
    std::memcpy(ph, &prel, 4), std::memcpy(ph + 4, &two, 4);
    set_owner_label(PACK, "pack blocks");
    store_put(PACK, kPackSeq, 1000, WOOD, 40, kGdSubUi, A(WOOD_AT + kRowsAt), 8, ph, "blocks: content/items.json");
    g_files["m/content/a.json"] = R"({"registry": {"alter": [
        {"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "bonus.health", "op": 40}
    ]}})";
    apply_registry_files(files);
    check(wood_rows() == std::vector<ListEl>{{0x00bbbb01, 3}, {0x00bbbb02, 4}, {0xf38b388c, 40}}, "the pack's rows, then the registry's: " + list_text(wood_rows()));
    // the pack's list taken off: the registry's row goes over the game's rows again
    store_drop(PACK, A(WOOD_AT + kRowsAt));
    std::string ferr;
    store_flush(&ferr);
    check(wood_rows() == std::vector<ListEl>{{0x00aaaa01, 7}, {0xf38b388c, 40}}, "the pack's list gone: over the game's rows: " + list_text(wood_rows()));
    // another writer replaces the configs list after Kiln's layer: it stays theirs, said in Kiln words
    mem<uint64_t>(WOOD_AT + kCfgSimple, simple0);
    apply_registry_files(files);
    check(at<uint64_t>(WOOD_AT + kCfgSimple) == simple0, "the other writer's list stays");
    check(reported("items[game:material_t1_wood_logs].bonus.health was written by another writer after Kiln's layer"), "and the report names the Kiln field");
}
// attr-gear R1: two bands and a raw map key: a generation-1 add over a generation-0 add of the same config is one element (the list
// below already holds it); a whole-number config refuses a fraction (not_exact) as an existing one does
void item_config_add_bands_and_exact() {
    world();
    g_generations = {{"gate", 1}};
    g_files = {{"m/content/a.json", R"({"registry": {"alter": [{"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "bonus.health", "op": 25}]}})"},
               {"gate/content/a.json", R"({"registry": {"alter": [{"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "bonus.health", "op": 50}]}})"}};
    const auto files = files_of({{"m", "m/content/a.json"}, {"gate", "gate/content/a.json"}});
    stage(files);
    apply_registry_files(files);
    check(wood_configs() == std::vector<ListEl>{{0xc0ffee01, 7}, {0x9d74c0c0, 50}}, "one element, the generation-1 value on top: " + list_text(wood_configs()));
    check(wood_rows() == std::vector<ListEl>{{0x00aaaa01, 7}, {0xf38b388c, 50}}, "one row: " + list_text(wood_rows()));
    g_generations.clear();
    world();
    g_files = {{"m/content/a.json", R"({"registry": {"alter": [{"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "bonus.health", "op": 2.5}]}})"}};
    const auto one = files_of({{"m", "m/content/a.json"}});
    stage(one);
    apply_registry_files(one);
    check(reported("not_exact: items.bonus.health of game:material_t1_wood_logs is a whole number on this build"), "a fraction on an added whole-number config: not_exact");
    check(wood_configs() == std::vector<ListEl>{{0xc0ffee01, 7}}, "and nothing is added: " + list_text(wood_configs()));
}

// attr-gear R2/R3: items.configs adds a key the item lacks with its equipment row (gear_rows.g.h); the weapon fields add their
// configs and rows (overcharge, drawTime / chargeTime one value), a tooltip row alone (attackSpeedShown), a member's row
// (arrowSpeed, one value with launch.speed) and Kiln's attack speed factor (kiln.internal.actionspeed)
std::map<uint32_t, std::pair<double, KilnOwner>> g_as_set;
KilnResult KILN_CALL as_set(uint32_t item, double rate, KilnOwner owner) {
    if (rate <= 0 || rate == 1) g_as_set.erase(item);
    else g_as_set[item] = {rate, owner};
    return KILN_OK;
}
double KILN_CALL as_rate(uint32_t item, KilnOwner* owner) {
    const auto it = g_as_set.find(item);
    if (owner) *owner = it == g_as_set.end() ? 0 : it->second.second;
    return it == g_as_set.end() ? 1.0 : it->second.first;
}
const KilnActionSpeedInternalApi kFakeActionSpeed = {{sizeof(KilnActionSpeedInternalApi), KILN_ACTIONSPEED_INTERNAL_VERSION}, &as_set, &as_rate};
size_t g_as_cells = 0;
double* arena_action_speed_cell() { return reinterpret_cast<double*>(g_arena + 0x7F800 + 8 * g_as_cells++); }
float wood_float_config(uint32_t id) {
    const size_t header = WOOD_AT + kCfgSimple;
    const int32_t rel = at<int32_t>(header);
    const uint32_t n = rel ? at<uint32_t>(header + 4) : 0;
    for (uint32_t i = 0; i < n; ++i) {
        const size_t e = header + rel + i * 12;
        const size_t data = e + 4 + at<int32_t>(e + 4);
        if (at<uint32_t>(data) == id) return at<float>(data + 0x10);
    }
    return -1;
}
void item_weapon_fields() {
    auto run = [](const std::string& text) {
        world();
        g_action_speed.clear(), g_as_set.clear(), g_as_cells = 0;
        g_action_speed_api = [] { return &kFakeActionSpeed; };
        g_action_speed_cell = &arena_action_speed_cell;
        g_stage_extra = [](RegistryLive& in) {
            // what the model gives from the regmap (registry_model_test holds the model's side): fields one value with another, the
            // raw map keys a named field covers (on a map that adds keys, whether the item carries the key or not)
            in.base.same_as["items"] = {{"chargeTime", "drawTime"}, {"arrowSpeed", "launch.speed"}};
            for (auto& e : in.base.registries["items"]) {
                e.fields["attackSpeed"] = registry::Value::number(1);
                e.covers["configs.0x9d74c0c0"] = "bonus.health";
                if (e.id == "game:material_t1_wood_logs")  // the wood carries one config of its own (world())
                    e.fields["configs"] = make_struct({{"0xc0ffee01", make_struct({{"kind", registry::Value::text("sint32")}, {"value", registry::Value::integer(7)}})}});
            }
        };
        g_files = {{"m/content/a.json", text}};
        const auto files = files_of({{"m", "m/content/a.json"}});
        stage(files);
        registry_live_world_begin();
        apply_registry_files(files);
        for (const auto& r : g_last_report.refused) std::fprintf(stderr, "  refused: %s\n", r.reason.c_str());
    };
    auto edit = [](const std::string& id, const std::string& field, const std::string& op) {
        return R"({"registry": "items", "select": {"id": "game:)" + id + R"("}, "field": ")" + field + R"(", "op": )" + op + "}";
    };
    // items.configs: CritChance_Adder_Melee (a float) on the wood, which lacks it: added, its gear row (Percentage, signed) after the rows
    run(R"({"registry": {"alter": [)" + edit("material_t1_wood_logs", "configs.0x7a1297c6", "0.08") + "]}}");
    check(std::fabs(wood_float_config(0x7a1297c6) - 0.08f) < 1e-6, "configs.0x7a1297c6 added to the wood with 0.08");
    check(wood_rows() == std::vector<ListEl>{{0x00aaaa01, 7}, {0x380ba786, 8}}, "its gear row follows, 8 %: " + list_text(wood_rows()));
    {
        std::string t;
        const KilnResult rc = registry_live_read("items", "game:material_t1_wood_logs", "configs.0x7a1297c6", &t);
        check(rc == KILN_OK && t != "null" && std::fabs(std::stod(t) - 0.08) < 1e-6, "the added key reads its value by its key: " + t);
    }
    // a raw key a named field covers is that field (P113): configs.0x9d74c0c0 is bonus.health, one value, the row of the named field
    run(R"({"registry": {"alter": [)" + edit("material_t1_wood_logs", "bonus.health", "10") + "," + edit("material_t1_wood_logs", "configs.0x9d74c0c0", "30") + "]}}");
    check(wood_configs() == std::vector<ListEl>{{0xc0ffee01, 7}, {0x9d74c0c0, 30}}, "bonus.health and configs.0x9d74c0c0 are one value, the later wins: " + list_text(wood_configs()));
    check(json_field({"items", "game:material_t1_wood_logs", "bonus.health"})["result"] == 30, "the report names the named field");
    // a relative op on a key the item lacks: no number to change, nothing added
    run(R"({"registry": {"alter": [)" + edit("material_t1_wood_logs", "configs.0x7a1297c6", R"({"mul": 2})") + "]}}");
    check(reported("has no number to change here") && wood_configs() == std::vector<ListEl>{{0xc0ffee01, 7}}, "a relative op on an absent key adds nothing");
    // overcharge on an item without it: the config and its Overcharge row (Percentage, isSigned false)
    run(R"({"registry": {"alter": [)" + edit("material_t1_wood_logs", "overcharge", "0.4") + "]}}");
    check(std::fabs(wood_float_config(0xbc34a504) - 0.4f) < 1e-6 && wood_rows() == std::vector<ListEl>{{0x00aaaa01, 7}, {0x385ebd13, 40}},
          "overcharge 0.4 added with its row, 40 %: " + list_text(wood_rows()));
    const size_t rows_at = WOOD_AT + kRowsAt + at<int32_t>(WOOD_AT + kRowsAt);
    check(at<uint8_t>(rows_at + kRowSize + 4) == 1 && at<uint8_t>(rows_at + kRowSize + 12) == 0, "the row's format Percentage, isSigned false");
    // drawTime and chargeTime are one value: the later edit wins, its row is the one added, Conflicts names both
    run(R"({"registry": {"alter": [)" + edit("material_t1_wood_logs", "drawTime", "1.5") + "," + edit("material_t1_wood_logs", "chargeTime", "2") + "]}}");
    check(std::fabs(wood_float_config(0x579b2657) - 2.0f) < 1e-6, "one config: the later edit (chargeTime 2) wins");
    check(wood_rows() == std::vector<ListEl>{{0x00aaaa01, 7}, {0x5c76837c, 2000}}, "the Charge Time row (the name the later edit used), 2000 ms: " + list_text(wood_rows()));
    const auto dt = json_field({"items", "game:material_t1_wood_logs", "drawTime"});
    check(dt["result"] == 2 && dt.dump().find("chargeTime") != std::string::npos, "registry.json: drawTime's chain names chargeTime: " + dt.dump());
    std::string text;
    check(registry_live_read("items", "game:material_t1_wood_logs", "chargeTime", &text) == KILN_OK && text != "null" && std::stod(text) == 2,
          "chargeTime reads the one value: " + text);
    // attackSpeedShown: the Attack Speed row alone, added where the item has none (Duration: 0.5 s shows 500 ms)
    run(R"({"registry": {"alter": [)" + edit("material_t1_wood_logs", "attackSpeedShown", "0.5") + "]}}");
    check(wood_rows() == std::vector<ListEl>{{0x00aaaa01, 7}, {0xce1adcb5, 500}}, "the Attack Speed row added: " + list_text(wood_rows()));
    check(registry_live_read("items", "game:material_t1_wood_logs", "attackSpeedShown", &text) == KILN_OK && text != "null" && std::stod(text) == 0.5,
          "it reads 0.5 s: " + text);
    check(registry_live_read("items", "game:material_stone", "attackSpeedShown", &text) == KILN_OK && text == "null", "an item without the row reads null");
    // arrowSpeed: the member (launch.speed's) and the Arrow Speed row, the share above 75 m/s (90 m/s: 20 %)
    run(R"({"registry": {"alter": [)" + edit("material_t1_wood_logs", "arrowSpeed", "90") + "," + edit("material_stone", "launch.speed", "100") + "]}}");
    check(at<float>(WOOD_AT + 0xf0) == 90.0f && wood_rows() == std::vector<ListEl>{{0x00aaaa01, 7}, {0x036b8596, 20}}, "arrowSpeed 90 and its row 20 %: " + list_text(wood_rows()));
    check(at<float>(STONE_AT + 0xf0) == 100.0f && at<uint64_t>(STONE_AT + kRowsAt) == 0, "launch.speed alone adds no Arrow Speed row to an item without one");
    // a row the item has follows launch.speed too: the wood's own row list gets an Arrow Speed row of 20 (90 m/s)
    world();
    const size_t two_rows = 0x5E300;
    mem<uint32_t>(two_rows, 0x00aaaa01), mem<int32_t>(two_rows + 8, 7), mem<uint32_t>(two_rows + kRowSize, 0x036b8596), mem<int32_t>(two_rows + kRowSize + 8, 20);
    mem<int32_t>(WOOD_AT + kRowsAt, static_cast<int32_t>(two_rows - (WOOD_AT + kRowsAt))), mem<uint32_t>(WOOD_AT + kRowsAt + 4, 2);
    mem<float>(WOOD_AT + 0xf0, 90.0f);
    g_files = {{"m/content/a.json", R"({"registry": {"alter": [)" + edit("material_t1_wood_logs", "launch.speed", "100") + "]}}"}};
    const auto lf = files_of({{"m", "m/content/a.json"}});
    stage(lf);
    apply_registry_files(lf);
    check(at<int32_t>(two_rows + kRowSize + 8) == 33, "the wood's own Arrow Speed row follows launch.speed: 100 m/s shows 33 %");
    // attackSpeed: kiln.combat takes the factor (1.25) after the flush, and an item's own Attack Speed row shows its seconds / factor
    run(R"({"registry": {"alter": [)" + edit("material_t1_wood_logs", "attackSpeed", "1.25") + "," + edit("material_stone", "attackSpeed", R"({"mul": 1.5})") + "]}}");
    check(g_as_set.count(WOOD) && g_as_set[WOOD].first == 1.25 && g_as_set.count(STONE) && g_as_set[STONE].first == 1.5,
          "kiln.combat holds the items' factors: 1.25, and 1.5 over the game's 1");
    check(registry_live_read("items", "game:material_t1_wood_logs", "attackSpeed", &text) == KILN_OK && std::stod(text) == 1.25, "it reads 1.25: " + text);
    run(R"({"registry": {"alter": []}})");
    check(g_as_set.empty(), "the edits gone: kiln.combat forgets the factors");
    // the wood's own Attack Speed row (600 ms) follows its factor in a server world (600 / 1.25 = 480); in a joined client's world the
    // row stays as the layers below give it (the server's content sync), as the client's speed is the server's
    for (const uint32_t kind : {static_cast<uint32_t>(KILN_WORLD_SERVER), static_cast<uint32_t>(KILN_WORLD_CLIENT)}) {
        world();
        g_action_speed.clear(), g_as_set.clear(), g_as_cells = 0;
        g_action_speed_api = [] { return &kFakeActionSpeed; };
        g_action_speed_cell = &arena_action_speed_cell;
        const size_t own_rows = 0x5E300;
        mem<uint32_t>(own_rows, 0x00aaaa01), mem<int32_t>(own_rows + 8, 7), mem<uint32_t>(own_rows + kRowSize, 0xce1adcb5), mem<int32_t>(own_rows + kRowSize + 8, 600);
        mem<int32_t>(WOOD_AT + kRowsAt, static_cast<int32_t>(own_rows - (WOOD_AT + kRowsAt))), mem<uint32_t>(WOOD_AT + kRowsAt + 4, 2);
        g_files = {{"m/content/a.json", R"({"registry": {"alter": [)" + edit("material_t1_wood_logs", "attackSpeed", "1.25") + "]}}"}};
        const auto sf = files_of({{"m", "m/content/a.json"}});
        stage(sf);
        registry_live_world_begin(kind);
        apply_registry_files(sf);
        const int32_t shown = at<int32_t>(own_rows + kRowSize + 8);
        check(kind == KILN_WORLD_SERVER ? shown == 480 : shown == 600,
              std::string(kind == KILN_WORLD_SERVER ? "a server world: the Attack Speed row shows 600 ms / 1.25 = 480: "
                                                    : "a joined client's world: the row is left to the server's sync, 600: ") + std::to_string(shown));
    }
    g_action_speed_api = &action_speed_service;
    g_action_speed_cell = &heap_action_speed_cell;
}

// lane modattr-equip: items.configs keyed by a mod attribute's id is that attribute's bonus on the item: Kiln's value (no game config is
// added, no row), composed over 0 (two mods' adds stack, one mod's mul changes another's value), handed to kiln.combat after the flush
// (kiln.internal.modbonus), read back by its key, and taken back when the edits go or the world ends; a key no item carries and no
// program declares counts from 0 too (a mod attribute not defined when the pass composes), a declared game config keeps "no number"
constexpr uint32_t kEchoId = 0xa0d0a001u, kWardId = 0xa0d0a002u, kStrayId = 0xbadbad01u;
std::map<std::pair<uint32_t, uint32_t>, double> g_mb_set;
int g_mb_clears = 0;
uint32_t g_mb_extra = 0;  // review: one more id the fake kiln.combat calls a mod attribute's (a clash with the wood's own config)
uint32_t g_declared_extra = 0;  // review: one more id the fake vocabulary calls declared (a named mod attribute's: a clash)
int g_declared_state = -1;  // review: >= 0: the fake vocabulary's answer for every id (2: the programs are not read yet)
uint32_t KILN_CALL mb_is(uint32_t id) { return id == kEchoId || id == kWardId || (g_mb_extra && id == g_mb_extra) ? 1u : 0u; }
KilnResult KILN_CALL mb_set(uint32_t item, uint32_t attr, double v) {
    if (v == 0) g_mb_set.erase({item, attr});
    else g_mb_set[{item, attr}] = v;
    return KILN_OK;
}
KilnResult KILN_CALL mb_clear() {
    g_mb_set.clear();
    ++g_mb_clears;
    return KILN_OK;
}
const KilnModBonusInternalApi kFakeModBonus = {{sizeof(KilnModBonusInternalApi), KILN_MODBONUS_INTERNAL_VERSION}, &mb_is, &mb_set, &mb_clear};
size_t g_mb_cells = 0;
double* arena_mod_bonus_cell() { return reinterpret_cast<double*>(g_arena + 0x7FC00 + 8 * g_mb_cells++); }
int fake_declared(uint32_t id, bool) {  // a config the equipment program declares
    if (g_declared_state >= 0) return g_declared_state;
    return id == 0x7a1297c6u || (g_declared_extra && id == g_declared_extra) ? 1 : 0;
}
void item_mod_bonuses() {
    auto run = [](const std::vector<std::pair<std::string, std::string>>& mods) {
        world();
        g_mod_bonus.clear(), g_mb_set.clear(), g_mb_cells = 0;
        g_mod_bonus_api = [] { return &kFakeModBonus; };
        g_mod_bonus_cell = &arena_mod_bonus_cell;
        gd_config_declared_hook() = &fake_declared;
        g_stage_extra = [](RegistryLive& in) {
            // the model gives every item its configs map (the wood carries one config of its own: world())
            for (auto& e : in.base.registries["items"])
                e.fields["configs"] = e.id == "game:material_t1_wood_logs"
                    ? make_struct({{"0xc0ffee01", make_struct({{"kind", registry::Value::text("sint32")}, {"value", registry::Value::integer(7)}})}})
                    : make_struct({});
        };
        g_files.clear();
        std::vector<std::pair<std::string, std::string>> owners;
        for (const auto& [mod, text] : mods) {
            g_files[mod + "/content/a.json"] = text;
            owners.push_back({mod, mod + "/content/a.json"});
        }
        const auto files = files_of(owners);
        stage(files);
        registry_live_world_begin();
        apply_registry_files(files);
        for (const auto& r : g_last_report.refused) std::fprintf(stderr, "  refused: %s\n", r.reason.c_str());
    };
    auto edit = [](const std::string& id, const std::string& field, const std::string& op) {
        return R"({"registry": {"alter": [{"registry": "items", "select": {"id": "game:)" + id + R"("}, "field": ")" + field + R"(", "op": )" + op + "}]}}";
    };
    const std::vector<ListEl> configs0 = [] { world(); return wood_configs(); }();
    char key[32];
    std::snprintf(key, sizeof key, "configs.0x%08x", kEchoId);
    // an absolute value: kiln.combat holds it after the flush; the item's game data is untouched (no config, no row)
    run({{"m", edit("material_t1_wood_logs", key, "0.25")}});
    check(g_mb_set.size() == 1 && g_mb_set[{WOOD, kEchoId}] == 0.25, "kiln.combat holds the wood's echo bonus 0.25");
    check(wood_configs() == configs0 && wood_rows() == std::vector<ListEl>{{0x00aaaa01, 7}}, "no game config and no row added: " + list_text(wood_configs()));
    std::string text;
    check(registry_live_read("items", "game:material_t1_wood_logs", key, &text) == KILN_OK && text != "null" && std::stod(text) == 0.25,
          "the key reads its value: " + text);
    // two mods' adds stack over 0; a third mod's mul changes the sum
    run({{"m1", edit("material_t1_wood_logs", key, R"({"add": 0.1})")}, {"m2", edit("material_t1_wood_logs", key, R"({"add": 0.05})")}});
    check(std::fabs(g_mb_set[{WOOD, kEchoId}] - 0.15) < 1e-12, "two mods' adds stack: 0.15");
    run({{"m1", edit("material_t1_wood_logs", key, "0.2")}, {"m2", edit("material_t1_wood_logs", key, R"({"mul": 2})")}});
    check(std::fabs(g_mb_set[{WOOD, kEchoId}] - 0.4) < 1e-12, "one mod's mul over another's value: 0.4");
    // every item a pattern selects: a relative edit of a mod attribute's bonus reaches the items that lack it (Kiln's value, from 0)
    run({{"m", R"({"registry": {"alter": [{"registry": "items", "select": {"id": "game:material_*"}, "field": ")" + std::string(key) + R"(", "op": {"add": 1}}]}})"}});
    check(g_mb_set.count({WOOD, kEchoId}) && g_mb_set.count({STONE, kEchoId}) && g_mb_set[{STONE, kEchoId}] == 1, "the pattern's items each hold 1");
    // the edits go: kiln.combat forgets them (0 removes)
    run({{"m", R"({"registry": {"alter": []}})"}});
    check(g_mb_set.empty(), "the edits gone: kiln.combat holds none");
    // a key no item carries and no program declares counts from 0 at composition (its mod attribute may be defined later), but no
    // mod attribute has it at binding: refused for the item, nothing handed over, nothing added
    char stray[32];
    std::snprintf(stray, sizeof stray, "configs.0x%08x", kStrayId);
    run({{"m", edit("material_t1_wood_logs", stray, R"({"add": 1})")}});
    check(g_mb_set.empty() && wood_configs() == configs0 && !g_last_report.refused.empty(), "a stray id: refused at binding, nothing added");
    // a declared config of the game's the item lacks keeps attr-gear's rule: a relative edit has no number to change
    run({{"m", edit("material_t1_wood_logs", "configs.0x7a1297c6", R"({"add": 0.1})")}});
    check(reported("has no number to change here") && wood_configs() == configs0, "a game config the wood lacks: no relative edit");
    // review of lane modattr-equip: the named form ("configs.<mod>:<name>", resolved at load) is the same key: a data pack's add and a
    // C# hex add stack in one cell; a named key binds as a bonus even before its mod defines the attribute (a dedicated server's
    // GameStart pass runs before OnLoad): the fake kiln.combat knows no "lab:later"
    const uint32_t later = registry::mod_attribute_id("lab:later", 0), laterBase = registry::mod_attribute_id("lab:later", 1);
    char lkey[32], lbase[32];
    std::snprintf(lkey, sizeof lkey, "configs.0x%08x", later);
    std::snprintf(lbase, sizeof lbase, "configs.0x%08x", laterBase);
    run({{"m1", edit("material_t1_wood_logs", "configs.lab:later", R"({"add": 0.25})")}, {"m2", edit("material_t1_wood_logs", lkey, R"({"add": 0.5})")},
         {"m3", edit("material_t1_wood_logs", "configs.LAB:later:base", "2")}});
    check(g_mb_set.size() == 2 && g_mb_set[{WOOD, later}] == 0.75 && g_mb_set[{WOOD, laterBase}] == 2 && wood_configs() == configs0,
          "the named form: the attribute's id, before its definition, stacking with the hex form; its slots by name");
    std::string ltext;
    check(registry_live_read("items", "game:material_t1_wood_logs", lbase, &ltext) == KILN_OK && std::stod(ltext) == 2, "read back by the hex key: " + ltext);
    // while the game's programs are not read yet, a named key is still a bonus (a hex key no item carries keeps attr-gear's rule)
    g_declared_state = 2;
    run({{"m", edit("material_t1_wood_logs", "configs.lab:later", R"({"add": 0.5})")}});
    check(g_mb_set.size() == 1 && g_mb_set[{WOOD, later}] == 0.5, "the vocabulary unread: the named key is a bonus all the same");
    run({{"m", edit("material_t1_wood_logs", stray, R"({"add": 1})")}});
    check(g_mb_set.empty() && reported("has no number to change here"), "the vocabulary unread: a hex key no item carries is no number of Kiln's");
    g_declared_state = -1;
    // a clash: a mod attribute's id that a game program declares (the named form) is refused on every entry, in words, and nothing is
    // written (neither the bonus nor a config)
    g_declared_extra = later;
    run({{"m", edit("material_t1_wood_logs", "configs.lab:later", "0.3")}});
    check(g_mb_set.empty() && wood_configs() == configs0 && reported("is the id of the mod attribute lab:later and of a config of the game's"),
          "a named mod attribute whose id a game program declares: refused, nothing written");
    g_declared_extra = 0;
    // a clash the other way: a defined mod attribute's id that an item carries as its own config (the wood's 0xc0ffee01): an edit of
    // that config is refused too (Kiln never turns a game config into a mod bonus, nor the reverse)
    g_mb_extra = 0xc0ffee01u;
    run({{"m", edit("material_t1_wood_logs", "configs.0xc0ffee01", R"({"add": 1})")}});
    check(g_mb_set.empty() && wood_configs() == configs0 && reported("a mod attribute a loaded mod defines and of a config of the game's (an item carries it)"),
          "a game config an item carries whose id a mod attribute has: refused, the config untouched");
    g_mb_extra = 0;
    run({{"m", edit("material_t1_wood_logs", "configs.0xc0ffee01", R"({"add": 1})")}});
    check(g_mb_set.empty() && !reported("is the id of"), "without the clash the wood's own config takes its edit as before");
    // the world ends: kiln.combat forgets the registry's bonuses
    run({{"m", edit("material_t1_wood_logs", key, "0.5")}});
    const int clears = g_mb_clears;
    registry_live_world_stop();
    check(g_mb_clears == clears + 1 && g_mb_set.empty(), "the world ends: the registry's bonuses go");
    g_mod_bonus_api = &mod_bonus_service;
    g_mod_bonus_cell = &heap_mod_bonus_cell;
    gd_config_declared_hook() = nullptr;
    g_stage_extra = nullptr;
}

// fields the live back-end does not take are refused loudly; restart fields are not touched and not refused
void refusals_and_restart_fields() {
    world();
    g_files = {{"m/content/a.json", R"({"registry": {"alter": [
        {"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "maxStack", "op": 99999},
        {"registry": "balance", "select": {"id": "*"}, "field": "levelCap", "op": 30}
    ]}})"}};
    const auto files = files_of({{"m", "m/content/a.json"}});
    stage(files);
    apply_registry_files(files);
    for (const auto& r : g_last_report.refused) std::fprintf(stderr, "  refused: %s\n", r.reason.c_str());
    check(!reported("levelCap"), "a restart field is the boot back-end's: not refused here");
    check(at<uint32_t>(WOOD_AT) == 10, "an out-of-range value is not written");
}

// a changed section is composed again; a removed pack's registry layer leaves nothing behind; a new field needs a restart
void hot_reload() {
    world();
    g_files = {{"a/content/a.json", R"({"registry": {"alter": [{"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "maxStack", "op": {"mul": 4}}]}})"},
               {"b/content/b.json", R"({"registry": {"alter": [{"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "maxStack", "op": {"mul": 2}}]}})"}};
    auto files = files_of({{"a", "a/content/a.json"}, {"b", "b/content/b.json"}});
    stage(files);
    apply_registry_files(files);
    check(at<uint32_t>(WOOD_AT) == 80, "x4 then x2 stack: 80");
    // b's section edited: x2 -> x3
    g_files["b/content/b.json"] = R"({"registry": {"alter": [{"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "maxStack", "op": {"mul": 3}}]}})";
    apply_registry_files(files);
    check(at<uint32_t>(WOOD_AT) == 120, "recomposed: x4 then x3 = 120");
    const auto r = registry_live_result();
    check(r && r->fields.count({"items", "game:material_t1_wood_logs", "maxStack"}) &&
              r->fields.at({"items", "game:material_t1_wood_logs", "maxStack"}).result == registry::Value::integer(120),
          "registry.json has the new result");
    // a's pack removed
    files = files_of({{"b", "b/content/b.json"}});
    apply_registry_files(files);
    check(at<uint32_t>(WOOD_AT) == 30, "a removed pack's x4 leaves nothing behind: x3 over 10");
    // b removed too: back to the game's value, no registry layer left
    files.clear();
    apply_registry_files(files);
    check(at<uint32_t>(WOOD_AT) == 10, "no residue");
    check(!owner_has_layers(registry_owner()), "no registry layer left");
    // a new field the start never decoded needs a restart
    files = files_of({{"b", "b/content/b.json"}});
    g_files["b/content/b.json"] = R"({"registry": {"alter": [{"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "levels.min", "op": 5}]}})";
    apply_registry_files(files);
    check(reported("RestartRequired: items.levels.min: the base was read at start"), "a field the start never decoded: refused, needs a restart (the stable token first)");
}

// A reload whose registry edits need a restart says so where the admin looks: every such row of
// registry.json starts with the stable token "RestartRequired: " and names the mod and the place, and counts has their
// number. Before, only kiln.log said a restart field changes at the next start, and a new field's row had no token.
std::vector<registry::Refusal> restart_rows() {
    std::vector<registry::Refusal> out;
    for (const registry::Refusal& r : g_last_report.refused)
        if (r.reason.rfind("RestartRequired: ", 0) == 0) out.push_back(r);
    return out;
}
const registry::Refusal* restart_row(const std::string& mod, const std::string& field) {
    static registry::Refusal found;
    for (const registry::Refusal& r : restart_rows())
        if (r.mod == mod && r.field == field) return &(found = r);
    return nullptr;
}
void restart_required_on_reload() {
    world();
    const std::string start = R"({"registry": {"alter": [
        {"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "maxStack", "op": 50},
        {"registry": "balance", "select": {"id": "*"}, "field": "levelCap", "op": 30}]}})";
    g_files = {{"m/content/a.json", start}};
    const auto only_m = files_of({{"m", "m/content/a.json"}});
    stage(only_m);
    apply_registry_files(only_m);
    check(restart_rows().empty(), "restart: at the start nothing waits for a restart");
    // the reload: m's restart field changes, m names a field the start never decoded, and n brings a registry section the
    // start did not have
    g_files["m/content/a.json"] = R"({"registry": {"alter": [
        {"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "maxStack", "op": 50},
        {"registry": "balance", "select": {"id": "*"}, "field": "levelCap", "op": 40},
        {"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "levels.min", "op": 5}]}})";
    g_files["n/content/n.json"] = R"({"registry": {"alter": [{"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "maxStack", "op": {"mul": 2}}]}})";
    const auto both = files_of({{"m", "m/content/a.json"}, {"n", "n/content/n.json"}});
    apply_registry_files(both);
    for (const auto& r : g_last_report.refused) std::fprintf(stderr, "  refused: %s: %s\n", r.mod.c_str(), r.reason.c_str());
    check(at<uint32_t>(WOOD_AT) == 50, "restart: the live field still applies (maxStack 50)");
    const registry::Refusal* cap = restart_row("m", "levelCap");
    check(cap && cap->registry == "balance" && cap->reason.find("next start") != std::string::npos,
          "restart: a changed restart field is a RestartRequired row naming m, balance and levelCap, applying at the next start");
    const registry::Refusal* min = restart_row("m", "levels.min");
    check(min && min->registry == "items" && min->id == "game:material_t1_wood_logs",
          "restart: a field the start never decoded is a RestartRequired row naming m, items, the entry and levels.min");
    check(std::any_of(restart_rows().begin(), restart_rows().end(), [](const registry::Refusal& r) { return r.mod == "n"; }),
          "restart: a section added after the start is a RestartRequired row naming n");
    const registry::json doc = registry::report_json(registry_schema(), g_last_report, {});
    check(doc["counts"].value("restartRequired", 0) == 3, "restart: registry.json counts the three (counts.restartRequired)");
    // back to the start's edits: nothing waits any more
    g_files["m/content/a.json"] = start;
    apply_registry_files(only_m);
    check(restart_rows().empty(), "restart: the start's edits again, nothing waits for a restart");
    check(registry::report_json(registry_schema(), g_last_report, {})["counts"].value("restartRequired", -1) == 0,
          "restart: counts.restartRequired is 0");
}

// A raw path of a registry read at the start: a reload changes it at the next start only, says so by the path, and reads keep
// what the start wrote.
void raw_restart_on_reload() {
    world();
    g_stage_extra = [](RegistryLive& in) {
        in.base.raw = [](const std::string&, const std::string&, const std::string& key, std::string* why) -> std::optional<registry::RawMember> {
            if (key != "genericweaponseed") return *why = "no such member", std::nullopt;
            registry::RawMember m;
            m.spec.name = key, m.spec.type = registry::FieldType::Float, m.spec.applies = registry::Applies::Restart;
            m.value = registry::Value::number(10);
            return m;
        };
    };
    auto edit = [](int seed) {
        return R"({"registry": {"alter": [{"registry": "balance", "select": {"id": "game:balance"}, "raw": {"genericWeaponSeed": )" +
               std::to_string(seed) + "}}]}}";
    };
    g_files = {{"m/content/a.json", edit(12)}};
    const auto only_m = files_of({{"m", "m/content/a.json"}});
    stage(only_m);
    apply_registry_files(only_m);
    const registry::FieldRef ref{"balance", "game:balance", "raw:genericweaponseed"};
    auto read = [&] {
        const auto r = registry_live_result();
        return r && r->fields.count(ref) ? r->fields.at(ref).result.as_double() : -1.0;
    };
    check(restart_rows().empty() && read() == 12, "raw reload: the start's value, nothing waits: " + std::to_string(read()));
    g_files["m/content/a.json"] = edit(14);
    apply_registry_files(only_m);
    const registry::Refusal* row = restart_row("m", "genericWeaponSeed");
    check(row && row->raw && row->registry == "balance" && row->id == "game:balance" &&
              row->reason.find("balance[game:balance]: raw path \"genericWeaponSeed\"") != std::string::npos &&
              row->reason.find("next start") != std::string::npos,
          "raw reload: a changed raw value waits for a restart, named by its path: " + (row ? row->reason : "no row"));
    check(read() == 12, "raw reload: and reads keep what the start wrote: " + std::to_string(read()));
    g_files["m/content/a.json"] = edit(12);
    apply_registry_files(only_m);
    check(restart_rows().empty() && read() == 12, "raw reload: the start's edit again, nothing waits");
    // Removing the start's raw edit queues RestartRequired; restoring it clears RestartRequired.
    g_files["m/content/a.json"] = R"({"registry": {"alter": []}})";
    apply_registry_files(only_m);
    const registry::Refusal* dropped = restart_row("m", "genericWeaponSeed");
    check(dropped && dropped->raw && dropped->registry == "balance" && dropped->id == "game:balance" &&
              dropped->reason.find("next start") != std::string::npos && read() == 12,
          "raw reload: removing the start's raw edit queues RestartRequired and keeps the written value: " +
              (dropped ? dropped->reason : "no row"));
    g_files["m/content/a.json"] = edit(12);
    apply_registry_files(only_m);
    check(restart_rows().empty() && read() == 12,
          "raw reload: putting the start's raw edit back after removing it clears RestartRequired");
    // Switching to another raw path never read at start is refused as RestartRequired naming that path.
    g_files["m/content/a.json"] =
        R"({"registry": {"alter": [{"registry": "balance", "select": {"id": "game:balance"}, "raw": {"otherSeed": 5}}]}})";
    apply_registry_files(only_m);
    const registry::Refusal* unread = restart_row("m", "otherSeed");
    check(unread && unread->raw && unread->registry == "balance" && unread->id == "game:balance" &&
              unread->reason.find("otherSeed") != std::string::npos &&
              unread->reason.find("read at start") != std::string::npos && read() == 12,
          "raw reload: an unread raw path in the same registry is refused as RestartRequired naming that path: " +
              (unread ? unread->reason : "no row"));
    g_files["m/content/a.json"] = edit(12);
    apply_registry_files(only_m);
    check(restart_rows().empty() && read() == 12, "raw reload: restoring start's raw edit after unread path clears all RestartRequired");
}

// A failed typed restart write (and a boot-adjusted succeeded one) must not come back when
// rebuild_entry_stage or install_live_base (deferred full base) recomposes the start's inputs,
// and installing the deferred full base after a pack reload must keep the reloaded edits (including
// a live field that went back to the game's value) and restart refusals instead of reviving start's.
void failed_typed_restart_stays_out_of_rebuild_and_deferred_base() {
    world();
    const std::string pack = R"({"registry": {"alter": [
        {"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "maxStack", "op": 50},
        {"registry": "balance", "select": {"id": "game:balance"}, "field": "levelCap", "op": 60},
        {"registry": "balance", "select": {"id": "game:balance"}, "field": "skillPointsPerLevel", "op": 4}]}})";
    g_files = {{"m/content/a.json", pack}};
    const auto only_m = files_of({{"m", "m/content/a.json"}});
    g_stage_extra = [](RegistryLive& in) {
        in.base.registries["balance"].front().fields["skillPointsPerLevel"] = registry::Value::integer(2);
        in.decoded.insert({"items.maxStack", "balance.levelCap", "balance.skillPointsPerLevel"});
        in.partial_base = true;
    };
    stage(only_m);
    const registry::FieldRef cap{"balance", "game:balance", "levelCap"};
    const registry::FieldRef sp{"balance", "game:balance", "skillPointsPerLevel"};
    const registry::FieldRef stack{"items", "game:material_t1_wood_logs", "maxStack"};
    std::vector<registry::ModInput> start_mods;
    RegistryLive in;
    {
        std::lock_guard lock(store_mutex());
        in = *g.in;
        start_mods = in.mods;
        in.result.fields.erase(cap);
        in.boot_fields.erase(cap);
        in.result.fields[sp].result = registry::Value::integer(7);
        in.boot_fields[sp] = in.result.fields[sp];
    }
    registry_live_install(std::move(in));
    registry_live_world_begin();
    apply_registry_files(only_m);
    auto read_field = [](const char* reg, const char* id, const char* field) {
        std::string out;
        const KilnResult rc = registry_live_read(reg, id, field, &out);
        return rc == KILN_OK ? out : std::string("rc=") + std::to_string(rc);
    };
    check(read_field("balance", "game:balance", "levelCap") == "25" &&
              read_field("balance", "game:balance", "skillPointsPerLevel") == "7" && at<uint32_t>(WOOD_AT) == 50,
          "initial handoff: failed levelCap reads base 25, written skillPointsPerLevel reads 7, maxStack is 50 (got " +
              read_field("balance", "game:balance", "levelCap") + ", " +
              read_field("balance", "game:balance", "skillPointsPerLevel") + ", " + std::to_string(at<uint32_t>(WOOD_AT)) + ")");
    // Reload on the partial base: drop maxStack (reverts to game's 10) and raise skillPointsPerLevel (RestartRequired).
    g_files["m/content/a.json"] = R"({"registry": {"alter": [
        {"registry": "balance", "select": {"id": "game:balance"}, "field": "skillPointsPerLevel", "op": 9}]}})";
    apply_registry_files(only_m);
    check(at<uint32_t>(WOOD_AT) == 10 && restart_row("m", "skillPointsPerLevel") != nullptr,
          "after reload: removed maxStack reverted to 10 and changed skillPointsPerLevel queued RestartRequired");
    std::string errs;
    // Call rebuild_entry_stage twice in a row.
    for (int pass = 0; pass < 2; ++pass) {
        {
            std::lock_guard lock(store_mutex());
            g.entry_failures[{"items", "m:missing"}] = "entry unavailable in this world";
            rebuild_entry_stage();
            compose_changes();
            report(false);
        }
        const auto r = registry_live_result();
        if (!r) errs += "rebuild_entry_stage pass " + std::to_string(pass) + " missing report; ";
        else {
            if (r->fields.count(cap)) errs += "rebuild_entry_stage pass " + std::to_string(pass) + " revived failed levelCap; ";
            if (r->fields.count(stack)) errs += "rebuild_entry_stage pass " + std::to_string(pass) + " revived removed maxStack; ";
            if (!r->fields.count(sp) || r->fields.at(sp).result != registry::Value::integer(7))
                errs += "rebuild_entry_stage pass " + std::to_string(pass) + " lost written skillPointsPerLevel; ";
        }
        const std::string c = read_field("balance", "game:balance", "levelCap");
        const std::string s = read_field("balance", "game:balance", "skillPointsPerLevel");
        const std::string m = read_field("items", "game:material_t1_wood_logs", "maxStack");
        if (c != "25" || s != "7" || m != "10")
            errs += "rebuild_entry_stage pass " + std::to_string(pass) + " reads=(" + c + "," + s + "," + m + ") want (25,7,10); ";
    }
    // Now install the deferred full base whose data.result was composed from start_mods (before the reload).
    {
        registry::stage::LiveData data;
        data.base = g.in->base;
        data.ids = g.in->ids;
        data.nums = g.in->nums;
        data.decoded = g.in->decoded;
        data.result = registry::compose(*g.in->schema, data.base, {}, start_mods);
        std::lock_guard lock(store_mutex());
        install_live_base(std::move(data));
        report(false);
    }
    {
        const auto r = registry_live_result();
        if (!r) errs += "install_live_base missing report; ";
        else {
            if (r->fields.count(cap)) errs += "install_live_base revived failed levelCap; ";
            if (r->fields.count(stack)) errs += "install_live_base revived removed maxStack from start inputs; ";
            if (!r->fields.count(sp) || r->fields.at(sp).result != registry::Value::integer(7))
                errs += "install_live_base lost written skillPointsPerLevel; ";
        }
        if (!restart_row("m", "skillPointsPerLevel")) errs += "install_live_base dropped reload RestartRequired refusal; ";
        const std::string c = read_field("balance", "game:balance", "levelCap");
        const std::string s = read_field("balance", "game:balance", "skillPointsPerLevel");
        const std::string m = read_field("items", "game:material_t1_wood_logs", "maxStack");
        if (c != "25" || s != "7" || m != "10")
            errs += "install_live_base reads=(" + c + "," + s + "," + m + ") want (25,7,10); ";
    }
    check(errs.empty(), errs);
}

// compare-before-write in the report: another writer's value stays
void another_writer_in_the_report() {
    world();
    g_files = {{"bigstacks/content/a.json",
                R"({"registry": {"alter": [{"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "maxStack", "op": {"mul": 4}}]}})"}};
    const auto files = files_of({{"bigstacks", "bigstacks/content/a.json"}});
    stage(files);
    apply_registry_files(files);
    mem<uint32_t>(WOOD_AT, 777);  // a ShroudForge run-time write in kiln mode
    apply_registry_files(files);   // a pack reload
    check(at<uint32_t>(WOOD_AT) == 777, "the other writer's value stays");
    check(reported("was written by another writer after Kiln's layer: Kiln's edit not applied"), "and registry.json says so");
    check(json_field({"items", "game:material_t1_wood_logs", "maxStack"})["result"] == 777, "the report shows the other writer's effective value");
    // P32: the row names the Kiln place, never the game's debug or member names
    check(reported("items[game:material_t1_wood_logs].maxStack was written by another writer after Kiln's layer"), "the skipped row names the Kiln field");
    check(!reported("Material_T1_Wood_Logs") && !reported("maxStackSize"), "no game debug or member name in the row");
    // the drift probe: the slot another writer changed after Kiln's layer gets a best-effort writer row, last
    const auto row = json_field({"items", "game:material_t1_wood_logs", "maxStack"});
    check(!row["writers"].empty(), "the field row has writers: " + row.dump());
    const auto& last = row["writers"].back();
    check(last["kind"] == "drift" && last["certainty"] == "bestEffort" && last["value"] == 777 && !last.contains("mod") &&
              last["who"].get<std::string>().rfind("outside Kiln (best effort", 0) == 0,
          "the foreign write is a best-effort drift row: " + row["writers"].dump());
}
// sfi R3: kiln.assets' record of a ShroudForge package's run-time write (kiln mode, through the named loaded write), placed in
// game memory: the place's value before the package's run of writes and the value it left.
registry::RuntimeWrite runtime_write(size_t off, uint32_t before, uint32_t after, const char* writer, uint64_t id) {
    registry::RuntimeWrite w;
    w.addr = A(off), w.width = 4, w.writer = writer, w.id = id;
    std::memcpy(w.before, &before, 4);
    std::memcpy(w.after, &after, 4);
    return w;
}
// sfi R3: a ShroudForge package of kiln mode that wrote the field at run time after Kiln's layer is named per field, as an
// archive-writer package is: the skipped row names it, and its writer row is "runtimeWriter", certainty "named", in place of
// the best-effort drift row. kiln.assets is asked once per report, and only when a row needs a name. An unnamed record (an
// older kiln-sfi) or one that does not explain the value (it wrote over another value than Kiln's) keeps today's rows.
void runtime_writer_after_kilns_layer() {
    world();
    g_files = {{"bigstacks/content/a.json",
                R"({"registry": {"alter": [{"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "maxStack", "op": {"mul": 4}}]}})"}};
    const auto files = files_of({{"bigstacks", "bigstacks/content/a.json"}});
    const registry::FieldRef logs{"items", "game:material_t1_wood_logs", "maxStack"};
    stage(files);
    apply_registry_files(files);
    check(at<uint32_t>(WOOD_AT) == 40 && g_runtime_asked == 0, "Kiln's 40; a report with nothing to name never asks kiln.assets");
    mem<uint32_t>(WOOD_AT, 777);  // the package's write, recorded by kiln.assets
    g_runtime = {runtime_write(WOOD_AT, 40, 777, "shroudforge:big-sf", 5)};
    apply_registry_files(files);  // a pack reload: compare-before-write skips Kiln's write
    check(at<uint32_t>(WOOD_AT) == 777, "the package's value stays");
    check(reported("items[game:material_t1_wood_logs].maxStack was written by shroudforge:big-sf at run time after Kiln's layer: Kiln's edit not applied"),
          "the skipped row names the package");
    check(!reported("another writer"), "not another writer");
    auto row = json_field(logs);
    auto last = row["writers"].back();
    check(last["kind"] == "runtimeWriter" && last["certainty"] == "named" && last["who"] == "shroudforge:big-sf" && last["value"] == 777 &&
              last["op"] == 777 && !last.contains("mod") && row["winner"] == "shroudforge:big-sf" && row["result"] == 777,
          "a named run-time writer row, last: " + row.dump());
    for (const auto& w : row["writers"]) check(w["kind"] != "drift", "no drift row beside it: " + row.dump());
    check(g_runtime_asked == 1, "kiln.assets asked once for the report (" + std::to_string(g_runtime_asked) + ")");
    // the document, for a schema check of its rows (REGISTRY_LIVE_DOC: where to write it)
    if (const char* doc = std::getenv("REGISTRY_LIVE_DOC"))
        if (FILE* f = std::fopen(doc, "w")) {
            const std::string text = registry::report_json(registry_schema(), g_last_report, {}).dump(1);
            std::fwrite(text.data(), 1, text.size(), f);
            std::fclose(f);
        }
    // an older kiln-sfi: its write named nobody
    g_runtime = {runtime_write(WOOD_AT, 40, 777, "", 6)};
    apply_registry_files(files);
    check(reported("items[game:material_t1_wood_logs].maxStack was written by another writer after Kiln's layer"), "unnamed: another writer");
    last = json_field(logs)["writers"].back();
    check(last["kind"] == "drift" && last["certainty"] == "bestEffort", "unnamed: the best-effort row: " + last.dump());
    // a record that does not explain it: the package wrote over 10 (before Kiln's layer), so something else wrote after Kiln
    g_runtime = {runtime_write(WOOD_AT, 10, 777, "shroudforge:big-sf", 7)};
    apply_registry_files(files);
    check(reported("was written by another writer after Kiln's layer") && json_field(logs)["writers"].back()["kind"] == "drift",
          "not proven: today's rows");
    // a newer value than the record's: not the package's
    g_runtime = {runtime_write(WOOD_AT, 40, 700, "shroudforge:big-sf", 8)};
    apply_registry_files(files);
    check(json_field(logs)["writers"].back()["kind"] == "drift", "777 is not the 700 it wrote");
}
// sfi R3: the skipped revert names the package too
void runtime_writer_skipped_revert() {
    world();
    g_files = {{"bigstacks/content/a.json",
                R"({"registry": {"alter": [{"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "maxStack", "op": {"mul": 4}}]}})"}};
    stage(files_of({{"bigstacks", "bigstacks/content/a.json"}}));
    apply_registry_files(files_of({{"bigstacks", "bigstacks/content/a.json"}}));
    mem<uint32_t>(WOOD_AT, 777);
    g_runtime = {runtime_write(WOOD_AT, 40, 777, "shroudforge:big-sf", 5)};
    apply_registry_files({});  // the pack removed: Kiln's revert is skipped
    check(at<uint32_t>(WOOD_AT) == 777, "the package's value stays");
    check(reported("items[game:material_t1_wood_logs].maxStack was written by shroudforge:big-sf at run time after Kiln's layer: Kiln's revert not applied"),
          "the skipped revert names the package");
}
// sfi R3: a package that wrote the field at run time before Kiln's first write in this world (the drift probe's case: here the
// stage read 10, the package made it 12): a named row below the registry edit, and a named line
void runtime_writer_before_kilns_first_write() {
    world();
    g_files = {{"bigstacks/content/a.json",
                R"({"registry": {"alter": [{"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "maxStack", "op": {"mul": 4}}]}})"}};
    const auto files = files_of({{"bigstacks", "bigstacks/content/a.json"}});
    stage(files);
    mem<uint32_t>(WOOD_AT, 12);
    g_runtime = {runtime_write(WOOD_AT, 10, 12, "shroudforge:early", 3)};
    apply_registry_files(files);
    check(at<uint32_t>(WOOD_AT) == 48, "Kiln's x4 composes on the value the game holds");
    check(g_last_report.refused.empty(), "never a refusal");
    const auto row = json_field({"items", "game:material_t1_wood_logs", "maxStack"});
    check(row["writers"].size() == 2 && row["writers"][0]["kind"] == "runtimeWriter" && row["writers"][0]["certainty"] == "named" &&
              row["writers"][0]["who"] == "shroudforge:early" && row["writers"][0]["value"] == 12 && row["writers"][1]["kind"] == "registry" &&
              row["result"] == 48,
          "a named row below the registry edit: " + row.dump());
    const registry::Line* line = nullptr;
    for (const registry::Line& l : g_last_report.lines)
        if (l.field.id == "game:material_t1_wood_logs") line = &l;
    check(line && line->certainty == registry::Certainty::Named && line->kind == registry::LineKind::ComposedOn && line->winner == "bigstacks" &&
              line->loser == "shroudforge:early" &&
              line->text.find("shroudforge:early changed it at run time after the stage read it (10 -> 12") != std::string::npos &&
              line->text.find("best effort") == std::string::npos,
          "one named line: " + (line ? line->text : std::string("none")));
    // the record does not take it back to what the stage read: the best-effort row
    world();
    g_files = {{"bigstacks/content/a.json",
                R"({"registry": {"alter": [{"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "maxStack", "op": {"mul": 4}}]}})"}};
    stage(files);
    mem<uint32_t>(WOOD_AT, 12);
    g_runtime = {runtime_write(WOOD_AT, 11, 12, "shroudforge:early", 3)};
    apply_registry_files(files);
    check(json_field({"items", "game:material_t1_wood_logs", "maxStack"})["writers"][0]["kind"] == "drift", "11 is not what the stage read");
}

// P32: a skipped revert (the pack removed after another writer took the slot) still names the Kiln place it had
void skipped_revert_names_the_kiln_place() {
    world();
    g_files = {{"bigstacks/content/a.json",
                R"({"registry": {"alter": [{"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "maxStack", "op": {"mul": 4}}]}})"}};
    stage(files_of({{"bigstacks", "bigstacks/content/a.json"}}));
    apply_registry_files(files_of({{"bigstacks", "bigstacks/content/a.json"}}));
    mem<uint32_t>(WOOD_AT, 777);
    apply_registry_files({});  // the pack removed: Kiln's revert is skipped
    check(at<uint32_t>(WOOD_AT) == 777, "the other writer's value stays");
    check(reported("items[game:material_t1_wood_logs].maxStack was written by another writer after Kiln's layer: Kiln's revert not applied"),
          "the skipped revert names the Kiln field");
    check(!reported("Material_T1_Wood_Logs") && !reported("maxStackSize"), "no game debug or member name in the row");
}

// The drift probe (commitment 7): a value that changed outside Kiln between the stage's read (10) and Kiln's first write at
// world load (12) is a best-effort writer row with a line, never a refusal; Kiln's relative edit composes on what the game
// holds. Without drift no such row; an entry the stage read the same as the game has none.
void drift_probe() {
    world();
    g_files = {{"bigstacks/content/a.json",
                R"({"registry": {"alter": [{"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "maxStack", "op": {"mul": 4}},
                                           {"registry": "items", "select": {"id": "game:material_stone"}, "field": "maxStack", "op": {"mul": 2}}]}})"}};
    const auto files = files_of({{"bigstacks", "bigstacks/content/a.json"}});
    stage(files);
    mem<uint32_t>(WOOD_AT, 12);  // another DLL engine wrote the logs' stack size after resources-ready
    apply_registry_files(files);
    check(at<uint32_t>(WOOD_AT) == 48, "Kiln's x4 composes on the value the game holds");
    check(g_last_report.refused.empty(), "drift is never a refusal");
    const auto row = json_field({"items", "game:material_t1_wood_logs", "maxStack"});
    check(row["writers"].size() == 2 && row["writers"][0]["kind"] == "drift" && row["writers"][0]["certainty"] == "bestEffort" &&
              row["writers"][0]["value"] == 12 && row["writers"][1]["kind"] == "registry" && row["result"] == 48,
          "a drift row below the registry edit: " + row.dump());
    check(row["base"]["value"] == 10, "the base stays what the stage read");
    const registry::Line* line = nullptr;
    for (const registry::Line& l : g_last_report.lines)
        if (l.field.id == "game:material_t1_wood_logs") line = &l;
    check(line && line->certainty == registry::Certainty::BestEffort && line->kind == registry::LineKind::ComposedOn && line->winner == "bigstacks" &&
              line->text.find("changed outside Kiln") != std::string::npos && line->text.find("best effort") != std::string::npos,
          "one best-effort line: " + (line ? line->text : std::string("none")));
    const auto stone = json_field({"items", "game:material_stone", "maxStack"});
    check(stone["writers"].size() == 1 && stone["writers"][0]["kind"] == "registry", "no drift where the game holds what the stage read");
    // a reload checks again: the drift row stays (the slot's original is the value before Kiln's first write)
    apply_registry_files(files);
    check(json_field({"items", "game:material_t1_wood_logs", "maxStack"})["writers"][0]["kind"] == "drift", "a reload reports it again");
}
// registry-followups 1 (the compat rehearsal: EMF's big_stacks raised the logs to 1200 after the world load's report, and
// registry.json said 300 until the next pack reload). A write made after the report reaches registry.json without a reload:
// another loader's code change through kiln.content (as EMF's set_item_max_stack makes one) once the store's generation moved
// and a short wait passed, and a write outside Kiln's store (a DLL writing game memory) at the next modest timer. Looks in
// between do nothing (never per tick), a look that finds nothing changed rebuilds nothing, and a drift row is never a refusal.
uint64_t g_now = 1000;
void later_writes_reach_the_report() {
    world();
    g_registry_now_ms = [] { return g_now; };
    g_files = {{"compat/content/a.json",
                R"({"registry": {"alter": [{"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "maxStack", "op": 30}]}})"}};
    const auto files = files_of({{"compat", "compat/content/a.json"}});
    stage(files);
    registry_live_world_begin();
    apply_registry_files(files);
    const registry::FieldRef logs{"items", "game:material_t1_wood_logs", "maxStack"};
    check(at<uint32_t>(WOOD_AT) == 30 && json_field(logs)["result"] == 30, "the world load's report: the registry's 30");
    const int reports = g_reports;
    const size_t refused = g_last_report.refused.size();
    // EMF's big_stacks after the report: a code layer through kiln.content's set() (its source in the game's words)
    uint8_t b[4] = {120, 0, 0, 0};
    store_put(CODE, next_code_seq(), KILN_CONTENT_ITEMS, WOOD, 0, -1, A(WOOD_AT), 4, b, "owner 44: items Material_T1_Wood_Logs.maxStackSize");
    store_flush(nullptr);
    check(at<uint32_t>(WOOD_AT) == 120, "the code change is in the game");
    registry_live_publish();
    check(g_reports == reports, "not at the next tick: the look waits");
    g_now += 500;
    registry_live_publish();
    check(g_reports == reports, "nor half a second later");
    g_now += 2000;
    registry_live_publish();
    check(g_reports == reports + 1, "the store moved and the wait passed: registry.json is rebuilt (" + std::to_string(g_reports - reports) + ")");
    auto row = json_field(logs);
    check(row["result"] == 120 && row["writers"].back()["kind"] == "code" && row["writers"].back()["certainty"] == "certain",
          "the report has the later code writer: " + row.dump());
    // nothing changed since: later looks rebuild nothing, also a mod that sets the same value again
    g_now += 20000;
    registry_live_publish();
    store_put(CODE, next_code_seq(), KILN_CONTENT_ITEMS, WOOD, 0, -1, A(WOOD_AT), 4, b, "owner 44: items Material_T1_Wood_Logs.maxStackSize");
    store_flush(nullptr);
    g_now += 3000;
    registry_live_publish();
    check(g_reports == reports + 1, "the same value set again rebuilds nothing (" + std::to_string(g_reports - reports) + ")");
    // a write outside Kiln's store: the store's generation does not move, the timer's look finds it
    mem<uint32_t>(WOOD_AT, 777);
    g_now += 1000;
    registry_live_publish();
    check(g_reports == reports + 1, "not before the timer");
    g_now += 15000;
    registry_live_publish();
    check(g_reports == reports + 2, "the timer's look rebuilds registry.json (" + std::to_string(g_reports - reports) + ")");
    row = json_field(logs);
    const auto& last = row["writers"].back();
    check(row["result"] == 777 && last["kind"] == "drift" && last["certainty"] == "bestEffort" && last["value"] == 777 &&
              last["who"].get<std::string>().rfind("outside Kiln (best effort", 0) == 0 && row["winner"] == last["who"],
          "a later write outside Kiln is a best-effort row, last: " + row.dump());
    bool line = false;
    for (const registry::Line& l : g_last_report.lines)
        line = line || (l.field == logs && l.certainty == registry::Certainty::BestEffort && l.text.find("after Kiln's last write") != std::string::npos);
    check(line, "with a best-effort line");
    check(g_last_report.refused.size() == refused, "never a refusal");
    check(at<uint32_t>(WOOD_AT) == 777, "and nothing was written over it");
    g_registry_now_ms = &steady_ms;
}
// sfi R3: a package's run-time write after the world load's report, found by the later-writes look: a named row, last, and a
// named line
void runtime_writer_later_write() {
    world();
    g_registry_now_ms = [] { return g_now; };
    g_files = {{"compat/content/a.json",
                R"({"registry": {"alter": [{"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "maxStack", "op": 30}]}})"}};
    const auto files = files_of({{"compat", "compat/content/a.json"}});
    stage(files);
    registry_live_world_begin();
    apply_registry_files(files);
    const registry::FieldRef logs{"items", "game:material_t1_wood_logs", "maxStack"};
    check(at<uint32_t>(WOOD_AT) == 30, "the registry's 30");
    const int reports = g_reports;
    mem<uint32_t>(WOOD_AT, 999);
    g_runtime = {runtime_write(WOOD_AT, 30, 999, "shroudforge:late-sf", 9)};
    g_now += 20000;
    registry_live_publish();
    check(g_reports == reports + 1, "the look rebuilt registry.json");
    const auto row = json_field(logs);
    const auto& last = row["writers"].back();
    check(row["result"] == 999 && last["kind"] == "runtimeWriter" && last["certainty"] == "named" && last["who"] == "shroudforge:late-sf" &&
              last["value"] == 999 && row["winner"] == "shroudforge:late-sf",
          "a named row, last: " + row.dump());
    bool line = false;
    for (const registry::Line& l : g_last_report.lines)
        line = line || (l.field == logs && l.certainty == registry::Certainty::Named && l.winner == "shroudforge:late-sf" && l.loser == "compat" &&
                        l.text == "items[game:material_t1_wood_logs].maxStack: shroudforge:late-sf changed it at run time after Kiln's last write in this world (30 -> 999)");
    check(line, "with a named line");
    check(g_last_report.refused.empty() && at<uint32_t>(WOOD_AT) == 999, "never a refusal, nothing written over it");
    g_registry_now_ms = &steady_ms;
}
// registry-followups 1: a code writer's row names the Kiln place and the mod, never the game's debug or member names (the
// rehearsal's "owner 67: items Material_T1_Wood_Logs.maxStackSize", EMF's big_stacks). kiln.content's own calls (set, set_stacks,
// set_ref, kiln.gamedata's values) describe their layer in the game's words after the owner's label, and kiln.log's conflict
// lines keep that; registry.json names "<mod>: <Kiln place>": the mod the owner's label gives, else the core's id of the owner
// ("emf:big_stacks"), else the label. A source the mod chose itself (Content.Apply's label, a file name) stays as it is.
void code_writers_are_named_in_kiln_words() {
    world();
    g_owner_name = [](KilnOwner o) -> std::string { return o == CODE ? "emf:big_stacks" : ""; };
    g_files = {{"compat/content/a.json",
                R"({"registry": {"alter": [{"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "maxStack", "op": 30}]}})"}};
    const auto files = files_of({{"compat", "compat/content/a.json"}});
    stage(files);
    registry_live_world_begin();
    apply_registry_files(files);
    auto code = [](KilnOwner owner, uint32_t v, const std::string& source) {
        uint8_t b[4];
        std::memcpy(b, &v, 4);
        check(store_put(owner, next_code_seq(), KILN_CONTENT_ITEMS, WOOD, 0, -1, A(WOOD_AT), 4, b, source), "code layer " + source);
    };
    set_owner_label(45, "mod bigstacks");
    set_owner_label(46, "mod chosen");
    set_owner_label(48, "mod files");
    code(CODE, 120, "owner 44: items Material_T1_Wood_Logs.maxStackSize");      // EMF's big_stacks through kiln.content's set()
    code(45, 121, "mod bigstacks: items Material_T1_Wood_Logs.maxStackSize");   // a Kiln mod's Content set()
    code(46, 122, "chosen x2: items *");                                         // Content.Apply with the mod's own label
    code(47, 123, "owner 47: items Material_T1_Wood_Logs.maxStackSize");        // an owner the core has no id for
    code(48, 124, "mod files: content/b.json: items Material_T1_Wood_Logs");     // ApplyFile: the mod's file and its own selector
    store_flush(nullptr);
    apply_registry_files(files);  // a reload rebuilds the rows
    const auto row = json_field({"items", "game:material_t1_wood_logs", "maxStack"});
    std::vector<registry::json> codes;
    for (const auto& w : row["writers"])
        if (w["kind"] == "code") codes.push_back(w);
    check(codes.size() == 5, "five code writers: " + row["writers"].dump());
    const std::string place = "items[game:material_t1_wood_logs].maxStack";
    check(codes[0]["who"] == "emf:big_stacks: " + place && !codes[0].contains("mod"), "the core's id of an unlabelled owner: " + codes[0].dump());
    check(codes[1]["who"] == "bigstacks: " + place && codes[1]["mod"] == "bigstacks", "a labelled mod: " + codes[1].dump());
    check(codes[2]["who"] == "chosen x2: items *" && codes[2]["mod"] == "chosen", "the mod's own label stays: " + codes[2].dump());
    check(codes[3]["who"] == "owner 47: " + place, "no id for the owner: its label, and the Kiln place: " + codes[3].dump());
    check(codes[4]["who"] == "mod files: content/b.json: items Material_T1_Wood_Logs" && codes[4]["mod"] == "files",
          "a file and selector the mod wrote stay: " + codes[4].dump());
    check(row["winner"] == "mod files: content/b.json: items Material_T1_Wood_Logs" && row["result"] == 124, "the last code writer wins");
    for (size_t i : {size_t(0), size_t(1), size_t(3)}) {
        const std::string text = codes[i].dump();
        check(text.find("Material_T1_Wood_Logs") == std::string::npos && text.find("maxStackSize") == std::string::npos,
              "no game debug or member name in Kiln's own wording: " + text);
    }
    // kiln.log's conflict lines keep the store's own text (diagnostics)
    bool kept = false;
    for (const Conflict& c : store_conflicts()) kept = kept || c.loser == "owner 44: items Material_T1_Wood_Logs.maxStackSize";
    check(kept, "the store's conflicts keep their text");
}
// registry-followups 3 (the compat rehearsal's mixed set: BigStacks' Content.Apply {"mul": 4, "max": 9999, "raiseOnly": true}
// gave wood logs 1000 over the registry's 2000). Content.* changes made by code sit above registry edits (D1, services/
// registry.md), and a data-pack op made by code is computed on the game's original value (services/content.md "an op relative
// to the game's original value"; raiseOnly: "never below the game's value"), never on what the registry made of it. That is
// 31.15's behaviour and stays (a later code layer wins, at the value it computed); registry.json now says so: one certain
// "overridden" line naming the code writer, the registry edit it replaced and both values. No line when code sets the
// registry's own value.
void code_over_a_registry_value_is_reported() {
    world();
    g_files = {{"m/content/a.json",
                R"({"registry": {"alter": [{"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "maxStack", "op": {"mul": 200}}]}})"}};
    const auto files = files_of({{"m", "m/content/a.json"}});
    stage(files);
    registry_live_world_begin();
    apply_registry_files(files);
    check(at<uint32_t>(WOOD_AT) == 2000, "the registry's x200 over the game's 10");
    // BigStacks: Content.Apply's x4 raiseOnly, computed by kiln.content on the game's 10, a code layer of 40
    set_owner_label(45, "mod bigstacks");
    uint8_t b[4] = {40, 0, 0, 0};
    store_put(45, next_code_seq(), KILN_CONTENT_ITEMS, WOOD, 0, -1, A(WOOD_AT), 4, b, "bigstacks x4 max 9999: items *");
    store_flush(nullptr);
    apply_registry_files(files);
    check(at<uint32_t>(WOOD_AT) == 40, "the code layer above the registry wins, at the value it computed (31.15's behaviour, kept)");
    const registry::FieldRef logs{"items", "game:material_t1_wood_logs", "maxStack"};
    const auto row = json_field(logs);
    check(row["result"] == 40 && row["winner"] == "bigstacks x4 max 9999: items *", "the report's result and winner: " + row.dump());
    const registry::Line* line = nullptr;
    for (const registry::Line& l : g_last_report.lines)
        if (l.field == logs && l.loser == "m") line = &l;
    check(line && line->kind == registry::LineKind::Overridden && line->certainty == registry::Certainty::Certain &&
              line->winner == "bigstacks x4 max 9999: items *" && line->text.find("sets 40 over m's 2000") != std::string::npos &&
              line->text.find("game's value, 10") != std::string::npos,
          "one overridden line names the code writer and the registry edit it replaced: " + (line ? line->text : std::string("none")));
    check(g_last_report.refused.empty(), "never a refusal");
    // code that sets the registry's own value: no line
    uint8_t same[4];
    const uint32_t v = 2000;
    std::memcpy(same, &v, 4);
    store_put(45, next_code_seq(), KILN_CONTENT_ITEMS, WOOD, 0, -1, A(WOOD_AT), 4, same, "bigstacks x4 max 9999: items *");
    store_flush(nullptr);
    apply_registry_files(files);
    bool any = false;
    for (const registry::Line& l : g_last_report.lines) any = any || (l.field == logs && l.loser == "m");
    check(!any && at<uint32_t>(WOOD_AT) == 2000, "code that keeps the registry's value: no line");
    // the value code's op was computed on is the one kiln.content holds as the original (the game's before any Kiln layer),
    // not the stage's base: here another loader made it 12 before Kiln's first write (a drift row), and the line says 12
    world();
    stage(files);
    registry_live_world_begin();
    mem<uint32_t>(WOOD_AT, 12);
    apply_registry_files(files);
    uint8_t c[4] = {48, 0, 0, 0};
    store_put(45, next_code_seq(), KILN_CONTENT_ITEMS, WOOD, 0, -1, A(WOOD_AT), 4, c, "bigstacks x4 max 9999: items *");
    store_flush(nullptr);
    apply_registry_files(files);
    line = nullptr;
    for (const registry::Line& l : g_last_report.lines)
        if (l.field == logs && l.loser == "m") line = &l;
    check(line && line->text.find("sets 48 over m's 2400") != std::string::npos && line->text.find("game's value, 12,") != std::string::npos,
          "the value code computed on: " + (line ? line->text : std::string("none")));
}
// Review of G4 (its lab C: registry.json had wood logs 1000 with no BigStacks row while the game held 2000). The live report
// does pick up a later code layer under a generation-1 row: the late look rebuilds it, the code row then the stack band's row
// over it, with the game's value. Lab C's file was the one written after the stop (BigStacks reverted, the world's live rows
// dropped at its end: the stage's own composition, no code band there), not the running world's.
void later_code_under_a_generation_one_row_reaches_the_report() {
    world();
    g_registry_now_ms = [] { return g_now; };
    g_generations = {{"gate-pack-test", 1}};
    g_files = {{"gate-pack-test/content/a.json",
                R"({"registry": {"alter": [{"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "maxStack", "op": {"mul": 2}}]}})"}};
    const auto files = files_of({{"gate-pack-test", "gate-pack-test/content/a.json"}});
    stage(files);
    registry_live_world_begin();
    put_pack(WOOD_AT, 50);  // an older mod's data pack (registry-compat-test's old.json in the lab)
    store_flush(nullptr);
    apply_registry_files(files);
    const registry::FieldRef logs{"items", "game:material_t1_wood_logs", "maxStack"};
    auto row = json_field(logs);
    check(at<uint32_t>(WOOD_AT) == 100 && row["result"] == 100, "the world load: x2 over the old pack's 50: " + row.dump());
    const int reports = g_reports;
    // BigStacks (built before the Gate) after the world load: its Content code x4 on the game's 10 = 40, under the stack band
    set_owner_label(45, "mod bigstacks");
    uint8_t b[4] = {40, 0, 0, 0};
    store_put(45, next_code_seq(), KILN_CONTENT_ITEMS, WOOD, 0, -1, A(WOOD_AT), 4, b, "bigstacks x4 max 9999: items *");
    store_flush(nullptr);
    check(at<uint32_t>(WOOD_AT) == 80, "the game: the generation-1 x2 over the code's 40: " + std::to_string(at<uint32_t>(WOOD_AT)));
    g_now += 2500;
    registry_live_publish();
    check(g_reports == reports + 1, "the late look rebuilt registry.json (" + std::to_string(g_reports - reports) + ")");
    row = json_field(logs);
    const auto& w = row["writers"];
    check(row["result"] == 80 && row["winner"] == "gate-pack-test" && w.size() >= 3 && w[w.size() - 2]["kind"] == "code" &&
              w[w.size() - 2]["who"] == "bigstacks x4 max 9999: items *" && w[w.size() - 1]["mod"] == "gate-pack-test" && w[w.size() - 1]["value"] == 80,
          "the report: the old pack, the code row, then the generation-1 row over it, the game's value: " + row.dump());
    g_generations.clear();
}
// Review (registry-followups 1): the later-writes look runs in the tick's publish under the store's lock, and read every bound
// slot in one tick (a slot's bytes and its store signature): about 19 ms at 40,000 slots with four layers each (a loot or
// stacks pack over every entry binds that many), every 10 s, and every 2 s while the store moves, also holding up the game's
// job threads waiting for the lock. A look now reads at most kLateBatch slots a tick and goes on at the next ticks; a write
// it finds anywhere is in registry.json within the look's ticks, as before.
void later_writes_look_a_batch_a_tick() {
    world();
    g_registry_now_ms = [] { return g_now; };
    constexpr size_t kBulk = 2500;  // more than two batches
    constexpr size_t kBulkAt = 0x50000;
    Registry& I = g_regs[KILN_CONTENT_ITEMS];
    std::vector<std::string> names;
    for (size_t i = 0; i < kBulk; ++i) names.push_back("Bulk_" + std::to_string(i));
    for (size_t i = 0; i < kBulk; ++i) {
        uint8_t guid[16] = {0xB0, 0x1C};
        std::memcpy(guid + 4, &i, sizeof i);
        add_entry(I, static_cast<uint32_t>(0x100000 + i), names[i].c_str(), kBulkAt + i * 4, guid);
        mem<uint32_t>(kBulkAt + i * 4, 20);
    }
    g_stage_extra = [](RegistryLive& in) {
        for (size_t i = 0; i < kBulk; ++i) {
            const std::string id = "game:bulk_" + std::to_string(i);
            registry::BaseModel::Entry e;
            e.id = id;
            e.fields["maxStack"] = registry::Value::integer(20);
            in.base.registries["items"].push_back(e);
            in.ids["items|" + id] = guid_text(g_regs[KILN_CONTENT_ITEMS].get(static_cast<uint32_t>(0x100000 + i))->guid);
            in.nums["items|" + id] = static_cast<uint32_t>(0x100000 + i);
        }
    };
    g_files = {{"bulk/content/a.json",
                R"({"registry": {"alter": [{"registry": "items", "select": {"id": "game:bulk_*"}, "field": "maxStack", "op": {"mul": 2}}]}})"}};
    const auto files = files_of({{"bulk", "bulk/content/a.json"}});
    stage(files);
    registry_live_world_begin();
    apply_registry_files(files);
    check(at<uint32_t>(kBulkAt) == 40 && at<uint32_t>(kBulkAt + (kBulk - 1) * 4) == 40, "the pack's x2 on every bulk item");
    const int reports = g_reports;
    g_now += 11000;  // the timer's look is due
    g_rd_calls = 0;
    registry_live_publish();
    check(g_rd_calls <= kLateBatch, "one tick of the look reads at most a batch of slots (" + std::to_string(g_rd_calls) + " reads)");
    check(g_reports == reports, "nothing changed so far");
    // a write outside Kiln on the last bound slot: found by the same look, a batch a tick
    mem<uint32_t>(kBulkAt + (kBulk - 1) * 4, 777);
    int ticks = 1;
    for (; ticks < 16 && g_reports == reports; ++ticks) {
        g_rd_calls = 0;
        registry_live_publish();
        check(g_reports != reports || g_rd_calls <= kLateBatch, "every tick of the look reads at most a batch (" + std::to_string(g_rd_calls) + ")");
    }
    check(g_reports == reports + 1, "the write is in registry.json within the look (" + std::to_string(ticks) + " ticks)");
    const auto row = json_field({"items", "game:bulk_" + std::to_string(kBulk - 1), "maxStack"});
    check(row["result"] == 777 && row["writers"].back()["kind"] == "drift", "a best-effort row, last: " + row.dump());
    // the next look starts over from the new report: nothing changed since, nothing rebuilt
    const int after = g_reports;
    g_now += 11000;
    for (int t = 0; t < 16; ++t) registry_live_publish();
    check(g_reports == after, "a whole look over unchanged slots rebuilds nothing");
    g_registry_now_ms = &steady_ms;
}
// Review (registry-followups 1): kiln.gamedata's values (t_set, t_set_json) word their layer "<label>: items <game name>.<config
// path>" as kiln.content's do, on a slot of a gamedata kind: the config value items.manaCost and items.staminaCost write. Its
// row kept the game's item and member names ("mod spelltweaks: items Sword_T2.impactValues.0xaf236ece.value"); it is in Kiln
// words like the other code writers.
void gamedata_code_writer_in_kiln_words() {
    world();
    g_files = {{"m/content/a.json",
                R"({"registry": {"alter": [{"registry": "items", "select": {"id": "game:sword_t2"}, "field": "manaCost", "op": {"mul": 1.5}}]}})"}};
    const auto files = files_of({{"m", "m/content/a.json"}});
    stage(files);
    registry_live_world_begin();
    apply_registry_files(files);
    check(at<float>(SWORD_AT + 0x40) == 15.0f, "the registry's x1.5 on the mana cost");
    set_owner_label(45, "mod spelltweaks");
    const float v = 20.0f;
    uint8_t b[4];
    std::memcpy(b, &v, 4);
    // as gamedata_api.cpp t_set_json puts it, on the config value's slot (gd_item_config_slot: a gamedata kind, the item's id)
    check(store_put(45, next_code_seq(), 1000, SWORD, 7, -1, A(SWORD_AT + 0x40), 4, b, "mod spelltweaks: items Sword_T2.impactValues.0xaf236ece.value"),
          "kiln.gamedata's code layer");
    store_flush(nullptr);
    apply_registry_files(files);
    const auto row = json_field({"items", "game:sword_t2", "manaCost"});
    registry::json code;
    for (const auto& w : row["writers"])
        if (w["kind"] == "code") code = w;
    check(!code.is_null() && code["who"] == "spelltweaks: items[game:sword_t2].manaCost" && code["mod"] == "spelltweaks",
          "the mod and the Kiln place: " + row["writers"].dump());
    check(row.dump().find("Sword_T2") == std::string::npos && row.dump().find("impactValues") == std::string::npos,
          "no game item or member name in the row: " + row.dump());
}
// Review (registry-followups 3): the code-over-registry line said the code writer "sets" the value the game holds now. After a
// later write outside Kiln (the late look's best-effort row) that is the other writer's value, not the code's: the line named
// BigStacks as setting 777, and a code layer that kept the registry's own value got the line too. It names the value the
// code layer gives; the write outside Kiln has its own best-effort line.
void code_over_registry_line_names_the_code_value() {
    world();
    g_registry_now_ms = [] { return g_now; };
    g_files = {{"m/content/a.json",
                R"({"registry": {"alter": [{"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "maxStack", "op": {"mul": 200}}]}})"}};
    const auto files = files_of({{"m", "m/content/a.json"}});
    stage(files);
    registry_live_world_begin();
    apply_registry_files(files);
    const registry::FieldRef logs{"items", "game:material_t1_wood_logs", "maxStack"};
    set_owner_label(45, "mod bigstacks");
    auto code = [](uint32_t v) {
        uint8_t b[4];
        std::memcpy(b, &v, 4);
        store_put(45, next_code_seq(), KILN_CONTENT_ITEMS, WOOD, 0, -1, A(WOOD_AT), 4, b, "bigstacks x4 max 9999: items *");
        store_flush(nullptr);
    };
    auto code_line = [&]() -> const registry::Line* {
        for (const registry::Line& l : g_last_report.lines)
            if (l.field == logs && l.loser == "m" && l.certainty == registry::Certainty::Certain) return &l;
        return nullptr;
    };
    code(40);
    apply_registry_files(files);
    mem<uint32_t>(WOOD_AT, 777);  // a DLL writes the game's memory after it
    g_now += 11000;
    registry_live_publish();
    auto row = json_field(logs);
    check(row["result"] == 777 && row["writers"].back()["kind"] == "drift", "the late look's best-effort row: " + row.dump());
    const registry::Line* line = code_line();
    check(line && line->text.find("sets 40 over m's 2000") != std::string::npos && line->text.find("777") == std::string::npos,
          "the line names what the code layer sets: " + (line ? line->text : std::string("none")));
    // code that keeps the registry's value, then a write outside Kiln: the code replaced nothing, no code line
    code(2000);
    apply_registry_files(files);
    check(at<uint32_t>(WOOD_AT) == 2000 && !code_line(), "code that keeps the registry's value: no line");
    mem<uint32_t>(WOOD_AT, 777);
    g_now += 11000;
    registry_live_publish();
    row = json_field(logs);
    check(row["result"] == 777, "the write outside Kiln is in the report: " + row.dump());
    check(!code_line(), "still no code line: " + (code_line() ? code_line()->text : std::string()));
    g_registry_now_ms = &steady_ms;
}
// Review (registry-writers): an entry an old boot document wrote (boot_bridge.cpp's entry mark: a path no Kiln field's row
// covers, such as a formula's input or "[*]" over a registry's elements) holds Kiln's own patch where the stage read the
// value before it: the drift probe never calls that change another loader's. An entry no document wrote is still checked.
void drift_probe_kiln_boot_patch() {
    world();
    g_files = {{"bigstacks/content/a.json",
                R"({"registry": {"alter": [{"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "maxStack", "op": {"mul": 4}},
                                           {"registry": "items", "select": {"id": "game:material_stone"}, "field": "maxStack", "op": {"mul": 2}}]}})"}};
    const auto files = files_of({{"bigstacks", "bigstacks/content/a.json"}});
    registry::OldWrite mark;
    mark.kind = registry::WriterKind::OldPatch, mark.mod = "oldmod", mark.who = "oldmod/stacks", mark.field = {"items", "game:material_t1_wood_logs", ""};
    stage(files, {}, "", {}, {mark});
    mem<uint32_t>(WOOD_AT, 12);   // oldmod's boot patch: the game holds 12 where the stage read 10
    mem<uint32_t>(STONE_AT, 70);  // the stone: no document wrote it, so a change there is still drift
    apply_registry_files(files);
    check(at<uint32_t>(WOOD_AT) == 48, "Kiln's x4 composes on the value the game holds");
    const auto logs = json_field({"items", "game:material_t1_wood_logs", "maxStack"});
    for (const auto& w : logs["writers"]) check(w["kind"] != "drift", "no drift row on an entry Kiln's boot patch wrote: " + logs.dump());
    for (const registry::Line& l : g_last_report.lines)
        check(!(l.field.id == "game:material_t1_wood_logs" && l.certainty == registry::Certainty::BestEffort), "no best-effort line there: " + l.text);
    const auto stone = json_field({"items", "game:material_stone", "maxStack"});
    check(!stone["writers"].empty() && stone["writers"][0]["kind"] == "drift" && stone["writers"][0]["value"] == 70,
          "an entry no document wrote is still checked: " + stone.dump());
}
// start speed (dev.32 round 3): the handoff builds no second index of the base; the first live change builds it, once. A data-only
// start's partial base composes its own sections without a first-use preparation; a section that names more prepares the whole
// base first.
void lazy_live_index_and_partial_base() {
    world();
    g_files = {{"m/content/a.json", R"({"registry": {"alter": [{"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "maxStack", "op": 20}]}})"}};
    auto files = files_of({{"m", "m/content/a.json"}});
    const uint64_t before = registry_live_prepared_builds();
    stage(files);
    registry_live_world_begin();
    apply_registry_files(files);
    check(registry_live_prepared_builds() == before, "install and the world's first application build no index of the base");
    uint64_t h = 0;
    RegistryLiveReply reply;
    check(registry_live_begin(77, "change", 4, &h) == KILN_OK, "begin");
    registry_live_submit(77, h, R"({"ir":1,"mod":"change","stage":"alter","edits":[{"registry":"items","select":"game:material_t1_wood_logs","field":"maxStack","op":{"mul":3}}]})", &reply, nullptr);
    check(registry_live_commit(77, h, &reply) == KILN_OK && at<uint32_t>(WOOD_AT) == 60, "a live change composes over the pack's 20: 60");
    check(registry_live_prepared_builds() == before + 1, "the first live change built the index, once");
    // a partial base (a data-only start): its prepare runs only for sections that name what it does not hold
    world();
    int prepares = 0;
    g_stage_extra = [&prepares](RegistryLive& in) {
        in.partial_base = true;
        in.decoded = {"items.maxStack"};
        in.prepare = [&prepares](registry::stage::LiveData*, std::string* why) { ++prepares; *why = "test: no whole base here"; return false; };
    };
    stage(files);
    registry_live_world_begin();
    apply_registry_files(files);
    check(prepares == 0 && at<uint32_t>(WOOD_AT) == 20, "its own sections apply over the partial base, no first-use preparation");
    // (a registry the partial base holds nothing of: this fixture's stage() marks the items, recipes, loot, drops and skills fields decoded)
    g_files["m/content/b.json"] = R"({"registry": {"alter": [{"registry": "balance", "select": {"id": "game:balance"}, "field": "levelCap", "op": 60}]}})";
    apply_registry_files(files_of({{"m", "m/content/a.json"}, {"m", "m/content/b.json"}}));
    check(prepares == 1, "a section naming a field the partial base does not hold asks for the whole base first");
}

// G4: the old code APIs as front-ends for a mod built for the Gate (code_frontend.h): its ContentEntry.Set of a one-to-one path
// is its retained live registry change (in the stack band, above an older mod's code, replaced whole at each write, taken off by
// reset), Content.Apply / block rules the same for every such value of the document (the rest stays the code band), and a mod
// built before the Gate is not one (its writes are the code band as before).
std::string fake_bound_mod(KilnOwner owner, bool* revoked);  // below (kiln.registry.live's C table cases)
void content_front_end_for_a_gate_mod() {
    world();
    g_files.clear();
    g_generations = {{"change", 1}};
    stage({});
    registry_live_world_begin();
    apply_registry_files({});
    registry::stage::LiveTableEnv env;
    env.bound_mod = &fake_bound_mod;
    env.generation = [] { return uint64_t(1); };
    registry::stage::live_table(env);
    std::string mod, field, why;
    registry::json kv;
    check(codefront::gate_owner(77, &mod) && mod == "change", "owner 77's mod is built for the Gate");
    check(!codefront::gate_owner(55, &mod) && !codefront::gate_owner(99, &mod), "an owner bound to no mod, a revoked one: not");
    check(registry_live_content_field("items", "maxStackSize", 5, &field, &kv, &why) && field == "maxStack" && kv == 5, "maxStackSize is items.maxStack one to one");
    check(registry_live_content_field("items", "rarity", "Epic", &field, &kv, &why) && field == "rarity" && kv == "epic", "an enum: the game's name as Kiln's");
    const bool formula = registry_live_content_field("items", "damageSetup.dmgMod", 2, &field, &kv, &why);
    check(!formula && why.find("one to one") != std::string::npos, "a formula's member (items.power reads it with two more) is not one to one: " + why);
    check(!registry_live_content_field("items", "noSuchMember", 2, &field, &kv, &why), "a member no Kiln field maps: no");
    // an older mod's Content code (40 on wood logs, generation 0), then the Gate mod's ContentEntry.Set x3: 120 (the value beneath)
    set_owner_label(45, "mod oldmod");
    uint8_t b[4] = {40, 0, 0, 0};
    store_put(45, next_code_seq(), KILN_CONTENT_ITEMS, WOOD, 0, -1, A(WOOD_AT), 4, b, "oldmod: items Material_T1_Wood_Logs.maxStackSize");
    store_flush(nullptr);
    check(codefront::set(77, "change", "items", "Material_T1_Wood_Logs", "maxStackSize", codefront::ojson{{"mul", 3}}, &why) && at<uint32_t>(WOOD_AT) == 120,
          "the Gate mod's write is its registry edit, x3 over the older mod's code: " + std::to_string(at<uint32_t>(WOOD_AT)) + " " + why);
    Slot slot;
    check(store_slot_copy(A(WOOD_AT), &slot) && std::any_of(slot.layers.begin(), slot.layers.end(), [](const Layer& l) { return is_stack_seq(l.seq); }) &&
              std::none_of(slot.layers.begin(), slot.layers.end(), [](const Layer& l) { return l.owner == 77; }),
          "a layer in the stack band, none of the mod's owner in the code band");
    // a second write replaces the first (its layer of the field is its last write)
    check(codefront::set(77, "change", "items", "Material_T1_Wood_Logs", "maxStackSize", 500, &why) && at<uint32_t>(WOOD_AT) == 500, "replaced whole: 500");
    // a document (Content.Apply, block rules): the one-to-one values are edits, the rest is returned for the code band
    codefront::ojson rest;
    size_t n = 0;
    std::vector<std::string> kept;
    const uint32_t stone0 = at<uint32_t>(STONE_AT);
    codefront::apply(77, "change", codefront::ojson::parse(R"({"items": {"Material_Stone": {"maxStackSize": 7, "noSuchMember": 1}, "0x1234": {"maxStackSize": 2}}})"),
                     &rest, &n, &kept);
    check(n == 1 && at<uint32_t>(STONE_AT) == 7 && at<uint32_t>(WOOD_AT) == 500, "the document's one-to-one value is an edit (stone 7), the earlier one stays (500)");
    check(rest["items"].contains("0x1234") && rest["items"]["Material_Stone"].contains("noSuchMember") && !rest["items"]["Material_Stone"].contains("maxStackSize") &&
              kept.size() == 2,  // review of G4: noSuchMember, and the rule by number (named since 758f20de)
          "the rest is the code band's: " + rest.dump());
    // review of G4: a rule kept whole for the code band (its selector by number, "@where", a new entry) is named too, as every
    // other value that stays (BigStacks' own document is {"*": {"@where": {"maxStackSize": ">1"}, ...}})
    rest = {}, n = 0, kept.clear();
    codefront::apply(77, "change", codefront::ojson::parse(R"({"items": {"*": {"@where": {"maxStackSize": ">1"}, "maxStackSize": {"mul": 4}}, "0x77": {"maxStackSize": 3}}})"),
                     &rest, &n, &kept);
    const auto named = [&](const std::string& part) { return std::any_of(kept.begin(), kept.end(), [&](const std::string& k) { return k.find(part) != std::string::npos; }); };
    check(n == 0 && rest["items"].contains("*") && rest["items"].contains("0x77") && named("items *") && named("@where") && named("items 0x77"),
          "rules kept whole are named: " + std::to_string(kept.size()) + (kept.empty() ? std::string() : " " + kept[0]));
    // reset takes the edit off: wood back to the older mod's 40
    check(codefront::reset(77, "items", "Material_T1_Wood_Logs", "maxStackSize") && at<uint32_t>(WOOD_AT) == 40, "reset: back to the code's 40");
    codefront::forget(77);
    check(at<uint32_t>(STONE_AT) == stone0, "forget (Content.RevertOwner, an unload): the owner's remaining edits come off with it");
    g_generations.clear();
}

// Review of G4: a Gate mod's first Content front-end write at a start whose base waits for a first use (no mod uses the registry
// API: a data-only or front-end-only start, or no registry work at all) prepares that base without the store's lock held (review4
// NS1: seconds of archive decode with the world thread's store users and the game's drop-table hooks waiting behind it). The
// front-end took the lock first and the preparation ran inside it; kiln.content's own entry points held it too (codefront::ready
// is what they call before their lock).
void content_front_end_prepares_the_base_unlocked() {
    world();
    g_files.clear();
    g_generations = {{"change", 1}};
    int prepares = 0;
    bool locked = false;
    const auto lazy = [&](RegistryLive& in) {
        // the whole base as the first use reads it (this fixture's stage() names what its base holds after this hook)
        const registry::stage::LiveData whole{in.base, in.old, in.result, in.ids, in.nums, {"items.maxStack", "items.rarity"}};
        in.prepare = [whole, &prepares, &locked](registry::stage::LiveData* out, std::string*) {
            ++prepares;
            locked = locked || store_locked_here();
            *out = whole;
            return true;
        };
    };
    g_stage_extra = lazy;
    stage({});
    registry_live_world_begin();
    apply_registry_files({});
    registry::stage::LiveTableEnv env;
    env.bound_mod = &fake_bound_mod;
    env.generation = [] { return uint64_t(1); };
    registry::stage::live_table(env);
    std::string why;
    const bool set = codefront::set(77, "change", "items", "Material_T1_Wood_Logs", "maxStackSize", 70, &why);
    check(set && at<uint32_t>(WOOD_AT) == 70, "the Gate mod's write is its registry edit: " + std::string(set ? "set, " : "refused, ") + why + " (" +
                                                   std::to_string(at<uint32_t>(WOOD_AT)) + ", " + std::to_string(prepares) + " prepare(s))");
    check(prepares == 1 && !locked, "its first write prepared the base once, without the store's lock (" + std::to_string(prepares) + (locked ? ", locked)" : ")"));
    // kiln.content's set, apply_json and kiln.gamedata's set_json call ready before they take the store's lock
    world();
    g_generations = {{"change", 1}};
    g_stage_extra = lazy;  // world() clears it
    prepares = 0, locked = false;
    stage({});
    registry_live_world_begin();
    apply_registry_files({});
    registry::stage::live_table(env);
    codefront::ready(77);
    check(prepares == 1 && !locked, "ready prepares it without the lock");
    codefront::ready(55);  // an owner bound to no mod: nothing
    check(prepares == 1, "once");
    codefront::forget(77);
    g_generations.clear();
    g_stage_extra = {};
}

// Review of G4: the one-to-one rule over the committed regmap for the registries without a raw tier (a Gate mod's pack buffs and
// skills sections are lowered through it, pack_lowering.h FieldOf): a buff's defaultLifeTime is buffs.duration, its applyType
// buffs.stacking (the game's name as Kiln's), a skill node's costs skills.cost; a member Kiln reads only (slot, maxLevel) or
// converts (impactValues) is not.
void one_to_one_buffs_and_skills() {
    const registry::Schema& sc = registry_schema();
    std::string field, why;
    registry::json kv;
    check(registry_one_to_one(*g_regmap, sc, "buffs", "defaultLifeTime", registry::json{{"mul", 2}}, &field, &kv, &why) && field == "duration" &&
              kv == registry::json{{"mul", 2}},
          "buffs: defaultLifeTime is duration, its op as written: " + why);
    check(registry_one_to_one(*g_regmap, sc, "buffs", "applyType", "Replace", &field, &kv, &why) && field == "stacking" && kv == "replace",
          "applyType is stacking, the game's Replace as Kiln's replace: " + why);
    check(!registry_one_to_one(*g_regmap, sc, "buffs", "applyType", registry::json{{"mul", 2}}, &field, &kv, &why), "an enum takes a name, not an op");
    check(registry_one_to_one(*g_regmap, sc, "skills", "costs", 0, &field, &kv, &why) && field == "cost" && kv == 0, "skills: costs is cost: " + why);
    const bool level = registry_one_to_one(*g_regmap, sc, "skills", "maxLevel", 3, &field, &kv, &why);
    check(!level, "maxLevel is read only (no write back-end): not a field edit");
    const bool configs = registry_one_to_one(*g_regmap, sc, "buffs", "impactValues", 3, &field, &kv, &why);
    check(!configs, "impactValues is Kiln's conversion, not one to one: " + why);
}

// Review of G4 (work-69): GearStats' typed keys for a mod built for the Gate. Power and armour are formulas of the items registry
// (dmgMod, speedMod and the level; a share and the level), so no member path GearStats writes is them one to one and they stayed
// the code band; kiln.content's "@gear.power" / "@gear.armor.<kind>" / "@gear.socket" are the mod's edits of the Kiln fields
// (codefront::set_field), which the registry solves into the members, and GearStats' Reset ("@gear") takes them off.
void gear_typed_fields_of_a_gate_mod() {
    world();
    g_files.clear();
    g_generations = {{"change", 1}};
    stage({});
    g.in->decoded.insert("items.armor.physical");  // the base holds the sword's armour (this fixture's stage() lists power only)
    registry_live_world_begin();
    apply_registry_files({});
    registry::stage::LiveTableEnv env;
    env.bound_mod = &fake_bound_mod;
    env.generation = [] { return uint64_t(1); };
    registry::stage::live_table(env);
    const auto c = registry::formulas::constants_of({});
    std::string why;
    const bool power = codefront::set_field(77, "change", "items", "Sword_T2", "power", codefront::ojson(50), &why);
    const int read = registry::formulas::power_read(at<float>(SWORD_AT + 8), at<float>(SWORD_AT + 0x0c), static_cast<int>(at<uint32_t>(SWORD_AT + 0x10)), c);
    check(power && std::abs(read - 50) <= 1, "items.power 50 is the Gate mod's edit, solved into dmgMod: " + std::to_string(read) + " " + why);
    const bool armor = codefront::set_field(77, "change", "items", "Sword_T2", "armor.physical", codefront::ojson(20), &why);
    const int arm = registry::formulas::armor_read(at<float>(SWORD_AT + 0x90), static_cast<int>(at<uint32_t>(SWORD_AT + 0x10)), c);
    check(armor && std::abs(arm - 20) <= 1, "items.armor.physical 20, solved into its share: " + std::to_string(arm) + " " + why);
    Slot slot;
    check(store_slot_copy(A(SWORD_AT + 8), &slot) && std::any_of(slot.layers.begin(), slot.layers.end(), [](const Layer& l) { return is_stack_seq(l.seq); }),
          "the member's layer is in the stack band (generation 1), not the code band");
    check(codefront::reset_fields(77, "items", "Sword_T2", {"power", "armor.physical", "socket"}) == 2 && at<float>(SWORD_AT + 8) == 1.0f &&
              at<float>(SWORD_AT + 0x90) == 1.0f,
          "Reset takes both edits off: the game's 1 and 1 again");
    check(codefront::reset_fields(77, "items", "Sword_T2", {"power"}) == 0, "nothing left to take off");
    codefront::forget(77);
    g_generations.clear();
}

// fix-gate-writes: a mod built for the Gate writing many entries one at a time (ContentEntry.MaxStack = x per item, as a stack
// raise over every item does). n made-up items "Bench_0000".. at 0x60000 (16 bytes apart, maxStack 10), in the base and the store.
constexpr size_t BENCH_AT = 0x60000;
std::string bench_name(size_t i) {
    char b[24];
    std::snprintf(b, sizeof b, "Bench_%04u", static_cast<unsigned>(i));
    return b;
}
uint32_t bench_at(size_t i) { return at<uint32_t>(BENCH_AT + 16 * i); }
// owners 77 ("change") and 78 ("other"), both built for the Gate
std::string two_bound_mods(KilnOwner owner, bool* revoked) {
    *revoked = false;
    return owner == 77 ? "change" : owner == 78 ? "other" : std::string();
}
void bench_world(size_t n) {
    world();
    g_files.clear();
    g_generations = {{"change", 1}, {"other", 1}};
    Registry& I = g_regs[KILN_CONTENT_ITEMS];
    I.entries.reserve(I.entries.size() + n);
    for (size_t i = 0; i < n; ++i) {
        const uint8_t guid[16] = {0xB0, static_cast<uint8_t>(i >> 8), static_cast<uint8_t>(i), 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7};
        add_entry(I, 0x70000 + static_cast<uint32_t>(i), "", BENCH_AT + 16 * i, guid);
        I.entries.back().name = bench_name(i);
        mem<uint32_t>(BENCH_AT + 16 * i, 10);
    }
    g_stage_extra = [n](RegistryLive& in) {
        for (size_t i = 0; i < n; ++i) {
            const Entry& e = g_regs[KILN_CONTENT_ITEMS].entries[3 + i];
            registry::BaseModel::Entry b;
            b.id = "game:" + lower(e.name);
            b.fields["maxStack"] = registry::Value::integer(10);
            in.base.registries["items"].push_back(b);
            in.ids["items|" + b.id] = guid_text(e.guid);
            in.nums["items|" + b.id] = e.id;
        }
    };
    stage({});
    registry_live_world_begin();
    apply_registry_files({});
    registry::stage::LiveTableEnv env;
    env.bound_mod = &two_bound_mods;
    env.generation = [] { return uint64_t(1); };
    registry::stage::live_table(env);
}
// What an owner's writes cost the registry: turns (a retained change each) and the edits those turns carried, counted from the
// live back-end's own state after each write.
struct GateCost {
    size_t turns = 0, edits = 0;
    uint64_t last = 0;
    void look(KilnOwner owner) {
        const codefront::Burst burst(owner);  // a look that lands nothing of the owner's (as its own next write)
        std::lock_guard lock(store_mutex());
        for (const auto& [h, c] : g.changes) {
            if (c.owner != owner || !c.order || h == last) continue;
            last = h, ++turns;
            for (const auto& b : c.batches) edits += b.edits.size();
        }
    }
};
// The writes that ended in the code band (a deferred write's fallback): entry -> the registry's reason.
std::map<std::string, std::string> g_fell;
codefront::Fallback fell(const std::string& entry) {
    return [entry](const std::string& why) { g_fell[entry] = why; };
}
// the bytes of an items field in its entry (kiln.content's t_set hands them with the write)
codefront::Spot spot_of(const std::string& path) {
    const Field* f = g_regs[KILN_CONTENT_ITEMS].schema.find(path);
    return f ? codefront::Spot{f->offset, f->bytes} : codefront::Spot{};
}
bool put(KilnOwner owner, const std::string& entry, int64_t v, const std::string& path = "maxStackSize") {
    std::string why;
    const codefront::Burst burst(owner);  // as kiln.content's t_set
    return codefront::defer(owner, owner == 77 ? "change" : "other", "items", entry, path, codefront::ojson(v), spot_of(path), fell(entry), &why);
}

// KILN_GATE_COST_N="100,1000,3000" (gate_writes_cost_test.sh, -O2): the numbers for the report; no checks.
void gate_writes_cost() {
    const char* list = std::getenv("KILN_GATE_COST_N");
    std::string ns = list && *list ? list : "100";
    for (size_t at_ = 0; at_ < ns.size();) {
        const size_t comma = ns.find(',', at_);
        const size_t n = std::stoul(ns.substr(at_, comma - at_));
        at_ = comma == std::string::npos ? ns.size() : comma + 1;
        bench_world(n);
        g_fell.clear();
        GateCost cost;
        const auto t0 = std::chrono::steady_clock::now();
        for (size_t i = 0; i < n; ++i) {
            put(77, bench_name(i), 100 + i % 50);
            cost.look(77);
        }
        const double write_ms = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - t0).count();
        codefront::flush(77);  // the next flush point (a read, the step's end)
        cost.look(77);
        const double ms = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - t0).count();
        size_t landed = 0;
        for (size_t i = 0; i < n; ++i) landed += bench_at(i) == 100 + i % 50;
        std::printf("gate writes n=%zu: %.1f ms (writes %.1f ms, flush %.1f ms), %zu registry turn(s), %zu edit(s) serialized, %zu to the code band, "
                    "%zu landed\n", n, ms, write_ms, ms - write_ms, cost.turns, cost.edits, g_fell.size(), landed);
        codefront::forget(77);
    }
    g_generations.clear();
    g_stage_extra = {};
}

// fix-gate-writes: a Gate mod's per-entry writes (kiln.content's t_set: codefront::defer) land in one registry turn at the next flush
// point, not one turn each over every edit so far (n turns, n(n+1)/2 edits composed); a read lands them first; the last write of a
// field wins; a write the registry refuses ends in the code band (the caller's fallback, as a refused write did); another owner's
// write lands what waits first, so the owners' layers keep the order of their writes; an unload takes them off with the rest.
void gate_writes_coalesce() {
    constexpr size_t N = 200;
    bench_world(N);
    g_fell.clear();
    GateCost cost;
    bool deferred = true;
    for (size_t i = 0; i < N; ++i) {
        deferred = put(77, bench_name(i), 100 + i) && deferred;
        cost.look(77);
    }
    codefront::flush(77);
    cost.look(77);
    size_t landed = 0;
    for (size_t i = 0; i < N; ++i) landed += bench_at(i) == 100 + i;
    check(deferred && cost.turns == 1 && cost.edits == N && landed == N && g_fell.empty(),
          "200 writes, one turn of 200 edits, every value in place: " + std::to_string(cost.turns) + " turn(s), " + std::to_string(cost.edits) +
              " edit(s), " + std::to_string(landed) + " landed, " + std::to_string(g_fell.size()) + " to the code band");
    // a read after a write sees it: the store's lock, taken by anything but the owner's own next write, lands what waits first
    put(77, bench_name(0), 7);
    std::string out;
    const bool read = registry_live_read("items", "game:bench_0000", "maxStack", &out) == KILN_OK;
    check(read && out == "7" && bench_at(0) == 7, "a read (the registry's) lands the write first: " + out + ", " + std::to_string(bench_at(0)));
    put(77, bench_name(0), 8);
    { std::lock_guard lock(store_mutex()); }  // kiln.content's Get takes it so (t_get), another mod's as well
    check(bench_at(0) == 8, "a Content read lands it too: " + std::to_string(bench_at(0)));
    // the last write of a field wins; the owner's other edits stay (the turn carries all N)
    cost.look(77);
    const size_t edits0 = cost.edits;
    put(77, bench_name(1), 5), put(77, bench_name(2), 11), put(77, bench_name(1), 9);
    codefront::flush(77);
    cost.look(77);
    check(bench_at(1) == 9 && bench_at(2) == 11 && bench_at(3) == 103 && cost.edits - edits0 == N,
          "the last write wins (9), one turn of the owner's N edits: " + std::to_string(bench_at(1)) + " " + std::to_string(cost.edits - edits0));
    // a write the registry refuses (a field the base did not read at the start) ends in the code band, the others land in one turn
    put(77, bench_name(4), 3, "itemLevelRange.minLevel"), put(77, bench_name(5), 60), put(77, bench_name(6), 61);
    codefront::flush(77);
    check(g_fell.size() == 1 && g_fell.count(bench_name(4)) && bench_at(5) == 60 && bench_at(6) == 61,
          "the refused write went to the code band, the rest landed: " + (g_fell.empty() ? std::string("none") : g_fell.begin()->first + ": " + g_fell.begin()->second));
    // another owner's write lands what waits first: the owners' layers in the order of their writes (the later one on top)
    put(77, bench_name(7), 300);
    put(78, bench_name(7), 400);
    codefront::flush();
    check(bench_at(7) == 400, "the later owner's layer is on top: " + std::to_string(bench_at(7)));
    put(78, bench_name(8), 401);
    put(77, bench_name(7), 301);  // 77 writes again: its change lands after 78's, on top, its earlier 108 of entry 8 with it (as today)
    codefront::flush();
    check(bench_at(7) == 301 && bench_at(8) == 108,
          "77's newer turn is on top again: " + std::to_string(bench_at(7)) + " " + std::to_string(bench_at(8)));
    // a reset (the revert of a field) lands what waits first, then takes the field off
    put(77, bench_name(9), 50);
    check(codefront::reset(77, "items", bench_name(9), "maxStackSize") && bench_at(9) == 10, "reset: back to the game's 10: " + std::to_string(bench_at(9)));
    // an unload (Content.RevertOwner) takes the owner's edits off, what waits included, and nothing of it ends in the code band
    g_fell.clear();
    put(77, bench_name(10), 77);
    codefront::forget(77);
    codefront::forget(78);
    check(bench_at(10) == 10 && bench_at(0) == 10 && bench_at(7) == 10 && g_fell.empty(),
          "forget: every edit off, the waiting one never lands: " + std::to_string(bench_at(10)) + " " + std::to_string(bench_at(7)));
    g_generations.clear();
    g_stage_extra = {};
}

// fix-gate-writes: the registry takes 4,096 edits of the items registry in one call (schema editsPerCall); a mod writing more items
// one at a time had its first 4,096 as registry edits and the later ones in the code band, each write refused alone. One turn keeps
// that: the writes past the cap, in the order they were made, end in the code band; the rest land.
void gate_writes_over_the_cap() {
    constexpr size_t N = 4100;
    bench_world(N);
    g_fell.clear();
    GateCost cost;
    for (size_t i = 0; i < N; ++i) put(77, bench_name(N - 1 - i), 20);  // written from the last item down
    codefront::flush(77);
    cost.look(77);
    size_t landed = 0;
    for (size_t i = 0; i < N; ++i) landed += bench_at(i) == 20;
    const bool firsts = g_fell.count(bench_name(0)) && g_fell.count(bench_name(3)) && !g_fell.count(bench_name(4));
    check(g_fell.size() == 4 && firsts && cost.turns == 1 && cost.edits == 4096 && landed == N - 4,
          "the last 4 writes (items 3..0) in the code band, 4,096 edits in one turn: " + std::to_string(g_fell.size()) + " " +
              std::to_string(cost.edits) + " " + std::to_string(landed) + (g_fell.empty() ? std::string() : " " + g_fell.begin()->second));
    codefront::forget(77);
    g_generations.clear();
    g_stage_extra = {};
}

// review-gate-writes: a registry transaction begun while a Gate mod's writes wait (kiln.registry.live's commit or revert, another
// mod's or its own; Registry.Reauthor's landing) lands them first, as each write was its own turn before it. Their turn inside the
// transaction was refused (UNAVAILABLE): every write went to the code band, one turn each, and each turn left its draft behind
// (an owner's 16 open drafts, then everyone's 64: begin refused from then on).
void gate_writes_before_a_transaction() {
    bench_world(4);
    g_fell.clear();
    uint64_t h = 0;
    RegistryLiveReply reply;
    const std::string ir = R"({"ir":1,"mod":"other","stage":"alter","edits":[{"registry":"items","select":{"id":"game:bench_0001"},"field":"maxStack","op":42}]})";
    check(registry_live_begin(78, "other", KILN_REGISTRY_LIVE_MANUAL, &h) == KILN_OK && registry_live_submit(78, h, ir, &reply, nullptr) == KILN_OK,
          "another mod's live change, begun and submitted");
    put(77, bench_name(0), 300), put(77, bench_name(1), 301), put(77, bench_name(2), 302);
    const KilnResult rc = registry_live_commit(78, h, &reply);
    uint32_t drafts = registry_live_status().drafts;
    check(rc == KILN_OK && reply.outcome == RegistryLiveOutcome::Applied && bench_at(0) == 300 && bench_at(1) == 42 && bench_at(2) == 302 &&
              g_fell.empty() && drafts == 0,
          "its commit lands the waiting writes first, as registry edits (its own change on top: 42): rc " + std::to_string(rc) + ", " +
              std::to_string(bench_at(0)) + " " + std::to_string(bench_at(1)) + ", " + std::to_string(g_fell.size()) + " to the code band, " +
              std::to_string(drafts) + " draft(s) left");
    put(77, bench_name(3), 303);
    const KilnResult rrc = registry_live_revert(78, h, &reply);
    drafts = registry_live_status().drafts;
    check(rrc == KILN_OK && bench_at(3) == 303 && bench_at(1) == 301 && g_fell.empty() && drafts == 0,
          "its revert lands them first too (77's 301 beneath it again): rc " + std::to_string(rrc) + ", " + std::to_string(bench_at(3)) + " " +
              std::to_string(bench_at(1)) + ", " + std::to_string(g_fell.size()) + " to the code band, " + std::to_string(drafts) + " draft(s) left");
    codefront::forget(77);
    g_generations.clear();
    g_stage_extra = {};
}

// review-gate-writes: a client-only field's edit on a server is skipped (registry::CLIENT_ONLY_SKIP_REASON: it applies on each
// player's own game), not refused: as before the deferral it stays the owner's edit and never goes to the code band, whether its
// turn lands (the change's skip row) or another edit's refusal sends the turn round again (the submit report's "skipped" rows).
void gate_writes_client_only_skip() {
    bench_world(4);
    g_fell.clear();
    // items.rarity as a client-only field on this server (as unmapped.h's guard skips one; recipes.unlock is such a field)
    g.in->check = [](registry::Batch* b, std::vector<registry::Refusal>* refused) {
        std::erase_if(b->edits, [&](const registry::Edit& e) {
            if (e.field != "rarity") return false;
            refused->push_back({b->mod, b->source, b->stage, e.n, registry::CLIENT_ONLY_SKIP_REASON, "", e.registry, e.select.id, e.field});
            return true;
        });
    };
    std::string why;
    const auto rarity = [&](size_t i) {
        const codefront::Burst burst(77);  // as kiln.content's t_set
        return codefront::defer(77, "change", "items", bench_name(i), "rarity", codefront::ojson("Epic"), spot_of("rarity"), fell(bench_name(i)), &why);
    };
    const auto fallen = [] {
        std::string s;
        for (const auto& [entry, reason] : g_fell) s += " " + entry + " (" + reason + ")";
        return s;
    };
    put(77, bench_name(0), 300);
    const bool deferred = rarity(1);
    codefront::flush(77);
    check(deferred && bench_at(0) == 300 && g_fell.empty(), "a landed turn's skipped client-only edit is no refusal:" + fallen());
    put(77, bench_name(2), 3, "itemLevelRange.minLevel");  // refused (the base did not read it): the turn goes round again without it
    rarity(3);
    put(77, bench_name(0), 310);
    codefront::flush(77);
    check(bench_at(0) == 310 && g_fell.size() == 1 && g_fell.count(bench_name(2)),
          "a refused turn sends only the refused write to the code band, not the skipped one:" + fallen());
    g.in->check = {};
    codefront::forget(77);
    g_generations.clear();
    g_stage_extra = {};
}

// P2: an explicit retained live change, reverted by handle, must compose over packs and never overtake code.
void live_transactions() {
    world();
    g_files.clear();
    stage({});
    registry_live_world_begin();
    apply_registry_files({});
    uint64_t h = 0;
    RegistryLiveReply reply;
    check(registry_live_begin(77, "change", 4, &h) == KILN_OK && h, "begin an owner-scoped live transaction");
    const std::string ir = R"({"ir":1,"mod":"change","stage":"alter","edits":[{"registry":"items","select":"game:material_t1_wood_logs","field":"maxStack","op":{"mul":3}}]})";
    check(registry_live_submit(77, h, ir, &reply, nullptr) == KILN_OK, "submit Kiln fields");
    check(registry_live_commit(77, h, &reply) == KILN_OK && reply.outcome == RegistryLiveOutcome::Applied, "commit the live transaction");
    check(at<uint32_t>(WOOD_AT) == 30, "the live change writes through the real store");
    registry_live_publish();
    check(registry::report_json(registry_schema(), g_last_report, {}).dump().find("live:") != std::string::npos, "the live owner and transaction are in the report");
    check(registry_live_revert(78, h, &reply) == KILN_ERR_INVALID_ARGUMENT, "another owner cannot revert it");
    check(registry_live_revert(77, h, &reply) == KILN_OK && at<uint32_t>(WOOD_AT) == 10, "revert restores the layer below");
    check(registry_live_revert(77, h, &reply) == KILN_ERR_NOT_FOUND, "revert does not reuse stale handles");
}

// Lore note texts (registry "lore") changed while the game runs: the text lookup gets the accepted changes' rows in commit
// order, and the whole set again after a revert, an unload and the world's end. A client that cannot show them refuses the change.
std::vector<GameTextRow> g_lore_rows;
void lore_note_texts_live() {
    const auto before = nc_live_lore_texts_hook;
    nc_live_lore_texts_hook = [](const std::vector<GameTextRow>& rows) { g_lore_rows = rows; };
    std::string cannot;
    bool client = false;
    const auto notes = [&](RegistryLive& in) {
        registry::BaseModel::Entry one, two;
        one.id = "game:lore_1a2b3c4d", two.id = "game:lore_1a2b3c4e";
        in.base.registries["lore"] = {one, two};
        in.server_mods = {"first"};
        if (client) {
            auto rm = std::make_shared<registry::map::RegMap>(*g_regmap);
            rm->side = "client";
            in.regmap = rm;
        }
        in.text_support = [&](const std::string& registry, std::string* why) -> uint32_t {
            if (cannot.empty() || registry != "lore") return KILN_CAP_REASON_NONE;
            return *why = cannot, KILN_CAP_REASON_SYMBOL_MISSING;
        };
    };
    const auto start = [&] {
        world();
        g_stage_extra = notes;
        g_files.clear(), g_lore_rows.clear();
        stage({});
        registry_live_world_begin();
        apply_registry_files({});
    };
    const auto change = [&](KilnOwner owner, const std::string& mod, const std::string& id, const std::string& texts, RegistryLiveReply* reply) {
        uint64_t h = 0;
        check(registry_live_begin(owner, mod, 4, &h) == KILN_OK && h, "begin");
        registry_live_submit(owner, h, R"({"ir":1,"mod":")" + mod + R"(","stage":"alter","edits":[{"registry":"lore","select":")" + id +
                                           R"(","gameTexts":true,)" + texts + "}]}", reply, nullptr);
        check(registry_live_commit(owner, h, reply) == KILN_OK, "commit");
        return h;
    };
    const auto rows = [] {
        std::string s;
        for (const auto& r : g_lore_rows) {
            s += r.mods + (r.broadcast ? "+" : "") + " " + r.id.substr(r.id.size() - 2) + " " + r.slot;
            for (const auto& [language, text] : r.texts) s += " " + language + "=" + text;
            s += ";";
        }
        return s;
    };
    start();
    RegistryLiveReply reply;
    const auto one = change(77, "first", "game:lore_1a2b3c4d", R"("name":{"en":"A","de":"B"},"description":"C")", &reply);
    check(reply.outcome == RegistryLiveOutcome::Applied && rows() == "first+ 4d description *=C;first+ 4d name de=B en=A;", "a live change: " + rows());
    const auto two = change(78, "second", "game:lore_1a2b3c4d", R"("name":{"en":"D"})", &reply);
    check(reply.outcome == RegistryLiveOutcome::Applied && rows() == "first+ 4d description *=C;first+ 4d name de=B en=A;second 4d name en=D;",
          "a second mod's comes after it, and only a server-side mod's is sent on: " + rows());
    check(registry_live_revert(77, one, &reply) == KILN_OK && rows() == "second 4d name en=D;", "the first taken back leaves the second's: " + rows());
    change(77, "first", "game:lore_1a2b3c4d", R"("name":{"en":"E"})", &reply);
    check(rows() == "second 4d name en=D;first+ 4d name en=E;", "changed again: now the later one: " + rows());
    registry_live_owner_gone(78);
    registry_live_publish();
    apply_registry_files({});
    check(rows() == "first+ 4d name en=E;", "the second mod unloaded: its text goes, the other's stays: " + rows());
    check(registry_live_revert(78, two, &reply) != KILN_OK, "an unloaded mod's handle is dead");
    change(77, "first", "game:lore_00000000", R"("name":"X")", &reply);
    check(reply.outcome != RegistryLiveOutcome::Applied && rows() == "first+ 4d name en=E;", "an unknown note is refused: " + reply.reason);
    registry_live_world_stop();
    check(rows().empty(), "the world's end takes a world's changes back: " + rows());

    // A ModLoad live lore change survives world_stop; retiring its owner while no world is loaded still clears its lore texts.
    start();
    {
        uint64_t mh = 0;
        check(registry_live_begin(79, "first", KILN_REGISTRY_LIVE_MOD_LOAD, &mh) == KILN_OK && mh, "begin ModLoad lore");
        registry_live_submit(79, mh, R"({"ir":1,"mod":"first","stage":"alter","edits":[{"registry":"lore","select":"game:lore_1a2b3c4d","gameTexts":true,"name":"Across"}]})",
                             &reply, nullptr);
        check(registry_live_commit(79, mh, &reply) == KILN_OK && reply.outcome == RegistryLiveOutcome::Applied, "commit ModLoad lore");
        check(rows() == "first+ 4d name *=Across;", "ModLoad lore active: " + rows());
        registry_live_world_stop();
        check(rows() == "first+ 4d name *=Across;", "ModLoad lore survives world_stop: " + rows());
        registry_live_owner_gone(79);
        registry_live_publish();
        check(rows().empty(), "retiring a ModLoad owner outside a world clears its lore texts: " + rows());
    }
    client = true;
    start();
    change(77, "first", "game:lore_1a2b3c4e", R"("description":"F")", &reply);
    check(reply.outcome == RegistryLiveOutcome::Applied && rows() == "first+ 4e description *=F;", "a client that shows texts takes the change");
    registry_live_world_stop();
    cannot = "the hook on the game's text lookup is not in";
    start();
    change(77, "first", "game:lore_1a2b3c4e", R"("description":"F")", &reply);
    check(reply.outcome != RegistryLiveOutcome::Applied && rows().empty(), "one that cannot refuses it");
    registry_live_world_stop();
    g_stage_extra = nullptr;
    nc_live_lore_texts_hook = before;
}

// review2 S5 remainder: kiln.registry.live's C table (registry/live_table.cpp: the wrappers kiln-content.dll registers),
// bound to a fake owner table and generation: argument and owner checks, the result struct, the copies out.
std::string fake_bound_mod(KilnOwner owner, bool* revoked) {
    *revoked = owner == 99;  // revoked (or never made)
    return owner == 77 ? "change" : std::string();  // 55: an owner bound to no mod id
}
// The Gate's definitions binder (DESIGN 1.1, 8.1): the registries as LAYERED kinds of kiln.internal.gate (a fake register_kind
// here: the core's is G1a's); a BIND_LAYER write becomes its owner's registry edit, replaced whole at its next write, composed in
// the mod's generation; another bind is refused gate:use_a_layer; reads are the registry's.
std::vector<KilnGateKindDesc> g_gate_registered;
KilnResult KILN_CALL fake_register_kind(KilnOwner service, const KilnGateKindDesc* d, uint32_t* kind, uint32_t* first) {
    if (!service || !d || d->size != sizeof(KilnGateKindDesc)) return KILN_ERR_INVALID_ARGUMENT;
    g_gate_registered.push_back(*d);
    *kind = static_cast<uint32_t>(g_gate_registered.size()), *first = 100 * *kind;
    return KILN_OK;
}
void gate_definitions_binder() {
    world(); g_files.clear(); stage({}); registry_live_world_begin(); apply_registry_files({});
    registry::stage::LiveTableEnv env;
    env.bound_mod = &fake_bound_mod;
    env.generation = [] { return uint64_t(1); };
    registry::stage::live_table(env);
    KilnGateInternalApi t{};
    t.header = {sizeof(KilnGateInternalApi), KILN_GATE_INTERNAL_VERSION};
    t.kind_desc_size = sizeof(KilnGateKindDesc), t.bind_write_size = sizeof(KilnGateBindWrite);
    t.register_kind = &fake_register_kind;
    const size_t n = registry_live_gate_register(&t, 5, registry_schema());
    check(n == registry_schema().registries.size() && n == g_gate_registered.size(), "one kind per registry: " + std::to_string(n));
    check(registry_live_gate_register(&t, 5, registry_schema()) == 0, "once per process");
    const KilnGateKindDesc* items = nullptr;
    for (const KilnGateKindDesc& d : g_gate_registered)
        if (std::string(d.registry.ptr, d.registry.len) == "items") items = &d;
    check(items && items->space == KILN_GATE_SPACE_DEF && (items->flags & KILN_GATE_KIND_LAYERED) && items->key_kind == KILN_GATE_KEY_ID, "items: a LAYERED definitions kind");
    uint32_t ms = UINT32_MAX;
    for (uint32_t i = 0; items && i < items->field_count; ++i)
        if (std::string(items->fields[i].name.ptr, items->fields[i].name.len) == "maxStack") ms = i;
    check(ms != UINT32_MAX && items->fields[ms].type == KILN_REGISTRY_TYPE_INT && (items->fields[ms].flags & KILN_GATE_F_LAYERED), "items.maxStack is a layered int field");
    // review-base3 (R2d x G2): a raw map (buffs.configs) is read whole through the Gate (read_json, as a list's) and never written
    // whole: the registry refuses a whole-map edit, and a Gate field names no key of it, so the Gate refuses the write up front
    // (gate:read_only) instead of queueing it and telling the mod to name a key the Gate cannot address
    const KilnGateKindDesc* buffs = nullptr;
    for (const KilnGateKindDesc& d : g_gate_registered)
        if (std::string(d.registry.ptr, d.registry.len) == "buffs") buffs = &d;
    const KilnGateFieldDesc* configs = nullptr;
    const KilnGateFieldDesc* stacking = nullptr;
    for (uint32_t i = 0; buffs && i < buffs->field_count; ++i) {
        const std::string n(buffs->fields[i].name.ptr, buffs->fields[i].name.len);
        if (n == "configs") configs = &buffs->fields[i];
        if (n == "stacking") stacking = &buffs->fields[i];
    }
    check(configs && (configs->flags & KILN_GATE_F_LIST) && (configs->flags & KILN_GATE_F_READ_ONLY) && configs->type == KILN_REGISTRY_TYPE_LIST,
          "buffs.configs (a raw map) is read as JSON and read-only at the Gate: flags " + std::to_string(configs ? configs->flags : 0));
    check(stacking && !(stacking->flags & KILN_GATE_F_READ_ONLY) && !(stacking->flags & KILN_GATE_F_LIST), "buffs.stacking (an enum) stays a writable field");
    KilnGateKey key{};
    const std::string logs = "Game:Material_T1_Wood_Logs";
    check(items->resolve_key(items->user, KilnStr{logs.data(), logs.size()}, &key) == KILN_OK && key.kind == KILN_GATE_KEY_ID && key.a, "a Kiln id resolves to the Gate's number");
    char text[128];
    size_t len = 0;
    check(items->format_key(items->user, &key, text, sizeof text, &len) == KILN_OK && std::string(text) == "game:material_t1_wood_logs", "and back, lower case");
    auto write = [&](uint32_t op, int64_t v, uint32_t bind = KILN_GATE_BIND_LAYER, uint32_t gen = 0) {
        KilnGateBindWrite w{};
        w.size = sizeof w, w.bind = bind, w.field = ms, w.op = op, w.owner = 77, w.generation = gen;
        w.value.type = KILN_CV_INT, w.value.i = v, w.value.f = static_cast<double>(v);
        const char src[] = "change x3";
        w.source = KilnStr{src, sizeof src - 1};
        KilnGateResult r{};
        r.size = sizeof r;
        const KilnResult rc = items->write(items->user, &key, &w, &r);
        return std::make_pair(rc, r);
    };
    auto [rc1, r1] = write(KILN_GATE_OP_MUL, 3);
    check(rc1 == KILN_OK && r1.outcome == KILN_GATE_APPLIED && at<uint32_t>(WOOD_AT) == 30, std::string("x3 over the game's 10: ") + r1.reason);
    auto [rc2, r2] = write(KILN_GATE_OP_SET, 25);
    check(r2.outcome == KILN_GATE_APPLIED && at<uint32_t>(WOOD_AT) == 25 && registry_live_status().active == 1,
          "the owner's next write of the field replaces its layer: 25, one retained change");
    KilnContentValue v{};
    check(items->read(items->user, &key, ms, &v) == KILN_OK && v.type == KILN_CV_INT && v.i == 25, "a read is the registry's value");
    check(items->read_json(items->user, &key, ms, text, sizeof text, &len) == KILN_OK && std::string(text) == "25", "as JSON too");
    // review-base3 (coordinator, with G12's ac538251: the core asks a binder's read_json for ENUM and ID fields): an enum field
    // (items.rarity) answers read_json with its name as JSON text; read() cannot carry a name and says so
    uint32_t rar = UINT32_MAX;
    for (uint32_t i = 0; items && i < items->field_count; ++i)
        if (std::string(items->fields[i].name.ptr, items->fields[i].name.len) == "rarity") rar = i;
    check(rar != UINT32_MAX && items->fields[rar].type == KILN_REGISTRY_TYPE_ENUM, "items.rarity is an enum field of the kind");
    if (rar != UINT32_MAX) {
        check(items->read(items->user, &key, rar, &v) == KILN_ERR_INVALID_ARGUMENT, "read() of an enum: a KilnContentValue carries no name");
        std::string direct;
        check(registry_live_read("items", "game:material_t1_wood_logs", "rarity", &direct) == KILN_OK, "the registry reads the rarity");
        len = 0;
        const KilnResult rj = items->read_json(items->user, &key, rar, text, sizeof text, &len);
        check(rj == KILN_OK && std::string(text, len) == direct && direct.size() > 2 && direct.front() == '"' && direct.back() == '"',
              "read_json of an enum answers its name as JSON text: " + std::to_string(rj) + " " + std::string(text, rj == KILN_OK ? len : 0) + " / " + direct);
    }
    auto [rc3, r3] = write(KILN_GATE_OP_SET, 40, KILN_GATE_BIND_HOLD);
    check(r3.outcome == KILN_GATE_REFUSED && std::string(r3.reason).rfind("gate:use_a_layer", 0) == 0 && at<uint32_t>(WOOD_AT) == 25, "a hold is refused gate:use_a_layer");
    auto [rc4, r4] = write(KILN_GATE_OP_SET, 70000);
    check(r4.outcome == KILN_GATE_REFUSED && at<uint32_t>(WOOD_AT) == 25, std::string("a value out of the field's range is refused, the last layer stays: ") + r4.reason);
    // a code layer of an old mod over it: the owner (generation 0 by the order rows) stays below code, as any old registry edit
    set_owner_label(45, "mod bigstacks");
    uint8_t b[4] = {40, 0, 0, 0};
    store_put(45, next_code_seq(), KILN_CONTENT_ITEMS, WOOD, 0, -1, A(WOOD_AT), 4, b, "bigstacks x4");
    store_flush(nullptr);
    check(at<uint32_t>(WOOD_AT) == 40, "generation 0: old code wins over the owner's layer, as today");
    g.in->generations["change"] = 1;  // the Gate's word: built for the Gate
    auto [rc5, r5] = write(KILN_GATE_OP_MUL, 2, KILN_GATE_BIND_LAYER, KILN_GATE_GEN_STACK);
    check(r5.outcome == KILN_GATE_APPLIED && at<uint32_t>(WOOD_AT) == 80, "generation 1: x2 over old code's 40, in the stack band: " + std::to_string(at<uint32_t>(WOOD_AT)));
    g_gate_registered.clear();
}
bool utf8_whole(const char* s) {
    for (size_t i = 0; s[i];) {
        const unsigned char c = static_cast<unsigned char>(s[i]);
        const size_t n = c < 0x80 ? 1 : (c & 0xe0) == 0xc0 ? 2 : (c & 0xf0) == 0xe0 ? 3 : (c & 0xf8) == 0xf0 ? 4 : 0;
        if (!n) return false;
        for (size_t k = 1; k < n; ++k)
            if ((static_cast<unsigned char>(s[i + k]) & 0xc0) != 0x80) return false;
        i += n;
    }
    return true;
}
void live_c_table() {
    world(); g_files.clear(); stage({}); registry_live_world_begin(); apply_registry_files({});
    registry::stage::LiveTableEnv env;
    env.bound_mod = &fake_bound_mod;
    env.generation = [] { return uint64_t(41); };
    const KilnRegistryLiveApi* t = registry::stage::live_table(env);
    check(t->header.size == sizeof(KilnRegistryLiveApi) && t->header.version == KILN_REGISTRY_LIVE_VERSION, "C table: header size and version");
    KilnHandle h = 0;
    check(t->begin(77, KILN_REGISTRY_LIVE_MANUAL, nullptr) == KILN_ERR_INVALID_ARGUMENT, "C begin: no out handle is refused");
    check(t->begin(0, KILN_REGISTRY_LIVE_MANUAL, &h) == KILN_ERR_INVALID_ARGUMENT && !h, "C begin: owner 0 is refused");
    check(t->begin(55, KILN_REGISTRY_LIVE_MANUAL, &h) == KILN_ERR_INVALID_ARGUMENT && !h, "C begin: an owner bound to no mod is refused");
    check(t->begin(99, KILN_REGISTRY_LIVE_MANUAL, &h) == KILN_ERR_REVOKED && !h, "C begin: a revoked owner is REVOKED");
    check(t->begin(77, KILN_REGISTRY_LIVE_MANUAL, &h) == KILN_OK && h, "C begin: the bound owner gets a handle");
    const std::string ir = R"({"ir":1,"mod":"change","stage":"alter","edits":[{"registry":"items","select":"game:material_t1_wood_logs","field":"maxStack","op":{"mul":3}}]})";
    const KilnStr irs{ir.data(), ir.size()};
    KilnRegistryLiveResult r{};
    r.size = sizeof r - 8;
    check(t->submit(77, h, irs, &r, nullptr, 0, nullptr) == KILN_ERR_INVALID_ARGUMENT, "C submit: a result struct shorter than v1 is refused");
    r.size = sizeof r;
    check(t->submit(77, h, irs, &r, nullptr, 8, nullptr) == KILN_ERR_INVALID_ARGUMENT, "C submit: a cap without a buffer is refused");
    check(t->submit(77, h, KilnStr{nullptr, 4}, &r, nullptr, 0, nullptr) == KILN_ERR_INVALID_ARGUMENT, "C submit: a null text with a length is refused");
    check(t->submit(99, h, irs, &r, nullptr, 0, nullptr) == KILN_ERR_REVOKED, "C submit: a revoked owner is REVOKED");
    size_t len = 0;
    char rep[8];
    check(t->submit(77, h, irs, &r, rep, sizeof rep, &len) == KILN_OK && r.size == sizeof r && r.accepted == 1 && r.generation == 41,
          "C submit: accepted, the result struct filled (size, accepted, the stage's generation)");
    check(len > 0 && std::strlen(rep) == std::min(len, sizeof rep - 1), "C submit: the report is cut to the buffer, 0-terminated, its whole length in out_len");
    std::memset(&r, 0x5a, sizeof r);
    r.size = sizeof r + 16;  // a newer caller's bigger struct: v1's part is written, the size says v1
    const KilnResult committed = t->commit(77, h, &r);
    const size_t used = strnlen(r.reason, sizeof r.reason);
    check(committed == KILN_OK && r.outcome == KILN_REGISTRY_LIVE_APPLIED && r.size == sizeof r && r.generation == 41 && r.reserved == 0 &&
              used < sizeof r.reason && std::all_of(r.reason + used, r.reason + sizeof r.reason, [](char c) { return c == 0; }),
          "C commit: Applied, the struct zeroed then filled (outcome " + std::to_string(r.outcome) + ", reason \"" + std::string(r.reason, used) + "\")");
    check(at<uint32_t>(WOOD_AT) == 30, "C commit: the change is written (10 x3)");
    char buf[2];
    len = 0;
    const char* reg = "items"; const char* id = "game:material_t1_wood_logs"; const char* field = "maxStack";
    const KilnStr R{reg, 5}, I{id, std::strlen(id)}, F{field, std::strlen(field)};
    check(t->read(77, R, I, F, buf, sizeof buf, &len) == KILN_ERR_BUFFER_TOO_SMALL && len == 2 && buf[0] == '3' && buf[1] == 0,
          "C read: a buffer too small says so, the cut text 0-terminated, the whole length in out_len");
    char whole[16];
    check(t->read(77, R, I, F, whole, sizeof whole, &len) == KILN_OK && std::string(whole) == "30", "C read: the value as text");
    check(t->read(77, R, I, F, nullptr, 4, &len) == KILN_ERR_INVALID_ARGUMENT, "C read: a cap without a buffer is refused");
    check(t->read(55, R, I, F, whole, sizeof whole, &len) == KILN_ERR_INVALID_ARGUMENT, "C read: an owner bound to no mod is refused");
    KilnRegistryLiveStatus st{};
    st.size = sizeof st - 4;
    check(t->status(&st) == KILN_ERR_INVALID_ARGUMENT && t->status(nullptr) == KILN_ERR_INVALID_ARGUMENT, "C status: a short or missing struct is refused");
    st.size = sizeof st;
    check(t->status(&st) == KILN_OK && st.size == sizeof st && st.generation == 41 && st.world != 0 && st.world_kind == KILN_WORLD_SERVER && st.active >= 1,
          "C status: the world, its kind, the generation and the active changes");
    check(t->revert(99, h, &r) == KILN_ERR_REVOKED && at<uint32_t>(WOOD_AT) == 30, "C revert: a revoked owner is REVOKED, nothing changes");
    r.size = 4;
    check(t->revert(77, h, &r) == KILN_ERR_INVALID_ARGUMENT && at<uint32_t>(WOOD_AT) == 30, "C revert: a short result struct is refused before anything changes");
    r.size = sizeof r;
    check(t->revert(77, h, &r) == KILN_OK && r.outcome == KILN_REGISTRY_LIVE_REVERTED && at<uint32_t>(WOOD_AT) == 10, "C revert: Reverted, the value back");
    check(t->commit(77, h, nullptr) == KILN_ERR_NOT_FOUND, "C commit: a reverted handle is gone (a null result struct is allowed)");
    // a long reason is cut on a UTF-8 boundary: an entry id of 2-byte characters (no such entry in this world, so the
    // binding refuses it and names its place) runs past the 192-byte reason; the odd prefix puts a cut inside a character
    for (const char* prefix : {"game:x", "game:xy"}) {
        KilnHandle h2 = 0;
        t->begin(77, KILN_REGISTRY_LIVE_MANUAL, &h2);
        std::string id = prefix;
        for (int i = 0; i < 150; ++i) id += "\xc3\xa9";  // é
        const std::string bad = R"({"ir":1,"mod":"change","stage":"alter","edits":[{"registry":"items","select":")" + id + R"(","field":"maxStack","op":3}]})";
        t->submit(77, h2, KilnStr{bad.data(), bad.size()}, &r, nullptr, 0, nullptr);
        t->commit(77, h2, &r);
        const size_t n = std::strlen(r.reason);
        check(n > 0 && n < sizeof r.reason && utf8_whole(r.reason) && r.outcome != KILN_REGISTRY_LIVE_APPLIED,
              "C result: a long reason is cut on a UTF-8 boundary and 0-terminated (" + std::to_string(n) + " bytes): " + std::string(r.reason, std::min<size_t>(n, 60)));
        t->revert(77, h2, &r);
    }
}

void live_transaction_foreign_revert() {
    world(); g_files.clear(); stage({}); registry_live_world_begin(); apply_registry_files({});
    uint64_t h = 0; RegistryLiveReply reply;
    registry_live_begin(77, "change", 4, &h);
    registry_live_submit(77, h, R"({"ir":1,"mod":"change","stage":"alter","edits":[{"registry":"items","select":"game:material_t1_wood_logs","field":"maxStack","op":90}]})", &reply, nullptr);
    registry_live_commit(77, h, &reply);
    mem<uint32_t>(WOOD_AT, 777);
    check(registry_live_revert(77, h, &reply) == KILN_OK && reply.outcome == RegistryLiveOutcome::Skipped, "a foreign write makes the revert explicitly skipped");
    check(at<uint32_t>(WOOD_AT) == 777, "revert never overwrites the foreign writer");
}

void live_transaction_points_and_revoke() {
    world(); g_files.clear(); stage({});
    uint64_t h = 0; RegistryLiveReply reply;
    registry_live_begin(77, "change", 1, &h);
    registry_live_submit(77, h, R"({"ir":1,"mod":"change","stage":"alter","edits":[{"registry":"items","select":"game:material_t1_wood_logs","field":"maxStack","op":90}]})", &reply, nullptr);
    check(registry_live_commit(77, h, &reply) == KILN_OK && reply.outcome == RegistryLiveOutcome::PendingWorld, "mod-load changes can wait for the first world");
    check(at<uint32_t>(WOOD_AT) == 10, "no premature game write before world readiness");
    registry_live_world_begin(); apply_registry_files({});
    check(at<uint32_t>(WOOD_AT) == 90, "the queued mod-load change applies at world load");
    registry_live_owner_gone(77); registry_live_publish();
    check(at<uint32_t>(WOOD_AT) == 10, "revoked live owners lose their live layers on the world thread");
    check(registry_live_begin(77, "change", 2, &h) == KILN_ERR_REVOKED, "a revoked owner cannot create more transactions");
    registry_live_begin(88, "later", 3, &h);
    registry_live_submit(88, h, R"({"ir":1,"mod":"later","stage":"alter","edits":[{"registry":"balance","select":"game:balance","field":"levelCap","op":60}]})", &reply, nullptr);
    check(registry_live_commit(88, h, &reply) == KILN_OK && reply.outcome == RegistryLiveOutcome::RestartRequired, "a restart field is never silently written from hot reload");
}
}  // namespace

// registry-rollback, package K (registry/saves.h): a write that would change what existing saves hold, at the world's load
int g_guard_calls = 0;
bool g_guard_ok = true;
bool fake_guard(std::string* why) {
    ++g_guard_calls;
    if (!g_guard_ok) *why = "not on this build";
    return g_guard_ok;
}
int g_level_calls = 0;
bool g_level_ok = true;
bool fake_level_guard(std::string* why) {
    ++g_level_calls;
    if (!g_level_ok) *why = "level protection unavailable on this build";
    return g_level_ok;
}
void save_checks_at_world_load() {
    g_registry_level_guard = &fake_level_guard;
    g_level_calls = 0, g_level_ok = true;
    world();
    g_registry_stack_guard = &fake_guard;
    g_guard_calls = 0, g_guard_ok = true;
    // a lower max stack than the old pack's (30): the stack guard goes on, then the layer is written
    g_files = {{"m/content/a.json", R"({"registry": {"alter": [{"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "maxStack", "op": 20}]}})"}};
    auto files = files_of({{"m", "m/content/a.json"}});
    stage(files);
    put_pack(WOOD_AT, 30);
    apply_registry_files(files);
    check(at<uint32_t>(WOOD_AT) == 20 && g_guard_calls > 0, "lowering the old pack's 30 to 20: written, the stack guard on first (" + std::to_string(at<uint32_t>(WOOD_AT)) + ")");
    check(!reported("saves:"), "and not refused");
    // the guard not available here: refused for that entry, the pack's 30 stays (no saved stack loses items)
    world();
    g_guard_ok = false;
    stage(files);
    put_pack(WOOD_AT, 30);
    apply_registry_files(files);
    check(at<uint32_t>(WOOD_AT) == 30 && reported("stack guard is not available here") && reported("this edit was not applied"),
          "without the guard the lowering is refused, with why; the value under it stays (" + std::to_string(at<uint32_t>(WOOD_AT)) + ")");
    // raising needs no guard from the registry (the store's own guard follows a raise, as before)
    world();
    g_guard_calls = 0, g_guard_ok = false;
    g_files["m/content/a.json"] = R"({"registry": {"alter": [{"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "maxStack", "op": {"mul": 4}}]}})";
    stage(files);
    apply_registry_files(files);
    check(at<uint32_t>(WOOD_AT) == 40 && g_guard_calls == 0 && !reported("saves:"), "a raise is written without asking the guard");
    // a lower level maximum uses its own guard; a wider range needs no registry guard
    world();
    g_guard_ok = true;
    g_files["m/content/a.json"] = R"({"registry": {"alter": [{"registry": "items", "select": {"id": "game:sword_t2"}, "field": "levels.max", "op": 12}]}})";
    stage(files);
    apply_registry_files(files);
    check(at<uint32_t>(SWORD_AT + 0x14) == 12 && g_level_calls > 0 && !reported("saves:"), "levels.max 15 -> 12: level guard on, lowering applies");
    world();
    g_level_ok = false, g_level_calls = 0, g_guard_calls = 0;
    stage(files);
    apply_registry_files(files);
    check(at<uint32_t>(SWORD_AT + 0x14) == 15 && g_level_calls > 0 && g_guard_calls == 0 &&
          reported("level protection unavailable on this build") && !reported("stack guard"), "level lowering without protection is refused with its own reason");
    world();
    g_level_ok = true, g_level_calls = 0;
    mem<uint32_t>(SWORD_AT + 0x10, 15);
    stage(files);
    apply_registry_files(files);
    check(at<uint32_t>(SWORD_AT + 0x14) == 15 && reported("the game makes no item with a level range whose minimum is above its maximum"),
          "fixed range 15..15 cannot become 15..12");
    world();
    mem<uint32_t>(SWORD_AT + 0x10, 15);
    g_files["m/content/a.json"] = R"({"registry": {"alter": [
        {"registry": "items", "select": {"id": "game:sword_t2"}, "field": "levels.min", "op": 12},
        {"registry": "items", "select": {"id": "game:sword_t2"}, "field": "levels.max", "op": 12}]}})";
    stage(files);
    apply_registry_files(files);
    check(at<uint32_t>(SWORD_AT + 0x10) == 12 && at<uint32_t>(SWORD_AT + 0x14) == 12 && !reported("saves:"),
          "lowering both bounds of a fixed range together is valid");
    world();
    g_files["m/content/a.json"] = R"({"registry": {"alter": [{"registry": "items", "select": {"id": "game:sword_t2"}, "field": "levels.min", "op": 12}]}})";
    stage(files);
    apply_registry_files(files);
    check(reported("narrows the level range"), "raising the minimum remains refused");
    g_level_calls = 0;
    world();
    g_files["m/content/a.json"] = R"({"registry": {"alter": [{"registry": "items", "select": {"id": "game:sword_t2"}, "field": "levels.max", "op": 20}]}})";
    stage(files);
    apply_registry_files(files);
    check(at<uint32_t>(SWORD_AT + 0x14) == 20 && g_level_calls == 0 && !reported("saves:"), "levels.max 15 -> 20: written without asking the level guard");
    g_registry_stack_guard = &fake_guard, g_guard_ok = true;
}

// review-lg: a prepared turn checks a pair of bounds against its own composition, not the live composition it replaces.
void prepared_level_bounds() {
    struct Case { bool lower_min, guard; };
    for (const auto c : {Case{true, true}, Case{true, false}, Case{false, true}}) {
        world();
        g_files.clear();
        mem<uint32_t>(SWORD_AT + 0x10, 15);
        g_stage_extra = [](RegistryLive& in) {
            for (auto& entry : in.base.registries["items"])
                if (entry.id == "game:sword_t2") {
                    entry.fields["levels.min"] = registry::Value::integer(15);
                    entry.fields["levels.max"] = registry::Value::integer(15);
                }
            in.decoded.insert({"items.levels.min", "items.levels.max"});
        };
        stage({});
        registry_live_world_begin();
        apply_registry_files({});
        g_registry_level_guard = &fake_level_guard;
        g_level_ok = c.guard, g_level_calls = 0, g_guard_calls = 0;
        g_log_lines.clear();
        registry::json edits = {{{"registry", "items"}, {"select", "game:sword_t2"}, {"field", "levels.max"}, {"op", 12}}};
        if (c.lower_min) edits.push_back({{"registry", "items"}, {"select", "game:sword_t2"}, {"field", "levels.min"}, {"op", 12}});
        const std::string ir = registry::json{{"ir", 1}, {"mod", "change"}, {"stage", "alter"}, {"edits", edits}}.dump();
        uint64_t ticket = 0;
        uint32_t stale = 0;
        check(registry_live_prepare({{77, "change", KILN_REGISTRY_LIVE_WORLD_LOAD, ir}}, {}, registry_live_epoch(), &ticket, &stale) == KILN_OK,
              "prepare a fixed-range lowering");
        check(g_level_calls == 0 && at<uint32_t>(SWORD_AT + 0x10) == 15 && at<uint32_t>(SWORD_AT + 0x14) == 15,
              "preparation neither patches the guard nor writes the level bounds");
        std::vector<RegistryLiveReply> replies;
        std::vector<uint64_t> handles;
        check(registry_live_install_turn(ticket, 0, &replies, &handles, &stale) == KILN_OK && replies.size() == 1,
              "land the prepared fixed-range lowering");
        if (c.lower_min && c.guard) {
            check(replies[0].outcome == RegistryLiveOutcome::Applied && replies[0].accepted == 2 && replies[0].refused == 0 &&
                  at<uint32_t>(SWORD_AT + 0x10) == 12 && at<uint32_t>(SWORD_AT + 0x14) == 12 && g_level_calls > 0 && g_guard_calls == 0,
                  "prepared fixed range 15..15 -> 12..12 applies both bounds with only the level guard: " + replies[0].reason);
        } else if (c.lower_min) {
            check(at<uint32_t>(SWORD_AT + 0x14) == 15 && g_level_calls > 0 && g_guard_calls == 0 &&
                  replies[0].reason.find("level protection unavailable") != std::string::npos,
                  "a prepared lowering without protection keeps the maximum and reports the level reason: " + replies[0].reason);
        } else {
            check(at<uint32_t>(SWORD_AT + 0x14) == 15 && g_level_calls == 0 &&
                  replies[0].reason.find("the game makes no item with a level range whose minimum is above its maximum") != std::string::npos,
                  "a prepared inverted range is still refused with the technical reason: " + replies[0].reason);
        }
        check(std::none_of(g_log_lines.begin(), g_log_lines.end(), [](const std::string& line) {
                  return line.find("stack guard") != std::string::npos;
              }), "a prepared level edit's diagnostic never names the stack guard");
    }
    g_level_ok = true;
}

// gate-writes-loops: a Content read as kiln.content makes one (t_get, t_entry_at, t_find): the store's lock under a Look, which lands
// nothing, then what of the waiting writes the read can see (settle_read): the bytes [offset, offset + bytes) of the entry, or any
// of it (bytes 0: a lookup's MODIFIED flag). true: it landed.
bool content_read(const std::string& entry, uint32_t offset = 0, uint32_t bytes = 0) {
    std::unique_lock<StoreMutex> lock;
    {
        const codefront::Look look;
        lock = std::unique_lock<StoreMutex>(store_mutex());
    }
    return codefront::settle_read("items", entry, offset, bytes);
}

// gate-writes-loops: the review's cost case (review-gate-writes F4): a loop that reads each entry before it writes it (foreach over
// Content.Items: EntryAt, then Get, then Set) took a registry turn per write, n turns over every edit so far (3,000 writes: 80 s).
// A read lands only what it can see, and none of the loop's writes is of an entry it reads before writing it: one turn.
// KILN_GATE_LOOP_N="300,1000,3000" (gate_writes_cost_test.sh, -O2): the numbers for the report, no checks.
void gate_writes_read_loop() {
    const char* list = std::getenv("KILN_GATE_LOOP_N");
    const std::string ns = list && *list ? list : "300";
    for (size_t at_ = 0; at_ < ns.size();) {
        const size_t comma = ns.find(',', at_);
        const size_t n = std::stoul(ns.substr(at_, comma - at_));
        at_ = comma == std::string::npos ? ns.size() : comma + 1;
        bench_world(n);
        g_fell.clear();
        GateCost cost;
        const auto t0 = std::chrono::steady_clock::now();
        for (size_t i = 0; i < n; ++i) {
            content_read(bench_name(i));        // EntryAt: the entry, its MODIFIED flag
            content_read(bench_name(i), 0, 4);  // Get("maxStackSize")
            put(77, bench_name(i), bench_at(i) * 10 + i % 50);
            cost.look(77);
        }
        codefront::flush(77);  // the step's Post
        cost.look(77);
        const double ms = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - t0).count();
        size_t landed = 0;
        for (size_t i = 0; i < n; ++i) landed += bench_at(i) == 100 + i % 50;
        std::printf("gate reads-then-writes n=%zu: %.1f ms, %zu registry turn(s), %zu edit(s) serialized, %zu to the code band, %zu landed\n", n, ms,
                    cost.turns, cost.edits, g_fell.size(), landed);
        if (!list)
            check(cost.turns == 1 && cost.edits == n && landed == n && g_fell.empty(),
                  "a loop that reads each entry, then writes it: " + std::to_string(cost.turns) + " turn(s), " + std::to_string(cost.edits) + " edit(s), " +
                      std::to_string(landed) + " of " + std::to_string(n) + " landed");
        codefront::forget(77);
    }
    g_generations.clear();
    g_stage_extra = {};
}

// gate-writes-loops: what a read lands. A Get of the written field and a lookup of the written entry (its MODIFIED flag) land the
// write first; a read of another entry or of another field does not. A write that can change another entry lands at any read: a
// field another field's binding reads (the power and armor formulas read itemLevelRange.minLevel), and an owner whose change is not
// the last one composed (its turn puts its earlier edits on top again, above another owner's change).
void gate_writes_reads_see() {
    bench_world(8);  // (16 bytes apart: entry i's itemLevelRange.minLevel is entry i+1's maxStackSize; entry 7's has no neighbour)
    g_fell.clear();
    put(77, bench_name(0), 100);
    const bool same = content_read(bench_name(0), 0, 4);
    check(same && bench_at(0) == 100, "read-after-write: a Get of the written field lands it first (100): " + std::to_string(bench_at(0)));
    put(77, bench_name(1), 101);
    const bool other = content_read(bench_name(2), 0, 4), field = content_read(bench_name(1), 4, 4);
    check(!other && !field && bench_at(1) == 10, "a Get of another entry, or of another field of the written one, lands nothing: " + std::to_string(bench_at(1)));
    const bool looked = content_read(bench_name(1));
    check(looked && bench_at(1) == 101, "a lookup of the written entry (EntryAt, Find: its MODIFIED flag) lands it: " + std::to_string(bench_at(1)));
    put(77, bench_name(3), 103);
    size_t landings = 0;
    for (size_t i = 0; i < 8; ++i) landings += content_read(bench_name(i));
    check(landings == 1 && bench_at(3) == 103, "enumerating after a write lands once, at the written entry: " + std::to_string(landings) + " landing(s)");
    put(77, bench_name(7), 3, "itemLevelRange.minLevel");  // refused at its turn (the base never read it): the code band then
    const bool linked = content_read(bench_name(5), 0, 4);
    check(linked && g_fell.count(bench_name(7)), "a write of a formula's input (levels.min) lands at a read of any entry");
    std::string why;
    const bool held = codefront::set(77, "change", "items", bench_name(6), "maxStackSize", codefront::ojson{{"mul", 2}}, &why) &&
                      codefront::set(78, "other", "items", bench_name(6), "maxStackSize", codefront::ojson(100), &why);
    put(77, bench_name(5), 55);
    const bool below = bench_at(6) == 100 && content_read(bench_name(6), 0, 4);
    check(held && below && bench_at(6) == 200 && bench_at(5) == 55,
          "an owner under another's change: its write lands at a read of any entry, its mul on top again (100 x2): " + std::to_string(bench_at(6)) + " " + why);
    put(77, bench_name(5), 56);
    const bool on_top = content_read(bench_name(6), 0, 4);
    check(!on_top && bench_at(5) == 55, "its change the last one again, a read of another entry lands nothing");
    codefront::flush();
    codefront::forget(77), codefront::forget(78);
    g_generations.clear();
    g_stage_extra = {};
}

// gate-writes-loops: a dependency between entries, for real. Another mod's change holds Sword_T2's level minimum (5) and Wood's max
// stack (999); a Gate mod's waiting write lowers Sword_T2's level maximum below that minimum (4). Its turn checks both bounds
// together (save_check), the other mod's binding fails, and its change leaves whole (reject_unbound_changes), Wood's 999 with it.
// A read of Wood, which no write waits on, lands the write first and sees the game's 10, as each write's own turn showed.
void gate_writes_level_bound_dependency() {
    world();
    g_files.clear();
    g_generations = {{"change", 1}, {"other", 1}};
    g_stage_extra = [](RegistryLive& in) {
        for (auto& entry : in.base.registries["items"])
            if (entry.id == "game:sword_t2")
                entry.fields["levels.min"] = registry::Value::integer(10), entry.fields["levels.max"] = registry::Value::integer(15);
        in.decoded.insert({"items.levels.min", "items.levels.max"});
    };
    stage({});
    registry_live_world_begin();
    apply_registry_files({});
    registry::stage::LiveTableEnv env;
    env.bound_mod = &two_bound_mods;
    env.generation = [] { return uint64_t(1); };
    registry::stage::live_table(env);
    g_registry_level_guard = &fake_level_guard;
    g_level_ok = true;
    g_fell.clear();
    std::string why;
    const bool held = codefront::set(78, "other", "items", "Sword_T2", "itemLevelRange.minLevel", codefront::ojson(5), &why) &&
                      codefront::set(78, "other", "items", "Material_T1_Wood_Logs", "maxStackSize", codefront::ojson(999), &why);
    check(held && at<uint32_t>(SWORD_AT + 0x10) == 5 && at<uint32_t>(WOOD_AT) == 999, "the other mod's change: Sword_T2 levels 5..15, Wood 999 " + why);
    put(77, "Sword_T2", 4, "itemLevelRange.maxLevel");
    const uint32_t before = at<uint32_t>(WOOD_AT);
    const bool landed = content_read("Material_T1_Wood_Logs", 0, 4);
    check(before == 999 && landed && at<uint32_t>(WOOD_AT) == 10,
          "a read of Wood lands the level write: the other change left whole, Wood is the game's 10: " + std::to_string(before) + " -> " +
              std::to_string(at<uint32_t>(WOOD_AT)));
    codefront::forget(77), codefront::forget(78);
    g_generations.clear();
    g_stage_extra = {};
}

// J3c 2: a replayed package's live saves check at the world's load refuses the package whole, never one field of it: its
// stand-in (effect replay) is all or nothing in every world, as at the stage. A narrower level range (refuse) or a lowered max
// stack without the stack guard on one of its fields leaves every field of it the game's (the other one too), says so once
// for the package, and the report knows the package is out of this world (registry.json replay says refused). With the guard,
// both are written. A rest of the package that the saves never refuse is never written alone.
registry::Batch stand_in_batch(const std::string& mod, const std::vector<std::pair<registry::FieldRef, registry::json>>& fields) {
    registry::json edits = registry::json::array();
    for (const auto& [ref, value] : fields)
        edits.push_back({{"registry", ref.registry}, {"select", {{"id", ref.id}}}, {"field", ref.field}, {"op", value}});
    const registry::json doc = {{"ir", 1}, {"mod", mod}, {"stage", "alter"}, {"source", "replay/" + mod + ".json"}, {"edits", edits}};
    registry::Batch b;
    std::vector<registry::Refusal> refused;
    std::string err;
    if (!registry::parse_batch(doc, registry_schema(), &b, &refused, &err) || !refused.empty()) throw std::runtime_error("stand-in batch: " + err);
    for (registry::Edit& e : b.edits) e.stand_in = true, e.yield = true;
    return b;
}
// A registry mod's batch of one edit (a mod's code: after the stand-ins, as the stage puts them in front)
registry::Batch code_batch(const std::string& mod, const registry::FieldRef& ref, const registry::json& op) {
    const registry::json doc = {{"ir", 1}, {"mod", mod}, {"stage", "alter"}, {"source", "code"},
                                {"edits", {{{"registry", ref.registry}, {"select", {{"id", ref.id}}}, {"field", ref.field}, {"op", op}}}}};
    registry::Batch b;
    std::vector<registry::Refusal> refused;
    std::string err;
    if (!registry::parse_batch(doc, registry_schema(), &b, &refused, &err) || !refused.empty()) throw std::runtime_error("code batch: " + err);
    return b;
}
void stand_in_saves_whole() {
    const registry::FieldRef wood{"items", "game:material_t1_wood_logs", "maxStack"}, levels{"items", "game:sword_t2", "levels.max"};
    const std::string mod = "replay.sf.betterstacks";
    g_registry_stack_guard = &fake_guard;
    g_registry_level_guard = &fake_level_guard;
    auto run = [&](const std::vector<std::pair<registry::FieldRef, registry::json>>& fields) {
        world();
        stage({}, {stand_in_batch(mod, fields)});
        registry_live_world_begin(KILN_WORLD_SERVER);
        apply_registry_files({});
    };
    // a stack raise and a level lowering without level protection: neither is written
    g_guard_ok = true, g_level_ok = false;
    run({{wood, 25}, {levels, 12}});
    check(at<uint32_t>(WOOD_AT) == 10 && at<uint32_t>(SWORD_AT + 0x14) == 15,
          "one field's saves check refuses the package whole: the stacks stay the game's 10 (" + std::to_string(at<uint32_t>(WOOD_AT)) + "), the range 15 (" +
              std::to_string(at<uint32_t>(SWORD_AT + 0x14)) + ")");
    size_t rows = 0;
    for (const registry::Refusal& r : g_last_report.refused)
        rows += r.mod == mod && r.reason.find("level protection unavailable") != std::string::npos && r.reason.find("nothing of the package is replayed") != std::string::npos;
    check(rows == 1, "one refusal row names the package, the field and why");
    check(g_last_report.stand_ins_out.count(mod) && g_last_report.stand_ins_out.at(mod).find("level protection unavailable") != std::string::npos,
          "the report knows the package is out of this world (registry.json replay)");
    bool kept = false;
    for (const auto& [ref, fo] : g_last_report.fields)
        for (const registry::ChainRow& c : fo.chain) kept = kept || (c.stand_in && c.mod == mod);
    check(!kept, "and lists none of its rows");
    g_level_ok = true, g_level_calls = 0, g_guard_calls = 0;
    run({{wood, 25}, {levels, 12}});
    check(at<uint32_t>(WOOD_AT) == 25 && at<uint32_t>(SWORD_AT + 0x14) == 12 && g_level_calls > 0 && g_guard_calls == 0,
          "replayed level lowering uses only the level guard and applies the whole package");
    // a lowered max stack without the stack guard: refused whole too
    g_guard_ok = false;
    run({{wood, 5}, {levels, 20}});
    check(at<uint32_t>(WOOD_AT) == 10 && at<uint32_t>(SWORD_AT + 0x14) == 15, "without the guard the lowered stacks refuse the package whole, its wider range too");
    // with the guard: both written
    g_guard_ok = true, g_guard_calls = 0;
    run({{wood, 5}, {levels, 20}});
    check(at<uint32_t>(WOOD_AT) == 5 && at<uint32_t>(SWORD_AT + 0x14) == 20 && g_guard_calls > 0 && g_last_report.stand_ins_out.empty(),
          "with the guard both are written, the guard on first (" + std::to_string(at<uint32_t>(WOOD_AT)) + ", " + std::to_string(at<uint32_t>(SWORD_AT + 0x14)) + ")");
}

// review-j3c 4: a drop table the world loads later, whose recorded value no longer fits it (another number of stacks after the game
// update), refuses the package there, in a world already running with the package's other values (its raised max stack). Taking
// those off now changes what players hold, so it is judged as any write is (saves.h): a lowered max stack needs the stack guard.
// Without it the package keeps its values in this world and only that table keeps its own; with it, the guard goes on first and
// the package comes off whole, as before.
void stand_in_later_table_judges_the_withdrawal() {
    const registry::FieldRef wood{"items", "game:material_t1_wood_logs", "maxStack"}, wolf{"drops", "game:dt_wolf", "entries"};
    const std::string mod = "replay.sf.moreloot";
    registry::json three = registry::json::array();  // the table has two stacks on this build
    for (int i = 0; i < 3; ++i) three.push_back({{"chance", 0.5}, {"count.max", 9}, {"count.min", 1}, {"item", "game:material_t1_wood_logs"}, {"weight", 1}});
    g_registry_stack_guard = &fake_guard;
    for (const bool guard : {false, true}) {
        world();
        g_guard_ok = true;
        stage({}, {stand_in_batch(mod, {{wood, 25}, {wolf, three}})});
        registry_live_world_begin(KILN_WORLD_SERVER);
        apply_registry_files({});
        check(at<uint32_t>(WOOD_AT) == 25 && at<uint32_t>(0x31018) == 3, "the replayed stacks in the world, the drop table not loaded yet");
        g_guard_ok = guard, g_guard_calls = 0;
        add_drop_table();
        {  // drops_table_loaded's steps (no old drop rules or new content here; registry_sync_test links packs.cpp, which has them)
            std::lock_guard lock(store_mutex());
            registry_live_table_stand_ins(g_regs[KILN_CONTENT_DROPS].entries[0]);
            registry_live_table(g_regs[KILN_CONTENT_DROPS].entries[0]);
        }
        store_flush(nullptr);
        apply_registry_files({});
        const std::string tag = guard ? "with the guard: " : "without the guard: ";
        check(at<uint32_t>(0x31018) == 3 && at<uint32_t>(0x31058) == 3, tag + "the table keeps its own counts (" + std::to_string(at<uint32_t>(0x31018)) + ")");
        if (!guard) {
            check(at<uint32_t>(WOOD_AT) == 25, tag + "the max stack players hold stays the replayed 25, never lowered under them: " + std::to_string(at<uint32_t>(WOOD_AT)));
            bool said = false;
            for (const registry::Refusal& r : g_last_report.refused)
                said = said || (r.mod == mod && r.reason.find("drops[game:dt_wolf].entries") != std::string::npos &&
                                r.reason.find("stays replayed in this world") != std::string::npos);
            check(said && !g_last_report.stand_ins_out.count(mod), tag + "one refusal names the table and says the package stays");
            const registry::json w = json_field(wood), t = json_field(wolf);
            bool wood_named = false, wolf_named = false;
            for (const auto& x : w["writers"]) wood_named = wood_named || (x.value("standIn", false) && x.value("mod", "") == mod);
            for (const auto& x : t["writers"]) wolf_named = wolf_named || (x.value("standIn", false) && x.value("mod", "") == mod);
            check(wood_named && w["result"] == 25 && !wolf_named, tag + "registry.json: the stand-in on the stacks, none on the table: " + t.dump());
        } else {
            check(at<uint32_t>(WOOD_AT) == 10 && g_guard_calls > 0 && g_last_report.stand_ins_out.count(mod),
                  tag + "the guard on first, then the package off whole: " + std::to_string(at<uint32_t>(WOOD_AT)) + ", guard calls " + std::to_string(g_guard_calls));
        }
    }
    g_guard_ok = true;
}

// review-j3c 1: two replayed packages on one field stand in the plan's order (the journal's, in which their Lua ran), as the
// registry composed them: the later package's value is the one in the game, and registry.json says the same value and winner.
// The stand-ins' own ids (their alphabetical order) never decide it.
void stand_ins_in_the_plan_order() {
    const registry::FieldRef wood{"items", "game:material_t1_wood_logs", "maxStack"};
    world();
    // the journal's order: zeta's Lua ran first, alpha's after it
    stage({}, {stand_in_batch("replay.sf.zeta", {{wood, 30}}), stand_in_batch("replay.sf.alpha", {{wood, 40}})});
    registry_live_world_begin(KILN_WORLD_SERVER);
    apply_registry_files({});
    const registry::json row = json_field(wood);
    check(at<uint32_t>(WOOD_AT) == 40, "the later package's value is in the game, as the registry composed it: " + std::to_string(at<uint32_t>(WOOD_AT)) +
                                           " (registry.json: " + row.dump() + ")");
    check(row["result"] == 40 && row["winner"] == "replay.sf.alpha", "registry.json says the same value and winner: " + row.dump());
    std::string values;
    for (const auto& w : row["writers"])
        if (w.value("standIn", false)) values += w.value("mod", "") + "=" + w.value("value", registry::json()).dump() + " ";
    check(values == "replay.sf.zeta=30 replay.sf.alpha=40 ", "each stand-in row with its own value, in the plan's order: " + values);
}

// review-j3c 2: a replayed package's value that has a tooltip row (an item's mana or stamina cost, a perk's value): the row
// follows the replayed value, as it followed the package's own archive value, and a registry edit over it as before
void stand_in_tooltip_follows() {
    const registry::FieldRef mana{"items", "game:sword_t2", "manaCost"};
    world();
    stage({}, {stand_in_batch("replay.sf.cheapmana", {{mana, 15}})});
    registry_live_world_begin(KILN_WORLD_SERVER);
    apply_registry_files({});
    check(at<float>(SWORD_AT + 0x40) == 15.0f, "the replayed manaCost: " + std::to_string(at<float>(SWORD_AT + 0x40)));
    check(at<int32_t>(SWORD_AT + 0x44) == 15, "its tooltip row follows the replayed value: " + std::to_string(at<int32_t>(SWORD_AT + 0x44)) + " (the game's 10)");
    // a registry edit that changes nothing over it keeps the replayed tooltip; one that changes it shows its own value (the stand-in
    // first, as the stage puts it in front of every mod)
    for (const auto& [mul, want] : std::vector<std::pair<int, int>>{{1, 15}, {2, 30}}) {
        world();
        stage({}, {stand_in_batch("replay.sf.cheapmana", {{mana, 15}}), code_batch("m", mana, {{"mul", mul}})});
        registry_live_world_begin(KILN_WORLD_SERVER);
        apply_registry_files({});
        check(at<float>(SWORD_AT + 0x40) == static_cast<float>(want) && at<int32_t>(SWORD_AT + 0x44) == want,
              "x" + std::to_string(mul) + " over the replayed 15: " + std::to_string(at<float>(SWORD_AT + 0x40)) + ", its tooltip " +
                  std::to_string(at<int32_t>(SWORD_AT + 0x44)));
    }
}

// review-j3c 3: a replayed package taken out of a world at its load (a live field of it refused there) keeps its restart fields as
// the start's boot back-end wrote them, until the next start (docs: the documented limit). registry.json still names the
// package on those fields with the value the game has, and the refusal says what stays instead of "nothing is replayed".
void stand_in_out_keeps_restart_fields() {
    const registry::FieldRef wood{"items", "game:material_t1_wood_logs", "maxStack"}, cap{"balance", "game:balance", "levelCap"};
    const std::string mod = "replay.sf.capstacks";
    g_registry_stack_guard = &fake_guard;
    g_guard_ok = false;  // the lowered stacks cannot be written in this world: the package's live part comes off whole
    world();
    stage({}, {stand_in_batch(mod, {{wood, 5}, {cap, 30}})});
    registry_live_world_begin(KILN_WORLD_SERVER);
    apply_registry_files({});
    g_guard_ok = true;
    check(at<uint32_t>(WOOD_AT) == 10 && g_last_report.stand_ins_out.count(mod), "the live field is not written: the package is out of this world");
    const registry::FieldOutcome& fo = g_last_report.fields.at(cap);
    const bool named = std::any_of(fo.chain.begin(), fo.chain.end(), [&](const registry::ChainRow& c) { return c.stand_in && c.mod == mod; });
    check(named && fo.result == registry::Value::integer(30),
          "the restart field keeps the value the start wrote, named as the package's: " + fo.result.text_of() + (named ? "" : " (no stand-in row)"));
    const registry::json row = json_field(wood);
    check(row["result"] == 10, "the live field's row has the game's value: " + row.dump());
    bool said = false, wrong = false;
    for (const registry::Refusal& r : g_last_report.refused) {
        if (r.mod != mod) continue;
        said = said || (r.reason.find("1 restart field") != std::string::npos && r.reason.find("next start") != std::string::npos);
        wrong = wrong || r.reason.find("nothing of the package is replayed") != std::string::npos;
    }
    check(said && !wrong, "the refusal says its restart field stays until the next start, never that nothing of it is replayed");
}

// dev.32 skills: a skill node's cost is kiln.gamedata's slot (the skills section's store kind): a pack's registry edit, a relative
// edit over an older skills-section layer, a Manual live change read back and reverted, another writer's value kept and named
// by its Kiln place, the range, a node missing from this world refused for that entry only, and the saves note of a raise.
void skills_cost_live() {
    world();
    g_files = {{"m/content/a.json", R"({"registry": {"alter": [{"registry": "skills", "select": {"id": "game:skill_4475e8dd"}, "field": "cost", "op": 0}]}})"}};
    auto files = files_of({{"m", "m/content/a.json"}});
    stage(files);
    apply_registry_files(files);
    check(at<uint16_t>(SKILL_AT) == 0 && g_last_report.refused.empty(), "skills.cost 3 -> 0 from a data pack (" + std::to_string(at<uint16_t>(SKILL_AT)) + ")");
    check(json_field({"skills", "game:skill_4475e8dd", "cost"})["result"] == 0, "the report row of skills.cost");
    apply_registry_files({});
    check(at<uint16_t>(SKILL_AT) == 3, "the pack gone: the game's cost is back");
    // relative over an older path's layer (kiln.gamedata's skills section: "skills": {"0x4475e8dd": {"costs": 2}})
    world();
    g_files["m/content/a.json"] = R"({"registry": {"alter": [{"registry": "skills", "select": {"id": "game:skill_4475e8dd"}, "field": "cost", "op": {"add": 1}}]}})";
    stage(files);
    set_owner_label(PACK, "pack oldskills");
    const uint8_t two[2] = {2, 0};
    store_put(PACK, kPackSeq, SKILLS_KIND, SKILL_NODE, 1, -1, A(SKILL_AT), 2, two, "oldskills: content/a.json");
    apply_registry_files(files);
    check(at<uint16_t>(SKILL_AT) == 3, "the registry's +1 composes on the old skills section's 2 (" + std::to_string(at<uint16_t>(SKILL_AT)) + ")");
    const auto row = json_field({"skills", "game:skill_4475e8dd", "cost"});
    check(row["writers"].size() == 2 && row["writers"][0]["kind"] == "oldPack" && row["writers"][0]["value"] == 2 && row["result"] == 3,
          "the old section's layer is a writer below the registry: " + row.dump());
    // a Manual live change, read back through the schema, reverted
    world(); g_files.clear(); stage({}); registry_live_world_begin(); apply_registry_files({});
    uint64_t h = 0;
    RegistryLiveReply reply;
    check(registry_live_begin(77, "change", KILN_REGISTRY_LIVE_MANUAL, &h) == KILN_OK, "begin");
    check(registry_live_submit(77, h, R"({"ir":1,"mod":"change","stage":"alter","edits":[{"registry":"skills","select":"game:skill_8efcc472","field":"cost","op":5}]})",
                               &reply, nullptr) == KILN_OK && reply.accepted == 1, "submit a skills.cost edit");
    check(registry_live_commit(77, h, &reply) == KILN_OK && reply.outcome == RegistryLiveOutcome::Applied && at<uint16_t>(ROOT_AT) == 5,
          "commit: the node costs 5 (" + std::to_string(at<uint16_t>(ROOT_AT)) + ", " + reply.reason + ")");
    std::string text;
    check(registry_live_read("skills", "game:skill_8efcc472", "cost", &text) == KILN_OK && text == "5", "read back through the schema: " + text);
    check(registry_live_read("skills", "game:skill_00000001", "cost", &text) == KILN_ERR_NOT_FOUND, "a node id no world has: NOT_FOUND");
    check(registry_live_revert(77, h, &reply) == KILN_OK && at<uint16_t>(ROOT_AT) == 1, "revert: the game's cost is back");
    // another writer after Kiln's layer: its value stays, named by the Kiln place
    world();
    g_files["m/content/a.json"] = R"({"registry": {"alter": [{"registry": "skills", "select": {"id": "game:skill_4475e8dd"}, "field": "cost", "op": 0}]}})";
    stage(files);
    apply_registry_files(files);
    mem<uint16_t>(SKILL_AT, 9);
    apply_registry_files(files);
    check(at<uint16_t>(SKILL_AT) == 9 && reported("skills[game:skill_4475e8dd].cost was written by another writer after Kiln's layer"),
          "another writer's cost stays, the row names the Kiln place");
    // the range: refused, the game's value stays
    world();
    g_files["m/content/a.json"] = R"({"registry": {"alter": [{"registry": "skills", "select": {"id": "game:skill_4475e8dd"}, "field": "cost", "op": {"mul": 30000}}]}})";
    stage(files);
    apply_registry_files(files);
    check(at<uint16_t>(SKILL_AT) == 3 && reported("outside the field's range"), "90000 is outside 0..65535: refused, the cost stays 3");
    // a node this world's tree does not have: that entry is refused, the other is written
    world();
    std::erase_if(g_gd_sections[KILN_GD_SKILLS].entries, [](const auto& kv) { return kv.second.id == ROOT_NODE; });
    g_files["m/content/a.json"] = R"({"registry": {"alter": [{"registry": "skills", "select": "game:skill_*", "field": "cost", "op": {"add": 1}}]}})";
    stage(files);
    apply_registry_files(files);
    check(at<uint16_t>(SKILL_AT) == 4 && at<uint16_t>(ROOT_AT) == 1 && reported("skills[game:skill_8efcc472].cost: the entry is not in this world"),
          "per entry: the missing node refused, the other written");
    // a raise is a saves note (skillTree, warn): written, and registry.json's "saves" (stage.cpp saves_json) says what it does to
    // characters in saves
    const auto notes = registry::saves::notes_json(registry::saves::notes(g_last_report));
    bool note = false;
    for (const auto& n : notes) note = note || (n["class"] == "skillTree" && n["decision"] == "warn" && n["field"] == "skills[game:skill_4475e8dd].cost");
    check(note, "the raise has a skillTree warning for registry.json: " + notes.dump());
}

// registry trial merge (dev.32): skills.cost moved onto the one gamedata-section writer (R2a's bind_section) from R3a's own,
// which refused a member that is not a plain value (a GUID, a reference) as a mapping this build broke. The one writer keeps
// that: such a member is refused for the entry, in Kiln words, and its bytes stay the game's.
void skills_cost_not_a_plain_value() {
    for (const bool guid : {true, false}) {
        world();
        GdValueSlot& s = g_gd_sections[KILN_GD_SKILLS].slots[{SKILL_NODE, "costs"}];
        if (guid) s.f.vt = KILN_CV_GUID;
        else s.f.ref = true;
        g_files = {{"m/content/a.json", R"({"registry": {"alter": [{"registry": "skills", "select": {"id": "game:skill_4475e8dd"}, "field": "cost", "op": 0}]}})"}};
        const auto files = files_of({{"m", "m/content/a.json"}});
        stage(files);
        apply_registry_files(files);
        std::string reasons;
        for (const registry::Refusal& r : g_last_report.refused) reasons += r.reason + " | ";
        check(at<uint16_t>(SKILL_AT) == 3 && reported("skills[game:skill_4475e8dd].cost: the game's value of this field is missing on this game build"),
              std::string(guid ? "a GUID member" : "a reference member") + " is not a plain value: refused, the cost stays 3 (" +
                  std::to_string(at<uint16_t>(SKILL_AT)) + "): " + reasons);
    }
}

// review of registry-rollback: a start on a rolled-back plan. A pack reload's changed registry section is RestartRequired, not
// composed over the plan's edits; a mod the plan leaves out has its live changes RestartRequired too; a plan mod's are applied.
void rolled_back_start_live() {
    world();
    g_files = {{"m/content/a.json", R"({"registry": {"alter": [{"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "maxStack", "op": 20}]}})"}};
    auto files = files_of({{"m", "m/content/a.json"}});
    stage(files, {}, std::string(64, 'a'), {"later"});
    registry_live_world_begin();
    apply_registry_files(files);
    check(at<uint32_t>(WOOD_AT) == 20, "the plan's edit is written at the world's load");
    g_files["m/content/a.json"] = R"({"registry": {"alter": [{"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "maxStack", "op": 40}]}})";
    apply_registry_files(files);
    check(at<uint32_t>(WOOD_AT) == 20 && reported("RestartRequired: this start runs on the rolled-back registry plan aaaaaaaaaaaa"),
          "a pack reload's changed section is not composed over the plan: RestartRequired");
    uint64_t h = 0;
    RegistryLiveReply reply;
    check(registry_live_begin(88, "later", 4, &h) == KILN_OK, "begin (a mod the plan leaves out)");
    registry_live_submit(88, h, R"({"ir":1,"mod":"later","stage":"alter","edits":[{"registry":"items","select":"game:material_t1_wood_logs","field":"maxStack","op":90}]})", &reply, nullptr);
    check(registry_live_commit(88, h, &reply) == KILN_OK && reply.outcome == RegistryLiveOutcome::RestartRequired && at<uint32_t>(WOOD_AT) == 20,
          "a left-out mod's live change is RestartRequired, nothing written (" + std::to_string(at<uint32_t>(WOOD_AT)) + ")");
    uint64_t h2 = 0;
    check(registry_live_begin(77, "m", 4, &h2) == KILN_OK, "begin (a mod of the plan)");
    registry_live_submit(77, h2, R"({"ir":1,"mod":"m","stage":"alter","edits":[{"registry":"items","select":"game:material_t1_wood_logs","field":"maxStack","op":30}]})", &reply, nullptr);
    check(registry_live_commit(77, h2, &reply) == KILN_OK && reply.outcome == RegistryLiveOutcome::Applied && at<uint32_t>(WOOD_AT) == 30,
          "a plan mod's live change is applied over the plan (" + std::to_string(at<uint32_t>(WOOD_AT)) + ")");
}


// The Gate (DESIGN 3.2-3.4, owner answer Q1): a generation-1 mod's registry rows are one evaluated layer in the store's stack band,
// above code; a generation-0 mod's stay in the registry band below code, exactly as before. Wood logs: the game's 10.
void generation_one_rows_stack_above_code() {
    const registry::FieldRef logs{"items", "game:material_t1_wood_logs", "maxStack"};
    const std::string bigstacks = R"({"registry": {"alter": [{"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "maxStack", "op": {"mul": 4, "max": 9999, "raiseOnly": true}}]}})";
    const std::string pack2000 = R"({"registry": {"alter": [{"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "maxStack", "op": 2000}]}})";
    auto code40 = [] {  // BigStacks built before the Gate: Content code, its x4 computed on the game's 10
        set_owner_label(45, "mod bigstacks");
        uint8_t b[4] = {40, 0, 0, 0};
        store_put(45, next_code_seq(), KILN_CONTENT_ITEMS, WOOD, 0, -1, A(WOOD_AT), 4, b, "bigstacks x4 max 9999: items *");
        store_flush(nullptr);
    };
    // generation 0 both: registry 2000, code 40 above it: 40 (today's number)
    world();
    g_files = {{"registry-mixed-test/content/a.json", pack2000}};
    auto files = files_of({{"registry-mixed-test", "registry-mixed-test/content/a.json"}});
    stage(files);
    registry_live_world_begin();
    apply_registry_files(files);
    code40();
    apply_registry_files(files);
    check(at<uint32_t>(WOOD_AT) == 40, "old mods: code over the registry, as today");
    Slot slot;
    check(store_slot_copy(A(WOOD_AT), &slot) && std::none_of(slot.layers.begin(), slot.layers.end(), [](const Layer& l) { return is_stack_seq(l.seq); }),
          "an old set puts nothing in the stack band");
    // BigStacks built for the Gate (its x4 a registry edit, generation 1) over the old pack 2000 (generation 0): 8000
    world();
    g_generations = {{"bigstacks", 1}};
    g_files = {{"bigstacks/content/a.json", bigstacks}, {"registry-mixed-test/content/a.json", pack2000}};
    files = files_of({{"bigstacks", "bigstacks/content/a.json"}, {"registry-mixed-test", "registry-mixed-test/content/a.json"}});
    stage(files);
    registry_live_world_begin();
    apply_registry_files(files);
    check(at<uint32_t>(WOOD_AT) == 8000, "x4 on the old stack's 2000, though bigstacks loads first: " + std::to_string(at<uint32_t>(WOOD_AT)));
    check(store_slot_copy(A(WOOD_AT), &slot) && slot.layers.size() == 2 && is_registry_seq(slot.layers[0].seq) && is_stack_seq(slot.layers[1].seq),
          "one layer in the registry band, one in the stack band");
    auto row = json_field(logs);
    check(row["result"] == 8000 && row["winner"] == "bigstacks", "the report: 8000, bigstacks last: " + row.dump());
    // an old code layer arrives (another old mod's Content.* x4 on the game's 10 = 40): the new mod's x4 goes over it
    code40();
    apply_registry_files(files);
    check(at<uint32_t>(WOOD_AT) == 160, "a generation-1 x4 over old code's 40: " + std::to_string(at<uint32_t>(WOOD_AT)));
    row = json_field(logs);
    const auto& w = row["writers"];
    check(row["result"] == 160 && row["winner"] == "bigstacks" && w.size() >= 3 && w[w.size() - 1]["mod"] == "bigstacks" &&
              w[w.size() - 2]["who"] == "bigstacks x4 max 9999: items *",
          "the report: the code row, then the generation-1 row over it: " + row.dump());
    // G11b: registry.json names a generation-1 row's generation (kiln.worldtables stacks a Gate mod's relative materials edit on a
    // tweak by it); a generation-0 row says nothing (the report as before the Gate)
    check(w[w.size() - 1].value("generation", 0) == 1 && !w[0].contains("generation"), "the writers' generations: " + w.dump());
    bool code_wins = false;
    for (const registry::Line& l : g_last_report.lines) code_wins = code_wins || (l.field == logs && l.winner == "bigstacks x4 max 9999: items *");
    check(!code_wins, "no \"code wins\" line: code no longer has the last word");
    // a pass read without bigstacks' own rows: the old stack (code's 40), the other mod's rows in their bands
    std::string text;
    check(registry_live_read("items", "game:material_t1_wood_logs", "maxStack", &text, "bigstacks") == KILN_OK && text == "40", "read without its own rows: " + text);
    check(registry_live_read("items", "game:material_t1_wood_logs", "maxStack", &text, "registry-mixed-test") == KILN_OK && text == "160",
          "read without the old mod's rows: code still 40 under the stack: " + text);
    // the new mod removed: the stack band empties, today's 40 again
    world();
    g_files = {{"registry-mixed-test/content/a.json", pack2000}};
    files = files_of({{"registry-mixed-test", "registry-mixed-test/content/a.json"}});
    stage(files);
    registry_live_world_begin();
    apply_registry_files(files);
    check(at<uint32_t>(WOOD_AT) == 2000, "old mod alone: 2000");
    // a pack of 2000 built for the Gate over BigStacks built before it (code 40): 2000
    world();
    g_generations = {{"pack2000", 1}};
    g_files = {{"pack2000/content/a.json", pack2000}};
    files = files_of({{"pack2000", "pack2000/content/a.json"}});
    stage(files);
    registry_live_world_begin();
    apply_registry_files(files);
    code40();
    apply_registry_files(files);
    check(at<uint32_t>(WOOD_AT) == 2000, "a new absolute above old code: " + std::to_string(at<uint32_t>(WOOD_AT)));
    // "base": "game": a generation-1 BigStacks that keeps the game's value as its base: x4 on the game's 10 = 40, above old code
    world();
    g_generations = {{"bigstacks", 1}};
    g_files = {{"bigstacks/content/a.json", R"({"registry": {"alter": [{"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "maxStack", "op": {"mul": 4, "max": 9999, "raiseOnly": true, "base": "game"}}]}})"},
               {"registry-mixed-test/content/a.json", pack2000}};
    files = files_of({{"bigstacks", "bigstacks/content/a.json"}, {"registry-mixed-test", "registry-mixed-test/content/a.json"}});
    stage(files);
    registry_live_world_begin();
    apply_registry_files(files);
    check(at<uint32_t>(WOOD_AT) == 40, "base game: x4 on the game's 10, not on the old pack's 2000: " + std::to_string(at<uint32_t>(WOOD_AT)));
}
// G6b: drop-stack add. game:dt_boar is a selector table (one stack picked by weight) whose root group holds two stacks and one child
// group with a third: walk order wood, wood (the root's), stone (the child's) = entries[0..2]. A mod appends a sword (entries[3]) and
// edits the child's stack (entries[2]) and the appended one. kiln.content's back-end (registry_entries.h) is the fake below, made
// as newcontent.cpp makes a selector root's list: the root's stacks copied, the appended ones after them, inert.
constexpr KilnOwner NC = 55;
const uint8_t G5[16] = {5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5};
constexpr uint32_t BOAR = 0x666;
constexpr size_t BOAR_AT = 0x34000, BOAR_S0 = 0x34100, BOAR_S1 = 0x34128, BOAR_CHILD = 0x34200, BOAR_C0 = 0x34300;
std::map<uint32_t, DropAppendState> g_nc_drops;
int g_nc_refreshes = 0;
bool fake_nc_drop_appends(uint32_t table, DropAppendState* out) {
    const auto it = g_nc_drops.find(table);
    if (it == g_nc_drops.end()) return false;
    *out = it->second;
    return true;
}
void fake_nc_drop_appends_refresh(const Entry& table) {
    ++g_nc_refreshes;
    std::vector<DropAppendItem> items;
    if (!registry_live_drop_appends || !registry_live_drop_appends(table, &items)) items.clear();
    const uintptr_t header = table.addr + DL.group_stacks;
    const std::vector<uintptr_t> before = g_nc_drops.count(table.id) ? g_nc_drops[table.id].stacks : std::vector<uintptr_t>{};
    if (items.empty()) {
        store_drop(NC, header);
        drop_extended_clear(header);
        drop_registry_stacks(before, {});
        g_nc_drops.erase(table.id);
    } else {
        uint8_t hb[8];
        if (!store_original(header, 8, hb)) rd(header, hb, 8);
        int32_t off = 0;
        uint32_t cnt = 0;
        std::memcpy(&off, hb, 4), std::memcpy(&cnt, hb + 4, 4);
        const uintptr_t odata = header + static_cast<intptr_t>(off);
        auto* p = static_cast<uint8_t*>(near_alloc(header, (cnt + items.size()) * DL.stack_size));
        for (uint32_t i = 0; i < cnt; ++i) {
            const uintptr_t sa = odata + i * DL.stack_size;
            rd(sa, p + i * DL.stack_size, DL.stack_size);
            for (uint32_t fo : {DL.s_min, DL.s_max, DL.s_chance, DL.s_weight}) store_game_original(sa + fo, 4, p + i * DL.stack_size + fo);
        }
        std::vector<uintptr_t> stacks;
        for (size_t j = 0; j < items.size(); ++j) {
            uint8_t* st = p + (cnt + j) * DL.stack_size;
            std::memset(st, 0, DL.stack_size);
            std::memcpy(st + DL.s_item, &items[j].item, 4);
            stacks.push_back(reinterpret_cast<uintptr_t>(st));
        }
        uint8_t nb[8];
        const int32_t rel = static_cast<int32_t>(reinterpret_cast<uintptr_t>(p) - header);
        const uint32_t n = cnt + static_cast<uint32_t>(items.size());
        std::memcpy(nb, &rel, 4), std::memcpy(nb + 4, &n, 4);
        store_put(NC, next_code_seq(), KILN_CONTENT_DROPS, table.id, -1, -1, header, 8, nb, "new content: drops");
        drop_extended_set(header, cnt);
        drop_registry_stacks(before, stacks);
        g_nc_drops[table.id] = DropAppendState{drop_appends_sig(items), true, "", stacks};
    }
    std::string e;
    store_flush(&e);
    registry_live_table(table);  // drops_apply_rules' last step
}
size_t boar_stacks_at() { return BOAR_AT + DL.group_stacks + at<int32_t>(BOAR_AT + DL.group_stacks); }
void boar_table() {
    auto stack = [](size_t s, uint32_t item, uint32_t lo, uint32_t hi, float chance, float weight) {
        mem<uint32_t>(s + 0x10, item), mem<uint32_t>(s + 0x14, lo), mem<uint32_t>(s + 0x18, hi), mem<float>(s + 0x1C, chance), mem<float>(s + 0x20, weight);
    };
    mem<int32_t>(BOAR_AT + 4, static_cast<int32_t>(BOAR_S0 - (BOAR_AT + 4))), mem<uint32_t>(BOAR_AT + 8, 2);
    mem<int32_t>(BOAR_AT + 0xC, static_cast<int32_t>(BOAR_CHILD - (BOAR_AT + 0xC))), mem<uint32_t>(BOAR_AT + 0x10, 1);
    mem<int32_t>(BOAR_CHILD + 4, static_cast<int32_t>(BOAR_C0 - (BOAR_CHILD + 4))), mem<uint32_t>(BOAR_CHILD + 8, 1);
    stack(BOAR_S0, WOOD, 1, 3, 0.5f, 1), stack(BOAR_S1, WOOD, 2, 4, 0.5f, 2), stack(BOAR_C0, STONE, 2, 2, 1.0f, 1);
    g_stage_extra = [](RegistryLive& in) {
        registry::BaseModel::Entry dt;
        dt.id = "game:dt_boar";
        auto entry = [](const char* item, int lo, int hi, double chance, double weight) {
            registry::Value x;
            x.kind = registry::Value::Struct;
            x.keys = {"chance", "count.max", "count.min", "item", "weight"};
            x.list = {registry::Value::number(chance), registry::Value::integer(hi), registry::Value::integer(lo), registry::Value::text(item), registry::Value::number(weight)};
            return x;
        };
        dt.fields["entries"] = registry::Value::of_list({entry("game:material_t1_wood_logs", 1, 3, 0.5, 1), entry("game:material_t1_wood_logs", 2, 4, 0.5, 2),
                                                          entry("game:material_stone", 2, 2, 1.0, 1)});
        in.base.registries["drops"].push_back(dt);
        in.ids["drops|game:dt_boar"] = guid_text(G5);
        in.nums["drops|game:dt_boar"] = BOAR;
    };
}

void drop_stacks_appended() {
    world();
    drop_extended_reset();
    g_nc_drops.clear(), g_nc_refreshes = 0;
    nc_drop_appends = &fake_nc_drop_appends, nc_drop_appends_refresh = &fake_nc_drop_appends_refresh;
    struct Unhook { ~Unhook() { nc_drop_appends = nullptr, nc_drop_appends_refresh = nullptr, drop_extended_reset(); } } unhook;
    boar_table();
    add_entry(g_regs[KILN_CONTENT_DROPS], BOAR, "DT_Boar", BOAR_AT, G5);
    g_files = {{"boar/content/a.json", R"({"registry": {"alter": [
        {"registry": "drops", "select": {"id": "game:dt_boar"}, "field": "entries", "list": {"append": [{"item": "game:sword_t2", "chance": 0.25}]}},
        {"registry": "drops", "select": {"id": "game:dt_boar"}, "field": "entries[2].count.max", "op": 5},
        {"registry": "drops", "select": {"id": "game:dt_boar"}, "field": "entries[3].weight", "op": 4}
    ]}})"}};
    const auto files = files_of({{"boar", "boar/content/a.json"}});
    stage(files);
    apply_registry_files(files);
    std::string reasons;
    for (const registry::Refusal& r : g_last_report.refused) reasons += r.reason + " | ";
    check(g_last_report.refused.empty(), "an appended stack is no refusal: " + reasons);
    check(g_nc_refreshes == 1, "kiln.content made the appended stack once (" + std::to_string(g_nc_refreshes) + ")");
    const size_t list = boar_stacks_at();
    check(list != BOAR_S0 && at<uint32_t>(BOAR_AT + 8) == 3, "the root's list is the game's two stacks and the appended one");
    const size_t sw = list + 2 * DL.stack_size;
    check(at<uint32_t>(sw + 0x10) == SWORD, "the appended stack holds the sword");
    check(at<uint32_t>(sw + 0x14) == 1 && at<uint32_t>(sw + 0x18) == 1 && at<float>(sw + 0x1C) == 0.25f && at<float>(sw + 0x20) == 4.0f,
          "its values: count 1..1 (what an append leaves out), chance 0.25 as given, weight 4 by its own edit");
    check(at<uint32_t>(BOAR_C0 + 0x18) == 5, "entries[2] is still the child group's stone (walk order: the game's stacks first)");
    check(at<uint32_t>(list + 0x18) == 3 && at<uint32_t>(list + DL.stack_size + 0x18) == 4, "the game's stacks keep their values in the copy");
    std::vector<DropStackRef> walk;
    walk_drop_table(A(BOAR_AT), &walk);
    check(walk.size() == 4 && walk[2].addr == A(BOAR_C0) && !walk[2].added && walk[3].addr == A(sw) && walk[3].added == kDropAddedRegistry,
          "the walk lists the game's stacks, then the appended one");
    const registry::FieldOutcome& fo = g_last_report.fields.at({"drops", "game:dt_boar", "entries"});
    check(fo.result.list.size() == 4 && fo.result.list[3].leaf("item")->t == "game:sword_t2" && fo.result.list[2].leaf("item")->t == "game:material_stone",
          "registry.json lists the appended stack last: " + fo.result.text_of());
    bool drift = false;
    for (const ChainRow& r : fo.chain) drift = drift || r.kind == registry::WriterKind::Drift;
    check(!drift, "the appended stack is no change outside Kiln (the game's list read before it has three)");
    check(fo.base.list.size() == 3, "the base is the game's three stacks");
    // the mod goes: the appended stack comes off, the game's list is back
    g_files.clear();
    apply_registry_files({});
    check(g_nc_refreshes == 2 && !g_nc_drops.count(BOAR), "kiln.content took the appended stack off");
    check(boar_stacks_at() == BOAR_S0 && at<uint32_t>(BOAR_AT + 8) == 2 && at<uint32_t>(BOAR_C0 + 0x18) == 2, "the game's list and values are back");
    // a list edit that does not keep the game's stacks is refused for the table
    g_files = {{"clear/content/a.json", R"({"registry": {"alter": [
        {"registry": "drops", "select": {"id": "game:dt_boar"}, "field": "entries", "list": "clear"}]}})"}};
    const auto clear = files_of({{"clear", "clear/content/a.json"}});
    stage(clear);
    apply_registry_files(clear);
    check(reported("a drop table keeps its stacks (their items and their order)"), "a cleared table is refused: it keeps its stacks");
    check(at<uint32_t>(BOAR_AT + 8) == 2 && at<float>(BOAR_S0 + 0x1C) == 0.5f, "and nothing of it is written");

    // In a running world, registry_live_read reads appended drop stacks via bound live slots (including defaulted count.min = 1)
    // and says the element count for an index past the end.
    g_files = {{"boar/content/a.json", R"({"registry": {"alter": [
        {"registry": "drops", "select": {"id": "game:dt_boar"}, "field": "entries", "list": {"append": [{"item": "game:sword_t2", "chance": 0.25}]}},
        {"registry": "drops", "select": {"id": "game:dt_boar"}, "field": "entries[2].count.max", "op": 5},
        {"registry": "drops", "select": {"id": "game:dt_boar"}, "field": "entries[3].weight", "op": 4}
    ]}})"}};
    const auto live_files = files_of({{"boar", "boar/content/a.json"}});
    stage(live_files);
    registry_live_world_begin();
    apply_registry_files(live_files);
    {
        std::string v;
        check(registry_live_read("drops", "game:dt_boar", "entries[3].item", &v) == KILN_OK && v == "\"game:sword_t2\"",
              "live read reaches the appended drop entry's item: " + v);
        check(registry_live_read("drops", "game:dt_boar", "entries[3].count.min", &v) == KILN_OK && v == "1",
              "live read reaches the appended drop entry's count.min: " + v);
        check(registry_live_read("drops", "game:dt_boar", "entries[3].chance", &v) == KILN_OK && std::fabs(std::stod(v) - 0.25) < 1e-6,
              "live read reaches the appended drop entry's chance: " + v);
        check(registry_live_read("drops", "game:dt_boar", "entries[3].weight", &v) == KILN_OK && std::fabs(std::stod(v) - 4.0) < 1e-6,
              "live read reaches the appended drop entry's edited weight: " + v);
        v.clear();
        check(registry_live_read("drops", "game:dt_boar", "entries[99].item", &v) == KILN_ERR_NOT_FOUND &&
                  v.find("entries has 4 elements, no element 99") != std::string::npos,
              "a drop index past the end is NOT_FOUND, with the element count: " + v);
        // the appended stack could not be made (kiln.content said why): the table's own stacks still read
        auto& made = g_nc_drops.at(BOAR);
        const auto kept = made;
        made.ok = false, made.why = "no room for it", made.stacks.clear();
        check(registry_live_read("drops", "game:dt_boar", "entries[0].item", &v) == KILN_OK && v == "\"game:material_t1_wood_logs\"",
              "a table whose appended stack could not be made reads its own stacks: " + v);
        check(registry_live_read("drops", "game:dt_boar", "entries", &v) == KILN_OK && registry::json::parse(v).size() == 3,
              "and its list is the game's three: " + v);
        made = kept;
    }
    registry_live_world_stop();
}

void drop_table_cleared_table_live() {
    auto run_clear = [](const std::string& json_pack, bool test_late_refusal) {
        world();
        drop_extended_reset();
        g_nc_drops.clear(), g_nc_refreshes = 0;
        nc_drop_appends = &fake_nc_drop_appends, nc_drop_appends_refresh = &fake_nc_drop_appends_refresh;
        g_generations.clear();
        std::memset(g_arena + BOAR_AT, 0, 36);  // cleared added DefaultInventoryResource: !isSelector, 0 stacks, 0 groups
        std::memset(g_arena + 0x30000, 0, 36);
        mem<int32_t>(0x30004, static_cast<int32_t>(0x30100 - 0x30004)), mem<uint32_t>(0x30008, 1);
        mem<uint32_t>(0x30110, WOOD), mem<uint32_t>(0x30114, 1), mem<uint32_t>(0x30118, 1), mem<float>(0x3011C, 1.0f), mem<float>(0x30120, 1.0f);
        add_drop_table();
        add_entry(g_regs[KILN_CONTENT_DROPS], BOAR, "Nightcrops_Lily_Harvest", BOAR_AT, G5);
        g_stage_extra = [](RegistryLive& in) {
            in.ids["drops|nightcrops:lily_harvest"] = guid_text(G5);
            in.nums["drops|nightcrops:lily_harvest"] = BOAR;
        };
        struct Unhook { ~Unhook() { nc_drop_appends = nullptr, nc_drop_appends_refresh = nullptr, drop_extended_reset(), g_stage_extra = nullptr, g_generations.clear(); } } unhook;
        g_files = {{"nightcrops/content/a.json", json_pack}};
        if (test_late_refusal) {
            g_generations["late_clear"] = 1;
            g_files["late_clear/content/a.json"] = R"({"registry": {"alter": [
                {"registry": "drops", "select": {"id": "nightcrops:lily_harvest"}, "field": "entries", "list": "clear"}
            ]}})";
            g_files["game_clear/content/a.json"] = R"({"registry": {"alter": [
                {"registry": "drops", "select": {"id": "game:dt_wolf"}, "field": "entries", "list": "clear"}
            ]}})";
        }
        const auto files = test_late_refusal
            ? files_of({{"nightcrops", "nightcrops/content/a.json"}, {"late_clear", "late_clear/content/a.json"}, {"game_clear", "game_clear/content/a.json"}})
            : files_of({{"nightcrops", "nightcrops/content/a.json"}});
        stage(files);
        apply_registry_files(files);
        if (!test_late_refusal) {
            std::string reasons;
            for (const registry::Refusal& r : g_last_report.refused) reasons += r.reason + " | ";
            check(g_last_report.refused.empty(), "cleared added drop table with fresh stack has zero refusals: " + reasons);
        } else {
            bool refused_late = false, refused_night = false;
            for (const registry::Refusal& r : g_last_report.refused) {
                if (r.id == "nightcrops:lily_harvest") {
                    if (r.mod == "late_clear") refused_late = true;
                    if (r.mod == "nightcrops") refused_night = true;
                }
            }
            check(refused_late && !refused_night && reported("drops[nightcrops:lily_harvest].entries: a drop table keeps its stacks"),
                  "WorldLoad clear on added table refuses late_clear without breaking nightcrops");
            check(reported("drops[game:dt_wolf].entries: a drop table keeps its stacks"),
                  "GameStart clear on game table is still refused");
        }
        check(at<uint32_t>(BOAR_AT + 8) == 1 && at<uint32_t>(BOAR_AT + 0x10) == 0,
              "cleared added drop table has 1 stack directly in rootGroup.stacks and 0 rootGroup.groups");
        const size_t list = boar_stacks_at();
        check(list != BOAR_AT && at<uint32_t>(list + 0x10) == SWORD && at<uint32_t>(list + 0x14) == 2 &&
                  at<uint32_t>(list + 0x18) == 3 && at<float>(list + 0x1C) == 1.0f,
              "rootGroup.stacks[0] is sword_t2 x2..3 @ 1.0");
    };
    run_clear(R"({"registry": {"add": [
        {"registry": "drops", "entry": "add", "id": "nightcrops:lily_harvest", "like": "game:dt_wolf",
         "fields": {"entries": [{"item": "game:sword_t2", "count": {"min": 2, "max": 3}, "chance": 1.0}]}}
    ]}})", true);
    run_clear(R"({"registry": {
        "add": [{"registry": "drops", "entry": "add", "id": "nightcrops:lily_harvest", "like": "game:dt_wolf"}],
        "alter": [
            {"registry": "drops", "select": {"id": "nightcrops:lily_harvest"}, "field": "entries", "list": "clear"},
            {"registry": "drops", "select": {"id": "nightcrops:lily_harvest"}, "field": "entries",
             "list": {"append": [{"item": "game:sword_t2", "count": {"min": 2, "max": 3}, "chance": 1.0}]}}
        ]
    }})", false);

    // kiln#198 review: generation-1 GameStart clear/append + real WorldLoad (live:) clear/remove refusal in both generation 0 and 1,
    // including when the added table starts empty (0 stacks after GameStart).
    for (uint8_t live_gen : {uint8_t(0), uint8_t(1)}) {
        world();
        drop_extended_reset();
        g_nc_drops.clear(), g_nc_refreshes = 0;
        nc_drop_appends = &fake_nc_drop_appends, nc_drop_appends_refresh = &fake_nc_drop_appends_refresh;
        g_generations.clear();
        g_generations["nightcrops"] = 1;
        g_generations["late_clear"] = live_gen;
        std::memset(g_arena + BOAR_AT, 0, 36);
        add_drop_table();
        add_entry(g_regs[KILN_CONTENT_DROPS], BOAR, "Nightcrops_Lily_Harvest", BOAR_AT, G5);
        g_stage_extra = [](RegistryLive& in) {
            in.ids["drops|nightcrops:lily_harvest"] = guid_text(G5);
            in.nums["drops|nightcrops:lily_harvest"] = BOAR;
        };
        struct UnhookLive { ~UnhookLive() { nc_drop_appends = nullptr, nc_drop_appends_refresh = nullptr, drop_extended_reset(), g_stage_extra = nullptr, g_generations.clear(); } } unhook;
        g_files = {{"nightcrops/content/a.json", R"({"registry": {
            "add": [{"registry": "drops", "entry": "add", "id": "nightcrops:lily_harvest", "like": "game:dt_wolf"}],
            "alter": [
                {"registry": "drops", "select": {"id": "nightcrops:lily_harvest"}, "field": "entries", "list": "clear"},
                {"registry": "drops", "select": {"id": "nightcrops:lily_harvest"}, "field": "entries",
                 "list": {"append": [{"item": "game:sword_t2", "count": {"min": 2, "max": 3}, "chance": 1.0}]}}
            ]
        }})"}};
        const auto files = files_of({{"nightcrops", "nightcrops/content/a.json"}});
        stage(files);
        registry_live_world_begin();
        apply_registry_files(files);
        check(g_last_report.refused.empty(), "gen-1 GameStart clear+append has zero refusals (gen=" + std::to_string(live_gen) + ")");
        check(at<uint32_t>(BOAR_AT + 8) == 1 && at<uint32_t>(boar_stacks_at() + 0x10) == SWORD,
              "gen-1 GameStart clear+append writes sword_t2 to rootGroup.stacks[0]");

        uint64_t h = 0;
        RegistryLiveReply reply;
        check(registry_live_begin(77, "late_clear", KILN_REGISTRY_LIVE_WORLD_LOAD, &h) == KILN_OK, "begin WorldLoad clear");
        const std::string clear_ir = R"({"ir":1,"mod":"late_clear","stage":"alter","edits":[{"registry":"drops","select":"nightcrops:lily_harvest","field":"entries","list":{"clear":true}}]})";
        check(registry_live_submit(77, h, clear_ir, &reply, nullptr) == KILN_OK, "submit WorldLoad clear");
        check(registry_live_commit(77, h, &reply) == KILN_OK, "commit WorldLoad clear returns reply");
        check(reply.outcome == RegistryLiveOutcome::Refused && reply.refused >= 1 &&
                  reply.reason.find("a drop table keeps its stacks") != std::string::npos,
              "WorldLoad clear on gen-1 added table is refused regardless of mod generation");
        check(at<uint32_t>(BOAR_AT + 8) == 1 && at<uint32_t>(boar_stacks_at() + 0x10) == SWORD,
              "WorldLoad clear refusal leaves gen-1 GameStart stack intact");
    }

    // Empty suppressed table at GameStart + WorldLoad clear: must STILL refuse WorldLoad clear.
    for (uint8_t live_gen : {uint8_t(0), uint8_t(1)}) {
        world();
        drop_extended_reset();
        g_nc_drops.clear(), g_nc_refreshes = 0;
        nc_drop_appends = &fake_nc_drop_appends, nc_drop_appends_refresh = &fake_nc_drop_appends_refresh;
        g_generations.clear();
        g_generations["late_clear"] = live_gen;
        std::memset(g_arena + BOAR_AT, 0, 36);
        add_drop_table();
        add_entry(g_regs[KILN_CONTENT_DROPS], BOAR, "Nightcrops_Lily_Empty", BOAR_AT, G5);
        g_stage_extra = [](RegistryLive& in) {
            in.ids["drops|nightcrops:lily_harvest"] = guid_text(G5);
            in.nums["drops|nightcrops:lily_harvest"] = BOAR;
        };
        struct UnhookEmpty { ~UnhookEmpty() { nc_drop_appends = nullptr, nc_drop_appends_refresh = nullptr, drop_extended_reset(), g_stage_extra = nullptr, g_generations.clear(); } } unhook;
        g_files = {{"nightcrops/content/a.json", R"({"registry": {"add": [
            {"registry": "drops", "entry": "add", "id": "nightcrops:lily_harvest", "like": "game:dt_wolf",
             "fields": {"entries": []}}
        ]}})"}};
        const auto files = files_of({{"nightcrops", "nightcrops/content/a.json"}});
        stage(files);
        registry_live_world_begin();
        apply_registry_files(files);
        uint64_t h = 0;
        RegistryLiveReply reply;
        check(registry_live_begin(77, "late_clear", KILN_REGISTRY_LIVE_WORLD_LOAD, &h) == KILN_OK, "begin WorldLoad clear on empty added table");
        const std::string clear_ir = R"({"ir":1,"mod":"late_clear","stage":"alter","edits":[{"registry":"drops","select":"nightcrops:lily_harvest","field":"entries","list":{"clear":true}}]})";
        check(registry_live_submit(77, h, clear_ir, &reply, nullptr) == KILN_OK, "submit WorldLoad clear on empty added table");
        check(registry_live_commit(77, h, &reply) == KILN_OK, "commit WorldLoad clear on empty added table");
        check(reply.outcome == RegistryLiveOutcome::Refused && reply.refused >= 1 &&
                  reply.reason.find("a drop table keeps its stacks") != std::string::npos,
              "WorldLoad clear on empty added table is still refused (gen=" + std::to_string(live_gen) + ")");
    }
}

// review-gate-g6b: a new item's stack in a drop table (NewContent "drops": kiln.content's own, past the game's stacks in the walk)
// is no entry of the drops registry since G6b, but an older mod's (generation 0) every-entry edit ("entries[*].count.max") reached
// it before G6b and must still: an old mod keeps its numbers (decision 5). A generation-1 mod's edits are the game's entries and
// its own appends only. The table: boar's selector root as newcontent.cpp extends it (the root's two stacks copied, a new sword
// stack after them, the copy's first two the game's).
constexpr size_t BOAR_COPY = 0x34400;
void boar_with_new_item_stack() {
    boar_table();
    for (int i = 0; i < 2; ++i) std::memcpy(g_arena + BOAR_COPY + i * DL.stack_size, g_arena + (i ? BOAR_S1 : BOAR_S0), DL.stack_size);
    const size_t sw = BOAR_COPY + 2 * DL.stack_size;
    mem<uint32_t>(sw + 0x10, SWORD), mem<uint32_t>(sw + 0x14, 1), mem<uint32_t>(sw + 0x18, 2), mem<float>(sw + 0x1C, 1.0f), mem<float>(sw + 0x20, 1.0f);
    mem<int32_t>(BOAR_AT + 4, static_cast<int32_t>(BOAR_COPY - (BOAR_AT + 4))), mem<uint32_t>(BOAR_AT + 8, 3);
    drop_extended_set(A(BOAR_AT + DL.group_stacks), 2);
}
void old_wildcards_reach_new_item_stacks() {
    world();
    drop_extended_reset();
    struct Unhook { ~Unhook() { drop_extended_reset(); } } unhook;
    boar_with_new_item_stack();
    add_entry(g_regs[KILN_CONTENT_DROPS], BOAR, "DT_Boar", BOAR_AT, G5);
    const size_t sw = BOAR_COPY + 2 * DL.stack_size;
    std::vector<DropStackRef> walk;
    walk_drop_table(A(BOAR_AT), &walk);
    check(walk.size() == 4 && walk[3].addr == A(sw) && walk[3].added == kDropAddedContent, "the walk: the game's three, then the new item's stack");
    g_files = {{"old/content/a.json", R"({"registry": {"alter": [
        {"registry": "drops", "select": {"id": "game:dt_boar"}, "field": "entries[*].count.max", "op": {"mul": 2}},
        {"registry": "drops", "select": {"id": "game:dt_boar"}, "field": "entries[1].chance", "op": 0.75}]}})"}};
    auto files = files_of({{"old", "old/content/a.json"}});
    stage(files);
    apply_registry_files(files);
    std::string reasons;
    for (const registry::Refusal& r : g_last_report.refused) reasons += r.reason + " | ";
    check(g_last_report.refused.empty(), "no refusal: " + reasons);
    check(at<uint32_t>(BOAR_COPY + 0x18) == 6 && at<uint32_t>(BOAR_COPY + DL.stack_size + 0x18) == 8 && at<uint32_t>(BOAR_C0 + 0x18) == 4,
          "the game's stacks doubled");
    check(at<uint32_t>(sw + 0x18) == 4, "an old mod's every-entry edit doubles the new item's stack too, as before G6b: " + std::to_string(at<uint32_t>(sw + 0x18)));
    check(at<float>(sw + 0x1C) == 1.0f && at<float>(BOAR_COPY + DL.stack_size + 0x1C) == 0.75f, "an index edit is the game's stack's only");
    const registry::FieldOutcome& fo = g_last_report.fields.at({"drops", "game:dt_boar", "entries"});
    check(fo.result.list.size() == 3, "registry.json lists the game's three entries (the new item's stack is no entry): " + fo.result.text_of());
    // the mod goes: the new item's stack has its own numbers again
    g_files.clear();
    apply_registry_files({});
    check(at<uint32_t>(sw + 0x18) == 2 && at<uint32_t>(BOAR_C0 + 0x18) == 2, "the mod gone: the new item's stack and the game's are back");
    // a generation-1 mod's every-entry edit is over the registry's entries only
    g_generations = {{"newer", 1}};
    g_files = {{"newer/content/a.json", R"({"registry": {"alter": [
        {"registry": "drops", "select": {"id": "game:dt_boar"}, "field": "entries[*].count.max", "op": {"mul": 3}}]}})"}};
    files = files_of({{"newer", "newer/content/a.json"}});
    stage(files);
    apply_registry_files(files);
    check(at<uint32_t>(BOAR_C0 + 0x18) == 6 && at<uint32_t>(sw + 0x18) == 2, "a generation-1 mod's every-entry edit leaves the new item's stack alone");
}

// G6b: skills.links of the game's nodes. The made-up tree: the root ROOT_NODE, SKILL_NODE (ROOT -L1-> SKILL -L2-> X), X (ROOT -L3->
// X) and Y (ROOT -L4-> Y), each node's incomingLinks / outgoingLinks headers in the made-up memory (kiln.gamedata's gd_skill_lists,
// faked). cutter takes X's link with SKILL away: live, X stays reached from the root; cutter2 takes Y's only link away: refused with
// the saves reason (Y would be cut off); linker adds a link SKILL-Y: RestartRequired (kiln.skills builds it at the start); the mods
// gone, the lists are back.
constexpr uint32_t X_NODE = 0xabc, Y_NODE = 0xdef, L1 = 0x101, L2 = 0x102, L3 = 0x103, L4 = 0x104;
constexpr size_t X_AT = 0x50200, Y_AT = 0x50300, LISTS_AT = 0x51000;
std::vector<SkillNodeLists> g_tree_lists;
bool fake_skill_lists(std::vector<SkillNodeLists>* out, std::string*) { return *out = g_tree_lists, true; }
std::vector<uint32_t> list_at(size_t header) {
    std::vector<uint32_t> ids;
    const int32_t rel = at<int32_t>(header);
    for (uint32_t k = 0; k < at<uint32_t>(header + 4); ++k) ids.push_back(at<uint32_t>(header + rel + k * 4));
    return ids;
}
void link_tree() {
    size_t next = LISTS_AT;
    auto list = [&](size_t header, std::vector<uint32_t> ids) {
        mem<int32_t>(header, ids.empty() ? 0 : static_cast<int32_t>(next - header)), mem<uint32_t>(header + 4, static_cast<uint32_t>(ids.size()));
        for (uint32_t id : ids) mem<uint32_t>(next, id), next += 4;
    };
    g_tree_lists.clear();
    for (const auto& [id, node, root, in, out] : std::vector<std::tuple<uint32_t, size_t, bool, std::vector<uint32_t>, std::vector<uint32_t>>>{
             {ROOT_NODE, ROOT_AT, true, {}, {L1, L3, L4}}, {SKILL_NODE, SKILL_AT, false, {L1}, {L2}}, {X_NODE, X_AT, false, {L2, L3}, {}}, {Y_NODE, Y_AT, false, {L4}, {}}}) {
        list(node + 0x74, in), list(node + 0x7c, out);
        g_tree_lists.push_back({id, root, A(node + 0x74), A(node + 0x7c)});
    }
    GdSectionFake& S = g_gd_sections[KILN_GD_SKILLS];
    for (const auto& [id, node] : {std::pair{X_NODE, X_AT}, std::pair{Y_NODE, Y_AT}}) {
        char key[24];
        std::snprintf(key, sizeof key, "node:%08x", static_cast<unsigned>(id));
        Entry e;
        e.id = id, e.name = key, e.addr = A(node);
        S.entries[key] = e;
    }
    g_stage_extra = [](RegistryLive& in) {
        auto ids = [](std::initializer_list<const char*> l) {
            std::vector<registry::Value> v;
            for (const char* x : l) v.push_back(registry::Value::text(x));
            return registry::Value::of_list(std::move(v));
        };
        const std::map<std::string, registry::Value> links = {
            {"game:skill_8efcc472", ids({"game:skill_4475e8dd", "game:skill_00000abc", "game:skill_00000def"})},
            {"game:skill_4475e8dd", ids({"game:skill_8efcc472", "game:skill_00000abc"})},
            {"game:skill_00000abc", ids({"game:skill_8efcc472", "game:skill_4475e8dd"})}, {"game:skill_00000def", ids({"game:skill_8efcc472"})}};
        auto& skills = in.base.registries["skills"];
        for (const char* extra : {"game:skill_00000abc", "game:skill_00000def"}) {
            registry::BaseModel::Entry e;
            e.id = extra, e.fields["cost"] = registry::Value::integer(1);
            skills.push_back(e);
        }
        for (auto& e : skills) e.fields["links"] = links.at(e.id);
        in.nums["skills|game:skill_00000abc"] = X_NODE, in.nums["skills|game:skill_00000def"] = Y_NODE;
        in.decoded.insert("skills.links");
    };
}

void skills_links_live() {
    world();
    const moved_lists::Recording moved;
    gd_skill_lists = &fake_skill_lists;
    struct Unhook { ~Unhook() { gd_skill_lists = nullptr; } } unhook;
    link_tree();
    g_files = {{"cutter/content/a.json", R"({"registry": {"alter": [
        {"registry": "skills", "select": {"id": "game:skill_00000abc"}, "field": "links", "list": {"remove": ["game:skill_4475e8dd"]}}]}})"},
               {"cutter2/content/a.json", R"({"registry": {"alter": [
        {"registry": "skills", "select": {"id": "game:skill_00000def"}, "field": "links", "list": {"remove": ["game:skill_8efcc472"]}}]}})"},
               {"linker/content/a.json", R"({"registry": {"alter": [
        {"registry": "skills", "select": {"id": "game:skill_4475e8dd"}, "field": "links", "list": {"append": ["game:skill_00000def"]}}]}})"}};
    const auto files = files_of({{"cutter", "cutter/content/a.json"}, {"cutter2", "cutter2/content/a.json"}, {"linker", "linker/content/a.json"}});
    stage(files);
    apply_registry_files(files);
    check(list_at(SKILL_AT + 0x7c).empty() && list_at(X_AT + 0x74) == std::vector<uint32_t>{L3},
          "cutter's link taken away live: out of SKILL's outgoing and X's incoming lists (X stays reached from the root)");
    check(moved_lists::covered(A(X_AT + 0x74), 4), "X's incoming list, moved without the link, is noted for its header (a view reads it)");
    check(list_at(SKILL_AT + 0x74) == std::vector<uint32_t>{L1} && list_at(ROOT_AT + 0x7c) == std::vector<uint32_t>({L1, L3, L4}), "the other lists as they were");
    check(reported("saves: skills.links of game:skill_00000def: taking away its link with game:skill_8efcc472 cuts game:skill_00000def off every root"),
          "cutter2's removal would cut Y off every root: refused with the saves reason");
    check(list_at(Y_AT + 0x74) == std::vector<uint32_t>{L4}, "and Y keeps its link");
    check(reported("RestartRequired: skills.links of game:skill_4475e8dd: a link added between two nodes goes into the skill tree when the game starts"),
          "linker's added link waits for the start's tree");
    const registry::FieldOutcome& fo = g_last_report.fields.at({"skills", "game:skill_00000abc", "links"});
    check(fo.result.list.size() == 1 && fo.result.list[0].t == "game:skill_8efcc472", "registry.json: X is linked with the root only: " + fo.result.text_of());
    bool drift = false;
    for (const ChainRow& r : fo.chain) drift = drift || r.kind == registry::WriterKind::Drift;
    check(!drift, "no change outside Kiln in its report");
    apply_registry_files({});
    check(list_at(SKILL_AT + 0x7c) == std::vector<uint32_t>{L2} && list_at(X_AT + 0x74) == std::vector<uint32_t>({L2, L3}), "the mods gone: the game's lists are back");
}

// review-gate-g6b: two mods' rows on one node's links are judged one row at a time, in chain order: the row whose removal cuts a
// node off (or whose added link waits for the start) is refused and named, the other's harmless removal applies. On the root:
// "bad" takes Y's only link away (Y cut off), "good" X's link with the root (X stays reached through SKILL). On SKILL: "linker" adds
// Y (RestartRequired), "cutter" takes X away (X stays reached from the root).
bool refused_for(const std::string& mod, const std::string& needle) {
    for (const registry::Refusal& r : g_last_report.refused)
        if (r.mod == mod && r.reason.find(needle) != std::string::npos) return true;
    return false;
}
bool refused_any(const std::string& mod) {
    for (const registry::Refusal& r : g_last_report.refused)
        if (r.mod == mod) return true;
    return false;
}
void skills_links_one_row_at_a_time() {
    world();
    gd_skill_lists = &fake_skill_lists;
    struct Unhook { ~Unhook() { gd_skill_lists = nullptr; } } unhook;
    link_tree();
    g_files = {{"bad/content/a.json", R"({"registry": {"alter": [
        {"registry": "skills", "select": {"id": "game:skill_8efcc472"}, "field": "links", "list": {"remove": ["game:skill_00000def"]}}]}})"},
               {"good/content/a.json", R"({"registry": {"alter": [
        {"registry": "skills", "select": {"id": "game:skill_8efcc472"}, "field": "links", "list": {"remove": ["game:skill_00000abc"]}}]}})"}};
    auto files = files_of({{"bad", "bad/content/a.json"}, {"good", "good/content/a.json"}});
    stage(files);
    apply_registry_files(files);
    check(refused_for("bad", "saves: skills.links of game:skill_8efcc472: taking away its link with game:skill_00000def cuts game:skill_00000def off"),
          "the removal that cuts Y off is refused, and its own mod is named");
    check(!refused_any("good"), "the other mod's harmless removal is no refusal");
    check(list_at(ROOT_AT + 0x7c) == std::vector<uint32_t>({L1, L4}) && list_at(X_AT + 0x74) == std::vector<uint32_t>{L2} &&
              list_at(Y_AT + 0x74) == std::vector<uint32_t>{L4},
          "the root's link with X is taken away, its link with Y kept");
    g_files = {{"linker/content/a.json", R"({"registry": {"alter": [
        {"registry": "skills", "select": {"id": "game:skill_4475e8dd"}, "field": "links", "list": {"append": ["game:skill_00000def"]}}]}})"},
               {"cutter/content/a.json", R"({"registry": {"alter": [
        {"registry": "skills", "select": {"id": "game:skill_4475e8dd"}, "field": "links", "list": {"remove": ["game:skill_00000abc"]}}]}})"}};
    files = files_of({{"linker", "linker/content/a.json"}, {"cutter", "cutter/content/a.json"}});
    stage(files);
    apply_registry_files(files);
    check(refused_for("linker", "RestartRequired: skills.links of game:skill_4475e8dd"), "the added link waits for the start, its mod named");
    check(!refused_any("cutter"), "the other mod's removal on the same node is no refusal");
    check(list_at(SKILL_AT + 0x7c).empty() && list_at(X_AT + 0x74) == std::vector<uint32_t>{L3} && list_at(ROOT_AT + 0x7c) == std::vector<uint32_t>({L1, L3, L4}),
          "its removal applies (and the first pair's mods gone, the root's lists are the game's)");
    apply_registry_files({});
    check(list_at(SKILL_AT + 0x7c) == std::vector<uint32_t>{L2} && list_at(X_AT + 0x74) == std::vector<uint32_t>({L2, L3}), "the mods gone: the game's lists are back");
}

// G11b: items.toolWear, Kiln's own value (no game member). Its store slot is a Kiln cell per item, handed to kiln.items' per-use
// debit (a made-up kiln.internal.toolwear here) after each flush, under the owner of the mod whose layer is on top; a generation-0
// relative op computes on the game's 1, a generation-1 one on the older rules' cost; a non-tool and a full table refuse the entry;
// a revert and a world's end give kiln.items -1 (the older rules, else the game's own debit, apply again).
struct FakeToolWear {
    std::map<uint32_t, std::pair<int32_t, KilnOwner>> set;  // what kiln.items holds from the registry
    std::map<uint32_t, int32_t> rules;                      // the older rules' costs
    std::set<uint32_t> full;                                // items the table has no room for
} g_tw;
KilnResult KILN_CALL tw_set(uint32_t item, int32_t cost, KilnOwner owner) {
    if (cost >= 0 && g_tw.full.count(item)) return KILN_ERR_BUFFER_TOO_SMALL;
    if (cost < 0) g_tw.set.erase(item);
    else g_tw.set[item] = {cost, owner};
    return KILN_OK;
}
int32_t KILN_CALL tw_rules(uint32_t item, KilnOwner* owner) {
    if (owner) *owner = 0;
    const auto it = g_tw.rules.find(item);
    return it == g_tw.rules.end() ? -1 : it->second;
}
int32_t KILN_CALL tw_effective(uint32_t item, KilnOwner* owner) {
    const auto it = g_tw.set.find(item);
    if (it != g_tw.set.end()) return (owner ? *owner = it->second.second : 0), it->second.first;
    return tw_rules(item, owner);
}
const KilnToolWearInternalApi kFakeToolWear = {{sizeof(KilnToolWearInternalApi), KILN_TOOLWEAR_INTERNAL_VERSION}, &tw_set, &tw_effective, &tw_rules};
size_t g_tw_cells = 0;
int32_t* arena_tool_wear_cell() { return reinterpret_cast<int32_t*>(g_arena + 0x7F000 + 4 * g_tw_cells++); }
void tool_wear_cells() {
    g_tool_wear.clear();
    g_tw = {};
    g_tw_cells = 0;
    g_tool_wear_api = [] { return &kFakeToolWear; };
    g_tool_wear_cell = &arena_tool_wear_cell;
    g_tool_wear_refusal = [](uint32_t item) { return item == WOOD ? std::string("this item is no tool with an item entity") : std::string(); };
    const registry::FieldRef sword{"items", "game:sword_t2", "toolWear"};
    auto run = [&](const std::string& mod, const std::string& text, uint8_t generation = 0) {
        world();  // (clears the generations)
        if (generation) g_generations = {{mod, generation}};
        g_stage_extra = [](RegistryLive& in) {
            for (auto& e : in.base.registries["items"]) e.fields["toolWear"] = registry::Value::integer(1);
            in.decoded.insert("items.toolWear");
        };
        g_files.clear();
        std::vector<PackFile> files;
        if (!text.empty()) g_files = {{mod + "/content/a.json", text}}, files = files_of({{mod, mod + "/content/a.json"}});
        stage(files);
        registry_live_world_begin();
        apply_registry_files(files);
    };
    auto edit = [](const std::string& id, const std::string& op) {
        return R"({"registry": {"alter": [{"registry": "items", "select": {"id": ")" + id + R"("}, "field": "toolWear", "op": )" + op + "}]}}";
    };
    // a data pack's value: in kiln.items under the registry's own owner, the report's result
    run("wearpack", edit("game:sword_t2", "3"));
    check(g_tw.set.count(SWORD) && g_tw.set[SWORD].first == 3 && g_tw.set[SWORD].second == registry_owner(), "a pack's 3 in kiln.items, the registry's owner");
    check(json_field(sword)["result"] == 3, "the report: 3: " + json_field(sword).dump());
    std::string text;
    check(registry_live_read("items", "game:sword_t2", "toolWear", &text) == KILN_OK && text == "3", "read: 3, not " + text);
    // the pack gone: -1 in kiln.items (the older rules again)
    run("", "");
    check(!g_tw.set.count(SWORD), "the pack gone: kiln.items holds nothing of the registry's");
    // not a tool: refused for that entry, nothing in kiln.items
    run("wearpack", edit("game:material_t1_wood_logs", "2"));
    check(!g_tw.set.count(WOOD) && reported("no tool"), "a non-tool is refused per entry");
    // relative: an older mod's x4 on the game's 1; a Gate mod's x4 on the older rule's 7
    g_tw.rules[SWORD] = 7;
    run("wearpack", edit("game:sword_t2", R"({"mul": 4})"));
    check(g_tw.set.count(SWORD) && g_tw.set[SWORD].first == 4, "generation 0: x4 on the game's 1");
    run("newwear", edit("game:sword_t2", R"({"mul": 4})"), 1);
    check(g_tw.set.count(SWORD) && g_tw.set[SWORD].first == 28, "generation 1: x4 on the rule's 7: " + std::to_string(g_tw.set.count(SWORD) ? g_tw.set[SWORD].first : -9));
    g_generations.clear();
    g_tw.rules.clear();
    // a live change of owner 77 (mod "change"): its value, counted under its owner; its revert gives the pack's back
    run("wearpack", edit("game:sword_t2", "3"));
    uint64_t h = 0;
    RegistryLiveReply reply;
    check(registry_live_begin(77, "change", 4, &h) == KILN_OK && h, "begin a live change");
    const std::string ir = R"({"ir":1,"mod":"change","stage":"alter","edits":[{"registry":"items","select":"game:sword_t2","field":"toolWear","op":5}]})";
    check(registry_live_submit(77, h, ir, &reply, nullptr) == KILN_OK && registry_live_commit(77, h, &reply) == KILN_OK &&
              reply.outcome == RegistryLiveOutcome::Applied,
          "commit the live change");
    check(g_tw.set.count(SWORD) && g_tw.set[SWORD].first == 5 && g_tw.set[SWORD].second == 77, "the live change's 5 under its owner 77");
    check(registry_live_revert(77, h, &reply) == KILN_OK && g_tw.set.count(SWORD) && g_tw.set[SWORD].first == 3 &&
              g_tw.set[SWORD].second == registry_owner(),
          "reverted: the pack's 3 again, the registry's owner");
    // kiln.items' table is full: the entry is refused, kiln.items keeps what it had
    g_tw.full = {SWORD};
    g_tw.set.erase(SWORD);
    run("wearpack", edit("game:sword_t2", "9"));
    check(!g_tw.set.count(SWORD) && reported("256 items"), "a full table refuses the entry");
    g_tw.full.clear();
    run("wearpack", edit("game:sword_t2", "9"));
    check(g_tw.set.count(SWORD) && g_tw.set[SWORD].first == 9, "room again: 9");
    // the world ends: kiln.items forgets the registry's values
    registry_live_world_stop();
    check(!g_tw.set.count(SWORD), "a world's end gives kiln.items -1");
    g_tool_wear_refusal = &tool_wear_status_refusal;
    g_tool_wear_api = &tool_wear_service;
    g_tool_wear_cell = &heap_tool_wear_cell;
    g_tool_wear.clear();
}
// KR-WV6T: bind_drops shares one epoch-validated evaluation cache across all 4*bound slots, pre-resolves item values,
// stacks band 0 + band 1 cleanly in O(m) instead of O(m^3), invalidates on below-band mutation or foreign mark,
// does not poison the cache on synthetic/stand-in overrides, and handles appended stacks (i >= m).
void bind_drops_cache_and_invalidation() {
    // static: the captureless drop hook below reads them, and gcc 13 takes those reads for uses that need a capture
    static constexpr size_t kStacks = 120;
    static constexpr size_t kBigRoot = 0x60000, kBigStacks = 0x60100;
    constexpr uint32_t kBigId = 0x777;
    const uint8_t G6[16] = {6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6};

    auto setup_big = [&](bool with_band1) {
        world();
        for (size_t i = 0; i < kStacks; ++i) {
            const size_t s = kBigStacks + i * DL.stack_size;
            mem<uint32_t>(s + 0x10, WOOD);
            mem<uint32_t>(s + 0x14, 1);
            mem<uint32_t>(s + 0x18, static_cast<uint32_t>(2 + (i % 5)));
            mem<float>(s + 0x1C, 0.5f);
            mem<float>(s + 0x20, 1.0f);
        }
        g_walk_drop_hook = [](uintptr_t res, std::vector<DropStackRef>* out) {
            if (res != A(kBigRoot)) return false;
            out->reserve(kStacks);
            for (size_t i = 0; i < kStacks; ++i) out->push_back({A(kBigStacks + i * DL.stack_size), 0});
            return true;
        };
        g_stage_extra = [&](RegistryLive& in) {
            registry::BaseModel::Entry dt;
            dt.id = "game:dt_big";
            std::vector<registry::Value> list;
            list.reserve(kStacks);
            for (size_t i = 0; i < kStacks; ++i) {
                registry::Value x;
                x.kind = registry::Value::Struct;
                x.keys = {"chance", "count.max", "count.min", "item", "weight"};
                x.list = {registry::Value::number(0.5), registry::Value::integer(static_cast<int64_t>(2 + (i % 5))),
                          registry::Value::integer(1), registry::Value::text("game:material_t1_wood_logs"), registry::Value::number(1)};
                list.push_back(std::move(x));
            }
            dt.fields["entries"] = registry::Value::of_list(std::move(list));
            in.base.registries["drops"].push_back(std::move(dt));
            in.ids["drops|game:dt_big"] = guid_text(G6);
            in.nums["drops|game:dt_big"] = kBigId;
        };
        g_files = {{"m0/content/a.json", R"({"registry":{"alter":[{"registry":"drops","select":{"id":"game:dt_big"},"field":"entries[*].count.max","op":{"mul":2}}]}})"}};
        std::vector<std::pair<std::string, std::string>> list{{"m0", "m0/content/a.json"}};
        if (with_band1) {
            g_generations = {{"m1", 1}};
            g_files["m1/content/b.json"] = R"({"registry":{"alter":[{"registry":"drops","select":{"id":"game:dt_big"},"field":"entries[*].count.max","op":{"mul":3}}]}})";
            list.push_back({"m1", "m1/content/b.json"});
        }
        const auto files = files_of(list);
        stage(files);
        g_stage_extra = {};
        registry_live_world_begin(KILN_WORLD_SERVER);
        apply_registry_files(files);
    };

    struct Cleanup { ~Cleanup() { g_stage_extra = {}; g_walk_drop_hook = {}; g_generations.clear(); } } cleanup;

    // 1. 120-stack table (480 slots): band 0 evaluates ONCE on flush (not 480 times).
    setup_big(false);
    add_entry(g_regs[KILN_CONTENT_DROPS], kBigId, "DT_Big", kBigRoot, G6);
    registry_live_table(g_regs[KILN_CONTENT_DROPS].entries.back());
    g_drop_eval_runs = 0;
    {
        std::string err;
        store_flush(&err);
        check(err.empty(), "120-stack flush clean: " + err);
    }
    check(g_drop_eval_runs == 1, "band 0 120-stack flush runs evaluate_binding ONCE (got " + std::to_string(g_drop_eval_runs) + ")");
    for (size_t i = 0; i < kStacks; ++i)
        check(at<uint32_t>(kBigStacks + i * DL.stack_size + 0x18) == static_cast<uint32_t>((2 + (i % 5)) * 2),
              "band 0 stack " + std::to_string(i) + " doubled");

    // 2. Band 0 + Band 1 stacking on 120 stacks: 1 eval per band (2 total, not O(m^3)).
    setup_big(true);
    add_entry(g_regs[KILN_CONTENT_DROPS], kBigId, "DT_Big", kBigRoot, G6);
    registry_live_table(g_regs[KILN_CONTENT_DROPS].entries.back());
    g_drop_eval_runs = 0;
    {
        std::string err;
        store_flush(&err);
        check(err.empty(), "band0+band1 flush clean: " + err);
    }
    check(g_drop_eval_runs == 2, "band 0 + band 1 120-stack flush runs 2 evaluations total (got " + std::to_string(g_drop_eval_runs) + ")");
    for (size_t i = 0; i < kStacks; ++i)
        check(at<uint32_t>(kBigStacks + i * DL.stack_size + 0x18) == static_cast<uint32_t>((2 + (i % 5)) * 6),
              "band 0 + band 1 stack " + std::to_string(i) + " multiplied x6");

    // 3. Cache invalidation when a below-band layer changes.
    {
        const uint32_t pack_val = 10;
        const size_t s5_max = kBigStacks + 5 * DL.stack_size + 0x18;
        store_put(PACK, kPackSeq, KILN_CONTENT_DROPS, kBigId, 1, 5, A(s5_max), 4, reinterpret_cast<const uint8_t*>(&pack_val), "old: pack");
        g_drop_eval_runs = 0;
        std::string err;
        store_flush(&err);
        check(g_drop_eval_runs >= 2, "below-band pack put invalidates cache and re-evaluates both bands (got " + std::to_string(g_drop_eval_runs) + ")");
        check(at<uint32_t>(s5_max) == 60, "stack 5 recomputed over pack 10 -> 10*2*3=60 (got " + std::to_string(at<uint32_t>(s5_max)) + ")");
        check(at<uint32_t>(kBigStacks + 4 * DL.stack_size + 0x18) == 36, "adjacent stack 4 keeps 6*6=36");
    }

    // 4. Synthetic/override below (exclude_mod pass read via store_effective_without_registry) does NOT poison cache.
    {
        const size_t s10_max = kBigStacks + 10 * DL.stack_size + 0x18;  // orig 2, band0=4, band1=12
        uint32_t eff = 0;
        g_drop_eval_runs = 0;
        check(store_effective(A(s10_max), 4, reinterpret_cast<uint8_t*>(&eff)) && eff == 12 && g_drop_eval_runs == 0,
              "warm cache hit on store_effective without re-evaluating");
        std::string without_m0;
        check(registry_live_read("drops", "game:dt_big", "entries[10].count.max", &without_m0, "m0") == KILN_OK && without_m0 == "6",
              "exclude_mod=m0 read gives 2*3=6: " + without_m0);
        // Also invoke the live band-1 LayerEval directly via store_effective_without_registry with synthetic below (m0 skipped):
        Slot sl;
        check(store_slot_copy(A(s10_max), &sl), "slot copy exists");
        const LayerEval* live_stack_eval = nullptr;
        for (const Layer& l : sl.layers)
            if (is_stack_seq(l.seq) && l.eval) live_stack_eval = l.eval.get();
        check(live_stack_eval != nullptr, "band 1 LayerEval present on slot");
        uint32_t synth_out = 0;
        check(store_effective_without_registry(A(s10_max), 4, nullptr, reinterpret_cast<uint8_t*>(&synth_out), live_stack_eval) && synth_out == 6,
              "synthetic below on live band-1 LayerEval returns 6 (got " + std::to_string(synth_out) + ")");
        // Verify the cached result of live_stack_eval was NOT poisoned by the synthetic evaluation:
        g_drop_eval_runs = 0;
        eff = 0;
        check(store_effective(A(s10_max), 4, reinterpret_cast<uint8_t*>(&eff)) && eff == 12 && g_drop_eval_runs == 0,
              "cache untouched after synthetic override: still 12 with 0 re-evals (got " + std::to_string(eff) + ", runs " + std::to_string(g_drop_eval_runs) + ")");
        // Calling a LayerEval directly without holding store_mutex() must acquire the lock across eval_for + decode.
        uint32_t unlocked_below = 4, unlocked_out = 0;
        std::string unlocked_why;
        check(!store_locked_here() && (*live_stack_eval)(reinterpret_cast<const uint8_t*>(&unlocked_below), 4,
                                                         reinterpret_cast<uint8_t*>(&unlocked_out), &unlocked_why) &&
                  unlocked_out == 12,
              "unlocked LayerEval call evaluates cleanly under store_mutex (got " + std::to_string(unlocked_out) + ")");
    }

    // 5. Cache invalidation when a slot is marked foreign mid-flush.
    {
        const size_t s0_max = kBigStacks + 0 * DL.stack_size + 0x18;
        mem<uint32_t>(s0_max, 777);  // another writer overwrote stack 0's countMax outside the store
        store_mark_evals();          // mark all 480 evaluated slots dirty
        const uint64_t ep_before = store_eval_epoch();
        g_drop_eval_runs = 0;
        std::string err;
        store_flush(&err);
        check(store_eval_epoch() > ep_before, "marking a slot foreign mid-flush increments store_eval_epoch");
        check(at<uint32_t>(s0_max) == 777, "foreign slot keeps the other writer's bytes");
        // Stack 0 countMin ran before countMax (2 evals at ep_before), then countMax became foreign (ep_before+1),
        // invalidating the cache so subsequent slots re-evaluated (at least 4 evals total across the flush).
        check(g_drop_eval_runs >= 4 && g_drop_eval_runs < 10,
              "foreign mark invalidates cache once without falling back to O(m) evals (got " + std::to_string(g_drop_eval_runs) + ")");
    }

    // 6. Appended stacks (i >= m) with band 0 + band 1 stacking.
    {
        world();
        drop_extended_reset();
        g_nc_drops.clear(), g_nc_refreshes = 0;
        nc_drop_appends = &fake_nc_drop_appends, nc_drop_appends_refresh = &fake_nc_drop_appends_refresh;
        struct Unhook { ~Unhook() { nc_drop_appends = nullptr, nc_drop_appends_refresh = nullptr, drop_extended_reset(); } } unhook;
        boar_table();
        add_entry(g_regs[KILN_CONTENT_DROPS], BOAR, "DT_Boar", BOAR_AT, G5);
        g_generations = {{"m1", 1}};
        g_files = {
            {"m0/content/a.json", R"({"registry":{"alter":[
                {"registry":"drops","select":{"id":"game:dt_boar"},"field":"entries","list":{"append":[{"item":"game:sword_t2","count.min":1,"count.max":2,"chance":0.25,"weight":1}]}},
                {"registry":"drops","select":{"id":"game:dt_boar"},"field":"entries[*].count.max","op":{"mul":2}}
            ]}})" },
            {"m1/content/b.json", R"({"registry":{"alter":[
                {"registry":"drops","select":{"id":"game:dt_boar"},"field":"entries[*].count.max","op":{"mul":3}}
            ]}})" },
        };
        const auto files = files_of({{"m0", "m0/content/a.json"}, {"m1", "m1/content/b.json"}});
        stage(files);
        g_stage_extra = {};
        apply_registry_files(files);
        const size_t list = boar_stacks_at();
        const size_t sw = list + 2 * DL.stack_size;
        check(at<uint32_t>(list + 0x18) == 18 && at<uint32_t>(list + DL.stack_size + 0x18) == 24 && at<uint32_t>(BOAR_C0 + 0x18) == 12,
              "game stacks stacked across band 0 + band 1 with append");
        check(at<uint32_t>(sw + 0x18) == 12, "appended stack (i >= m in band 0, i < m in band 1) got 2*2*3=12 (got " + std::to_string(at<uint32_t>(sw + 0x18)) + ")");
        // Verify a single re-flush of all 16 slots runs exactly 2 evaluations (1 per band).
        store_mark_evals();
        g_drop_eval_runs = 0;
        std::string err;
        store_flush(&err);
        check(g_drop_eval_runs == 2, "appended table flush runs 2 evaluations total across 16 slots (got " + std::to_string(g_drop_eval_runs) + ")");
    }
}

// KR-WV6T: drop_appends_wanted skips walking the table and evaluating drop_tail for element-only edits,
// while still finding list appends.
void drop_appends_wanted_fast_path() {
    world();
    add_drop_table();
    g_files = {{"m/content/a.json", R"({"registry":{"alter":[{"registry":"drops","select":{"id":"game:dt_wolf"},"field":"entries[*].count.max","op":{"mul":2}}]}})"}};
    auto files = files_of({{"m", "m/content/a.json"}});
    stage(files);
    apply_registry_files(files);
    std::vector<DropAppendItem> wanted;
    g_walk_drop_calls = 0;
    check(!drop_appends_wanted(g_regs[KILN_CONTENT_DROPS].entries[0], &wanted) && wanted.empty(),
          "element-only edit wants no appended stacks");
    check(g_walk_drop_calls == 0, "element-only edit skips walk_drop_table completely (calls=" + std::to_string(g_walk_drop_calls) + ")");

    // List append edit: must walk and return the appended item.
    world();
    boar_table();
    add_entry(g_regs[KILN_CONTENT_DROPS], BOAR, "DT_Boar", BOAR_AT, G5);
    g_files = {{"boar/content/a.json", R"({"registry":{"alter":[{"registry":"drops","select":{"id":"game:dt_boar"},"field":"entries","list":{"append":[{"item":"game:sword_t2","chance":0.25}]}}]}})"}};
    files = files_of({{"boar", "boar/content/a.json"}});
    stage(files);
    g_stage_extra = {};
    g_walk_drop_calls = 0;
    check(drop_appends_wanted(g_regs[KILN_CONTENT_DROPS].entries[0], &wanted) && wanted.size() == 1 && wanted[0].item == SWORD,
          "list append edit still resolves appended item");
    check(g_walk_drop_calls > 0, "list append edit walks the drop table as needed");
}

// KR-WV6T: failed_drop_exclusions skips reading/decoding drop-table slots when no removal: Check row exists,
// while still detecting actual removal failures.
void failed_drop_exclusions_fast_path() {
    world();
    add_drop_table();
    g_files = {{"m/content/a.json", R"({"registry":{"alter":[{"registry":"drops","select":{"id":"game:dt_wolf"},"field":"entries[*].count.max","op":{"mul":2}}]}})"}};
    const auto files = files_of({{"m", "m/content/a.json"}});
    stage(files);
    apply_registry_files(files);

    g_rd_calls = 0;
    {
        std::lock_guard lock(store_mutex());
        const auto failed = failed_drop_exclusions(true);
        check(failed.empty(), "no removals means no failed exclusions");
    }
    check(g_rd_calls == 0, "failed_drop_exclusions does 0 memory reads when no removal: checks exist (got " + std::to_string(g_rd_calls) + ")");

    // Now add an actual removal: Check row targeting entries[0].chance.
    {
        std::lock_guard lock(store_mutex());
        ChainRow chk;
        chk.kind = registry::WriterKind::Check;
        chk.source = "removal:game:material_t1_wood_logs";
        chk.element.on = true;
        chk.element.list = "entries";
        chk.element.index = 0;
        chk.element.leaf = "chance";
        chk.op.set = true;
        chk.op.value = Value::number(0);
        g.in->result.fields[{"drops", "game:dt_wolf", "entries"}].chain.push_back(chk);

        g_rd_calls = 0;
        const auto failed = failed_drop_exclusions(true);
        check(g_rd_calls > 0 && failed.count({"items", "game:material_t1_wood_logs"}) == 1,
              "non-zero chance with removal: Check row is caught as a failed drop exclusion");

        mem<float>(0x31000 + 0x1C, 0.0f);
        const auto ok = failed_drop_exclusions(true);
        check(ok.empty(), "zeroed chance satisfies the removal: Check row");
    }
}

// KR-WV6T: off-thread coalesced tables_changed, immediate late_check, overdue report_owed via post_live_report,
// retry on moved(), application=false / generation unchanged, and parity for game_texts / standin_* / waiting.
void async_coalesced_live_reports() {
    static uint64_t now = 10'000;
    struct Restore {
        ~Restore() {
            g_registry_now_ms = &steady_ms;
            g_report_slice_gap = nullptr;
            g_stage_extra = {};
        }
    } restore;
    g_registry_now_ms = [] { return now; };

    world();
    boar_table();
    g_files = {{"m/content/a.json", R"({"registry":{"alter":[
        {"registry":"items","select":{"id":"game:material_t1_wood_logs"},"field":"maxStack","op":20},
        {"registry":"drops","select":{"id":"game:dt_wolf"},"field":"entries[*].count.max","op":{"mul":2}},
        {"registry":"drops","select":{"id":"game:dt_boar"},"field":"entries[*].count.max","op":{"mul":3}}
    ]}})"}};
    const auto files = files_of({{"m", "m/content/a.json"}});
    stage(files);
    g_stage_extra = {};

    std::vector<std::function<void()>> posted;
    int report_calls = 0, changed_calls = 0;
    bool last_application = true;
    registry::Result last_result;
    {
        std::lock_guard lock(store_mutex());
        g.in->post_live_report = [&](std::function<void()> fn) { posted.push_back(std::move(fn)); };
        g.in->report = [&](registry::Result r, bool app) {
            ++report_calls;
            last_application = app;
            last_result = std::move(r);
        };
        g.in->changed = [&](registry::Result r, bool) {
            ++changed_calls;
            last_result = std::move(r);
        };
        // Seed parity fields: game_texts, standin_out, standin_partial, standin-only field, and a waiting field.
        registry::GameTexts gt;
        gt.texts["name"]["en"] = "Custom Wood";
        gt.by["name"]["en"] = "m";
        gt.mods = {"m"};
        g.in->result.game_texts[{"items", "game:material_t1_wood_logs"}] = gt;
        g.stage_result = std::make_shared<const registry::Result>(g.in->result);
    }

    auto run_posted = [&] {
        check(!posted.empty(), "expected a posted off-tick job");
        auto fn = std::move(posted.front());
        posted.erase(posted.begin());
        std::thread worker(std::move(fn));
        worker.join();
    };

    registry_live_world_begin(KILN_WORLD_SERVER);
    apply_registry_files(files);
    check(report_calls == 1 && last_application && posted.empty(), "initial world load delivers application=true synchronously");
    report_calls = 0, changed_calls = 0, last_application = true;

    // Seed standin_out, standin_partial, standin_fields (standin-only), and a waiting field for parity checks.
    const registry::FieldRef wait_ref{"items", "game:material_stone", "maxStack"};
    const registry::FieldRef st_ref{"items", "game:sword_t2", "maxStack"};
    {
        std::lock_guard lock(store_mutex());
        g.standin_out["replay.sf.bad"] = "incompatible layout";
        g.standin_partial["replay.sf.part"] = "table kept out";
        registry::FieldOutcome wfo;
        wfo.base = Value::integer(50);
        wfo.result = Value::integer(99);
        wfo.winner = "other";
        g.in->result.fields[wait_ref] = wfo;
        LiveField wf;
        wf.spec.type = FieldType::Int;
        wf.decode = [](const std::vector<SlotBytes>&, std::vector<double>*) -> std::optional<Value> { return std::nullopt; };
        wf.waiting = "every event of this moment is set by listmod";
        wf.waiting_by = "listmod";
        wf.waiting_of = "other";
        g.fields[wait_ref] = std::move(wf);

        registry::FieldOutcome sfo;
        sfo.base = Value::integer(1);
        sfo.result = Value::integer(1);
        g.in->result.fields[st_ref] = sfo;
        LiveField sf;
        sf.spec.type = FieldType::Int;
        sf.slots = {{A(SWORD_AT), 4}};
        sf.decode = [](const std::vector<SlotBytes>& bytes, std::vector<double>*) -> std::optional<Value> {
            uint32_t v = 0;
            std::memcpy(&v, bytes[0].data(), 4);
            return Value::integer(v);
        };
        g.standin_fields[st_ref] = std::move(sf);
        mem<uint32_t>(SWORD_AT, 7);
    }

    // 1. Coalesce two rapid drop-table loads within kTableReportDebounceMs (2500 ms).
    add_drop_table();
    registry_live_table(g_regs[KILN_CONTENT_DROPS].entries.back());
    { std::string err; store_flush(&err); }
    registry_live_publish();
    check(report_calls == 0 && changed_calls == 0 && posted.empty(), "table 1 load does not build synchronously or post before debounce");

    now += 1500;
    add_entry(g_regs[KILN_CONTENT_DROPS], BOAR, "DT_Boar", BOAR_AT, G5);
    registry_live_table(g_regs[KILN_CONTENT_DROPS].entries.back());
    { std::string err; store_flush(&err); }
    registry_live_publish();
    check(report_calls == 0 && posted.empty(), "table 2 load resets debounce window without building on tick");

    now += kTableReportDebounceMs - 1;
    registry_live_publish();
    check(posted.empty(), "still coalescing 1 ms before debounce expires");

    now += 1;
    registry_live_publish();
    check(report_calls == 0 && changed_calls == 0 && posted.size() == 1, "debounce expiry posts ONE coalesced job off-tick");

    run_posted();
    check(report_calls == 1 && changed_calls == 0 && !last_application,
          "coalesced job delivers report(application=false) without bumping generation");
    check(last_result.fields.at({"drops", "game:dt_wolf", "entries"}).result.list[0].leaf("count.max")->as_double() == 6 &&
              last_result.fields.at({"drops", "game:dt_boar", "entries"}).result.list[0].leaf("count.max")->as_double() == 9,
          "coalesced report contains both loaded drop tables");
    check(last_result.game_texts.count({"items", "game:material_t1_wood_logs"}) == 1 &&
              last_result.game_texts.at({"items", "game:material_t1_wood_logs"}).texts.at("name").at("en") == "Custom Wood",
          "sliced report preserves game_texts");
    check(last_result.stand_ins_out.count("replay.sf.bad") == 1 && last_result.stand_ins_partial.count("replay.sf.part") == 1,
          "sliced report preserves standin_out and standin_partial");
    check(last_result.fields.at(st_ref).result.as_double() == 7,
          "sliced report evaluates standin-only fields");
    check(last_result.fields.at(wait_ref).result.kind == Value::None && last_result.fields.at(wait_ref).winner == "listmod" &&
              std::any_of(last_result.lines.begin(), last_result.lines.end(), [&](const registry::Line& l) {
                  return l.field == wait_ref && l.winner == "listmod" && l.loser == "other" && l.text.find("waits and writes nothing") != std::string::npos;
              }),
          "sliced report preserves waiting field null result and line");

    // 2. Max-wait bound (kTableReportMaxWaitMs): continuous loads every 1500 ms still flush at 10 s.
    report_calls = 0;
    const uint64_t burst_start = now;
    while (now - burst_start < kTableReportMaxWaitMs) {
        registry_live_table(g_regs[KILN_CONTENT_DROPS].entries[0]);
        registry_live_publish();
        check(posted.empty(), "continuous burst coalesced before kTableReportMaxWaitMs");
        now += 1500;
    }
    registry_live_table(g_regs[KILN_CONTENT_DROPS].entries[0]);
    registry_live_publish();
    check(posted.size() == 1 && report_calls == 0, "continuous burst posts once kTableReportMaxWaitMs elapses");
    run_posted();
    check(report_calls == 1 && !last_application, "max-wait report delivered off-tick");

    // 3. Retry on moved() when another table loads mid-build.
    report_calls = 0;
    registry_live_table(g_regs[KILN_CONTENT_DROPS].entries[0]);
    registry_live_publish();
    now += kTableReportDebounceMs;
    registry_live_publish();
    check(posted.size() == 1, "job posted for mid-build move test");
    static bool injected = false;
    injected = false;
    g_report_slice_gap = [] {
        if (!injected) {
            injected = true;
            registry_live_table(g_regs[KILN_CONTENT_DROPS].entries[0]);
        }
    };
    run_posted();
    g_report_slice_gap = nullptr;
    check(report_calls == 0 && injected, "mid-build table load aborts via moved() without delivering stale report");
    {
        std::lock_guard lock(store_mutex());
        check(!g.bg_report_running && g.bg_report_dirty, "aborted job clears bg_report_running and re-marks bg_report_dirty");
    }
    now += kTableReportDebounceMs;
    registry_live_publish();
    check(posted.size() == 1, "retry job posted after next debounce window");
    run_posted();
    check(report_calls == 1 && !last_application, "retry job succeeds and delivers");

    // 4. Immediate off-thread late_check() (no synchronous tick report, no duplicate post while running).
    report_calls = 0, changed_calls = 0;
    mem<uint32_t>(WOOD_AT, 77);  // external write outside store
    now += kLateScanMs + 1;
    registry_live_publish();
    check(report_calls == 0 && changed_calls == 0 && posted.size() == 1,
          "late_check posts immediately off-tick without building on world thread");
    registry_live_publish();
    check(posted.size() == 1, "second tick while background job is pending does not post a duplicate");
    run_posted();
    check(report_calls == 1 && changed_calls == 0 && !last_application, "late_check job delivers report(application=false)");
    check(last_result.fields.at({"items", "game:material_t1_wood_logs", "maxStack"}).result.as_double() == 77,
          "late_check off-tick report reflects the external memory write");

    // 5. Overdue g.report_owed posts off-tick (as_change=true -> changed()) instead of blocking world tick.
    report_calls = 0, changed_calls = 0;
    {
        std::lock_guard lock(store_mutex());
        g.report_owed = true;
        g.report_owed_at = now;
    }
    now += kReportOwedMs;
    registry_live_publish();
    check(report_calls == 0 && changed_calls == 0 && posted.size() == 1,
          "overdue report_owed posts off-tick instead of running synchronously on tick");
    run_posted();
    check(changed_calls == 1 && report_calls == 0, "overdue report_owed off-tick job delivers via changed()");
    {
        std::lock_guard lock(store_mutex());
        check(!g.report_owed && !g.bg_report_running, "report_owed and bg_report_running cleared after delivery");
    }

    // 6. build_report_sliced(true) must NOT clear g.tables_changed so failed_drop_exclusions(true) still runs on tick.
    {
        std::lock_guard lock(store_mutex());
        g.tables_changed = true;
        g.tables_changed_at = now;
        g.report_owed = true;
        g.report_owed_at = now;
    }
    check(registry_live_build_report(), "build_report_sliced(true) succeeds with pending tables_changed");
    {
        std::lock_guard lock(store_mutex());
        check(g.tables_changed, "build_report_sliced(true) preserves g.tables_changed for tick drop-exclusion check");
        g.tables_changed = false;
        g.tables_changed_at = 0;
    }

    // 7. In-flight changed() delivery blocks both off-tick build_report_sliced(false) and tick report(false) from overtaking its seq.
    {
        report_calls = 0;
        g_pending_change_deliver.fetch_add(1, std::memory_order_acq_rel);
        const bool ran = build_report_sliced(false);
        check(!ran && report_calls == 0, "build_report_sliced(false) defers while a changed() delivery is in flight");
        {
            std::lock_guard lock(store_mutex());
            report(false);  // queues a lower-priority pending report on the tick
        }
        registry_live_publish();
        check(report_calls == 0, "registry_live_publish defers lower-priority report(false) while changed() delivery is in flight");
        g_pending_change_deliver.fetch_sub(1, std::memory_order_acq_rel);
        registry_live_publish();
        check(report_calls == 1 && !last_application, "deferred report(false) delivers once in-flight changed() finishes");
    }

    // 8. Stale queued bg job skips redundantly building, and mid-build superseding does NOT re-mark bg_report_dirty.
    report_calls = 0, changed_calls = 0;
    registry_live_table(g_regs[KILN_CONTENT_DROPS].entries[0]);
    registry_live_publish();
    now += kTableReportDebounceMs;
    registry_live_publish();
    check(posted.size() == 1, "job posted before superseding synchronous report");
    {
        std::lock_guard lock(store_mutex());
        report(false);  // bumps g.report_seq and queues g.pending
    }
    registry_live_publish();
    check(report_calls == 1, "synchronous report delivered before stale bg job ran");
    run_posted();
    check(report_calls == 1, "superseded queued bg job skips without building a redundant report");
    {
        std::lock_guard lock(store_mutex());
        check(!g.bg_report_running && !g.bg_report_dirty,
              "superseded queued bg job clears bg_report_running without re-marking bg_report_dirty");
    }

    // 8b. Mid-build superseding (report() runs during a slice gap) aborts via moved() without re-marking bg_report_dirty.
    report_calls = 0;
    registry_live_table(g_regs[KILN_CONTENT_DROPS].entries[0]);
    registry_live_publish();
    now += kTableReportDebounceMs;
    registry_live_publish();
    check(posted.size() == 1, "job posted for mid-build superseding test");
    static bool superseded_mid_build = false;
    superseded_mid_build = false;
    g_report_slice_gap = [] {
        if (!superseded_mid_build) {
            superseded_mid_build = true;
            std::lock_guard lock(store_mutex());
            report(false);  // bumps g.report_seq mid-build
        }
    };
    run_posted();
    g_report_slice_gap = nullptr;
    check(superseded_mid_build && report_calls == 0, "mid-build superseding aborts bg job via moved()");
    {
        std::lock_guard lock(store_mutex());
        check(!g.bg_report_running && !g.bg_report_dirty,
              "mid-build superseded bg job clears bg_report_running without re-marking bg_report_dirty");
    }
    registry_live_publish();
    check(report_calls == 1, "superseding synchronous report delivers cleanly");

    // 9. Dropping a queued refresh bg_job before it runs restores bg_report_dirty and clears bg_report_running.
    report_calls = 0;
    registry_live_table(g_regs[KILN_CONTENT_DROPS].entries[0]);
    registry_live_publish();
    now += kTableReportDebounceMs;
    registry_live_publish();
    check(posted.size() == 1, "job posted before simulated drop");
    posted.clear();  // destroys BgGuard without invoking the lambda
    {
        std::lock_guard lock(store_mutex());
        check(!g.bg_report_running && g.bg_report_dirty,
              "dropping an unexecuted refresh bg_job clears bg_report_running and restores bg_report_dirty");
    }
    now += kTableReportDebounceMs;
    registry_live_publish();
    check(posted.size() == 1, "restored bg_report_dirty re-posts cleanly");
    run_posted();
    check(report_calls == 1, "re-posted job delivers cleanly");
}

// P2-2 + StoreFoldCacheScope: bind_perks shares an epoch-keyed evaluation cache across all 10 slots (5 refs + 5 ids),
// invalidates on store mutations below its band, and refuses to poison the cache on synthetic below overrides.
void bind_perks_cache_and_invalidation() {
    world();
    g_files = {{"m/content/a.json", R"({"registry": {"alter": [
        {"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "perks", "list": {"append": ["game:perk_b"]}}
    ]}})"}};
    const auto files = files_of({{"m", "m/content/a.json"}});
    stage(files);
    registry_live_world_begin();
    g_perk_eval_runs = 0;
    apply_registry_files(files);
    check(std::memcmp(g_arena + WOOD_AT + 0x30, P1, 16) == 0 && at<uint32_t>(WOOD_AT + 0x80) == 0x901, "perk slot 0 preserved");
    check(std::memcmp(g_arena + WOOD_AT + 0x40, P2, 16) == 0 && at<uint32_t>(WOOD_AT + 0x84) == 0x902, "perk_b appended with id");
    // StoreFoldCacheScope avoids double-folding between prepare_bindings() and store_flush_checked(), and PerkEvalShared runs once for all 10 slots.
    check(g_perk_eval_runs == 1,
          "band 0 perks apply_changes runs evaluate_binding ONCE across all 10 slots + flush (got " + std::to_string(g_perk_eval_runs) + ")");

    // Band 0 + band 1 stacking: generation-1 live change on top of generation-0 pack -> 1 eval per band (2 total).
    g.in->generations["g1"] = 1;
    RegistryLiveReply reply;
    uint64_t h1 = 0;
    check(registry_live_begin(91, "g1", KILN_REGISTRY_LIVE_MANUAL, &h1) == KILN_OK, "begin gen-1 perk change");
    const std::string ir1 = R"({"ir":1,"mod":"g1","stage":"alter","edits":[{"registry":"items","select":"game:material_t1_wood_logs","field":"perks","list":{"remove":["game:perk_a"]}}]})";
    check(registry_live_submit(91, h1, ir1, &reply, nullptr) == KILN_OK, "submit gen-1 perk change");
    g_perk_eval_runs = 0;
    check(registry_live_commit(91, h1, &reply) == KILN_OK && reply.outcome == RegistryLiveOutcome::Applied, "commit gen-1 perk change: " + reply.reason);
    check(std::memcmp(g_arena + WOOD_AT + 0x30, P2, 16) == 0 && at<uint32_t>(WOOD_AT + 0x80) == 0x902, "gen-1 removed perk_a leaving perk_b at slot 0");
    check(zero_bytes(g_arena + WOOD_AT + 0x40, 16) && at<uint32_t>(WOOD_AT + 0x84) == 0, "slot 1 cleared");
    check(g_perk_eval_runs == 2,
          "band 0 + band 1 perks commit runs 2 evaluations total (got " + std::to_string(g_perk_eval_runs) + ")");

    // Below-band pack write invalidates store_eval_epoch() and re-evaluates cleanly.
    const uint8_t zero16[16] = {};
    set_owner_label(PACK, "pack oldperks");
    g_perk_eval_runs = 0;
    store_put(PACK, kPackSeq, KILN_CONTENT_ITEMS, WOOD, -1, -1, A(WOOD_AT + 0x30), 16, zero16, "pack: clear slot 0");
    std::string ferr;
    store_flush(&ferr);
    check(g_perk_eval_runs == 2, "below-band pack put invalidates cache once per band (got " + std::to_string(g_perk_eval_runs) + ")");
    check(std::memcmp(g_arena + WOOD_AT + 0x30, P2, 16) == 0, "perk_b still present after pack cleared slot 0");

    // Synthetic below override passed directly to LayerEval must NOT poison the cache.
    {
        std::lock_guard lock(store_mutex());
        Slot slot;
        check(store_slot_copy(A(WOOD_AT + 0x30), &slot), "perk slot 0 copy");
        const Layer* reg_layer = nullptr;
        for (const Layer& l : slot.layers)
            if (is_registry_layer_seq(l.seq) && !is_stack_seq(l.seq) && l.eval) reg_layer = &l;
        check(reg_layer != nullptr, "found band-0 perk LayerEval");
        uint8_t out_synth[16] = {};
        std::string why;
        g_perk_eval_runs = 0;
        // Pass P1 as synthetic below when live below_band(0) is zero16
        check((*reg_layer->eval)(P1, 16, out_synth, &why), "synthetic perk eval succeeds");
        check(g_perk_eval_runs == 1 && std::memcmp(out_synth, P1, 16) == 0, "synthetic eval computed over P1");
        g_perk_eval_runs = 0;
        uint8_t eff[16] = {};
        check(store_effective(A(WOOD_AT + 0x30), 16, eff) && std::memcmp(eff, P2, 16) == 0 && g_perk_eval_runs == 0,
              "cache untouched after synthetic override: 0 re-evals (got " + std::to_string(g_perk_eval_runs) + ")");
    }
    // Calling copied PerkEvalShared ref_ev/id_ev lambdas outside store_mutex() acquires store_mutex across eval + decode.
    {
        std::shared_ptr<const LayerEval> ref_eval, id_eval;
        {
            std::lock_guard lock(store_mutex());
            Slot sref, sid;
            check(store_slot_copy(A(WOOD_AT + 0x30), &sref) && store_slot_copy(A(WOOD_AT + 0x80), &sid), "perk ref/id slot copies");
            for (const Layer& l : sref.layers)
                if (is_registry_layer_seq(l.seq) && !is_stack_seq(l.seq) && l.eval) ref_eval = l.eval;
            for (const Layer& l : sid.layers)
                if (is_registry_layer_seq(l.seq) && !is_stack_seq(l.seq) && l.eval) id_eval = l.eval;
        }
        check(ref_eval && id_eval && !store_locked_here(), "copied perk LayerEvals outside store_mutex");
        uint8_t out_ref[16] = {}, out_id[4] = {};
        uint32_t zero_id = 0;
        std::string why;
        check((*ref_eval)(zero16, 16, out_ref, &why) && std::memcmp(out_ref, P2, 16) == 0, "unlocked ref_ev succeeds");
        check((*id_eval)(reinterpret_cast<const uint8_t*>(&zero_id), 4, out_id, &why), "unlocked id_ev succeeds");
        uint32_t got_id = 0;
        std::memcpy(&got_id, out_id, 4);
        check(got_id == 0x902, "unlocked id_ev returns perk_b id");
    }
    store_drop_owner(PACK);
    registry_live_revert(91, h1, &reply);
}

// P2-3: node_ref_bytes memoizes FNV-1a preimages per node id and returns deterministic 16-byte references.
void node_ref_bytes_cache_and_determinism() {
    uint8_t out1[16] = {}, out2[16] = {}, out3[16] = {};
    check(!node_ref_bytes(0, out1), "node id 0 returns false");
    constexpr uint32_t kNodeA = 0x51a7b3c9u, kNodeB = 0x92d4e1f7u;
    g_node_ref_searches.store(0, std::memory_order_relaxed);
    check(node_ref_bytes(kNodeA, out1), "node A resolves");
    check(fnv1a(out1, 16) == kNodeA && std::memcmp(out1, "kiln.skill.", 11) == 0, "node A bytes hash to kNodeA with prefix");
    const uint64_t after_first = g_node_ref_searches.load(std::memory_order_relaxed);
    check(after_first <= 1, "at most 1 cold search for node A");
    for (int i = 0; i < 10; ++i) {
        check(node_ref_bytes(kNodeA, out2), "cached node A hit");
        check(std::memcmp(out1, out2, 16) == 0, "cached node A bytes identical");
    }
    check(g_node_ref_searches.load(std::memory_order_relaxed) == after_first, "repeated node A lookups do 0 additional searches");
    check(node_ref_bytes(kNodeB, out3), "node B resolves");
    check(fnv1a(out3, 16) == kNodeB && std::memcmp(out3, out1, 16) != 0, "node B hashes to kNodeB and differs from node A");
    const uint64_t after_b = g_node_ref_searches.load(std::memory_order_relaxed);
    check(node_ref_bytes(kNodeB, out2) && std::memcmp(out2, out3, 16) == 0 && g_node_ref_searches.load(std::memory_order_relaxed) == after_b,
          "repeated node B lookup hits cache");
}

// P2-3: row_list_eval indexes rows by loca id and bounds g.list_copies per (header, band) while clearing on world_stop.
void row_list_eval_index_and_bounded_list_copies() {
    world();
    g_files = {{"m/content/a.json", R"({"registry": {"alter": [
        {"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "bonus.health", "op": 10},
        {"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "bonus.mana", "op": 20}
    ]}})"}};
    const auto files = files_of({{"m", "m/content/a.json"}});
    stage(files);
    registry_live_world_begin();
    apply_registry_files(files);
    check(wood_rows() == std::vector<ListEl>{{0x00aaaa01, 7}, {0xf38b388c, 10}, {0xda23cb46, 20}}, "initial indexed rows match");
    // Mutate across more than kMaxListCopiesPerHeader distinct states -> g.list_copies stays bounded.
    for (int v = 11; v <= 18; ++v) {
        g_files["m/content/a.json"] = R"({"registry": {"alter": [
            {"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "bonus.health", "op": )" + std::to_string(v) + R"(},
            {"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "bonus.mana", "op": )" + std::to_string(v * 2) + R"(}
        ]}})";
        apply_registry_files(files);
        check(wood_rows() == std::vector<ListEl>{{0x00aaaa01, 7}, {0xf38b388c, v}, {0xda23cb46, v * 2}},
              "updated indexed tooltip rows match for v=" + std::to_string(v));
    }
    {
        std::lock_guard lock(store_mutex());
        const auto it = g.list_copies.find({A(WOOD_AT + kRowsAt), 0});
        check(it != g.list_copies.end() && it->second.size() <= LiveState::kMaxListCopiesPerHeader,
              "g.list_copies bounded per (header, band) (size " + std::to_string(it == g.list_copies.end() ? 0 : it->second.size()) + ")");
    }
    registry_live_world_stop();
    {
        std::lock_guard lock(store_mutex());
        check(g.list_copies.empty() && g.row_lists.empty() && g.cfg_adds.empty() && g.row_adds.empty() && g.row_cells.empty(),
              "world_stop clears list_copies, row_lists, cfg_adds, row_adds, and row_cells");
    }
}

// P2-1: live_row skips drift probe for r.added entries via EntryRefSet, and queue_change_report offloads commit/revert reports
// immediately via post_live_report when wired on a live world.
void live_row_added_parity_and_async_change_report() {
    world();
    g_files = {{"m/content/a.json", R"({"registry": {"alter": [
        {"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "maxStack", "op": {"mul": 2}},
        {"registry": "items", "select": {"id": "game:material_stone"}, "field": "maxStack", "op": {"mul": 2}}
    ]}})"}};
    const auto files = files_of({{"m", "m/content/a.json"}});
    stage(files);
    // Simulate wood being an added entry while stone is a vanilla game entry, both drifted from base before Kiln's write.
    g.in->result.added.push_back({"items", "game:material_t1_wood_logs"});
    g.stage_result = std::make_shared<const registry::Result>(g.in->result);
    mem<uint32_t>(WOOD_AT, 35);   // base 20, drifted to 35, but entry is in r.added -> NO drift row
    mem<uint32_t>(STONE_AT, 45);  // base 50, drifted to 45, NOT in r.added -> drift row emitted
    registry_live_world_begin();
    apply_registry_files(files);
    const auto wood_row = json_field({"items", "game:material_t1_wood_logs", "maxStack"});
    const auto stone_row = json_field({"items", "game:material_stone", "maxStack"});
    const auto has_drift = [](const registry::json& row) {
        for (const auto& w : row["writers"])
            if (w["kind"] == "drift") return true;
        return false;
    };
    check(!has_drift(wood_row) && wood_row["result"] == 70, "r.added entry skips drift probe (wood): " + wood_row.dump());
    check(has_drift(stone_row) && stone_row["result"] == 90, "non-added entry emits drift row (stone): " + stone_row.dump());

    // Now wire post_live_report and verify commit + revert offload queue_change_report immediately without waiting kReportOwedMs.
    std::vector<std::function<void()>> posted;
    int report_calls = 0, changed_calls = 0;
    registry::Result last_changed;
    static uint64_t now = 50000;
    g_registry_now_ms = [] { return now; };
    struct RestoreClock { ~RestoreClock() { g_registry_now_ms = &steady_ms; } } restore_clock;
    {
        std::lock_guard lock(store_mutex());
        g.in->report = [&](registry::Result, bool) { ++report_calls; };
        g.in->changed = [&](registry::Result r, bool) { ++changed_calls; last_changed = std::move(r); };
        g.in->post_live_report = [&](std::function<void()> fn) { posted.push_back(std::move(fn)); };
    }
    RegistryLiveReply reply;
    uint64_t h = 0;
    check(registry_live_begin(92, "live", KILN_REGISTRY_LIVE_MANUAL, &h) == KILN_OK, "begin live change");
    check(registry_live_submit(92, h, R"({"ir":1,"mod":"live","stage":"alter","edits":[{"registry":"items","select":"game:material_stone","field":"maxStack","op":123}]})",
                               &reply, nullptr) == KILN_OK, "submit live change");
    check(registry_live_commit(92, h, &reply) == KILN_OK && reply.outcome == RegistryLiveOutcome::Applied, "commit live change");
    check(at<uint32_t>(STONE_AT) == 123, "stone updated to 123");
    check(report_calls == 0 && changed_calls == 0, "commit did not synchronously build/deliver report on tick");
    registry_live_publish();  // WITHOUT advancing clock past kReportOwedMs!
    check(posted.size() == 1 && report_calls == 0 && changed_calls == 0, "commit queues immediate off-tick change report");
    {
        auto jobs = std::move(posted);
        for (auto& fn : jobs) fn();
    }
    check(changed_calls == 1 && report_calls == 0, "off-tick commit report delivered via changed()");
    check(last_changed.fields.at({"items", "game:material_stone", "maxStack"}).result.as_double() == 123,
          "off-tick commit report reflects committed value 123");

    // Revert also posts off-tick immediately via changed().
    changed_calls = 0;
    check(registry_live_revert(92, h, &reply) == KILN_OK && reply.outcome == RegistryLiveOutcome::Reverted, "revert live change");
    check(at<uint32_t>(STONE_AT) == 90, "stone reverted to 90");
    registry_live_publish();
    check(posted.size() == 1 && changed_calls == 0, "revert queues immediate off-tick change report");
    {
        auto jobs = std::move(posted);
        for (auto& fn : jobs) fn();
    }
    check(changed_calls == 1 && report_calls == 0, "off-tick revert report delivered via changed()");
    check(last_changed.fields.at({"items", "game:material_stone", "maxStack"}).result.as_double() == 90,
          "off-tick revert report reflects reverted value 90");

    // Review fix: mid-build abort of an immediate change report preserves report_owed + change_report_immediate
    // so it retries on the very next tick without waiting kReportOwedMs.
    changed_calls = 0;
    check(registry_live_begin(92, "live", KILN_REGISTRY_LIVE_MANUAL, &h) == KILN_OK, "begin live change for abort retry");
    check(registry_live_submit(92, h, R"({"ir":1,"mod":"live","stage":"alter","edits":[{"registry":"items","select":"game:material_stone","field":"maxStack","op":140}]})",
                               &reply, nullptr) == KILN_OK, "submit live change for abort retry");
    check(registry_live_commit(92, h, &reply) == KILN_OK && reply.outcome == RegistryLiveOutcome::Applied, "commit live change for abort retry");
    registry_live_publish();
    check(posted.size() == 1 && changed_calls == 0, "immediate change report posted before mid-build abort");
    static bool bumped_mid_change = false;
    bumped_mid_change = false;
    g_report_slice_gap = [] {
        if (!bumped_mid_change) {
            bumped_mid_change = true;
            std::lock_guard lock(store_mutex());
            ++g.bind_epoch;  // simulates a drop table loading mid-build without superseding report_owed
        }
    };
    {
        auto jobs = std::move(posted);
        for (auto& fn : jobs) fn();
    }
    g_report_slice_gap = nullptr;
    check(bumped_mid_change && changed_calls == 0, "mid-build bind_epoch bump aborted immediate change report");
    {
        std::lock_guard lock(store_mutex());
        check(!g.bg_report_running && g.report_owed && g.change_report_immediate,
              "aborted immediate change report clears bg_report_running and restores change_report_immediate");
    }
    registry_live_publish();  // WITHOUT advancing clock past kReportOwedMs!
    check(posted.size() == 1 && changed_calls == 0, "aborted immediate change report re-posts on the very next tick");
    // Also verify dropping a queued change bg_job before execution restores change_report_immediate cleanly.
    posted.clear();
    {
        std::lock_guard lock(store_mutex());
        check(!g.bg_report_running && g.report_owed && g.change_report_immediate,
              "dropped immediate change bg_job clears bg_report_running and restores change_report_immediate");
    }
    registry_live_publish();  // STILL without advancing clock!
    check(posted.size() == 1, "re-posted after drop without waiting kReportOwedMs");
    {
        auto jobs = std::move(posted);
        for (auto& fn : jobs) fn();
    }
    check(changed_calls == 1 && last_changed.fields.at({"items", "game:material_stone", "maxStack"}).result.as_double() == 140,
          "retried immediate change report delivers committed value 140");
    registry_live_revert(92, h, &reply);
    registry_live_publish();
    for (auto& fn : std::exchange(posted, {})) fn();

    // Round 2 review fix: a queued or in-flight lower-priority refresh job (launch_change=false) must yield to a
    // newer g.report_owed queued by queue_change_report() without delivering a stale report(false) or re-marking dirty.
    report_calls = 0, changed_calls = 0;
    {
        std::lock_guard lock(store_mutex());
        g.bg_report_dirty = true;
        g.bg_report_immediate = true;
    }
    registry_live_publish();  // posts launch_change=false refresh job
    check(posted.size() == 1 && report_calls == 0 && changed_calls == 0, "refresh job posted before live change");
    check(registry_live_begin(92, "live", KILN_REGISTRY_LIVE_MANUAL, &h) == KILN_OK, "begin live change while refresh queued");
    check(registry_live_submit(92, h, R"({"ir":1,"mod":"live","stage":"alter","edits":[{"registry":"items","select":"game:material_stone","field":"maxStack","op":155}]})",
                               &reply, nullptr) == KILN_OK, "submit live change while refresh queued");
    check(registry_live_commit(92, h, &reply) == KILN_OK && reply.outcome == RegistryLiveOutcome::Applied, "commit live change while refresh queued");
    // Run the already-queued refresh job: stale_before_run() must see g.report_owed and skip building report(false).
    for (auto& fn : std::exchange(posted, {})) fn();
    check(report_calls == 0 && changed_calls == 0, "stale refresh job yielded to owed change report without delivering report(false)");
    {
        std::lock_guard lock(store_mutex());
        check(!g.bg_report_running && !g.bg_report_dirty && g.report_owed && g.change_report_immediate,
              "yielded refresh clears bg_report_running without re-marking bg_report_dirty while change report remains owed");
    }
    registry_live_publish();  // posts immediate change report
    check(posted.size() == 1 && report_calls == 0 && changed_calls == 0, "immediate change report posted right after yielded refresh");
    for (auto& fn : std::exchange(posted, {})) fn();
    check(changed_calls == 1 && report_calls == 0 && last_changed.fields.at({"items", "game:material_stone", "maxStack"}).result.as_double() == 155,
          "immediate change report delivered committed value 155 via changed()");

    // Also test mid-slice arrival of g.report_owed during an in-flight refresh job: moved() aborts without report(false)
    // and BgGuard::finish(true) does not re-mark bg_report_dirty when g.report_owed supersedes it.
    report_calls = 0, changed_calls = 0;
    {
        std::lock_guard lock(store_mutex());
        g.bg_report_dirty = true;
        g.bg_report_immediate = true;
    }
    registry_live_publish();
    check(posted.size() == 1, "refresh job posted before mid-slice report_owed");
    static bool owed_mid_refresh = false;
    owed_mid_refresh = false;
    g_report_slice_gap = [] {
        if (!owed_mid_refresh) {
            owed_mid_refresh = true;
            std::lock_guard lock(store_mutex());
            g.report_owed = true;
            g.report_owed_at = now;
            g.change_report_immediate = true;
        }
    };
    for (auto& fn : std::exchange(posted, {})) fn();
    g_report_slice_gap = nullptr;
    check(owed_mid_refresh && report_calls == 0 && changed_calls == 0, "mid-slice report_owed aborted refresh without report(false)");
    {
        std::lock_guard lock(store_mutex());
        check(!g.bg_report_running && !g.bg_report_dirty && g.report_owed && g.change_report_immediate,
              "aborted refresh does not re-mark bg_report_dirty when superseded by report_owed");
    }
    registry_live_publish();
    check(posted.size() == 1, "superseding change report posted on next tick");
    for (auto& fn : std::exchange(posted, {})) fn();
    check(changed_calls == 1 && report_calls == 0, "superseding change report delivered via changed()");

    registry_live_revert(92, h, &reply);
    registry_live_publish();
    for (auto& fn : std::exchange(posted, {})) fn();
}

// KR-4VGP: live registry reads passes log their concrete trigger reason (apply, tables_changed with coalesced count,
// late_check with changed field, report_owed), preserve trigger metadata across mid-build aborts/retries, and throttle
// repeated passes from INFO to DEBUG after 5 per trigger mask per world.
void live_report_trigger_logging_and_coalescing() {
    static uint64_t now = 80'000;
    struct Restore {
        ~Restore() {
            g_registry_now_ms = &steady_ms;
            g_report_slice_gap = nullptr;
            g_stage_extra = {};
        }
    } restore;
    g_registry_now_ms = [] { return now; };

    world();
    boar_table();
    g_files = {{"m/content/a.json", R"({"registry":{"alter":[
        {"registry":"items","select":{"id":"game:material_t1_wood_logs"},"field":"maxStack","op":20},
        {"registry":"drops","select":{"id":"game:dt_wolf"},"field":"entries[*].count.max","op":{"mul":2}},
        {"registry":"drops","select":{"id":"game:dt_boar"},"field":"entries[*].count.max","op":{"mul":3}}
    ]}})"}};
    const auto files = files_of({{"m", "m/content/a.json"}});
    stage(files);

    std::vector<std::function<void()>> posted;
    int report_calls = 0, changed_calls = 0;
    {
        std::lock_guard lock(store_mutex());
        g.in->post_live_report = [&](std::function<void()> fn) { posted.push_back(std::move(fn)); };
        g.in->report = [&](registry::Result, bool) { ++report_calls; };
        g.in->changed = [&](registry::Result, bool) { ++changed_calls; };
    }
    auto pass_logs_since = [&](size_t from) {
        std::vector<std::string> out;
        for (size_t i = from; i < g_log_lines.size(); ++i)
            if (g_log_lines[i].find("registry (live): registry reads pass (") != std::string::npos) out.push_back(g_log_lines[i]);
        return out;
    };
    auto run_posted = [&] {
        check(!posted.empty(), "expected a posted off-tick job");
        auto fn = std::move(posted.front());
        posted.erase(posted.begin());
        std::thread worker(std::move(fn));
        worker.join();
    };

    // 1. Initial world load logs synchronous apply pass at INFO (level 3).
    size_t mark = g_log_lines.size();
    registry_live_world_begin(KILN_WORLD_SERVER);
    apply_registry_files(files);
    auto logs = pass_logs_since(mark);
    check(logs.size() == 1 && logs[0].rfind("3 ", 0) == 0 && logs[0].find("(apply;") != std::string::npos &&
              logs[0].find(", tick)") != std::string::npos,
          "initial world load logs INFO apply pass: " + (logs.empty() ? "<none>" : logs[0]));

    // 2. Two coalesced drop-table loads within kTableReportDebounceMs log 0 passes before debounce and 1 pass after with "tables_changed, 2 tables".
    mark = g_log_lines.size();
    add_drop_table();
    registry_live_table(g_regs[KILN_CONTENT_DROPS].entries.back());
    { std::string err; store_flush(&err); }
    registry_live_publish();
    now += 1000;
    add_entry(g_regs[KILN_CONTENT_DROPS], BOAR, "DT_Boar", BOAR_AT, G5);
    registry_live_table(g_regs[KILN_CONTENT_DROPS].entries.back());
    { std::string err; store_flush(&err); }
    registry_live_publish();
    check(posted.empty() && pass_logs_since(mark).empty(), "coalescing drop-table loads emit no pass log before debounce");

    now += kTableReportDebounceMs;
    registry_live_publish();
    check(posted.size() == 1, "debounce expiry posts one coalesced pass");
    run_posted();
    logs = pass_logs_since(mark);
    check(logs.size() == 1 && logs[0].rfind("3 ", 0) == 0 &&
              logs[0].find("(tables_changed, 2 tables;") != std::string::npos &&
              logs[0].find(", off-tick)") != std::string::npos,
          "coalesced pass logs INFO tables_changed with 2 tables: " + (logs.empty() ? "<none>" : logs[0]));

    // 3. Mid-build abort via moved() logs 0 passes; retry preserves tables_changed and counts both table loads.
    mark = g_log_lines.size();
    registry_live_table(g_regs[KILN_CONTENT_DROPS].entries[0]);
    registry_live_publish();
    now += kTableReportDebounceMs;
    registry_live_publish();
    check(posted.size() == 1, "posted job before mid-build table arrival");
    static bool injected_trigger = false;
    injected_trigger = false;
    g_report_slice_gap = [] {
        if (!injected_trigger) {
            injected_trigger = true;
            registry_live_table(g_regs[KILN_CONTENT_DROPS].entries[0]);
        }
    };
    run_posted();
    g_report_slice_gap = nullptr;
    check(injected_trigger && pass_logs_since(mark).empty(), "aborted mid-build pass emits no pass log");
    registry_live_publish();  // folds mid-build tables_changed into bg_report_tables
    now += kTableReportDebounceMs;
    registry_live_publish();
    check(posted.size() == 1, "retried job posted after debounce");
    run_posted();
    logs = pass_logs_since(mark);
    check(logs.size() == 1 && logs[0].rfind("3 ", 0) == 0 &&
              logs[0].find("(tables_changed, 2 tables;") != std::string::npos,
          "retried pass preserves tables_changed + accumulated table count: " + (logs.empty() ? "<none>" : logs[0]));

    // 4. late_check logs the concrete changed field name.
    mark = g_log_lines.size();
    mem<uint32_t>(WOOD_AT, 77);
    now += kLateScanMs + 1;
    registry_live_publish();
    check(posted.size() == 1, "late_check posts immediate off-tick pass");
    run_posted();
    logs = pass_logs_since(mark);
    check(logs.size() == 1 && logs[0].rfind("3 ", 0) == 0 &&
              logs[0].find("(late_check, field items[game:material_t1_wood_logs].maxStack;") != std::string::npos &&
              logs[0].find(", off-tick)") != std::string::npos,
          "late_check pass logs field name: " + (logs.empty() ? "<none>" : logs[0]));

    // 5. report_owed via live commit logs report_owed (off-tick).
    mark = g_log_lines.size();
    RegistryLiveReply reply;
    uint64_t h = 0;
    check(registry_live_begin(93, "live", KILN_REGISTRY_LIVE_MANUAL, &h) == KILN_OK, "begin live change for trigger log");
    check(registry_live_submit(93, h, R"({"ir":1,"mod":"live","stage":"alter","edits":[{"registry":"items","select":"game:material_stone","field":"maxStack","op":111}]})",
                               &reply, nullptr) == KILN_OK, "submit live change for trigger log");
    check(registry_live_commit(93, h, &reply) == KILN_OK && reply.outcome == RegistryLiveOutcome::Applied, "commit live change for trigger log");
    registry_live_publish();
    check(posted.size() == 1, "commit posts immediate report_owed pass");
    run_posted();
    logs = pass_logs_since(mark);
    check(logs.size() == 1 && logs[0].rfind("3 ", 0) == 0 &&
              logs[0].find("(report_owed;") != std::string::npos &&
              logs[0].find(", off-tick)") != std::string::npos,
          "commit report_owed pass logs report_owed: " + (logs.empty() ? "<none>" : logs[0]));
    registry_live_revert(93, h, &reply);
    registry_live_publish();
    run_posted();

    // 6. Direct registry_live_build_report() also logs report_owed.
    mark = g_log_lines.size();
    {
        std::lock_guard lock(store_mutex());
        g.report_owed = true;
        g.report_owed_at = now;
    }
    check(registry_live_build_report(), "direct registry_live_build_report succeeds");
    logs = pass_logs_since(mark);
    check(logs.size() == 1 && logs[0].rfind("3 ", 0) == 0 && logs[0].find("(report_owed;") != std::string::npos,
          "direct build_report logs report_owed: " + (logs.empty() ? "<none>" : logs[0]));

    // 7. Generic off-tick refresh logs apply.
    mark = g_log_lines.size();
    {
        std::lock_guard lock(store_mutex());
        g.bg_report_dirty = true;
        g.bg_report_immediate = true;
    }
    registry_live_publish();
    check(posted.size() == 1, "generic refresh posts off-tick pass");
    run_posted();
    logs = pass_logs_since(mark);
    check(logs.size() == 1 && logs[0].rfind("3 ", 0) == 0 && logs[0].find("(apply;") != std::string::npos &&
              logs[0].find(", off-tick)") != std::string::npos,
          "generic off-tick refresh logs apply: " + (logs.empty() ? "<none>" : logs[0]));

    // 8. INFO throttling: 2 tables_changed passes already logged at INFO above; passes 3..5 stay INFO (level 3),
    // and pass 6 drops to DEBUG (level 4) so repeated exploration table loads never spam kiln.log.
    for (int pass = 3; pass <= 6; ++pass) {
        mark = g_log_lines.size();
        registry_live_table(g_regs[KILN_CONTENT_DROPS].entries[0]);
        registry_live_publish();
        now += kTableReportDebounceMs;
        registry_live_publish();
        run_posted();
        logs = pass_logs_since(mark);
        const char* want_prefix = pass <= 5 ? "3 " : "4 ";
        check(logs.size() == 1 && logs[0].rfind(want_prefix, 0) == 0 &&
                  logs[0].find("(tables_changed, 1 table;") != std::string::npos,
              "tables_changed pass " + std::to_string(pass) + " logged at expected level: " + (logs.empty() ? "<none>" : logs[0]));
    }

    // 9. A report_owed pass that absorbs pending coalesced tables_changed preserves both in the log line.
    mark = g_log_lines.size();
    registry_live_table(g_regs[KILN_CONTENT_DROPS].entries[0]);
    registry_live_table(g_regs[KILN_CONTENT_DROPS].entries.back());
    registry_live_publish();  // folds 2 tables into bg_report_dirty (debouncing)
    check(posted.empty(), "tables_changed still debouncing before report_owed");
    {
        std::lock_guard lock(store_mutex());
        g.report_owed = true;
        g.report_owed_at = now;
        g.change_report_immediate = true;
    }
    registry_live_publish();
    check(posted.size() == 1, "report_owed posts immediate off-tick pass");
    run_posted();
    logs = pass_logs_since(mark);
    check(logs.size() == 1 && logs[0].rfind("3 ", 0) == 0 &&
              logs[0].find("(tables_changed+report_owed, 2 tables;") != std::string::npos,
          "report_owed absorbing pending tables_changed logs combined trigger + table count: " + (logs.empty() ? "<none>" : logs[0]));

    // 10. World stop + begin resets per-world trigger throttling back to INFO.
    registry_live_world_stop();
    registry_live_publish();
    registry_live_world_begin(KILN_WORLD_SERVER);
    apply_registry_files(files);
    registry_live_publish();
    mark = g_log_lines.size();
    registry_live_table(g_regs[KILN_CONTENT_DROPS].entries[0]);
    registry_live_publish();
    now += kTableReportDebounceMs;
    registry_live_publish();
    run_posted();
    logs = pass_logs_since(mark);
    check(logs.size() == 1 && logs[0].rfind("3 ", 0) == 0 &&
              logs[0].find("(tables_changed, 1 table;") != std::string::npos,
          "new world resets tables_changed throttling back to INFO: " + (logs.empty() ? "<none>" : logs[0]));
}

// Kiln's pieces can lie 3.5 GB apart (near_real.h: the real near allocator): the configs list the registry makes goes where it
// reaches the item's header and every config, not where it is merely near the header.
void cfg_list_reaches_every_config() {
    fake::RealNear real;
    const uintptr_t t = fake::kGameData, above = t + fake::kAbove, below = t - fake::kBelow;
    if (!(real.map(above, 1 << 17) && real.map_piece(below, 1 << 16))) return;
    real.piece(above + 0x10000, 1 << 16);  // the config Kiln made lies in the first 64 KB
    const uintptr_t header = t + 8, config = above + 64;
    const auto owner = std::make_shared<Binding>();
    owner->rows.emplace_back();  // what a refusal names
    const uint8_t empty[8] = {};
    uint8_t out[16] = {};
    std::string why;
    std::lock_guard lock(store_mutex());
    g.cfg_adds[{header, 0}] = {LiveState::CfgAdd{"a", config, 11, 8, {}}};
    g_near_real = &real;
    const bool made = cfg_list_eval(header, 0, owner)(empty, 0, out, &why);
    g_near_real = nullptr;
    g.cfg_adds.clear(), g.list_copies.clear(), g.refused_keys.clear();
    int32_t list = 0, element = 0;
    std::memcpy(&list, out, 4);
    if (made) std::memcpy(&element, reinterpret_cast<const void*>(header + list + 4), 4);
    check(made && header + static_cast<intptr_t>(list) + 4 + element == config, "a config far from the item's header is listed: " + why);
}

void unread_field_logged_once_live() {
    world();
    add_field(g_regs[KILN_CONTENT_ITEMS].schema, fld("fuelSetup.burnTime", 0xA0, 8, KILN_CV_TIME));
    mem<int64_t>(WOOD_AT + 0xA0, 30'000'000'000ll);
    mem<int64_t>(STONE_AT + 0xA0, 10'000'000'000ll);
    auto rm_copy = std::make_shared<registry::map::RegMap>(*g_regmap);
    auto& row = rm_copy->registries.at("items").rows.at("fuel.burnTime");
    row.state = registry::map::RowState::Mapped;
    row.read = registry::map::Read::Never;
    row.reason.clear();
    rm_copy->build.rows["items.fuel.burnTime"] = registry::map::BuildRow::Ok;
    rm_copy->build.reasons.erase("items.fuel.burnTime");
    auto saved_rm = g_regmap;
    g_regmap = rm_copy;
    g_stage_extra = [](RegistryLive& in) {
        in.decoded.insert("items.fuel.burnTime");
        for (auto& e : in.base.registries["items"]) e.fields["fuel.burnTime"] = registry::Value::number(30);
    };
    g_files.clear();
    g_files["fuelmod/content/fuel.json"] = R"({"registry":{"alter":[
        {"registry":"items","select":"game:material_t1_wood_logs","field":"fuel.burnTime","op":120},
        {"registry":"items","select":"game:material_stone","field":"fuel.burnTime","op":45}]}})";
    const auto files = files_of({{"fuelmod", "fuelmod/content/fuel.json"}});
    stage(files);
    g_log_lines.clear();
    registry_live_world_begin(KILN_WORLD_SERVER);
    apply_registry_files(files);
    check(at<int64_t>(WOOD_AT + 0xA0) == 120'000'000'000ll && at<int64_t>(STONE_AT + 0xA0) == 45'000'000'000ll,
          "live writes land on both items' fuelSetup.burnTime");
    // Second application via hot reload must not repeat the once-per-field notice.
    g_files["fuelmod/content/fuel.json"] = R"({"registry":{"alter":[
        {"registry":"items","select":"game:material_t1_wood_logs","field":"fuel.burnTime","op":180}]}})";
    apply_registry_files(files);
    check(at<int64_t>(WOOD_AT + 0xA0) == 180'000'000'000ll, "hot reload updates fuelSetup.burnTime");
    size_t notices = 0;
    for (const auto& line : g_log_lines)
        if (line.find("items.fuel.burnTime") != std::string::npos && line.find("does not read this field") != std::string::npos)
            ++notices;
    check(notices == 1, "live backend logs items.fuel.burnTime exactly once across multiple items and reloads, got " + std::to_string(notices));
    // When stage already logged the field and handed it off in in.not_read_logged, live logs zero duplicates.
    g_stage_extra = [](RegistryLive& in) {
        in.decoded.insert("items.fuel.burnTime");
        in.not_read_logged.insert("items.fuel.burnTime");
        for (auto& e : in.base.registries["items"]) e.fields["fuel.burnTime"] = registry::Value::number(30);
    };
    stage(files);
    g_log_lines.clear();
    registry_live_world_begin(KILN_WORLD_SERVER);
    apply_registry_files(files);
    notices = 0;
    for (const auto& line : g_log_lines)
        if (line.find("items.fuel.burnTime") != std::string::npos && line.find("does not read this field") != std::string::npos)
            ++notices;
    check(notices == 0, "handoff suppresses duplicate live log for already-logged field, got " + std::to_string(notices));
    // Direct live turn() and prepared off-tick turn both log once when first touched and zero on subsequent turns.
    g_stage_extra = [](RegistryLive& in) {
        in.decoded.insert("items.fuel.burnTime");
        for (auto& e : in.base.registries["items"]) e.fields["fuel.burnTime"] = registry::Value::number(30);
    };
    stage({});
    registry_live_world_begin(KILN_WORLD_SERVER);
    apply_registry_files({});
    g_log_lines.clear();
    uint64_t h1 = 0, h2 = 0;
    RegistryLiveReply r1{}, r2{};
    const std::string ir1 = R"({"ir":1,"mod":"fuelmod","stage":"alter","source":"code","edits":[{"registry":"items","select":{"id":"game:material_t1_wood_logs"},"field":"fuel.burnTime","op":240}]})";
    const std::string ir2 = R"({"ir":1,"mod":"fuelmod","stage":"alter","source":"code","edits":[{"registry":"items","select":{"id":"game:material_stone"},"field":"fuel.burnTime","op":75}]})";
    check(registry_live_begin(77, "fuelmod", KILN_REGISTRY_LIVE_WORLD_LOAD, &h1) == KILN_OK &&
          registry_live_submit(77, h1, ir1, &r1, nullptr) == KILN_OK &&
          registry_live_commit(77, h1, &r1) == KILN_OK && r1.outcome == RegistryLiveOutcome::Applied,
          "direct live turn accepts read-never field");
    check(registry_live_begin(77, "fuelmod", KILN_REGISTRY_LIVE_WORLD_LOAD, &h2) == KILN_OK &&
          registry_live_submit(77, h2, ir2, &r2, nullptr) == KILN_OK &&
          registry_live_commit(77, h2, &r2) == KILN_OK && r2.outcome == RegistryLiveOutcome::Applied,
          "second direct live turn accepts read-never field");
    notices = 0;
    for (const auto& line : g_log_lines)
        if (line.find("items.fuel.burnTime") != std::string::npos && line.find("does not read this field") != std::string::npos)
            ++notices;
    check(notices == 1, "direct live turns log items.fuel.burnTime once across two commits, got " + std::to_string(notices));
    // Prepared off-tick turn logs once on install_turn, and zero on a second prepared turn.
    stage({});
    registry_live_world_begin(KILN_WORLD_SERVER);
    apply_registry_files({});
    g_log_lines.clear();
    uint64_t ticket = 0;
    uint32_t stale = 0;
    std::vector<RegistryLiveReply> preps;
    std::vector<uint64_t> handles;
    check(registry_live_prepare({{77, "fuelmod", KILN_REGISTRY_LIVE_WORLD_LOAD, ir1}}, {}, 0, &ticket, &stale) == KILN_OK &&
          registry_live_install_turn(ticket, 0, &preps, &handles, &stale) == KILN_OK &&
          preps.size() == 1 && preps[0].outcome == RegistryLiveOutcome::Applied,
          "prepared turn accepts read-never field");
    ticket = 0;
    preps.clear();
    handles.clear();
    check(registry_live_prepare({{77, "fuelmod", KILN_REGISTRY_LIVE_WORLD_LOAD, ir2}}, {}, 0, &ticket, &stale) == KILN_OK &&
          registry_live_install_turn(ticket, 0, &preps, &handles, &stale) == KILN_OK &&
          preps.size() == 1 && preps[0].outcome == RegistryLiveOutcome::Applied,
          "second prepared turn accepts read-never field");
    notices = 0;
    for (const auto& line : g_log_lines)
        if (line.find("items.fuel.burnTime") != std::string::npos && line.find("does not read this field") != std::string::npos)
            ++notices;
    check(notices == 1, "prepared turns log items.fuel.burnTime once across two installs, got " + std::to_string(notices));
    g_regmap = saved_rm;
}

int main() {
    std::vector<std::string> errs;
    g_registry_stack_guard = &fake_guard;  // the host has no game code to patch: the guard as on a build that has it
    g_regmap = std::make_shared<registry::map::RegMap>();
    if (!registry::map::load_dir(KILN_REGMAP_DIR, "server", "f0d824be7fcd48ebfe2458ff5c28da26060c2074e3ec1fcac587e5a1d508aeb2", g_regmap.get(), &errs) || !g_regmap->has_build) {
        std::printf("FAIL cannot load the regmap at %s\n", KILN_REGMAP_DIR);
        return 1;
    }
    const std::pair<const char*, void (*)()> tests[] = {
        {"relative_over_packs_and_reload", relative_over_packs_and_reload},
        {"generation_one_rows_stack_above_code", generation_one_rows_stack_above_code},
        {"lazy_live_index_and_partial_base", lazy_live_index_and_partial_base},
        {"gate_definitions_binder", gate_definitions_binder},
        {"content_front_end_for_a_gate_mod", content_front_end_for_a_gate_mod},
        {"content_front_end_prepares_the_base_unlocked", content_front_end_prepares_the_base_unlocked},
        {"one_to_one_buffs_and_skills", one_to_one_buffs_and_skills},
        {"gear_typed_fields_of_a_gate_mod", gear_typed_fields_of_a_gate_mod},
        {"fix-gate-writes gate_writes_coalesce", gate_writes_coalesce},
        {"fix-gate-writes gate_writes_over_the_cap", gate_writes_over_the_cap},
        {"fix-gate-writes gate_writes_cost", gate_writes_cost},
        {"review-gate-writes gate_writes_before_a_transaction", gate_writes_before_a_transaction},
        {"review-gate-writes gate_writes_client_only_skip", gate_writes_client_only_skip},
        {"gate-writes-loops gate_writes_read_loop", gate_writes_read_loop},
        {"gate-writes-loops gate_writes_reads_see", gate_writes_reads_see},
        {"gate-writes-loops gate_writes_level_bound_dependency", gate_writes_level_bound_dependency},
        {"callback_order_survives_reloads", callback_order_survives_reloads},
        {"lore_note_texts_live", lore_note_texts_live},
        {"live_recipe_report", live_recipe_report},
        {"live_formula_report", live_formula_report},
        {"report_caps_lists", report_caps_lists},
        {"overflowing_live_operation_is_refused", overflowing_live_operation_is_refused},
        {"every_live_kind", every_live_kind},
        {"enum_refusal_names_the_kiln_field", enum_refusal_names_the_kiln_field},
        {"perks_costs_unlock_loot", perks_costs_unlock_loot},
        {"item_impact_configs", item_impact_configs},
        {"item_config_adds", item_config_adds},
        {"item_config_add_bands_and_exact", item_config_add_bands_and_exact},
        {"item_weapon_fields", item_weapon_fields},
        {"item_mod_bonuses", item_mod_bonuses},
        {"refusals_and_restart_fields", refusals_and_restart_fields},
        {"hot_reload", hot_reload},
        {"restart_required_on_reload", restart_required_on_reload},
        {"raw_restart_on_reload", raw_restart_on_reload},
        {"failed_typed_restart_stays_out_of_rebuild_and_deferred_base", failed_typed_restart_stays_out_of_rebuild_and_deferred_base},
        {"another_writer_in_the_report", another_writer_in_the_report},
        {"runtime_writer_after_kilns_layer", runtime_writer_after_kilns_layer},
        {"runtime_writer_skipped_revert", runtime_writer_skipped_revert},
        {"runtime_writer_before_kilns_first_write", runtime_writer_before_kilns_first_write},
        {"runtime_writer_later_write", runtime_writer_later_write},
        {"live_c_table", live_c_table},
        {"skipped_revert_names_the_kiln_place", skipped_revert_names_the_kiln_place},
        {"drift_probe", drift_probe},
        {"drift_probe_kiln_boot_patch", drift_probe_kiln_boot_patch},
        {"later_writes_reach_the_report", later_writes_reach_the_report},
        {"later_code_under_a_generation_one_row_reaches_the_report", later_code_under_a_generation_one_row_reaches_the_report},
        {"code_writers_are_named_in_kiln_words", code_writers_are_named_in_kiln_words},
        {"code_over_a_registry_value_is_reported", code_over_a_registry_value_is_reported},
        {"later_writes_look_a_batch_a_tick", later_writes_look_a_batch_a_tick},
        {"gamedata_code_writer_in_kiln_words", gamedata_code_writer_in_kiln_words},
        {"code_over_registry_line_names_the_code_value", code_over_registry_line_names_the_code_value},
        {"live_transactions", live_transactions},
        {"live_transaction_foreign_revert", live_transaction_foreign_revert},
        {"live_transaction_points_and_revoke", live_transaction_points_and_revoke},
        {"save_checks_at_world_load", save_checks_at_world_load},
        {"review-lg prepared_level_bounds", prepared_level_bounds},
        {"stand_in_saves_whole", stand_in_saves_whole},
        {"review-j3c stand_ins_in_the_plan_order", stand_ins_in_the_plan_order},
        {"review-j3c stand_in_tooltip_follows", stand_in_tooltip_follows},
        {"review-j3c stand_in_out_keeps_restart_fields", stand_in_out_keeps_restart_fields},
        {"review-j3c stand_in_later_table_judges_the_withdrawal", stand_in_later_table_judges_the_withdrawal},
        {"rolled_back_start_live", rolled_back_start_live},
        {"skills_cost_live", skills_cost_live},
        {"skills_cost_not_a_plain_value", skills_cost_not_a_plain_value},
        {"G6b drop_stacks_appended", drop_stacks_appended},
        {"G6b drop_table_cleared_table_live", drop_table_cleared_table_live},
        {"G6b skills_links_live", skills_links_live},
        {"review-gate-g6b old_wildcards_reach_new_item_stacks", old_wildcards_reach_new_item_stacks},
        {"review-gate-g6b skills_links_one_row_at_a_time", skills_links_one_row_at_a_time},
        {"G11b tool_wear_cells", tool_wear_cells},
        {"KR-WV6T bind_drops_cache_and_invalidation", bind_drops_cache_and_invalidation},
        {"KR-WV6T drop_appends_wanted_fast_path", drop_appends_wanted_fast_path},
        {"KR-WV6T failed_drop_exclusions_fast_path", failed_drop_exclusions_fast_path},
        {"KR-WV6T async_coalesced_live_reports", async_coalesced_live_reports},
        {"P2-2 bind_perks_cache_and_invalidation", bind_perks_cache_and_invalidation},
        {"P2-3 node_ref_bytes_cache_and_determinism", node_ref_bytes_cache_and_determinism},
        {"P2-3 row_list_eval_index_and_bounded_list_copies", row_list_eval_index_and_bounded_list_copies},
        {"P2-1 live_row_added_parity_and_async_change_report", live_row_added_parity_and_async_change_report},
        {"KR-4VGP live_report_trigger_logging_and_coalescing", live_report_trigger_logging_and_coalescing},
        {"nearpair cfg_list_reaches_every_config", cfg_list_reaches_every_config},
        {"unread_field_logged_once_live", unread_field_logged_once_live},
    };
    int failed = 0;
    const char* only = std::getenv("KILN_TEST_ONLY");  // one case by name (gate_writes_cost_test.sh)
    for (auto& [name, fn] : tests) {
        if (only && *only && std::string(name) != only) continue;
        try {
            fn();
            std::printf("ok   %s\n", name);
        } catch (const std::exception& e) {
            ++failed;
            std::printf("FAIL %s: %s\n", name, e.what());
        }
    }
    std::printf("registry live: %d checks, %d failed tests\n", checks, failed);
    return failed ? 1 : 0;
}

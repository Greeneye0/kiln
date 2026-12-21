// SPDX-License-Identifier: MIT
// kiln.content, host test (dev.32 G6b, drop-stack add): newcontent.cpp makes the drops registry's appended stacks
// (registry_entries.h nc_drop_appends_refresh / nc_drop_appends) in a table's root group, over the real newcontent.cpp and the
// walk (drop_walk.h), with a made-up table in memory and a store of one layer per slot:
//  - a selector root (one stack picked by weight) with a child group: its stacks copied, the appended ones after them, inert (the
//    item's GUID and id, no count, chance or weight); the walk lists the game's stacks first (the child's stone keeps entries[2]),
//    then the appended ones; what was made and where is said; the old rules (and the registry's layers) go on again
//  - asked again for the same items: nothing new is written
//  - nothing appended any more: the game's list is back, nothing is said made, the walk is the game's
//  - a plain root: one more child group holding the appended stacks, after the game's groups
//  - a selector past the game's 64 entries: nothing made, and why
// drop_appends_test.sh builds and runs it.
#include <windows.h>

#include <cstdarg>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <chrono>
#include <ctime>
#include <functional>
#include <map>
#include <mutex>
#include <string>
#include <unordered_map>
#include <vector>

// What newcontent.cpp takes from <windows.h> and <intrin.h> beyond host/windows.h (as text_test.cpp).
inline unsigned long long GetTickCount64() { return 1000; }
inline unsigned long GetExceptionCode() { return 0; }
#define EXCEPTION_EXECUTE_HANDLER 1
#define __except(x) catch (...)
#define __declspec(x)
inline long long _InterlockedOr64(volatile long long* p, long long v) {
    const long long old = *p;
    *p = old | v;
    return old;
}

#include "../newcontent.cpp"
#include "../drop_walk.h"
#include "moved_lists.h"  // the stacks list moved into near memory, noted for its header

// ============================================================================================= the fake game =====
namespace fake {
std::vector<std::string> lines;
std::map<KilnOwner, std::string> owner_labels;
const void* KILN_CALL service(KilnStr, uint32_t) { return nullptr; }
uint32_t KILN_CALL side() { return KILN_SIDE_SERVER; }
bool KILN_CALL on_world_thread(uint32_t) { return true; }
uintptr_t KILN_CALL world(uint32_t) { return 0; }
KilnResult KILN_CALL post_world(KilnOwner, uint32_t, KilnTaskFn, void*) { return KILN_OK; }  // every owner is alive
KilnApi api = [] {
    KilnApi a{};
    a.size = sizeof a;
    a.service = &service;
    a.side = &side;
    a.world = &world;
    a.on_world_thread = &on_world_thread;
    a.post_world = &post_world;
    return a;
}();
}  // namespace fake

// ============================================================================================= the service's other files
namespace kc {
const KilnApi* g_api = &fake::api;
KilnOwner g_owner = 1;
Engine E;
void logf(int, const char* fmt, ...) {
    char b[2048];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(b, sizeof b, fmt, ap);
    va_end(ap);
    fake::lines.emplace_back(b);
    if (std::getenv("PACKUNDO_TEST_LOG")) std::printf("  log: %s\n", b);
}
uint32_t fnv1a(const void* p, size_t n) {
    uint32_t h = 2166136261u;
    for (size_t i = 0; i < n; i++) h = (h ^ static_cast<const uint8_t*>(p)[i]) * 16777619u;
    return h;
}
std::string lower(std::string s) {
    for (char& c : s) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
    return s;
}
bool guid_parse(const std::string& s, uint8_t out[16]) {
    std::string hex;
    for (char c : s)
        if (c != '-') hex += c;
    if (hex.size() != 32) return false;
    for (int i = 0; i < 16; ++i) out[i] = static_cast<uint8_t>(std::strtoul(hex.substr(i * 2, 2).c_str(), nullptr, 16));
    return true;
}
std::string guid_text(const uint8_t*) { return "00000000-0000-0000-0000-000000000000"; }
bool rd(uintptr_t p, void* out, size_t n) {
    if (!p) return false;
    std::memcpy(out, reinterpret_cast<const void*>(p), n);
    return true;
}
alignas(16) uint8_t g_arena[1 << 16];  // the table and Kiln's near memory (within reach of its 32-bit offsets)
size_t g_near = 1 << 15;
void* near_alloc(uintptr_t, size_t n) {
    void* p = g_arena + g_near;
    g_near += (n + 15) & ~size_t(15);
    std::memset(p, 0, n);
    return p;
}
void StoreMutex::lock() { m_.lock(); }
void StoreMutex::unlock() { m_.unlock(); }
bool StoreMutex::try_lock() { return m_.try_lock(); }
StoreMutex g_store;
StoreMutex& store_mutex() { return g_store; }
PhaseTimer::PhaseTimer(Phase) {}
PhaseTimer::~PhaseTimer() {}
std::string owner_label(KilnOwner o) {
    if (const auto found = fake::owner_labels.find(o); found != fake::owner_labels.end()) return found->second;
    return "kiln";
}
void set_owner_label(KilnOwner o, const std::string& label) { fake::owner_labels[o] = label; }
std::string data_dir() { return "D:\\kiln\\data"; }
bool path_exists(const std::string&) { return false; }
const std::string& current_pack_dir() {
    static const std::string none;
    return none;
}
uintptr_t active_world() { return 0; }
uint32_t active_kind() { return KILN_WORLD_SERVER; }
// Reached from newcontent.cpp's other paths (the clone builder, recipes, loot, the store); never called by these cases.
DropLayout DL;
void boot_late_check() {}
void barber_sync(const std::vector<BarberItem>&) {}
bool build_schema(const char*, const std::vector<std::string>&, Schema*, std::string*) { return false; }
int64_t field_offset(const char* type, const char* field) {
    if (std::string(type) == "keen::ecs::DefaultInventoryGroupResource" && std::string(field) == "isSelector") return 0x20;
    if (std::string(type) == "keen::ecs::ItemStackInfoResource" && std::string(field) == "itemRef") return 0;
    return -1;
}
uint32_t type_size(const char*) { return 0; }
bool enum_values(const char*, std::vector<std::pair<std::string, int64_t>>*) { return false; }
bool self_relative_fields(const char* type, std::vector<uint32_t>* out, std::string*) {
    out->clear();
    if (std::string(type) == "keen::ecs::DefaultInventoryGroupResource") *out = {4, 0xC};  // its stacks and groups blob offsets
    return true;
}
bool encode(const Field&, const KilnContentValue&, uint8_t*, std::string*) { return false; }
const Field* Schema::find(const std::string&) const { return nullptr; }
Entry g_like;  // review-gate-g6b: the item a "like:" drop names (by its name)
const Entry* Registry::lookup(const std::string& k) const { return !g_like.name.empty() && k == g_like.name ? &g_like : nullptr; }
Registry& reg(uint32_t) {
    static Registry r;
    return r;
}
int g_rules_applied = 0;  // drops_apply_rules calls (the old rules and the registry's layers over the new list)
void drops_apply_rules(const Entry&) { ++g_rules_applied; }
void kitbash(const Schema&, const std::string&, const nlohmann::ordered_json&, const ItemFind&, const std::vector<uintptr_t>&,
             KitbashOut*, uintptr_t) {}
void set_kitbash_mod(const std::string*) {}
uint32_t map_count(uintptr_t) { return 0; }
bool map_read(uintptr_t, std::vector<uint32_t>*, std::vector<uint64_t>*) { return false; }
std::string near_alloc_report() { return "-"; }
std::string read_blob_string(uintptr_t) { return ""; }
uint64_t next_code_seq() { return 1; }
// a store of one layer per slot: put keeps the original and the layer, flush writes the layers, drop puts the original back
struct FakeSlot {
    std::vector<uint8_t> original, layer;
    bool dirty = false;
};
std::map<uintptr_t, FakeSlot> g_slots;
int g_puts = 0;
bool store_put(KilnOwner, uint64_t, uint32_t, uint32_t, int32_t, int32_t, uintptr_t addr, uint8_t n, const uint8_t* bytes, const std::string&) {
    FakeSlot& s = g_slots[addr];
    if (s.original.empty()) s.original.assign(reinterpret_cast<const uint8_t*>(addr), reinterpret_cast<const uint8_t*>(addr) + n);
    s.layer.assign(bytes, bytes + n), s.dirty = true;
    ++g_puts;
    return true;
}
bool store_drop(KilnOwner, uintptr_t addr) {
    const auto it = g_slots.find(addr);
    if (it == g_slots.end()) return false;
    std::memcpy(reinterpret_cast<void*>(addr), it->second.original.data(), it->second.original.size());
    g_slots.erase(it);
    return true;
}
bool store_original(uintptr_t addr, uint8_t n, uint8_t* out) {
    const auto it = g_slots.find(addr);
    if (it == g_slots.end() || it->second.original.size() != n) return false;
    std::memcpy(out, it->second.original.data(), n);
    return true;
}
void store_originals(uintptr_t, size_t, uint8_t*) {}
size_t store_flush(std::string*) {
    size_t n = 0;
    for (auto& [addr, s] : g_slots)
        if (s.dirty) std::memcpy(reinterpret_cast<void*>(addr), s.layer.data(), s.layer.size()), s.dirty = false, ++n;
    return n;
}
// G6: newcontent's drop copies and item clones follow a replayed package's stand-ins (store.cpp); none here
size_t store_follow_stand_ins(uintptr_t, uintptr_t, uint8_t, const uint32_t*) { return 0; }
bool store_game_original(uintptr_t, uint8_t, uint8_t*) { return false; }
}  // namespace kc

// ============================================================================================= the cases =========
namespace {

int failures = 0;
void check(bool ok, const std::string& what) {
    std::printf("  %s %s\n", ok ? "ok  " : "FAIL", what.c_str());
    if (!ok) ++failures;
}
template <class T>
T at(uintptr_t a) {
    T v{};
    std::memcpy(&v, reinterpret_cast<const void*>(a), sizeof v);
    return v;
}
template <class T>
void put(uintptr_t a, T v) { std::memcpy(reinterpret_cast<void*>(a), &v, sizeof v); }
uintptr_t A(size_t off) { return reinterpret_cast<uintptr_t>(kc::g_arena) + off; }

constexpr uint32_t WOOD = 0x111, STONE = 0x555, SWORD = 0x222, AXE = 0x223;
const uint8_t GSWORD[16] = {2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2}, GAXE[16] = {7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7};
std::vector<kc::DropAppendItem> g_wanted;  // what the registry appends (registry_live.cpp's side, faked)
bool wanted(const kc::Entry&, std::vector<kc::DropAppendItem>* out) {
    *out = g_wanted;
    return !out->empty();
}
kc::DropAppendItem item(uint32_t id, const uint8_t g[16]) {
    kc::DropAppendItem x;
    x.item = id;
    std::memcpy(x.guid, g, 16);
    return x;
}
// a table at `t`: a root group (selector or plain) with two wood stacks and a child group holding one stone stack
kc::Entry table(size_t t, bool selector) {
    const kc::DropLayout& L = kc::DL;
    const uintptr_t root = A(t), s0 = A(t + 0x100), child = A(t + 0x200), c0 = A(t + 0x300);
    std::memset(reinterpret_cast<void*>(root), 0, 0x400);
    put<int32_t>(root + L.group_stacks, static_cast<int32_t>(s0 - (root + L.group_stacks))), put<uint32_t>(root + L.group_stacks + 4, 2);
    put<int32_t>(root + L.group_groups, static_cast<int32_t>(child - (root + L.group_groups))), put<uint32_t>(root + L.group_groups + 4, 1);
    put<uint8_t>(root + 0x20, selector ? 1 : 0);
    put<int32_t>(child + L.group_stacks, static_cast<int32_t>(c0 - (child + L.group_stacks))), put<uint32_t>(child + L.group_stacks + 4, 1);
    auto stack = [&](uintptr_t s, uint32_t id, uint32_t hi, float chance) {
        put<uint32_t>(s + L.s_item, id), put<uint32_t>(s + L.s_min, 1), put<uint32_t>(s + L.s_max, hi), put<float>(s + L.s_chance, chance), put<float>(s + L.s_weight, 1);
    };
    stack(s0, WOOD, 3, 0.5f), stack(s0 + L.stack_size, WOOD, 4, 0.5f), stack(c0, STONE, 2, 1.0f);
    kc::Entry e;
    e.id = 0x666 + static_cast<uint32_t>(t), e.name = "DT_Boar", e.addr = root;
    return e;
}
bool inert(uintptr_t s) {
    const kc::DropLayout& L = kc::DL;
    return at<uint32_t>(s + L.s_min) == 0 && at<uint32_t>(s + L.s_max) == 0 && at<float>(s + L.s_chance) == 0 && at<float>(s + L.s_weight) == 0;
}

void selector_root() {
    std::printf("a selector root\n");
    const kc::DropLayout& L = kc::DL;
    const kc::Entry t = table(0x1000, true);
    check(kc::nc_drop_appends && kc::nc_drop_appends_refresh, "kiln.content's back-end for the registry's appended stacks is there");
    if (!kc::nc_drop_appends || !kc::nc_drop_appends_refresh) return;
    g_wanted = {item(SWORD, GSWORD), item(AXE, GAXE)};
    const moved_lists::Recording moved;
    kc::nc_drop_appends_refresh(t);
    check(moved_lists::covered(t.addr + L.group_stacks, L.stack_size),
          "the root's new stacks list is noted for the root's stacks header (a view of the table reads it)");
    const uintptr_t header = t.addr + L.group_stacks;
    const uintptr_t list = header + at<int32_t>(header);
    check(at<uint32_t>(header + 4) == 4 && list != A(0x1100), "the root's stacks: a new list of the game's two and the two appended");
    check(at<uint32_t>(list + L.s_max) == 3 && at<uint32_t>(list + L.stack_size + L.s_max) == 4, "the game's stacks first, as they were");
    const uintptr_t sw = list + 2 * L.stack_size, ax = list + 3 * L.stack_size;
    check(at<uint32_t>(sw + L.s_item) == SWORD && std::memcmp(reinterpret_cast<const void*>(sw), GSWORD, 16) == 0 &&
              at<uint32_t>(ax + L.s_item) == AXE && std::memcmp(reinterpret_cast<const void*>(ax), GAXE, 16) == 0,
          "then the appended ones in the registry's order, each with its item's GUID and id");
    check(inert(sw) && inert(ax), "inert: no count, chance or weight until the registry's layers give them");
    kc::DropAppendState st;
    check(kc::nc_drop_appends(t.id, &st) && st.ok && st.sig == kc::drop_appends_sig(g_wanted) && st.stacks == std::vector<uintptr_t>{sw, ax},
          "it says what it made and where");
    std::vector<kc::DropStackRef> walk;
    kc::drop_walk(t.addr, &walk);
    check(walk.size() == 5 && walk[2].addr == A(0x1300) && !walk[2].added && walk[3].addr == sw && walk[3].added == kc::kDropAddedRegistry &&
              walk[4].addr == ax && walk[4].added == kc::kDropAddedRegistry,
          "the walk: the game's stacks (the child's stone is entries[2]), then the appended ones");
    check(kc::g_rules_applied == 1, "the old rules and the registry's layers go on again over the new list");
    const int puts = kc::g_puts;
    kc::nc_drop_appends_refresh(t);
    check(kc::g_puts == puts && at<int32_t>(header) + header == list, "the same items again: nothing new written");
    g_wanted.clear();
    kc::nc_drop_appends_refresh(t);
    check(at<uint32_t>(header + 4) == 2 && header + at<int32_t>(header) == A(0x1100), "nothing appended any more: the game's list is back");
    check(!kc::nc_drop_appends(t.id, &st), "and nothing is said made");
    kc::drop_walk(t.addr, &walk);
    check(walk.size() == 3 && walk[2].addr == A(0x1300), "the walk is the game's");
}

void plain_root() {
    std::printf("a plain root\n");
    if (!kc::nc_drop_appends || !kc::nc_drop_appends_refresh) return check(false, "kiln.content's back-end for the registry's appended stacks is there");
    const kc::DropLayout& L = kc::DL;
    const kc::Entry t = table(0x2000, false);
    g_wanted = {item(SWORD, GSWORD)};
    kc::nc_drop_appends_refresh(t);
    // Plain groups (including plant harvest tables walked via immediate_loot_action, which ignores child groups) extend
    // rootGroup.stacks directly instead of appending a child group in rootGroup.groups.
    const uintptr_t sh = t.addr + L.group_stacks;
    const uintptr_t ns = sh + at<int32_t>(sh) + 2 * L.stack_size;
    check(at<uint32_t>(sh + 4) == 3 && at<uint32_t>(t.addr + L.group_groups + 4) == 1,
          "the root's stacks: its two and the appended one; its child groups as they were");
    check(at<uint32_t>(ns + L.s_item) == SWORD && inert(ns), "the root holds the appended stack, inert");
    kc::DropAppendState st;
    check(kc::nc_drop_appends(t.id, &st) && st.ok && st.stacks == std::vector<uintptr_t>{ns}, "where it is");
    std::vector<kc::DropStackRef> walk;
    kc::drop_walk(t.addr, &walk);
    check(walk.size() == 4 && walk[2].addr == A(0x2300) && walk[3].addr == ns && walk[3].added == kc::kDropAddedRegistry, "the walk: the game's, then it");
    g_wanted.clear();
    kc::nc_drop_appends_refresh(t);
    check(at<uint32_t>(sh + 4) == 2 && at<uint32_t>(t.addr + L.group_groups + 4) == 1, "nothing appended any more: the game's stack list is back");
}

void selector_full() {
    std::printf("a selector past 64 entries\n");
    if (!kc::nc_drop_appends || !kc::nc_drop_appends_refresh) return check(false, "kiln.content's back-end for the registry's appended stacks is there");
    const kc::Entry t = table(0x3000, true);
    g_wanted.assign(62, item(SWORD, GSWORD));  // 2 stacks + 1 group + 62 > 64
    kc::nc_drop_appends_refresh(t);
    kc::DropAppendState st;
    check(kc::nc_drop_appends(t.id, &st) && !st.ok && st.why.find("at most 64") != std::string::npos && st.stacks.empty(), "nothing made, and why: " + st.why);
    check(at<uint32_t>(t.addr + kc::DL.group_stacks + 4) == 2, "the table as the game has it");
    g_wanted.clear();
}

// review-gate-g6b: the registry's appends past a selector's 64 entries are refused alone: the new items' stacks an older mod's
// NewContent "drops" puts in the same root group are made as without the registry (an old mod keeps its numbers, decision 5)
kc::DropAdd new_item(uint32_t id, const uint8_t g[16]) {
    kc::DropAdd a{};
    a.id = id;
    std::memcpy(a.guid, g, 16);
    a.table = "dt_boar";
    a.cmin = 1, a.cmax = 2, a.chance = 1, a.weight = 1;
    return a;
}
void selector_full_keeps_new_items() {
    std::printf("a selector the registry's appends would take past 64 entries, with new items' stacks\n");
    const kc::DropLayout& L = kc::DL;
    const kc::Entry t = table(0x4000, true);
    const std::vector<kc::DropAdd> adds = {new_item(SWORD, GSWORD), new_item(AXE, GAXE)};
    g_wanted.assign(61, item(SWORD, GSWORD));  // 2 stacks + 1 group + 2 new items' + 61 > 64
    const uintptr_t header = t.addr + L.group_stacks;
    {
        std::lock_guard lock(kc::store_mutex());
        kc::drops_for_table(t, adds);
        std::string err;
        kc::store_flush(&err);
    }
    kc::DropAppendState st;
    check(kc::nc_drop_appends(t.id, &st) && !st.ok && st.why.find("at most 64") != std::string::npos && st.stacks.empty(),
          "the registry's appends are refused, and why: " + st.why);
    check(at<uint32_t>(header + 4) == 4, "the new items' two stacks are in the root as without the registry (" + std::to_string(at<uint32_t>(header + 4)) + " stacks)");
    const uintptr_t list = header + at<int32_t>(header);
    check(at<uint32_t>(list + 2 * L.stack_size + L.s_item) == SWORD && at<uint32_t>(list + 2 * L.stack_size + L.s_max) == 2 &&
              at<uint32_t>(list + 3 * L.stack_size + L.s_item) == AXE, "with their own numbers");
    std::vector<kc::DropStackRef> walk;
    kc::drop_walk(t.addr, &walk);
    check(walk.size() == 5 && walk[3].added == kc::kDropAddedContent && walk[4].added == kc::kDropAddedContent, "the walk: the game's three, then the new items'");
    g_wanted.assign(1, item(SWORD, GSWORD));  // one fits: both kinds in the list
    {
        std::lock_guard lock(kc::store_mutex());
        kc::drops_for_table(t, adds);
        std::string err;
        kc::store_flush(&err);
    }
    check(kc::nc_drop_appends(t.id, &st) && st.ok && st.stacks.size() == 1 && at<uint32_t>(header + 4) == 5, "one append that fits: made after the new items'");
    g_wanted.clear();
    {
        std::lock_guard lock(kc::store_mutex());
        kc::drops_for_table(t, {});
        std::string err;
        kc::store_flush(&err);
    }
}

// review-gate-g6b: a plain root the registry appends to gets its child groups copied (one more child group holds the appended
// stack); a new item's stacks an older mod puts "like:" an item into one of those child groups (a selector here) go onto the copy
// the game reads, so they stay in the table (before: they went onto the child group the game no longer reads, and were gone), and
// go back onto the game's child group when the append is taken off
void plain_root_keeps_nested_new_items() {
    std::printf("a plain root the registry appends to, with a new item's stacks in a child group\n");
    const kc::DropLayout& L = kc::DL;
    const kc::Entry t = table(0x5000, false);
    put<uint8_t>(A(0x5200) + 0x20, 1);  // the child group picks one of its stacks
    kc::g_like.id = STONE, kc::g_like.name = "stone";
    struct Unlike { ~Unlike() { kc::g_like = kc::Entry{}; } } unlike;
    kc::DropAdd axe = new_item(AXE, GAXE);
    axe.table = "like:stone";
    const std::vector<kc::DropAdd> adds = {axe};
    auto run = [&] {
        std::lock_guard lock(kc::store_mutex());
        kc::drops_for_table(t, adds);
        std::string err;
        kc::store_flush(&err);
    };
    auto has_axe = [&](std::vector<kc::DropStackRef>* walk) {
        kc::drop_walk(t.addr, walk);
        for (const kc::DropStackRef& r : *walk)
            if (at<uint32_t>(r.addr + L.s_item) == AXE) return r.added == kc::kDropAddedContent;
        return false;
    };
    std::vector<kc::DropStackRef> walk;
    run();
    check(has_axe(&walk) && walk.size() == 4, "the new item's stack is in the child group (" + std::to_string(walk.size()) + " stacks)");
    g_wanted = {item(SWORD, GSWORD)};
    run();
    kc::DropAppendState st;
    check(kc::nc_drop_appends(t.id, &st) && st.ok && st.stacks.size() == 1, "the registry's append is made");
    check(at<uint32_t>(t.addr + L.group_groups + 4) == 1 && at<uint32_t>(t.addr + L.group_stacks + 4) == 3,
          "the root: its stacks extended and its child group untouched");
    check(has_axe(&walk), "the new item's stack an older mod put in the child group is still in the table the game reads");
    check(walk.size() == 5 && walk[2].addr != A(0x5300) && !walk[2].added && at<uint32_t>(walk[2].addr + L.s_item) == STONE &&
              at<uint32_t>(walk[3].addr + L.s_item) == SWORD && walk[3].added == kc::kDropAddedRegistry &&
              at<uint32_t>(walk[4].addr + L.s_item) == AXE && walk[4].added == kc::kDropAddedContent,
          "the walk: the game's three (the stone in the child's list copy), the root's appended one, and the new item's");
    g_wanted.clear();
    run();
    check(at<uint32_t>(t.addr + L.group_groups + 4) == 1 && has_axe(&walk) && walk.size() == 4,
          "the append taken off: the game's child group again, the new item's stack in it");
    {
        std::lock_guard lock(kc::store_mutex());
        kc::drops_for_table(t, {});
        std::string err;
        kc::store_flush(&err);
    }
    kc::drop_walk(t.addr, &walk);
    check(walk.size() == 3, "nothing added: the game's table");
}

void plain_root_plant_harvest() {
    std::printf("a plain root plant harvest (0 stacks and 1 stack, no child groups)\n");
    const kc::DropLayout& L = kc::DL;
    auto plant = [&](size_t t, uint32_t base_stacks) {
        const uintptr_t root = A(t), s0 = A(t + 0x100);
        std::memset(reinterpret_cast<void*>(root), 0, 0x200);
        if (base_stacks) {
            put<int32_t>(root + L.group_stacks, static_cast<int32_t>(s0 - (root + L.group_stacks)));
            put<uint32_t>(root + L.group_stacks + 4, 1);
            put<uint32_t>(s0 + L.s_item, WOOD), put<uint32_t>(s0 + L.s_min, 1), put<uint32_t>(s0 + L.s_max, 1);
            put<float>(s0 + L.s_chance, 1.0f), put<float>(s0 + L.s_weight, 100.0f);
        }
        kc::Entry e;
        e.id = 0x777 + static_cast<uint32_t>(t), e.name = "DT_Plant", e.addr = root;
        return e;
    };
    for (auto [t_off, base_n] : {std::pair<size_t, uint32_t>{0x6000, 0}, std::pair<size_t, uint32_t>{0x6400, 1}}) {
        const kc::Entry t = plant(t_off, base_n);
        g_wanted = {item(SWORD, GSWORD)};
        kc::nc_drop_appends_refresh(t);
        const uintptr_t sh = t.addr + L.group_stacks;
        check(at<uint32_t>(t.addr + L.group_groups + 4) == 0 && at<uint32_t>(sh + 4) == base_n + 1,
              "rootGroup.stacks holds base + appended directly (immediate_loot_action reads rootGroup.stacks only)");
        const uintptr_t stacks = sh + at<int32_t>(sh);
        const uintptr_t appended = stacks + base_n * L.stack_size;
        check(at<uint32_t>(appended + L.s_item) == SWORD && inert(appended), "appended stack is at rootGroup.stacks[base]");
        if (base_n) check(at<uint32_t>(stacks + L.s_item) == WOOD, "base stack kept first");
        g_wanted.clear();
        kc::nc_drop_appends_refresh(t);
        check(at<uint32_t>(sh + 4) == base_n, "clearing appends restores original stack count");
    }
}

}  // namespace

int main() {
    kc::N.on = true;
    kc::registry_live_drop_appends = &wanted;
    selector_root();
    plain_root();
    selector_full();
    selector_full_keeps_new_items();
    plain_root_keeps_nested_new_items();
    plain_root_plant_harvest();
    std::printf("drop appends: %d failed\n", failures);
    return failures ? 1 : 0;
}

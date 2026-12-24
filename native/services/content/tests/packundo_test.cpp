// SPDX-License-Identifier: MIT
// kiln.content, host test: newcontent.cpp's pack journal (nc_pack_mark / nc_pack_rollback / nc_pack_unmark, content.h).
// A mod's pack that throws partway leaves nothing of what its "add" lists defined or changed: packs.cpp
// marks the mod's owner before its first pack and rolls it back at the throw. Over the real newcontent.cpp (definitions,
// their index by GUID and name, nc_packs_begin / nc_packs_end, the listing), with no world (nothing is synced), a fake
// kiln API and owner labels:
//  - an item the marked owner's pack adds: orphaned at the rollback, as a removed pack's item (its id stays registered)
//  - an item it redefines: its definition from before (text, name in the index, display name), as a new version, with the
//    clone the game had (so the layers other packs put on its fields reach the game again); a recipe its RecipeInfo, an
//    item its random-loot entry
//  - an item it takes over from another mod's pack: that pack's again (owner, label, source, its clone)
//  - an orphan it adopts: an orphan again
//  - a rollback, then more, then a rollback: the mark's state; the journal is empty after each (a third does nothing)
//  - another owner's rollback, and definitions after nc_pack_unmark: nothing is journaled or touched
// packundo_test.sh builds and runs it.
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
#include <thread>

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

// ============================================================================================= the fake game =====
namespace fake {
std::vector<std::string> lines;
thread_local bool watch_reset_lock = false;
std::atomic<int> reset_lock_probe{0};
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
void* near_alloc(uintptr_t, size_t n) { return std::calloc(1, n ? n : 1); }
void StoreMutex::lock() {
    if (fake::watch_reset_lock) fake::reset_lock_probe.store(1);
    m_.lock();
}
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
int64_t field_offset(const char*, const char*) { return -1; }
uint32_t type_size(const char*) { return 0; }
bool enum_values(const char*, std::vector<std::pair<std::string, int64_t>>*) { return false; }
bool self_relative_fields(const char*, std::vector<uint32_t>*, std::string*) { return false; }
bool encode(const Field&, const KilnContentValue&, uint8_t*, std::string*) { return false; }
const Field* Schema::find(const std::string&) const { return nullptr; }
const Entry* Registry::lookup(const std::string&) const { return nullptr; }
Registry& reg(uint32_t) {
    static Registry r;
    return r;
}
void drops_apply_rules(const Entry&) {}
void kitbash(const Schema&, const std::string&, const nlohmann::ordered_json&, const ItemFind&, const std::vector<uintptr_t>&,
             KitbashOut*, uintptr_t) {}
void set_kitbash_mod(const std::string*) {}
uint32_t map_count(uintptr_t) { return 0; }
bool map_read(uintptr_t, std::vector<uint32_t>*, std::vector<uint64_t>*) { return false; }
std::string near_alloc_report() { return "-"; }
std::string read_blob_string(uintptr_t) { return ""; }
uint64_t next_code_seq() { return 1; }
bool store_put(KilnOwner, uint64_t, uint32_t, uint32_t, int32_t, int32_t, uintptr_t, uint8_t, const uint8_t*, const std::string&) {
    return false;
}
bool store_drop(KilnOwner, uintptr_t) { return false; }
bool store_original(uintptr_t, uint8_t, uint8_t*) { return false; }
void store_originals(uintptr_t, size_t, uint8_t*) {}
size_t store_flush(std::string*) { return 0; }
// G6: newcontent's drop copies and item clones follow a replayed package's stand-ins (store.cpp); none here
size_t store_follow_stand_ins(uintptr_t, uintptr_t, uint8_t, const uint32_t*) { return 0; }
bool store_game_original(uintptr_t, uint8_t, uint8_t*) { return false; }
// Since 0.2.0-dev.32.17 (host10s's export_fingerprint case with emf-w2's text paths): under _GLIBCXX_ASSERTIONS, the
// default of Ubuntu's g++ on win1, the link keeps sync_world's clone and registry paths; their kitbash, registry and
// registry_live.cpp pieces are not built here (the same stubs as bootpack_test.cpp and lateref_test.cpp)
void set_kitbash_item(const uint8_t*) {}
size_t placeholder_clear_programs(KitbashOut*) { return 0; }
void Registry::add(Entry) {}
const Entry* Registry::get(uint32_t) const { return nullptr; }
bool guard_on() { return true; }
bool guard_set(bool, std::string*) { return true; }
bool registry_live_prepare_entry_identities(const registry::json&, std::string*) { return true; }
bool registry_live_initialize_entry(uint32_t, const Entry&, const std::string&, const registry::json&, std::string*, const Schema*) {
    return true;
}
}  // namespace kc

// ============================================================================================= the cases =========
namespace {

int failures = 0;
void check(bool ok, const std::string& what) {
    std::printf("  %s %s\n", ok ? "ok  " : "FAIL", what.c_str());
    if (!ok) ++failures;
}

constexpr KilnOwner kA = 11, kB = 12, kC = 13;  // pack a, pack b, mod c (code)

std::string item(const char* guid, const char* name, const char* display) {
    return std::string(R"({"guid": ")") + guid + R"(", "name": ")" + name + R"(", "base": "Wood", "displayName": ")" + display + "\"}";
}
// A pack's "add" entry, as nc_pack_add hands one to nc_define.
bool define(KilnOwner owner, const std::string& text, bool pack = true, const std::string& source = "content/x.json") {
    std::string report;
    return kc::nc_define(owner, KILN_CONTENT_ITEMS, text, pack, source, &report) == KILN_OK;
}
kc::DefPtr def(const char* guid) {
    uint8_t g[16];
    kc::guid_parse(guid, g);
    return kc::find_def(KILN_CONTENT_ITEMS, g);
}
bool define_recipe(KilnOwner owner, const char* guid, const char* name, const char* input) {
    std::string report;
    const std::string text = std::string(R"({"guid": ")") + guid + R"(", "name": ")" + name + R"(", "base": "Recipe_Rope", "inputs": [")" +
                             input + R"("], "outputs": ["Rope"]})";
    return kc::nc_define(owner, KILN_CONTENT_RECIPES, text, true, "content/x.json", &report) == KILN_OK;
}
kc::DefPtr recipe(const char* guid) {
    uint8_t g[16];
    kc::guid_parse(guid, g);
    return kc::find_def(KILN_CONTENT_RECIPES, g);
}
bool named(const std::string& name, const kc::DefPtr& d) {
    const auto* v = kc::g_index.named(KILN_CONTENT_ITEMS, name);
    return v && std::find(v->begin(), v->end(), d) != v->end();
}

constexpr const char* kX = "11111111-0000-4000-8000-000000000001";  // added by a's pack that throws
constexpr const char* kY = "11111111-0000-4000-8000-000000000002";  // a's, redefined by the pack that throws
constexpr const char* kZ = "11111111-0000-4000-8000-000000000003";  // b's, taken over by a's pack that throws
constexpr const char* kQ = "11111111-0000-4000-8000-000000000004";  // an orphan the pack that throws adopts
constexpr const char* kW = "11111111-0000-4000-8000-000000000005";  // added after a first rollback
constexpr const char* kK = "11111111-0000-4000-8000-000000000006";  // c's code definition (no pack)
constexpr const char* kR = "11111111-0000-4000-8000-000000000007";  // a's recipe, redefined by the pack that throws

void run() {
    kc::N.on = true;
    fake::owner_labels = {{kA, "pack a"}, {kB, "pack b"}, {kC, "mod c"}};

    // ---- the application before: a's pack defines Y and Q, b's pack Z; c's code K
    kc::nc_packs_begin();
    check(define(kA, item(kY, "Yew", "Yew Bow")) && define(kA, item(kQ, "Quill", "Quill")) && define(kB, item(kZ, "Zinc", "Zinc Bar")),
          "before: a's pack defines Y and Q, b's pack Z");
    check(define(kC, item(kK, "Kettle", "Kettle"), false, ""), "before: c's code defines K");
    kc::nc_packs_end();
    const std::string y_text = def(kY)->text, z_text = def(kZ)->text;
    const uint64_t y_version = def(kY)->version;

    // ---- Q's pack goes away for one application: an orphan
    kc::nc_packs_begin();
    define(kA, item(kY, "Yew", "Yew Bow"));
    define(kB, item(kZ, "Zinc", "Zinc Bar"));
    kc::nc_packs_end();
    check(def(kQ)->orphan, "Q is in no pack: an orphan");

    // ---- the world had built Y's and Z's clones and R's recipe before the reload (sync_world does it; no world here). The
    // game's maps point at them, and so do the layers other packs put on their fields: b's rules on its own Z, an earlier
    // mod's rule that matches Y (an "items *" stack size rule), since a layer is an address in the clone.
    def(kY)->clones[0x7000] = kc::CloneRec{0x7100};
    def(kZ)->clones[0x7000] = kc::CloneRec{0x7200};
    {
        kc::nc_packs_begin();
        define(kA, item(kY, "Yew", "Yew Bow"));
        define(kB, item(kZ, "Zinc", "Zinc Bar"));
        check(define_recipe(kA, kR, "Rope", "Wood"), "before: a's pack defines the recipe R");
        kc::nc_packs_end();
        const kc::DefPtr r = recipe(kR);
        r->info = 0x7300, r->info_version = r->version;
        r->loot_entry = 0, r->loot_version = ~0ull;
        def(kY)->loot_entry = 0x7400, def(kY)->loot_version = def(kY)->version;
    }
    const uint64_t r_version = recipe(kR)->version;

    // ---- the application with the pack that throws: b applies first, then a (marked) adds X, redefines Y with another
    // name and display name, takes Z over, adopts Q, redefines R, and throws
    kc::nc_packs_begin();
    define(kB, item(kZ, "Zinc", "Zinc Bar"));
    kc::nc_pack_mark(kA);
    check(define(kA, item(kX, "Xylo", "Xylophone")), "throw: a's pack adds X");
    check(define(kA, item(kY, "YewLong", "Long Yew Bow")), "throw: a's pack redefines Y (another name)");
    check(define(kA, item(kZ, "Zinc", "Zinc Bar (a)")), "throw: a's pack takes Z over from b's pack");
    check(define(kA, item(kQ, "Quill", "Quill")) && !def(kQ)->orphan, "throw: a's pack adopts the orphan Q");
    check(define_recipe(kA, kR, "Rope", "Stone"), "throw: a's pack redefines R (another input)");
    check(def(kY)->name == "YewLong" && named("YewLong", def(kY)), "throw: Y carries the new name in the index");
    check(def(kY)->clones.empty() && def(kZ)->clones.empty() && recipe(kR)->info == 0 && def(kY)->loot_entry == 0,
          "throw: the redefinitions dropped the clones, the recipe and the loot entry built for the version before");
    check(kc::nc_pack_rollback(kB) == 0 && def(kZ)->owner == kA, "another owner's rollback does nothing");
    check(kc::nc_pack_rollback(kA) == 5, "rollback: five definitions come back");
    const kc::DefPtr x = def(kX), y = def(kY), z = def(kZ), q = def(kQ), r = recipe(kR);
    check(x && x->orphan && !x->seen, "rollback: X, which the pack added, is orphaned (its id stays registered)");
    check(y->text == y_text && y->name == "Yew" && y->display == "Yew Bow" && y->owner == kA, "rollback: Y is its definition from before");
    check(named("Yew", y) && !named("YewLong", y), "rollback: the index names Y as before");
    check(y->version == y_version + 2, "rollback: Y is a new version (the maps are re-pointed at the next sync)");
    // the game gets back the clone it had (its memory stays valid): the layers other packs put on it reach the game again,
    // where a clone built anew from the definition would have none of them until the next application
    check(y->clones.size() == 1 && y->clones.count(0x7000) && y->clones.at(0x7000).at == 0x7100,
          "rollback: Y gets the clone it had before the reload back, with the layers on it (an earlier mod's rule), not a new one");
    check(z->clones.size() == 1 && z->clones.count(0x7000) && z->clones.at(0x7000).at == 0x7200,
          "rollback: Z, taken over, gets b's pack's clone back, with b's rules on it");
    check(r->version == r_version + 2 && r->info == 0x7300 && r->info_version == r->version,
          "rollback: R gets the recipe it had back (built for this version: not built again)");
    check(y->loot_entry == 0x7400 && y->loot_version == y->version, "rollback: Y gets its random-loot entry back");
    check(!y->seen && !y->orphan, "rollback: Y not seen in this application yet (the packs from before define it again, or it is orphaned)");
    check(z->owner == kB && z->owner_label == "pack b" && z->text == z_text && z->seen, "rollback: Z is b's pack's again, seen in this application");
    check(q->orphan, "rollback: Q is an orphan again");
    check(def(kK)->owner == kC && !def(kK)->orphan, "rollback: c's code definition is untouched");
    check(kc::nc_pack_rollback(kA) == 0, "a second rollback with nothing new does nothing");

    // ---- the packs from before apply again in a's place (Y only), then a later throw rolls back to the mark again
    check(define(kA, item(kY, "Yew", "Yew Bow")) && def(kY)->seen, "again: a's packs from before define Y (unchanged)");
    check(define(kA, item(kW, "Wand", "Wand")), "again: a pack adds W");
    check(kc::nc_pack_rollback(kA) == 2 && def(kW)->orphan && !def(kY)->seen, "a rollback after the packs from before: the mark's state again");
    kc::nc_pack_unmark();
    check(define(kA, item(kY, "Yew", "Yew Bow")), "after the mark: a defines Y");
    check(kc::nc_pack_rollback(kA) == 0 && def(kY)->seen, "unmarked: nothing is journaled, a rollback does nothing");
    kc::nc_packs_end();
    const std::string listing = kc::nc_definitions_json();
    const auto entries = nlohmann::json::parse(listing);
    std::map<std::string, std::string> state;
    for (const auto& e : entries) state[e["name"].get<std::string>()] = e["state"].get<std::string>();
    check(state["Xylo"] == "orphaned" && state["Wand"] == "orphaned" && state["Quill"] == "orphaned",
          "listing: X, W and Q are orphaned");
    check(state["Yew"] == "pending" && state["Zinc"] == "pending" && state["Kettle"] == "pending",
          "listing: Y, Z and K stay (pending: no world in this test)");
}

// registry-fixes item 4 (review-registry-reload perf note): packs.cpp marks every mod at every application (world load, each
// pack reload), so the journal runs for every definition a pack re-applies, not only when a pack throws. It copied every such
// definition and found them by a linear scan of what it held: quadratic per mod, tens of ms on the world thread at about
// 4,000 definitions. Membership is a hash lookup now, and an unchanged redefinition (the common case: the same pack applies
// again) keeps only what it changes, no copy of the definition.
// The thread's own CPU time (review-registry-fixes): a wall clock also counts the time the thread waits while other work runs,
// and the slot tool runs these tests at the lowest CPU priority, so on a busy runner a timed run that was paused read several
// times longer (x50 to x62 for a linear x8 in 3 of 8 runs of gdundo beside three busy loops on its core). Best of five rounds,
// the two sizes in turn in each, so a slower moment of the runner falls on both.
double cpu_seconds() {
    timespec t{};
    clock_gettime(CLOCK_THREAD_CPUTIME_ID, &t);
    return static_cast<double>(t.tv_sec) + static_cast<double>(t.tv_nsec) * 1e-9;
}
constexpr int kRounds = 5;
std::string bench_guid(int i) {
    char b[40];
    std::snprintf(b, sizeof b, "44444444-0000-4000-8000-%012d", i);
    return b;
}
void journal_cost() {
    constexpr KilnOwner kP = 41;
    constexpr int kSmall = 1000, kLarge = 8000;
    fake::owner_labels[kP] = "pack p";
    std::vector<kc::DefPtr> defs;
    kc::nc_packs_begin();
    for (int i = 0; i < kLarge; ++i) {
        const std::string g = bench_guid(i), n = "Bench_" + std::to_string(i);
        define(kP, item(g.c_str(), n.c_str(), n.c_str()));
        defs.push_back(def(g.c_str()));
    }
    kc::nc_packs_end();
    check(defs.size() == kLarge && std::all_of(defs.begin(), defs.end(), [](const kc::DefPtr& d) { return d != nullptr; }),
          "cost: pack p defines " + std::to_string(kLarge) + " items");
    // the journal's lookup alone: a second change of each of n definitions under the mark finds the first one's entry (best of
    // five; the first changes, which add the entries, are not timed). Linear: x8 for x8 definitions; a scan of what the journal
    // holds: about x64. One round: the lookups' CPU time, kept when it is the best so far.
    auto journal = [&](int n, double* best) {
        kc::nc_pack_mark(kP);
        for (int i = 0; i < n; ++i) kc::journal_change(defs[i], kP, true);
        const double t0 = cpu_seconds();
        for (int i = 0; i < n; ++i) kc::journal_change(defs[i], kP, true);
        *best = std::min(*best, cpu_seconds() - t0);
        kc::nc_pack_unmark();
    };
    double small = 1e9, large = 1e9;
    for (int k = 0; k < kRounds; ++k) journal(kSmall, &small), journal(kLarge, &large);
    const double ratio = large / std::max(small, 1e-9);
    std::printf("  info journal: %d lookups %.3f ms, %d lookups %.3f ms (x%.1f for x%d)\n", kSmall, small * 1e3, kLarge, large * 1e3, ratio,
                kLarge / kSmall);
    check(ratio < 24, "cost: the journal's lookup grows linearly with the definitions a pack changes (x" + std::to_string(ratio) +
                          " for x8, at most x24)");

    // the whole path at about 4,000 definitions: the same pack applies again under the mark (unchanged), then a rollback
    constexpr int kPath = 4000;
    kc::nc_packs_begin();
    kc::nc_pack_mark(kP);
    double t0 = cpu_seconds();
    for (int i = 0; i < kPath; ++i) {
        const std::string g = bench_guid(i), n = "Bench_" + std::to_string(i);
        define(kP, item(g.c_str(), n.c_str(), n.c_str()));
    }
    const double again = cpu_seconds() - t0;
    check(kc::nc_pack_journal_copies() == 0, "cost: the same pack applying again copies no definition (" +
                                                 std::to_string(kc::nc_pack_journal_copies()) + " copies)");
    t0 = cpu_seconds();
    const uint32_t back = kc::nc_pack_rollback(kP);
    const double rollback = cpu_seconds() - t0;
    std::printf("  info journal: %d unchanged redefinitions under the mark %.1f ms, their rollback %.1f ms\n", kPath, again * 1e3, rollback * 1e3);
    check(back == kPath, "cost: the rollback counts every definition the pack touched (" + std::to_string(back) + ")");
    check(std::none_of(defs.begin(), defs.begin() + kPath, [](const kc::DefPtr& d) { return d->seen; }) &&
              std::all_of(defs.begin(), defs.begin() + kPath, [](const kc::DefPtr& d) { return d->owner == kP && !d->orphan; }),
          "cost: an unchanged redefinition rolled back is as at the mark (not seen in this application yet, its owner, no orphan)");
    // one of them changed, then rolled back: its definition from before comes back (the copy is taken at the change)
    const std::string g0 = bench_guid(0);
    const std::string text0 = defs[0]->text;
    check(define(kP, item(g0.c_str(), "Bench_0", "Bench_0")) && define(kP, item(g0.c_str(), "Bench_0", "Bench zero, changed")) &&
              defs[0]->text != text0,
          "cost: Bench_0 redefined unchanged, then changed, in one application");
    check(kc::nc_pack_journal_copies() == 1, "cost: the change of its text copied it, once");
    check(kc::nc_pack_rollback(kP) == 1 && defs[0]->text == text0 && defs[0]->display == "Bench_0" && !defs[0]->seen,
          "cost: the rollback gives Bench_0 the definition it had at the mark");
    kc::nc_pack_unmark();
    kc::nc_packs_end();
}

// host10s (0.2.0-dev.32.17): nc_export_fingerprint, content_export_revision's part for the definitions the content sync sends, moves
// for a definition added, redefined (a new version), orphaned or adopted, and stays while nothing changed; with 8,000 definitions
// (journal_cost's) it costs a fraction of a millisecond.
void export_fingerprint() {
    // The any-thread revision reader holds store_mutex while it reads world membership. A reset must take the same lock.
    std::unique_lock held(kc::store_mutex());
    fake::reset_lock_probe.store(0);
    std::thread reset([] {
        fake::watch_reset_lock = true;
        kc::reset_ws(KILN_WORLD_SERVER, 0, 0);
        fake::reset_lock_probe.store(2);
    });
    while (fake::reset_lock_probe.load() == 0) std::this_thread::yield();
    const bool protected_reset = fake::reset_lock_probe.load() == 1;
    held.unlock();
    reset.join();
    check(protected_reset, "fingerprint: world membership resets share the any-thread reader's store lock");
    constexpr const char* kF = "11111111-0000-4000-8000-000000000008";
    const uint64_t f0 = kc::nc_export_fingerprint();
    check(kc::nc_export_fingerprint() == f0, "fingerprint: the same while nothing changed");
    kc::nc_packs_begin();
    check(define(kA, item(kF, "Fir", "Fir Plank")), "fingerprint: a's pack defines F");
    const uint64_t f1 = kc::nc_export_fingerprint();
    check(f1 != f0, "fingerprint: a new definition moves it");
    check(define(kA, item(kF, "Fir", "Fir Board")), "fingerprint: a's pack redefines F");
    const uint64_t f2 = kc::nc_export_fingerprint();
    check(f2 != f1 && kc::nc_export_fingerprint() == f2, "fingerprint: a redefinition (a new version) moves it, once");
    kc::nc_packs_end();
    kc::nc_packs_begin();
    kc::nc_packs_end();
    check(def(kF)->orphan && kc::nc_export_fingerprint() != f2, "fingerprint: F in no pack (an orphan) moves it");
    const uint64_t f3 = kc::nc_export_fingerprint();
    kc::nc_packs_begin();
    define(kA, item(kF, "Fir", "Fir Board"));
    kc::nc_packs_end();
    check(!def(kF)->orphan && kc::nc_export_fingerprint() != f3, "fingerprint: F adopted again moves it");
    const uint64_t adopted = kc::nc_export_fingerprint();
    const auto no_op_progress = kc::nc_export_changes();
    check(define(kA, item(kF, "Fir", "Fir Board")), "fingerprint: identical definition accepted");
    check(kc::nc_export_changes() == no_op_progress, "export progress: an identical redefinition does not advance it");
    check(kc::nc_export_fingerprint() == adopted, "fingerprint: identical definition does not move it");
    kc::nc_pack_mark(kA);
    check(define(kA, item(kF, "Fir", "Fir Changed")), "fingerprint: definition changed under a pack mark");
    check(kc::nc_export_fingerprint() != adopted, "fingerprint: changed definition body moves it");
    kc::nc_pack_rollback(kA);
    check(kc::nc_export_fingerprint() == adopted, "fingerprint: rollback restores the content fingerprint, not its version");
    kc::nc_pack_unmark();
    {
        std::lock_guard lock(kc::store_mutex());
        auto& world = kc::g_ws[KILN_WORLD_SERVER];
        world.world = 0x9876;
        world.items[def(kF)->id] = 0x1234;
        check(kc::nc_export_fingerprint() != adopted, "fingerprint: first server registration moves it without a body change");
        world.items.clear();
        world.world = 0;
        check(kc::nc_export_fingerprint() == adopted, "fingerprint: losing server membership restores the pending fingerprint");
        const auto mod = def(kF)->mod;
        def(kF)->mod = "other-mod";
        check(kc::nc_export_fingerprint() != adopted, "fingerprint: definition mod eligibility is an input");
        def(kF)->mod = mod;
    }
    {
        std::lock_guard lock(kc::store_mutex());
        auto d = def(kF);
        d->version = UINT64_MAX;
        d->export_version = UINT64_MAX;
        d->export_body = 0;
        check(kc::nc_export_fingerprint() == adopted, "fingerprint: a cold body cache at UINT64_MAX still hashes the content");
    }
    const auto changes = kc::nc_export_changes();
    define(kA, item(kF, "Fir", "Transient"));
    define(kA, item(kF, "Fir", "Fir Board"));
    check(kc::nc_export_changes() != changes, "export progress: a body changed and restored between samples is still detectable");
    {
        // the item's mod is gone: Kiln's stand-in takes its place, and the mod's own item does when it is back
        const uint64_t own = kc::nc_export_fingerprint();
        kc::nc_packs_begin();
        kc::nc_packs_end();
        const uint64_t gone = kc::nc_export_fingerprint(), gone_changes = kc::nc_export_changes();
        std::string stand_in = item(kF, "Fir", "Fir Board");
        stand_in.insert(stand_in.size() - 1, R"(, "placeholder": {"mod": "a", "item": "Fir"})");
        check(define(kA, stand_in) && def(kF)->placeholder, "fingerprint: F's stand-in");
        check(kc::nc_export_fingerprint() != own && kc::nc_export_fingerprint() != gone && kc::nc_export_changes() != gone_changes,
              "fingerprint: a stand-in moves it");
        const auto back = kc::nc_export_changes();
        check(define(kA, item(kF, "Fir", "Fir Board")) && !def(kF)->placeholder, "fingerprint: F itself again");
        check(kc::nc_export_fingerprint() == own && kc::nc_export_changes() != back, "fingerprint: the mod's own item moves it back");
    }
    const double t0 = cpu_seconds();
    constexpr int kReps = 20;
    uint64_t sink = 0;
    for (int i = 0; i < kReps; ++i) sink ^= kc::nc_export_fingerprint();
    const double ms = (cpu_seconds() - t0) * 1e3 / kReps;
    std::printf("  nc_export_fingerprint over %zu definitions: %.3f ms (sanitized -O1 build)\n", kc::g_defs.size(), ms);
    check(sink != 1 && ms < 5.0, "fingerprint: one look over every definition costs under 5 ms even sanitized");
}

}  // namespace

int main() {
    run();
    journal_cost();
    export_fingerprint();
    if (failures) std::printf("packundo-test: %d check(s) FAILED\n", failures);
    else std::printf("packundo-test: all checks passed\n");
    return failures ? 1 : 0;
}

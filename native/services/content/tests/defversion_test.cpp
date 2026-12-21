// SPDX-License-Identifier: MIT
// kiln.content, host test: definition_version (nc_definition_version_api, since 1.0; kiln_content.h), what Kiln's item names ask to
// know whether an id is a new item and whether their copy of definitions() is old. Over the real newcontent.cpp (definitions, their
// index, data packs' "add" lists, owners going away, the listing) and registry_entries.cpp (a registry add's define and forget),
// with no world (nothing is synced), a fake kiln API and owner labels:
//  - the version for 0; NOT_FOUND for a game item, an unknown id, a recipe's id and the null item; a null pointer refused
//  - a define() item, a registry add and a data pack's item answer with the version at once
//  - the version moves on every change: added, redefined, set aside (undefine_owner, an owner gone, a pack that dropped it),
//    adopted again, another owner's label, a pack rolled back, a registry add forgotten; not on the same definition again
//  - an item set aside still answers (the listing has it); one taken out answers NOT_FOUND
//  - the question never waits for the store lock
// defversion_test.sh builds and runs it.
#include <windows.h>

#include <chrono>
#include <cstdarg>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <ctime>
#include <functional>
#include <future>
#include <map>
#include <mutex>
#include <set>
#include <string>
#include <thread>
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

// ============================================================================================= the fake game =====
namespace fake {
std::map<KilnOwner, std::string> owner_labels;
std::set<KilnOwner> gone;  // owners whose mod went away: post_world answers REVOKED
KilnOwner next_owner = 1000;
const void* KILN_CALL service(KilnStr, uint32_t) { return nullptr; }
uint32_t KILN_CALL side() { return KILN_SIDE_SERVER; }
bool KILN_CALL on_world_thread(uint32_t) { return true; }
uintptr_t KILN_CALL world(uint32_t) { return 0; }
KilnResult KILN_CALL post_world(KilnOwner o, uint32_t, KilnTaskFn, void*) { return gone.count(o) ? KILN_ERR_REVOKED : KILN_OK; }
KilnOwner KILN_CALL owner_create(KilnStr) { return ++next_owner; }
KilnApi api = [] {
    KilnApi a{};
    a.size = sizeof a;
    a.service = &service;
    a.side = &side;
    a.world = &world;
    a.on_world_thread = &on_world_thread;
    a.post_world = &post_world;
    a.owner_create = &owner_create;
    return a;
}();
}  // namespace fake

// ============================================================================================= the service's other files
namespace kc {
const KilnApi* g_api = &fake::api;
KilnOwner g_owner = 1;
Engine E;
void logf(int, const char* fmt, ...) {
    if (!std::getenv("DEFVERSION_TEST_LOG")) return;
    char b[2048];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(b, sizeof b, fmt, ap);
    va_end(ap);
    std::printf("  log: %s\n", b);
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
bool guid_parse(const std::string& s, uint8_t out[16]) {  // the game's byte order (store.cpp), which the ids are hashed from
    unsigned d1, d2, d3, b[8];
    if (s.size() != 36 || std::sscanf(s.c_str(), "%8x-%4x-%4x-%2x%2x-%2x%2x%2x%2x%2x%2x", &d1, &d2, &d3, &b[0], &b[1], &b[2], &b[3],
                                      &b[4], &b[5], &b[6], &b[7]) != 11)
        return false;
    const uint32_t v1 = d1;
    const uint16_t v2 = static_cast<uint16_t>(d2), v3 = static_cast<uint16_t>(d3);
    std::memcpy(out, &v1, 4);
    std::memcpy(out + 4, &v2, 2);
    std::memcpy(out + 6, &v3, 2);
    for (int i = 0; i < 8; ++i) out[8 + i] = static_cast<uint8_t>(b[i]);
    return true;
}
std::string guid_text(const uint8_t*) { return "00000000-0000-0000-0000-000000000000"; }
bool rd(uintptr_t p, void* out, size_t n) {
    if (!p) return false;
    std::memcpy(out, reinterpret_cast<const void*>(p), n);
    return true;
}
void* near_alloc(uintptr_t, size_t n) { return std::calloc(1, n ? n : 1); }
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
size_t store_follow_stand_ins(uintptr_t, uintptr_t, uint8_t, const uint32_t*) { return 0; }
bool store_game_original(uintptr_t, uint8_t, uint8_t*) { return false; }
void set_kitbash_item(const uint8_t*) {}
size_t placeholder_clear_programs(KitbashOut*) { return 0; }
void Registry::add(Entry) {}
const Entry* Registry::get(uint32_t) const { return nullptr; }
bool registry_live_prepare_entry_identities(const registry::json&, std::string*) { return true; }
bool registry_live_initialize_entry(uint32_t, const Entry&, const std::string&, const registry::json&, std::string*, const Schema*) {
    return true;
}
// registry_entries.cpp's other back-ends (perks, buffs, drop tables), which these cases never add to
uint32_t (*g_registry_type_size)(const char*) = &type_size;
int64_t (*g_registry_field_offset)(const char*, const char*) = &field_offset;
void clones_registry_mark(const uint8_t*) {}
namespace gd {
uint32_t clones_forget_unbound(KilnOwner) { return 0; }
KilnResult clones_define(KilnOwner, uint32_t, const std::string&, bool, const std::string&, std::string*) { return KILN_ERR_UNAVAILABLE; }
}  // namespace gd
}  // namespace kc

// ============================================================================================= the cases =========
namespace {

int failures = 0;
void check(bool ok, const std::string& what) {
    std::printf("  %s %s\n", ok ? "ok  " : "FAIL", what.c_str());
    if (!ok) ++failures;
}

constexpr KilnOwner kPackA = 11, kModC = 13, kModD = 14, kModE = 15;

// What the slot says of an id: the version (OK), 0 when the id is no definition's (NOT_FOUND).
uint64_t ask(uint32_t id) {
    uint64_t v = 0xDEADBEEF;
    const KilnResult rc = kc::nc_definition_version_api(id, &v);
    if (rc == KILN_ERR_NOT_FOUND) return v == 0xDEADBEEF ? 0 : ~0ull;  // out untouched
    return rc == KILN_OK ? v : ~0ull;
}
uint64_t version() { return ask(0); }
// The version moved since `last` (and `last` becomes the current one).
bool moved(uint64_t& last) {
    const uint64_t now = version();
    const bool up = now > last;
    last = now;
    return up;
}
uint32_t id_of(const char* guid) {
    uint8_t g[16];
    kc::guid_parse(guid, g);
    return kc::fnv1a(g, 16);
}

std::string item(const char* guid, const char* name, const char* display) {
    return std::string(R"({"guid": ")") + guid + R"(", "name": ")" + name + R"(", "base": "Wood", "displayName": ")" + display + "\"}";
}
bool define(KilnOwner owner, const std::string& text, bool pack = false, const std::string& source = "") {
    std::string report;
    return kc::nc_define(owner, KILN_CONTENT_ITEMS, text, pack, source, &report) == KILN_OK;
}
// A data pack's "add" list (packs.cpp hands it to nc_pack_add).
bool add_pack(KilnOwner owner, const std::string& list) {
    kc::ApplyResult out;
    kc::nc_pack_add(owner, KILN_CONTENT_ITEMS, list, "content/items.json", &out);
    return out.errors.empty();
}

constexpr const char* kDefined = "22222222-0000-4000-8000-000000000001";  // NewContent.Define
constexpr const char* kPacked = "22222222-0000-4000-8000-000000000002";   // a data pack
constexpr const char* kAdded = "22222222-0000-4000-8000-000000000003";    // a registry add
constexpr const char* kThrown = "22222222-0000-4000-8000-000000000004";   // added by a pack that throws
constexpr const char* kRecipe = "22222222-0000-4000-8000-000000000005";
constexpr const char* kKept = "22222222-0000-4000-8000-000000000006";     // another mod's, set aside when its owner goes

void run() {
    kc::N.on = true;
    fake::owner_labels = {{kPackA, "mod a"}, {kModC, "mod c"}, {kModD, "mod d"}, {kModE, "mod c"}};

    // ---- arguments, and ids that are no definition
    check(kc::nc_definition_version_api(0, nullptr) == KILN_ERR_INVALID_ARGUMENT &&
              kc::nc_definition_version_api(id_of(kDefined), nullptr) == KILN_ERR_INVALID_ARGUMENT,
          "a null out pointer: INVALID_ARGUMENT (for 0 and for an id)");
    uint64_t last = version();
    check(last != 0 && last != ~0ull, "id 0: OK and the current version, before anything is defined");
    check(ask(0x12345678) == 0 && ask(id_of(kDefined)) == 0, "a game item's or unknown id: NOT_FOUND, out untouched");
    check(!moved(last), "asking changes nothing");

    // ---- the null item is in no list
    kc::define_null_item();
    moved(last);
    check(kc::g_unknown_id == kc::kNullItemId, "the null item is defined");
    check(ask(kc::kNullItemId) == 0, "the null item (in no list): NOT_FOUND");

    // ---- define(): a NewContent item
    check(define(kModC, item(kDefined, "Frost", "Frost Shard")), "define() adds an item");
    check(moved(last), "added: the version moves");
    check(ask(id_of(kDefined)) == last, "a define() item: OK with the current version, at once");
    check(define(kModC, item(kDefined, "Frost", "Frost Shard")) && !moved(last), "the same definition again: no new version");
    check(define(kModC, item(kDefined, "Frost", "Frost Splinter")) && moved(last), "redefined with a new name: the version moves");
    check(define(kModE, item(kDefined, "Frost", "Frost Splinter")) && !moved(last),
          "a new owner of the same mod (a reload) with the same definition: nothing the listing shows changed");

    // ---- a data pack's "add" list
    check(add_pack(kPackA, "[" + item(kPacked, "Ember", "Ember Shard") + "]"), "a data pack adds an item");
    check(moved(last), "added by a pack: the version moves");
    check(ask(id_of(kPacked)) == last, "a pack item: OK with the current version");

    // ---- a registry add (registry_entries.cpp's define, the body content_definition gives)
    const kc::registry::EntryRef ref{"items", "my-mod:frost_lance"};
    const kc::registry::json body = {{"guid", kAdded},
                                     {"name", "Kiln_Registry_items_222222220000400080000000000000003"},
                                     {"base", "Wood"},
                                     {"registryId", ref.id},
                                     {"registryKind", ref.registry},
                                     {"registryFields", kc::registry::json::object()},
                                     {"displayName", "Frost Lance"}};
    std::string why;
    check(kc::registry_entry_define_native(ref, body, &why), "a registry add defines its item" + (why.empty() ? "" : ": " + why));
    check(moved(last), "added through the registry: the version moves");
    check(ask(id_of(kAdded)) == last, "a registry add's item: OK with the current version");

    // ---- a recipe is no item
    {
        std::string report;
        const std::string recipe = std::string(R"({"guid": ")") + kRecipe + R"(", "name": "Rope2", "base": "Recipe_Rope", "inputs": ["Wood"], "outputs": ["Rope"]})";
        check(kc::nc_define(kModC, KILN_CONTENT_RECIPES, recipe, false, "", &report) == KILN_OK && moved(last), "a recipe is added: the version moves");
        check(ask(id_of(kRecipe)) == 0, "a recipe's id: NOT_FOUND (the slot answers for items)");
    }

    // ---- set aside, and adopted again
    check(kc::nc_undefine_owner(kModE) == 1 && moved(last), "undefine_owner: the version moves");
    check(ask(id_of(kDefined)) == last, "an item set aside still answers (the listing has it, orphaned)");
    check(define(kModD, item(kDefined, "Frost", "Frost Splinter")) && moved(last), "adopted by another mod (an orphan): the version moves");

    // ---- an owner that goes away (probe_owners, on the world's tick)
    check(define(kModC, item(kKept, "Kettle", "Kettle")) && moved(last), "another item");
    fake::gone.insert(kModC);
    kc::probe_owners(KILN_WORLD_SERVER);
    check(moved(last) && ask(id_of(kKept)) == last, "its mod went away: the version moves, the item still answers");

    // ---- another owner's label on the same definition (the listing shows it)
    check(define(kModD, item(kPacked, "Ember", "Ember Shard"), true, "content/items.json") && moved(last),
          "another pack takes the item over with the same definition: the version moves (owner, source)");

    // ---- a pack that no longer lists its item (nc_packs_begin / nc_packs_end, the packs' application)
    kc::nc_packs_begin();
    kc::nc_packs_end();
    check(moved(last), "an application without the pack's item: the version moves");
    check(ask(id_of(kPacked)) == last, "the item dropped by its pack still answers");

    // ---- a pack that throws: what it added comes off
    kc::nc_pack_mark(kPackA);
    check(add_pack(kPackA, "[" + item(kThrown, "Thorn", "Thorn") + "]") && moved(last), "a pack adds an item and then throws");
    check(kc::nc_pack_rollback(kPackA) == 1 && moved(last), "rolled back: the version moves");
    check(ask(id_of(kThrown)) == last, "the rolled back item is set aside, still answering");
    kc::nc_pack_unmark();

    // ---- a registry add refused after all: forgotten whole (no world had it)
    kc::registry_entry_forget_native(ref);
    check(moved(last), "a registry add forgotten: the version moves");
    check(ask(id_of(kAdded)) == 0, "an item taken out: NOT_FOUND");

    // ---- the listing and the slot agree
    {
        const auto listing = kc::json::parse(kc::nc_definitions_json());
        size_t items = 0, answered = 0;
        for (const auto& e : listing) {
            if (e.value("kind", "") != "item") continue;
            ++items;
            answered += ask(static_cast<uint32_t>(std::strtoul(e.value("id", "0x0").c_str() + 2, nullptr, 16))) == last;
        }
        check(items >= 3 && items == answered, "every item the listing has is a definition to the slot (" + std::to_string(answered) + "/" + std::to_string(items) + ")");
    }

    // ---- never waits for the store lock: a build step holds it for long
    {
        std::promise<void> held, release;
        std::thread builder([&] {
            std::lock_guard lock(kc::store_mutex());
            held.set_value();
            release.get_future().wait();
        });
        held.get_future().wait();
        auto asked = std::async(std::launch::async, [] { return std::make_pair(ask(0), ask(id_of(kDefined))); });
        const bool answered = asked.wait_for(std::chrono::seconds(10)) == std::future_status::ready;
        release.set_value();
        builder.join();
        const auto [all, one] = asked.get();
        check(answered && all == last && one == last, "answers while another thread holds the store lock");
    }
}

}  // namespace

int main() {
    run();
    if (failures) std::printf("defversion-test: %d check(s) FAILED\n", failures);
    else std::printf("defversion-test: all checks passed\n");
    return failures ? 1 : 0;
}

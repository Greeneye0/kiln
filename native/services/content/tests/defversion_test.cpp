// SPDX-License-Identifier: MIT
// kiln.content, host test: item_definition_version and item_definitions (since 1.0; kiln_content.h, definition_rows.h), what Kiln's item
// names ask to know whether an id is a new item, whether their copy of its definition is old, and for the new one. Over the real
// newcontent.cpp (definitions, their index, data packs' "add" lists, owners going away, the listing) and registry_entries.cpp
// (a registry add's define and forget), with no world (nothing is synced), a fake kiln API and owner labels:
//  - the version for 0; NOT_FOUND for a game item, an unknown id, a recipe's id and the null item; a null pointer refused
//  - a define() item, a registry add and a data pack's item answer with the version at once
//  - the version moves on every change: added, redefined, set aside (undefine_owner, an owner gone, a pack that dropped it),
//    adopted again, another owner's label, a pack rolled back, a registry add forgotten; not on the same definition again
//  - an item set aside still answers (the listing has it); one taken out answers NOT_FOUND
//  - an item that did not change keeps its version while others change; item_definitions gives only what changed
//  - the first build's base, icon and root base are a change of the item, the same ones again are none; a redefinition keeps them
//  - neither question waits for the store lock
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
void* near_alloc_between(uintptr_t target, uintptr_t, uintptr_t, size_t n) { return near_alloc(target, n); }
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
bool guard_on() { return true; }
bool guard_set(bool, std::string*) { return true; }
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
    const KilnResult rc = kc::nc_item_definition_version_api(id, &v);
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

// item_definitions as a reader calls it: the length first, then the text.
kc::json changed(uint32_t id, uint64_t since, uint64_t* now = nullptr) {
    uint64_t v = 0;
    size_t len = 0;
    if (kc::nc_item_definitions_api(id, since, nullptr, 0, &len, &v) != KILN_ERR_BUFFER_TOO_SMALL) return nullptr;
    std::string b(len + 1, 0);
    if (kc::nc_item_definitions_api(id, since, b.data(), b.size(), &len, &v) != KILN_OK) return nullptr;
    if (now) *now = v;
    return kc::json::parse(b.c_str(), nullptr, false);
}

constexpr const char* kOne = "33333333-0000-4000-8000-000000000001";
constexpr const char* kTwo = "33333333-0000-4000-8000-000000000002";

// Versions per item, and what item_definitions gives of a change.
void per_item() {
    std::string why;
    uint64_t v = 0;
    check(kc::nc_item_definitions_api(0, 0, nullptr, 0, nullptr, nullptr) == KILN_ERR_INVALID_ARGUMENT, "item_definitions: a null out_version is refused");
    check(kc::nc_item_definitions_api(0x12345678, 0, nullptr, 0, nullptr, &v) == KILN_ERR_NOT_FOUND, "item_definitions: a game item is NOT_FOUND");
    uint64_t all = version();
    define(kModD, R"({"guid": ")" + std::string(kOne) + R"(", "name": "One", "base": "Wood", "displayName": "One", "icon": "one.png",
        "texts": {"de": {"name": "Eins", "description": "Das \"erste\""}}})");
    const uint64_t one = ask(id_of(kOne));
    for (int i = 0; i < 3; ++i) define(kModD, item(kTwo, "Two", ("Two " + std::to_string(i)).c_str()));
    check(one > all && ask(id_of(kOne)) == one && ask(id_of(kTwo)) == version() && ask(id_of(kTwo)) > one,
          "an item that did not change keeps its version while another is added and redefined");
    auto rows = changed(0, all, &v);
    check(rows.size() == 2 && v == version() && rows[0]["guid"] == kOne && rows[1]["guid"] == kTwo && rows[1]["definition"]["displayName"] == "Two 2",
          "since a version: the two items changed after it, each once, as they are now");
    check(rows[0]["definition"]["texts"]["de"]["description"] == "Das \"erste\"" && rows[0]["iconFile"].is_string() && !rows[0].contains("baseGuid"),
          "a row has the definition's texts and its icon file, and no base before a world built it");
    {
        char small[8];
        size_t need = 0;
        uint64_t kept = 77;
        check(kc::nc_item_definitions_api(0, all, small, sizeof small, &need, &kept) == KILN_ERR_BUFFER_TOO_SMALL && kept == 77 && need > sizeof small,
              "a buffer too small: the length, and no version (a reader that kept it would never see the change)");
    }
    check(changed(0, version()).empty() && changed(id_of(kOne), one).empty() && changed(id_of(kOne), one - 1).size() == 1, "nothing newer: []");

    // a world builds item one (newcontent.cpp build_clone's fields, then the same call)
    const auto def = [] {
        std::lock_guard lock(kc::store_mutex());
        uint8_t g[16];
        kc::guid_parse(kOne, g);
        return kc::find_def(KILN_CONTENT_ITEMS, g);
    }();
    std::memset(def->base_guid, 0x11, 16);
    std::memset(def->icon_guid, 0x22, 16);
    const auto built = [&] { kc::g_rows.built(def.get(), def->id, kc::row_guid(def->base_guid), kc::row_guid(def->icon_guid)); };
    built();
    const uint64_t up = ask(id_of(kOne));
    check(up > one && changed(id_of(kOne), one)[0].contains("baseGuid"), "built: its base and icon are a change of the item");
    built();
    check(ask(id_of(kOne)) == up, "built the same again (another world): no change");
    define(kModD, item(kOne, "One", "One again"));
    rows = changed(id_of(kOne), up);
    check(rows.size() == 1 && rows[0]["definition"]["displayName"] == "One again" && rows[0].contains("baseGuid") && !rows[0].contains("iconFile"),
          "redefined over the same base: the new texts, with the last build's base until the next build");

    // an item taken out, and added again
    const kc::registry::EntryRef ref{"items", "my-mod:frost_lance"};
    const kc::registry::json body = {{"guid", kAdded}, {"name", "Again"}, {"base", "Wood"}, {"registryId", ref.id}, {"registryKind", ref.registry},
                                     {"registryFields", kc::registry::json::object()}, {"displayName", "Frost Lance"}};
    all = version();
    check(kc::registry_entry_define_native(ref, body, &why) && ask(id_of(kAdded)) == version() && changed(0, all).size() == 1, "an item taken out comes back: one row");
    all = version();
    kc::registry_entry_forget_native(ref);
    rows = changed(0, all);
    check(rows.size() == 1 && rows[0].value("gone", false) && rows[0]["version"] == version(), "taken out: a reader of everything is told");

    // two definitions with one id (a hash collision): the later answers, the other one when that goes
    kc::defrows::Rows r;
    const auto text = [](const char* t) { return std::make_shared<const std::string>(t); };
    int a = 0, b = 0;
    std::vector<kc::defrows::RowPtr> out;
    r.put(&a, 7, text("a"), "Wood", {}, {});
    r.put(&b, 7, text("b"), "Wood", {}, {});
    r.put(&a, 7, text("a2"), "Wood", {}, {});
    check(r.changed(7, 0, &out, &v) && out.size() == 1 && *out[0]->text == "b" && r.version(0, &all) && v == all, "one id, two definitions: the later one answers");
    out.clear();
    r.built(&a, 7, {1}, {1});
    check(r.changed(0, 0, &out, &v) && !out.empty() && *out.back()->text == "b" && r.version(7, &all) && v == all, "... also after a world built the other one");
    r.remove(&b, 7);
    out.clear();
    check(r.changed(7, v, &out, &v) && out.size() == 1 && *out[0]->text == "a2", "... and the other once that is taken out");
    r.remove(&a, 7);
    check(!r.version(7, &v) && r.changed(0, 0, &(out = {}), &v) && out.size() == 1 && out[0]->gone, "... and none after both");
}

void run() {
    kc::N.on = true;
    fake::owner_labels = {{kPackA, "mod a"}, {kModC, "mod c"}, {kModD, "mod d"}, {kModE, "mod c"}};

    // ---- arguments, and ids that are no definition
    check(kc::nc_item_definition_version_api(0, nullptr) == KILN_ERR_INVALID_ARGUMENT &&
              kc::nc_item_definition_version_api(id_of(kDefined), nullptr) == KILN_ERR_INVALID_ARGUMENT,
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
        size_t items = 0, answered = 0, same = 0;
        const auto rows = changed(0, 0);
        for (const auto& e : listing) {
            if (e.value("kind", "") != "item") continue;
            ++items;
            const uint64_t v = ask(static_cast<uint32_t>(std::strtoul(e.value("id", "0x0").c_str() + 2, nullptr, 16)));
            answered += v && v <= last;
            for (const auto& r : rows)
                if (r["id"] == e["id"] && !r.contains("gone"))
                    same += r["guid"] == e["guid"] && r["version"] == v && r["definition"].value("displayName", "") == e["definition"].value("displayName", "") &&
                            r["definition"].value("registryId", "") == e["definition"].value("registryId", "") &&
                            r["name"] == e["name"] && r["mod"] == e["mod"];
        }
        check(same == items, "item_definitions(0, 0) has each of them once, with the listing's GUID, names, mod and registry id");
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
        auto asked = std::async(std::launch::async, [] {
            const auto one = ask(id_of(kDefined));
            return std::make_pair(ask(0), changed(id_of(kDefined), 0).size() == 1 && !changed(0, 0).empty() ? one : 0);
        });
        const uint64_t was = ask(id_of(kDefined));
        const bool answered = asked.wait_for(std::chrono::seconds(10)) == std::future_status::ready;
        release.set_value();
        builder.join();
        const auto [all, one] = asked.get();
        check(answered && all == last && one && one == was, "both answer while another thread holds the store lock");
    }

    per_item();
}

}  // namespace

int main() {
    run();
    if (failures) std::printf("defversion-test: %d check(s) FAILED\n", failures);
    else std::printf("defversion-test: all checks passed\n");
    return failures ? 1 : 0;
}

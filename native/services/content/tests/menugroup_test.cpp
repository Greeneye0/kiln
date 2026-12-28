// SPDX-License-Identifier: MIT
// kiln.content, since 0.2.0-dev.30.5: a recipe definition's "menuGroup" (a tab of a crafting menu the game has, "0x<workshop>/<tab GUID>[/<list
// GUID>]", parse_menu_group) and "trackCrafted" (the game's "crafted once" completion query on the recipe's own id, crafted_query), on the host:
// newcontent.cpp over the fakes of itemfind_test.cpp, with the game's reflection of keen::KnowledgeQueryData and its enums (client 26430625)
// and an Alchemist menu for the registration order of new recipes (#356). Since 0.2.0-dev.33.23: kiln.craftmenu's tabs and
// subcategories (cm_plan, cm_build, cm_tabs) in a menu laid out as the game's keen::FbUiCraftingRecipeCollection. Since 0.2.0-dev.33.31:
// a workshop's recipe list a mod has made longer (recipe_list.h), through newcontent.cpp's list functions and its hidden recipes.
// Since 0.2.0-dev.33.41: the picture of a mod's own workshop (the game's list of workshop records, content/WorkshopAll).
#include <windows.h>
#include <sys/wait.h>
#include <unistd.h>

#include <array>
#include <cstdarg>
#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <functional>
#include <map>
#include <set>
#include <mutex>
#include <string>
#include <unordered_map>
#include <vector>

// What newcontent.cpp takes from <windows.h> and <intrin.h> beyond host/windows.h. libstdc++ already defines __try as
// `try` (bits/exception_defines.h), so an SEH guard reads as try / catch (...) here.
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
#include "moved_lists.h"  // the recipe id list moved into near memory, noted for its header
#include "near_real.h"

// ============================================================================================= the fake game =====
namespace fake {
// One Alchemist tab, one vanilla list. Keep the copy within reach of its self-relative header.
struct Array {
    int32_t offset;
    uint32_t count;
    void point_to(const void* data, uint32_t n) {
        offset = static_cast<int32_t>(reinterpret_cast<intptr_t>(data) - reinterpret_cast<intptr_t>(this));
        count = n;
    }
};
struct Menu {
    Array workshops, trees, tabs;
    uint32_t alchemist = 0xc86873f9;
    struct { uint8_t fields[0x30]; Array sets; } tab;
    struct { uint8_t fields[0x20]; Array entries; } set;
    uint32_t original[2] = {902, 901};
    uint32_t copy[64];
} menu{};
// The menu's configuration as a view reads it: the resource ends where the near memory the fake hands out (copy) starts
constexpr size_t kMenuBytes = offsetof(Menu, copy);
// A tab Kiln copied (kiln.craftmenu, a station's own menu): its subcategory in near memory outside the configuration, and the
// near memory menu_sync's list for it takes
decltype(Menu::set) kiln_set{};
uint32_t kiln_copy[64];
// kiln.craftmenu's tree (cm_build): a configuration whose collection lists one workshop of two tabs, one subcategory of one recipe
// each, and the menu's limits after the collection's two headers. The near memory Kiln copies the tree into (cm_arena) lies outside it.
struct CmConfig {
    Array workshops, trees;  // the collection (menu_ws 0)
    uint32_t max_groups = 8, max_sets = 8;
    uint32_t workshop = 0xbddd74e6;
    Array tree;  // the workshop's tabs
    struct Tab { uint8_t fields[0x30]; Array sets; } tabs[2];
    struct Set { uint8_t fields[0x20]; Array recipes; } sets[2];
    uint32_t ids[2] = {701, 702};
} cm{};
static_assert(sizeof(CmConfig::Tab) == 0x38 && sizeof(CmConfig::Set) == 0x28, "the game's tab and subcategory strides");
alignas(16) uint8_t cm_arena[4096];
uint8_t* cm_next = nullptr;  // set: near_alloc hands out cm_arena
// kiln.craftmenu: a menu laid out as keen::FbUiCraftingRecipeCollection is (the reflection below): the player's own menu (one tab)
// and an Alchemist's (two tabs: two lists, one list). Kiln's copies go into `arena` (near_alloc) so that every header reaches.
struct Craft {
    Array workshops, trees;
    uint32_t max_groups = 4, max_sets = 4;  // +0x10 / +0x14
    uint32_t ws[2] = {0, 0xc86873f9};
    Array tree[2];
    struct Tab {
        uint8_t id[16], icon[16], label[16];
        Array sets;
    } tabs[3];
    struct Set {
        uint8_t label[16], id[16];
        Array entries;
    } sets[4];
    uint32_t entries[4] = {501, 502, 503, 504};
    alignas(16) uint8_t arena[1 << 16];
    size_t used = 0;
};
static_assert(sizeof(Craft::Tab) == 0x38 && sizeof(Craft::Set) == 0x28, "the game's tab and list sizes");
Craft craft{};
size_t writes = 0;                 // header writes (write_batch)
std::vector<uint32_t> own_listed;  // what the last own_publish was asked to list in stations' own menus

bool client = true;              // side()
bool early_test = false;         // <kiln>/data/content/early-test
bool no_unknown = false;         // <kiln>/data/content/no-unknown-items
uintptr_t server_world = 0;      // the session's live server world (0: this game joined someone else's server)
uintptr_t client_world = 0;      // the session's live client world (0: still loading)
bool enter_during_install = false;  // raw_detour calls the new link before it returns (a job thread on the fresh detour)
bool refuse_checked = false;     // mid2_checked: a thread could not be checked
std::vector<std::string> installs;  // raw links' labels, in order
std::vector<std::string> checked;   // mid2_checked calls on the lookup: "placed" or "refused"
bool placed = false;             // the lookup has a physical detour that the checked installer wrote
int unchecked_patches = 0;       // raw links that wrote the lookup's detour themselves (the plain installer)
KilnHandle placer = 0;           // the checked placer's mid link on the lookup
bool placer_revoked = false;
std::vector<std::string> lines;     // kiln.log
// recipe_lists(): RecipeFinishLoading's code, the recipe map's size, a world, and writes through the store
uint8_t recipe_code[768];
uint32_t recipe_rows = 0;
uintptr_t active = 0;
uintptr_t workshop_reg = 0;  // workshop::WorkshopRegistry of the client world
bool store_writes = false;
KilnHandle next_handle = 1;

constexpr uint32_t kKnown = 0x11112222;  // an item of the registry
uint8_t known_item[64];
std::unordered_map<uint32_t, uintptr_t> registry = {{kKnown, reinterpret_cast<uintptr_t>(known_item)}};
constexpr uintptr_t kReg = 0x5000, kReg2 = 0x6000;  // two client worlds' item registries

using Find = uintptr_t (*)(uint32_t, uintptr_t);
// The game's ItemRegistryFind, and its entry: once hooked, the entry leads to the chain (the hook), whose
// continuation is the real function.
uintptr_t real_find(uint32_t id, uintptr_t) {
    const auto it = registry.find(id);
    return it == registry.end() ? 0 : it->second;
}
Find detour = nullptr;
uintptr_t entry(uint32_t id, uintptr_t reg) { return detour ? detour(id, reg) : real_find(id, reg); }
// RegisterSingleton and ItemRegistryUpdate (distinct addresses; never called here)
uintptr_t other_fn(uintptr_t, uintptr_t, uintptr_t, uintptr_t) { return 0; }
uintptr_t other_fn2(uintptr_t, uintptr_t, uintptr_t, uintptr_t) { return 1; }
uintptr_t entered = 0;  // what the link answered when entered inside raw_detour

KilnResult KILN_CALL raw_detour(KilnOwner, uintptr_t target, const KilnHookOrder* o, void* fn, void** original, KilnHandle* out) {
    installs.emplace_back(o && o->label.ptr ? std::string(o->label.ptr, o->label.len) : "?");
    if (target == reinterpret_cast<uintptr_t>(&entry)) {
        if (!placed && !detour) ++unchecked_patches;      // the first link on the target writes its detour
        *original = reinterpret_cast<void*>(&real_find);  // the continuation is published first, as kiln.hooks does
        detour = reinterpret_cast<Find>(fn);              // from here the link is reachable
        if (enter_during_install) entered = detour(kKnown, kReg);
    } else {
        *original = reinterpret_cast<void*>(&other_fn);
    }
    *out = next_handle++;
    return KILN_OK;
}
// The checked mid installation: places the target's detour, or refuses before writing anything.
KilnResult KILN_CALL mid2_checked(KilnOwner, uintptr_t target, const KilnHookOrder*, KilnMidFn, void*, KilnHandle* out, uint32_t* unchecked) {
    if (target == reinterpret_cast<uintptr_t>(&entry)) checked.emplace_back(refuse_checked ? "refused" : "placed");
    if (refuse_checked) {
        if (unchecked) *unchecked = 1;
        return KILN_HOOKS_ERR_UNCHECKED;
    }
    if (target == reinterpret_cast<uintptr_t>(&entry)) placed = true, placer = next_handle;
    *out = next_handle++;
    return KILN_OK;
}
KilnResult KILN_CALL revoke(KilnHandle h) {
    if (h && h == placer) placer_revoked = true;
    return KILN_OK;
}
uintptr_t KILN_CALL caller(KilnHandle) { return 0; }

KilnHooksApi hooks = [] {
    KilnHooksApi h{};
    h.header.size = sizeof h;
    h.header.version = 2;
    h.raw_detour = &raw_detour;
    h.mid2_checked = &mid2_checked;
    h.revoke = &revoke;
    h.caller = &caller;
    return h;
}();

const void* KILN_CALL service(KilnStr name, uint32_t) {
    return std::string(name.ptr, name.len) == KILN_HOOKS_SERVICE ? &hooks : nullptr;
}
KilnResult KILN_CALL symbol(KilnStr name, uintptr_t* out) {
    const std::string n(name.ptr, name.len);
    *out = n == "content/ItemRegistryFind"     ? reinterpret_cast<uintptr_t>(&entry)
           : n == "RegisterSingleton"          ? reinterpret_cast<uintptr_t>(&other_fn)
           : n == "content/ItemRegistryUpdate" ? reinterpret_cast<uintptr_t>(&other_fn2)
           : n == "content/RecipeFinishLoading" ? reinterpret_cast<uintptr_t>(recipe_code)
                                               : 0;
    return *out ? KILN_OK : KILN_ERR_NOT_FOUND;
}
KilnResult KILN_CALL constant(KilnStr name, int64_t* out) {
    const std::string n(name.ptr, name.len);
    *out = n == "world.storage" ? 0x10 : n == "storage.kind" ? 0x8 : 0;
    return KILN_OK;
}
uint32_t KILN_CALL side() { return client ? KILN_SIDE_CLIENT : KILN_SIDE_SERVER; }
uintptr_t KILN_CALL world(uint32_t kind) { return kind == KILN_WORLD_SERVER ? server_world : kind == KILN_WORLD_CLIENT ? client_world : 0; }
bool KILN_CALL on_world_thread(uint32_t) { return false; }
KilnResult KILN_CALL session(KilnSessionInfo* s) {
    const uint32_t size = s->size;
    std::memset(s, 0, size);
    s->size = size;
    s->side = side();
    s->worlds[KILN_WORLD_SERVER] = server_world;
    s->worlds[KILN_WORLD_CLIENT] = client_world;
    s->sessions[KILN_WORLD_SERVER] = server_world ? 1 : 0;
    return KILN_OK;
}

void KILN_CALL api_log(KilnOwner owner, int32_t, KilnStr text) {  // a line under an owner's name (kiln.craftmenu's refusals)
    lines.push_back("[owner " + std::to_string(owner) + "] " + std::string(text.ptr, text.len));
}

uintptr_t KILN_CALL singleton(uintptr_t, KilnStr name) {
    return std::string(name.ptr, name.len) == "workshop::WorkshopRegistry" ? workshop_reg : 0;
}

KilnApi api = [] {
    KilnApi a{};
    a.size = sizeof a;
    a.log = &api_log;
    a.service = &service;
    a.symbol = &symbol;
    a.owner_create = [](KilnStr) -> KilnOwner { return 9; };
    a.constant = &constant;
    a.side = &side;
    a.world = &world;
    a.singleton = &singleton;
    a.on_world_thread = &on_world_thread;
    a.session = &session;
    return a;
}();

bool has(const std::vector<std::string>& v, const std::string& s) {
    for (const auto& x : v)
        if (x == s) return true;
    return false;
}
bool logged(const std::string& part) {
    for (const auto& l : lines)
        if (l.find(part) != std::string::npos) return true;
    return false;
}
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
    if (std::getenv("ITEMFIND_TEST_LOG")) std::printf("  log: %s\n", b);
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
fake::RealNear* g_near_real = nullptr;  // set where a test is about where memory lands: the real allocator
void* near_alloc(uintptr_t anchor, size_t n) {
    if (g_near_real) return g_near_real->alloc(anchor, n);
    if (fake::cm_next) {
        uint8_t* p = fake::cm_arena + ((fake::cm_next - fake::cm_arena + 15) & ~size_t(15));
        if (n > sizeof fake::cm_arena - static_cast<size_t>(p - fake::cm_arena)) return nullptr;
        fake::cm_next = p + n;
        return p;
    }
    if (anchor == reinterpret_cast<uintptr_t>(&fake::menu.set.entries))
        return n <= sizeof fake::menu.copy ? fake::menu.copy : nullptr;
    if (anchor == reinterpret_cast<uintptr_t>(&fake::kiln_set.entries)) return n <= sizeof fake::kiln_copy ? fake::kiln_copy : nullptr;
    auto& c = fake::craft;
    if (anchor >= reinterpret_cast<uintptr_t>(&c) && anchor < reinterpret_cast<uintptr_t>(&c + 1)) {
        const size_t at = (c.used + 15) & ~size_t(15);
        if (at + n > sizeof c.arena) return nullptr;
        c.used = at + n;
        std::memset(c.arena + at, 0, n);
        return c.arena + at;
    }
    return std::calloc(1, n ? n : 1);
}
void* near_alloc_between(uintptr_t target, uintptr_t lo, uintptr_t hi, size_t n) {
    return g_near_real ? g_near_real->between(target, lo, hi, n) : near_alloc(target, n);
}
size_t write_batch(std::vector<Write>& writes, uintptr_t*) {
    for (const Write& w : writes) std::memcpy(reinterpret_cast<void*>(w.addr), w.bytes, w.n);
    fake::writes += writes.size();
    return writes.size();
}
namespace ml {
uint64_t version() { return 0; }
std::vector<Effective> effective() { return {}; }
// A station with a menu of its own: the recipes its menu would list, in their order; the menu can't be made here, so they fall back to the
// vanilla menu.
OwnResult own_publish(uintptr_t, const std::vector<OwnWorkshop>& menus, const Geometry&, MenuIo&, OwnState&) {
    fake::own_listed.clear();
    for (const OwnWorkshop& m : menus)
        for (const auto& p : m.places) fake::own_listed.push_back(p.id);
    return {};
}
}  // namespace ml
void StoreMutex::lock() { m_.lock(); }
void StoreMutex::unlock() { m_.unlock(); }
bool StoreMutex::try_lock() { return m_.try_lock(); }
StoreMutex g_store;
StoreMutex& store_mutex() { return g_store; }
PhaseTimer::PhaseTimer(Phase) {}
PhaseTimer::~PhaseTimer() {}
std::string owner_label(KilnOwner o) { return o == 1 ? "kiln" : o == 11 ? "pack test-pack" : "mod test-items"; }
std::string g_data_dir = "D:\\kiln\\data";  // recipe_record() points it at a scratch folder
std::string data_dir() { return g_data_dir; }
bool path_exists(const std::string& p) {
    return (fake::early_test && p == "D:\\kiln\\data\\content\\early-test") ||
           (fake::no_unknown && p == "D:\\kiln\\data\\content\\no-unknown-items");
}
const std::string& current_pack_dir() {
    static const std::string none;
    return none;
}
uintptr_t active_world() { return fake::active; }
uint32_t active_kind() { return KILN_WORLD_CLIENT; }
// Reached from newcontent.cpp's other paths (the clone builder, recipes, loot, the store); never called by these cases.
DropLayout DL;
void boot_late_check() {}
void barber_sync(const std::vector<BarberItem>&) {}
bool build_schema(const char*, const std::vector<std::string>&, Schema*, std::string*) { return false; }
int64_t field_offset(const char* type, const char* field) {
    const std::string t(type), g(field);  // the crafting menu's, as on client 27234833 (docs/re/game-ui.md)
    if (t == "keen::FbUiCraftingRecipeCollection") return g == "maxRecipeGroupCount" ? 0x10 : g == "maxRecipeSetCount" ? 0x14 : -1;
    if (t == "keen::FbUiCraftingRecipeGroup") return g == "groupId" ? 0 : g == "label" ? 0x20 : -1;
    if (t == "keen::FbUiCraftingRecipeSet") return g == "label" ? 0 : g == "recipeSetId" ? 0x10 : -1;
    if (t == "keen::WorkshopResource") {
        if (g == "isNpc") return 0;
        if (g == "ignoreInJournalUi") return 1;
        if (g == "workshopGuid") return 4;
        if (g == "workshopId") return 0x14;
        if (g == "name") return 0x18;
        if (g == "item") return 0x1c;
        if (g == "itemRef") return 0x20;
        return -1;
    }
    if (t != "keen::KnowledgeQueryData") return -1;
    const std::string f(field);  // the game's reflection, client 26430625
    return f == "knowledgeOrQueryId" ? 0 : f == "compareValue" ? 4 : f == "compareOperator" ? 8 : f == "type" ? 9 : f == "isExplicitPlayerKnowledgeQuery" ? 10 : -1;
}
uint32_t type_size(const char* type) {
    const std::string t(type);
    return t == "keen::FbUiCraftingRecipeGroup" ? 0x38
         : t == "keen::FbUiCraftingRecipeSet"   ? 0x28
         : t == "keen::WorkshopResource"        ? 0x38
         : t == "keen::ItemReference"           ? 16
                                                : 0;
}
bool enum_values(const char* type, std::vector<std::pair<std::string, int64_t>>* out) {
    const std::string t(type);
    if (t == "keen::CompareOperator") *out = {{"GreaterThan", 0}, {"LessThan", 1}, {"Equals", 2}};
    else if (t == "keen::KnowledgeQueryDataType") *out = {{"Extern", 0}, {"SimpleBool", 1}, {"SimpleCount", 2}, {"SimpleFlag", 3}};
    else return false;
    return true;
}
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
uint32_t map_count(uintptr_t) { return fake::recipe_rows; }
bool map_read(uintptr_t, std::vector<uint32_t>*, std::vector<uint64_t>*) { return false; }
std::string near_alloc_report() { return "-"; }
std::string read_blob_string(uintptr_t) { return ""; }
uint64_t next_code_seq() { return 1; }
bool store_put(KilnOwner, uint64_t, uint32_t, uint32_t, int32_t, int32_t, uintptr_t at, uint8_t n, const uint8_t* bytes, const std::string&) {
    if (!fake::store_writes) return false;
    std::memcpy(reinterpret_cast<void*>(at), bytes, n);
    return true;
}
bool store_effective(uintptr_t at, uint8_t n, uint8_t* out) {
    std::memcpy(out, reinterpret_cast<const void*>(at), n);
    return true;
}
void set_owner_label(KilnOwner, const std::string&) {}
bool store_drop(KilnOwner, uintptr_t) { return false; }
bool store_original(uintptr_t, uint8_t, uint8_t*) { return false; }
void store_originals(uintptr_t, size_t, uint8_t*) {}
size_t store_flush(std::string*) { return 0; }
// newcontent's drop copies and item clones follow a replayed package's stand-ins (store.cpp; G6's hook, and G6b's drop-appends one
// keeps its drop back-end in this link): none here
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

void menu_groups() {
    std::printf("== menuGroup\n");
    uint32_t w = 0;
    uint8_t g[16] = {}, s[16] = {};
    check(kc::parse_menu_group("0xbddd74e6/8c91ca52-be38-468c-ae74-bc6a5ffab28e", &w, g, s), "the Carpenter's Essentials tab parses");
    uint8_t want[16];
    kc::guid_parse("8c91ca52-be38-468c-ae74-bc6a5ffab28e", want);
    static const uint8_t zero[16] = {};
    check(w == 0xbddd74e6 && !std::memcmp(g, want, 16) && !std::memcmp(s, zero, 16), "workshop, tab and the first list");
    check(kc::parse_menu_group("0x0/8c91ca52-be38-468c-ae74-bc6a5ffab28e/51be23a7-616d-4158-96ed-815a47e1d507", &w, g, s) && w == 0, "the player's own menu, a list of a tab");
    kc::guid_parse("51be23a7-616d-4158-96ed-815a47e1d507", want);
    check(!std::memcmp(s, want, 16), "the list's GUID");
    for (const char* bad : {"", "0xbddd74e6", "bddd74e6/8c91ca52-be38-468c-ae74-bc6a5ffab28e", "0x/8c91ca52-be38-468c-ae74-bc6a5ffab28e",
                            "0x1bddd74e6/8c91ca52-be38-468c-ae74-bc6a5ffab28e", "0xbddd74eg/8c91ca52-be38-468c-ae74-bc6a5ffab28e",
                            "0xbddd74e6/00000000-0000-0000-0000-000000000000", "0xbddd74e6/8c91ca52-be38-468c-ae74-bc6a5ffab28e/x",
                            "0xbddd74e6/8c91ca52"})
        check(!kc::parse_menu_group(bad, &w, g, s), std::string("refused: \"") + bad + "\"");
}

// #356: read the actual entries array that menu_sync publishes, including the game's ids, and what a station's own menu is asked to list.
void menu_order() {
    std::printf("== crafting menu order (#356)\n");
    auto& menu = fake::menu;
    menu.workshops.point_to(&menu.alchemist, 1);
    menu.trees.point_to(&menu.tabs, 1);
    menu.tabs.point_to(&menu.tab, 1);
    menu.tab.sets.point_to(&menu.set, 1);
    menu.set.entries.point_to(menu.original, 2);
    const uintptr_t cfg = reinterpret_cast<uintptr_t>(&menu), app = reinterpret_cast<uintptr_t>(&cfg);
    struct Restore {  // the engine state and Kiln's subcategory list as the other cases had them, on every way out
        uintptr_t was_ui_app = kc::N.ui_app;
        bool was_on = kc::N.on, was_menu = kc::N.menu;
        ~Restore() {
            kc::N.ui_app = was_ui_app, kc::N.on = was_on, kc::N.menu = was_menu;
            kc::g_cm_recipes.clear();
        }
    } restore;
    kc::N.ui_app = reinterpret_cast<uintptr_t>(&app);
    kc::N.on = kc::N.menu = true;
    uint8_t registry[0x80]{}, info[0x80]{};
    std::memcpy(info + kc::L.r_wid, &menu.alchemist, 4);
    const uintptr_t recipe_info = reinterpret_cast<uintptr_t>(info);
    kc::WorldState ws;
    ws.ireg = ws.rreg = reinterpret_cast<uintptr_t>(registry);

    // A pack's add list followed by 26 registrations through the native entry used by C#. Every fourth recipe is crafted at a station of
    // a mod's own that takes the Alchemist's tabs: its own menu lists it, or the Alchemist's list when that menu can't be made (here).
    const auto own = [](unsigned i) { return i % 4 == 1; };
    const auto guid_of = [](unsigned i) {
        char guid[37];
        std::snprintf(guid, sizeof guid, "12345678-0000-4000-8000-%012x", (i * 17) % 31);
        return std::string(guid);
    };
    const auto definition = [&](unsigned i, const std::string& name) {
        kc::json j = {{"guid", guid_of(i)}, {"name", name}, {"station", "0xc86873f9"}, {"inputs", {"Wood"}}, {"outputs", {"Scroll"}}};
        if (own(i)) {
            j["station"] = "workshop:abcde000-0000-4000-8000-000000000001";
            j["menu"] = "0xc86873f9";
        }
        return j;
    };
    std::vector<uint32_t> ids;
    for (unsigned i = 0; i <= 30; ++i) {
        uint8_t bytes[16];
        kc::guid_parse(guid_of(i), bytes);
        ids.push_back(kc::fnv1a(bytes, 16));
    }
    kc::json pack = kc::json::array();
    for (unsigned i = 0; i < 4; ++i) pack.push_back(definition(i, "Scroll_" + std::to_string(i)));
    kc::ApplyResult result;
    kc::nc_pack_add(11, KILN_CONTENT_RECIPES, pack.dump(), "content/recipes.json", &result);
    check(result.applied == 4 && result.errors.empty(), "registered the pack's recipes");
    for (unsigned i = 4; i < 30; ++i) {
        std::string report;
        if (kc::nc_define(9, KILN_CONTENT_RECIPES, definition(i, "Scroll_" + std::to_string(i)).dump(), false, "", &report) != KILN_OK) {
            check(false, report);
            return;
        }
    }
    kc::g_cm_recipes.insert(ids[2]);  // Ui.Crafting already lists this one
    for (unsigned i = 0; i < 30; ++i) ws.listed[ids[i]] = recipe_info;
    ws.listed.erase(ids[1]);
    {
        std::vector<uint32_t> hashed, registered;
        for (const auto& [id, at] : ws.listed) hashed.push_back(id);
        for (uint32_t id : ids)
            if (ws.listed.count(id)) registered.push_back(id);
        check(hashed != registered, "the listed map's own order is not registration order (else this case proves nothing)");
    }
    const auto vanilla = [&] {
        std::vector<uint32_t> expected = {902, 901};
        for (uint32_t id : ids)
            if (ws.listed.count(id) && id != ids[2]) expected.push_back(id);
        const auto entries = kc::blob_at(reinterpret_cast<uintptr_t>(&menu.set.entries));
        return entries.count == expected.size() && entries.data &&
               !std::memcmp(reinterpret_cast<const void*>(entries.data), expected.data(), expected.size() * sizeof(uint32_t));
    };
    const auto own_menu = [&] {
        std::vector<uint32_t> expected;
        for (unsigned i = 0; i < ids.size(); ++i)
            if (own(i) && ws.listed.count(ids[i])) expected.push_back(ids[i]);
        return fake::own_listed == expected;
    };
    const auto view_reads = [&](const void* header) {
        return moved_lists::view_reads(cfg, fake::kMenuBytes, reinterpret_cast<uintptr_t>(header), 4);
    };
    {
        const moved_lists::Recording moved;
        kc::menu_sync(ws);
        check(view_reads(&menu.set.entries), "the subcategory's new id list is noted for the configuration (a view of it reads the list)");
    }
    check(vanilla(), "vanilla ids, then pack and code recipes in registration order (station fallbacks in their places), skipping unlisted "
                     "and Ui.Crafting recipes");
    check(own_menu(), "a station's own menu is asked for its recipes in registration order");
    ws.listed[ids[1]] = recipe_info;
    kc::menu_sync(ws);
    check(vanilla(), "a re-listed recipe falling back to the vanilla menu returns to its registration place");
    check(own_menu(), "... and to its place in its station's own menu");
    // the same state once more, after a rehash that changes the map's order: nothing rewritten, nothing moved
    const size_t writes = fake::writes;
    ws.listed.rehash(ws.listed.bucket_count() * 8);
    kc::g_menu_done = 0;
    kc::menu_sync(ws);
    check(vanilla() && fake::writes == writes, "running again (the listed map rehashed) rewrites nothing and moves nothing");
    // a new version of a recipe (as a reload registers it again) keeps its place; a recipe first registered later goes last
    std::string report;
    const bool redefined = kc::nc_define(9, KILN_CONTENT_RECIPES, definition(6, "Scroll_6_v2").dump(), false, "", &report) == KILN_OK &&
                           report.find("\"redefined\"") != std::string::npos;
    check(redefined, redefined ? "Scroll_6 registered again with a change: redefined" : "Scroll_6 registered again: " + report);
    const bool later = kc::nc_define(9, KILN_CONTENT_RECIPES, definition(30, "Scroll_30").dump(), false, "", &report) == KILN_OK;
    check(later, later ? "Scroll_30 registered after the others" : "Scroll_30: " + report);
    ws.listed[ids[30]] = recipe_info;
    kc::menu_sync(ws);
    check(vanilla(), "a redefined recipe keeps its place; one registered later goes after the others");
    ws.listed.clear();
    kc::menu_sync(ws);
    check(kc::blob_at(reinterpret_cast<uintptr_t>(&menu.set.entries)).data == reinterpret_cast<uintptr_t>(menu.original),
          "removing all recipes restores the game's original list");
    // A tab Kiln copied (kiln.craftmenu's subcategories, a station's own menu): the subcategory's header lies in that copy, in near
    // memory outside the configuration. The id list menu_sync makes there is noted with the menu collection's header, through which a
    // view of the configuration reaches it (noted with its own header, outside the configuration, a view refused it)
    {
        kc::cm_reset_placements();  // as cm_build leaves the placements before it points a tree at its copy
        fake::kiln_set = menu.set;
        fake::kiln_set.entries.point_to(menu.original, 2);
        menu.tab.sets.point_to(&fake::kiln_set, 1);
        ws.listed[ids[0]] = recipe_info;
        {
            const moved_lists::Recording moved;
            kc::menu_sync(ws);
            const auto in_copy = kc::blob_at(reinterpret_cast<uintptr_t>(&fake::kiln_set.entries));
            check(in_copy.count == 3 && in_copy.data == reinterpret_cast<uintptr_t>(fake::kiln_copy), "a recipe placed in Kiln's copy of a tab");
            check(view_reads(&fake::kiln_set.entries), "... its id list is noted for the configuration (a view of it reads the list)");
        }
        kc::cm_reset_placements();
        menu.tab.sets.point_to(&menu.set, 1);
        ws.listed.clear();
    }
}

// kiln.craftmenu (cm_build): Kiln's copy of a workshop's tabs (a subcategory added to a tab of the game's, a tab of its own) and a
// station's own menus (own_publish's blocks, through OwnIo) lie in near memory, nested: each list is noted with the menu collection's
// header, inside the configuration, so a view of the configuration reads every list of the menu the game shows
void craft_menu_tree() {
    std::printf("== crafting menu tree (views)\n");
    auto& cm = fake::cm;
    cm.workshops.point_to(&cm.workshop, 1);
    cm.trees.point_to(&cm.tree, 1);
    cm.tree.point_to(cm.tabs, 2);
    for (int i = 0; i < 2; ++i) cm.tabs[i].sets.point_to(&cm.sets[i], 1), cm.sets[i].recipes.point_to(&cm.ids[i], 1);
    const uintptr_t cfg = reinterpret_cast<uintptr_t>(&cm);
    const auto view_reads = [&](uintptr_t header, size_t element) { return moved_lists::view_reads(cfg, sizeof cm, header, element); };
    kc::cm_layout();  // once per process: the reflection's layout, then this configuration's (the fakes have no reflection of it)
    struct Restore {
        kc::CmLayout layout = kc::CL;  // the reflection's layout, put back for the tests after this one (craft_tabs reads its tree with it)
        ~Restore() {
            kc::CL = layout;
            fake::cm_next = nullptr;
            kc::g_cm_adds.clear(), kc::g_cm_trees.clear();
            kc::g_cm_headers.clear(), kc::g_cm_groups.clear(), kc::g_cm_recipes.clear();
        }
    } restore;
    fake::cm_next = fake::cm_arena;
    kc::CL.ok = true;
    kc::CL.max_groups = offsetof(fake::CmConfig, max_groups), kc::CL.max_sets = offsetof(fake::CmConfig, max_sets);
    kc::CL.g_label = 0, kc::CL.g_id = 0x10, kc::CL.s_label = 0, kc::CL.s_id = 0x10;
    kc::CL.gsize = sizeof(fake::CmConfig::Tab), kc::CL.ssize = sizeof(fake::CmConfig::Set);
    kc::CmAdd sub{};
    sub.workshop = cm.workshop, sub.tab = false, sub.tab_index = 0, sub.recipes = {801, 802};
    kc::CmAdd tab{};
    tab.workshop = cm.workshop, tab.tab = true, tab.tab_index = -1, tab.recipes = {901};
    kc::g_cm_adds = {sub, tab};
    {
        const moved_lists::Recording moved;
        kc::cm_build(cfg);
        const auto tabs = kc::blob_at(reinterpret_cast<uintptr_t>(&cm.tree));
        check(tabs.count == 3 && tabs.data >= reinterpret_cast<uintptr_t>(fake::cm_arena), "the workshop's tree points at Kiln's copy of its tabs");
        check(view_reads(reinterpret_cast<uintptr_t>(&cm.tree), 0x38), "a view of the configuration reads Kiln's copy of the tabs");
        uint32_t lists = 0, read = 0;
        for (uint32_t t = 0; t < tabs.count; ++t) {
            const uintptr_t sets_header = tabs.data + t * 0x38ull + 0x30;
            const auto sets = kc::blob_at(sets_header);
            ++lists, read += view_reads(sets_header, 0x28);
            for (uint32_t k = 0; k < sets.count; ++k) ++lists, read += view_reads(sets.data + k * 0x28ull + 0x20, 4);
        }
        // tab 0: the game's subcategory (its list the game's, in the configuration) and Kiln's; tab 1 the game's; tab 2 Kiln's own
        check(lists == 7 && read == lists, "... and every tab's subcategories and every subcategory's recipes, in Kiln's copies or the game's (" +
                                               std::to_string(read) + " of " + std::to_string(lists) + ")");
    }
    // a station's own menu (own_publish through OwnIo): every block is anchored at the collection and noted with it
    {
        const moved_lists::Recording moved;
        kc::OwnIo io;
        void* block = io.alloc(cfg, 24);
        check(block && moved_lists::in_block(cfg, reinterpret_cast<uintptr_t>(block), 24),
              "a block a station's own menu takes is noted with the collection it is anchored at");
    }
}

void crafted() {
    std::printf("== trackCrafted\n");
    uint8_t q[12];
    std::memset(q, 0xAA, sizeof q);
    std::string why;
    check(kc::crafted_query(q, sizeof q, 3289458456u, &why), "written");
    uint32_t id = 0, value = 0;
    std::memcpy(&id, q, 4);
    std::memcpy(&value, q + 4, 4);
    // as the game's own recipes have it (Prop_Decoration_T2_Bucket: its id, 2, Equals, SimpleFlag, explicit player)
    check(id == 3289458456u && value == 2 && q[8] == 2 && q[9] == 3 && q[10] == 1, "{recipe id, 2, Equals, SimpleFlag, explicit}");
    check(!kc::crafted_query(q, 8, 1, &why) && !why.empty(), "a smaller KnowledgeQueryData than the reflection says is refused");
}

// Since 1.0: a recipe's "unlockedBy": what nc_define accepts and refuses, the requirement write_unlock puts into the recipe,
// and that a pickup of several items stands on the first one's knowledge.
void unlocked_by() {
    std::printf("== unlockedBy\n");
    const bool was_on = kc::N.on;
    kc::N.on = true;
    std::string report;
    const auto recipe = [](const char* guid, const std::string& unlock) {
        return std::string(R"({"guid":")") + guid + R"(","name":"unlock.)" + guid + R"(","station":"0xc4acc104",)" + unlock +
               R"("inputs":[{"item":"Material_T1_Wood_Logs","count":1}],"outputs":[{"item":"Material_T1_Wood_Logs","count":1}]})";
    };
    for (const char* bad : {R"("unlockedBy":"mods",)", R"("unlockedBy":"knowledge:npc:x",)", R"("unlockedBy":"start","unlock":"base",)"}) {
        check(kc::nc_define(21, KILN_CONTENT_RECIPES, recipe("aaaaaaaa-1111-4222-8333-444444444444", bad), false, "test", &report) ==
                      KILN_ERR_INVALID_ARGUMENT && report.find("unlockedBy") != std::string::npos,
              "nc_define refuses " + std::string(bad) + " " + report);
    }
    check(kc::nc_define(21, KILN_CONTENT_RECIPES, recipe("bbbbbbbb-1111-4222-8333-444444444444", R"("unlockedBy":"knowledge:0x1234abcd",)"), false,
                        "test", &report) == KILN_OK,
          "an id is taken: " + report);
    check(kc::nc_define(21, KILN_CONTENT_RECIPES, recipe("cccccccc-1111-4222-8333-444444444444", R"("unlockedBy":"pickup:Material_T1_Stone,Material_T1_Wood_Logs",)"),
                        false, "test", &report) == KILN_OK,
          "a pickup of one of two items: " + report);

    kc::WorldState ws;
    ws.names_built = true;
    const auto item = [&](const char* name, uint32_t id) {
        kc::NameRec r{};
        r.id = id;
        r.info = 1;
        ws.names.emplace(name, r);
    };
    item("material_t1_wood_logs", 0x11110001u);
    item("material_t1_stone", 0x11110002u);
    kc::Def d;
    d.kind = KILN_CONTENT_RECIPES;
    uint8_t q[12];
    std::string why;
    const auto asks = [&](uint32_t id, uint32_t value, uint8_t op, uint8_t type, uint8_t mine) {
        uint32_t got_id = 0, got_value = 0;
        std::memcpy(&got_id, q, 4);
        std::memcpy(&got_value, q + 4, 4);
        return got_id == id && got_value == value && q[8] == op && q[9] == type && q[10] == mine;
    };
    const auto written = [&](kc::recipe_unlock::Spec::Kind kind) {
        std::memset(q, 0xAA, sizeof q);
        why.clear();
        d.unlocked_by.kind = kind;
        return kc::write_unlock(d, ws, q, sizeof q, &why);
    };
    check(written(kc::recipe_unlock::Spec::Kind::None) && q[0] == 0xAA, "no unlockedBy: the requirement as it was");
    check(written(kc::recipe_unlock::Spec::Kind::Start) && asks(0x11110001u, 0xFFFFFFFFu, 1, 2, 0), "start: a count below the maximum of the wood logs' knowledge: " + why);
    d.unlock_knowledge = 0x1234abcdu;
    check(written(kc::recipe_unlock::Spec::Kind::Knowledge) && asks(0x1234abcdu, 0, 0, 2, 0), "knowledge: set");
    d.unlocked_by.items = {"Material_T1_Stone", "Material_T1_Wood_Logs"};
    check(written(kc::recipe_unlock::Spec::Kind::Pickup) && asks(0x11110002u, 1, 2, 3, 1) &&
              d.unlock_items == (std::vector<uint32_t>{0x11110002u, 0x11110001u}),
          "pickup: the first item's Pickup flag, the others remembered: " + why);
    d.unlocked_by.items = {"Nope"};
    check(!written(kc::recipe_unlock::Spec::Kind::Pickup) && why.find("Nope") != std::string::npos, "an item no world has: " + why);
    std::memset(q, 0, sizeof q);
    d.unlocked_by.kind = kc::recipe_unlock::Spec::Kind::Start;
    check(!kc::write_unlock(d, ws, q, 8, &why), "a smaller KnowledgeQueryData than the reflection says is refused");
    kc::N.on = was_on;
}

// Since 0.2.0-dev.32.3: the recipes a mod registered are written down for kiln.knowledge's boot build (recipe_knowledge.h), so
// that the crafting menu's "new" mark clears on them as on the game's own. A definition Kiln.Blocks made under its own
// owner ("blocks:<mod>") is that mod's (def_mod, also the model exception of a dedicated server, refs.cpp).
void recipe_record() {
    std::printf("== recipe record\n");
    namespace fs = std::filesystem;
    char tmpl[] = "/tmp/kiln-recipe-record-XXXXXX";
    const char* root = mkdtemp(tmpl);
    check(root != nullptr, "a scratch data folder");
    if (!root) return;
    kc::g_data_dir = root;
    const auto def = [](const char* mod, const char* label, uint32_t id) {
        kc::Def d;
        d.kind = KILN_CONTENT_RECIPES, d.id = id, d.mod = mod, d.owner_label = label;
        return d;
    };
    check(kc::def_mod(def("", "blocks:kiln-storage-terminal", 1)) == "kiln-storage-terminal", "a blocks: owner's definition is that mod's");
    check(kc::def_mod(def("lumen", "mod lumen", 1)) == "lumen", "a mod's own definition: its mod");
    check(kc::def_mod(def("", "server sync", 1)).empty() && kc::def_mod(def("", "kiln", 1)).empty(), "no mod: a server's sync, Kiln's own");
    check(kc::def_mod(def("", "blocks:lumen:kind:plate", 1)) == "lumen", "a kind plan's owner (blocks:<mod>:kind:<plan>): that mod's");
    const fs::path dir = fs::path(root) / "kiln-quests" / "native";
    const fs::path ledger = dir / "kiln-storage-terminal.recipes.json";
    // an earlier start's record stays: the file only grows
    fs::create_directories(dir);
    { std::ofstream(ledger) << kiln::recipe_knowledge::serialize({0x777u}); }
    kc::record_recipe(def("", "blocks:kiln-storage-terminal", 0xc0ffee01));
    kc::record_recipe(def("", "blocks:kiln-storage-terminal", 0xc0ffee02));
    kc::record_recipe(def("", "blocks:kiln-storage-terminal", 0xc0ffee01));  // once
    kc::record_recipe(def("pack-mod", "pack pack-mod", 0x0badf00d));
    {
        kc::Def ph = def("gone", "content-missing", 0x1111);
        ph.placeholder = true;
        kc::record_recipe(ph);
        kc::Def orphan = def("gone", "mod gone", 0x2222);
        orphan.orphan = true;
        kc::record_recipe(orphan);
        kc::Def item = def("items", "mod items", 0x3333);
        item.kind = KILN_CONTENT_ITEMS;
        kc::record_recipe(item);
        kc::record_recipe(def("", "server sync", 0x4444));
    }
    kc::flush_recipe_record();
    const auto ids = [](const fs::path& f) {
        std::set<uint32_t> out;
        std::ifstream in(f, std::ios::binary);
        if (!in || !kiln::recipe_knowledge::parse(std::string(std::istreambuf_iterator<char>(in), {}), &out)) out.insert(0xFFFFFFFF);
        return out;
    };
    check(ids(ledger) == (std::set<uint32_t>{0x777u, 0xc0ffee01u, 0xc0ffee02u}), "the Blocks mod's recipes, and what the file had");
    check(ids(dir / "pack-mod.recipes.json") == (std::set<uint32_t>{0x0badf00du}), "a data pack's recipe");
    check(!fs::exists(dir / "gone.recipes.json") && !fs::exists(dir / "items.recipes.json"), "no placeholder or orphan, and no item through record_recipe, is written down");
    size_t files = 0;
    for (const auto& e : fs::directory_iterator(dir)) files += e.path().extension() == ".json";
    check(files == 2, "only the two mods' files (no temporary file left)");
    const auto stamp = fs::last_write_time(ledger);
    kc::record_recipe(def("", "blocks:kiln-storage-terminal", 0xc0ffee02));  // nothing new
    kc::flush_recipe_record();
    check(fs::last_write_time(ledger) == stamp, "nothing new: the file is not written again");
    // the format both DLLs share
    std::set<uint32_t> got;
    check(kiln::recipe_knowledge::parse(R"({"format":1,"recipes":["0x00000001","0XAB","0x","0x123456789","12",7,"0x00000000","0xzz"]})", &got) &&
              got == (std::set<uint32_t>{1u, 0xabu}), "parse: well-formed ids only, never 0");
    got.clear();
    check(!kiln::recipe_knowledge::parse(R"({"format":2,"recipes":["0x1"]})", &got) && got.empty(), "parse: another format is not read");
    check(!kiln::recipe_knowledge::parse("not json", &got), "parse: not JSON");
    check(kiln::recipe_knowledge::file_name("lumen") == "lumen.recipes.json", "the file's name");
    fs::remove_all(root);
    kc::g_data_dir = "D:\\kiln\\data";
}

// Review of 33-newdot: a damaged, oversized or hostile record is bounded and repaired; a write that fails is tried again a few
// times, then left alone; from a world's Pre the files are written on a thread of their own.
void recipe_record_robust() {
    std::printf("== recipe record: damaged files, failed writes, the writer thread\n");
    namespace fs = std::filesystem;
    namespace rk = ::kiln::recipe_knowledge;
    char tmpl[] = "/tmp/kiln-recipe-record-XXXXXX";
    const char* root = mkdtemp(tmpl);
    check(root != nullptr, "a scratch data folder");
    if (!root) return;
    kc::g_data_dir = root;
    const auto def = [](const char* label, uint32_t id) {  // as a definition's owner sets it (nc_define)
        kc::Def d;
        d.kind = KILN_CONTENT_RECIPES, d.id = id, d.owner_label = label, d.mod = kc::mod_of_label(label);
        return d;
    };
    const auto ids = [](const fs::path& f) {
        std::set<uint32_t> out;
        std::string text;
        if (!rk::read(f, &text) || !rk::parse(text, &out)) out.insert(0xFFFFFFFF);
        return out;
    };
    const fs::path dir = fs::path(root) / "kiln-quests" / "native";
    fs::create_directories(dir);
    // a damaged file is repaired by the next write (what this process registered)
    { std::ofstream(dir / "dmg.recipes.json") << "{\"format\": 1, \"recipes\": [\"0x1\""; }
    kc::record_recipe(def("mod dmg", 0x51));
    kc::flush_recipe_record();
    check(ids(dir / "dmg.recipes.json") == (std::set<uint32_t>{0x51u}), "a damaged record: written again with this start's recipes");
    // an oversized file is not read (bounded), and repaired the same way
    {
        std::ofstream big(dir / "big.recipes.json", std::ios::binary);
        big << "{\"format\":1,\"recipes\":[\"0x2\"";
        const std::string pad(64 * 1024, ' ');
        for (size_t n = 0; n <= rk::kMaxFileBytes / pad.size(); ++n) big << pad;
        big << "]}";
    }
    std::string text;
    check(!rk::read(dir / "big.recipes.json", &text) && text.empty(), "read: a file over kMaxFileBytes is refused, nothing kept");
    kc::record_recipe(def("mod big", 0x61));
    kc::flush_recipe_record();
    check(ids(dir / "big.recipes.json") == (std::set<uint32_t>{0x61u}), "an oversized record: written again with this start's recipes");
    // parse: the shape only, bounded nesting, never a throw
    std::set<uint32_t> got;
    check(!rk::parse(R"(["0x1"])", &got) && !rk::parse(R"("x")", &got) && !rk::parse("", &got), "parse: no object at the top");
    check(!rk::parse(R"({"format":"1","recipes":["0x1"]})", &got) && !rk::parse(R"({"format":1.0,"recipes":["0x1"]})", &got) &&
              !rk::parse(R"({"recipes":["0x1"]})", &got) && !rk::parse(R"({"format":1,"recipes":{"a":"0x1"}})", &got) &&
              !rk::parse(R"({"format":1})", &got) && got.empty(),
          "parse: format 1 (an integer) and a recipes array, or nothing");
    check(rk::parse(R"({"recipes":["0x5",["0x6"],{"k":"0x7"}],"format":1,"comment":"x"})", &got) && got == (std::set<uint32_t>{5u}),
          "parse: format after the list; only the list's own strings are ids");
    got.clear();
    check(rk::parse(R"({"format":1,"recipes":["0x8"],"recipes":["0x9"]})", &got) && got == (std::set<uint32_t>{9u}), "parse: a repeated key, the last");
    got.clear();
    std::string deep = R"({"format":1,"recipes":[)";
    for (int i = 0; i < 40; ++i) deep += "[";
    for (int i = 0; i < 40; ++i) deep += "]";
    deep += "]}";
    check(!rk::parse(deep, &got) && got.empty(), "parse: nested deeper than 16 is refused");
    {
        std::string many = R"({"format":1,"recipes":[)";
        char b[16];
        for (uint32_t i = 1; i <= rk::kMaxPerMod + 10; ++i) {
            std::snprintf(b, sizeof b, "\"0x%x\",", i);
            many += b;
        }
        many.back() = ']';
        many += "}";
        got.clear();
        check(rk::parse(many, &got) && got.size() == rk::kMaxPerMod, "parse: at most kMaxPerMod ids");
        got.clear();
    }
    // a write that fails is tried again, kRecipeRecordTries times in all, then left alone until the next start
    {
        const fs::path blocked = fs::path(root) / "blocked";
        { std::ofstream(blocked) << "a file where the data folder should be"; }
        kc::g_data_dir = blocked.string();
        kc::record_recipe(def("mod stuck", 0x71));
        int tries = 0;
        for (; tries < 10; ++tries) {
            {
                std::lock_guard lock(kc::g_recipe_record_mu);
                if (!kc::g_recipe_record_dirty.count("stuck")) break;
            }
            kc::flush_recipe_record();
        }
        check(tries == kc::kRecipeRecordTries, "a failed write: tried again, then left alone");
        kc::g_data_dir = root;
        kc::record_recipe(def("mod stuck", 0x72));  // a new id this start: written when the folder works again
        kc::flush_recipe_record();
        check(ids(dir / "stuck.recipes.json") == (std::set<uint32_t>{0x71u, 0x72u}), "a working folder again: both ids written");
        std::lock_guard lock(kc::g_recipe_record_mu);
        check(!kc::g_recipe_record_failures.count("stuck"), "a write that worked forgets the failures");
    }
    // from a world's Pre: the writer runs on a thread of its own
    kc::record_recipe(def("blocks:threaded", 0x81));
    kc::flush_recipe_record_soon();
    for (int i = 0; i < 500 && (kc::g_recipe_record_writing.load() || !fs::exists(dir / "threaded.recipes.json")); ++i) usleep(10000);
    check(!kc::g_recipe_record_writing.load() && ids(dir / "threaded.recipes.json") == (std::set<uint32_t>{0x81u}),
          "flush_recipe_record_soon: written by its own thread");
    size_t leftovers = 0;
    for (const auto& e : fs::directory_iterator(dir)) leftovers += e.path().extension() == ".tmp";
    check(leftovers == 0, "no temporary file left");
    fs::remove_all(root);
    kc::g_data_dir = "D:\\kiln\\data";
}


// Since 0.2.0-dev.33.4: the items a mod registered are written down in the same record (an "items" list beside "recipes"), so that
// kiln.knowledge's boot build gives each the player object and the ItemKnowledge row the backpack's "new" diamond needs, tracked or not
// (docs/re/content.md 8.4b). An older reader skips the list; an older file has none.
void item_record() {
    std::printf("== item record\n");
    namespace fs = std::filesystem;
    namespace rk = ::kiln::recipe_knowledge;
    char tmpl[] = "/tmp/kiln-item-record-XXXXXX";
    const char* root = mkdtemp(tmpl);
    check(root != nullptr, "a scratch data folder");
    if (!root) return;
    kc::g_data_dir = root;
    const auto def = [](const char* mod, const char* label, uint32_t id, uint32_t kind = KILN_CONTENT_ITEMS) {
        kc::Def d;
        d.kind = kind, d.id = id, d.mod = mod, d.owner_label = label;
        return d;
    };
    const auto read = [](const fs::path& f, std::set<uint32_t>* recipes, std::set<uint32_t>* items) {
        std::string text;
        return rk::read(f, &text) && rk::parse(text, recipes, items);
    };
    const fs::path dir = fs::path(root) / "kiln-quests" / "native";
    fs::create_directories(dir);
    // items of a mod, of a Blocks owner and of a data pack; recipes beside them; each in its own list
    kc::record_item(def("lumen", "mod lumen", 0x1001));
    kc::record_item(def("lumen", "mod lumen", 0x1002));
    kc::record_item(def("lumen", "mod lumen", 0x1001));  // once
    kc::record_item(def("", "blocks:lumen", 0x1003));
    kc::record_item(def("", "blocks:lumen:kind:plate", 0x1004));
    kc::record_item(def("pack-items", "pack pack-items", 0x2001));
    kc::record_recipe(def("lumen", "mod lumen", 0x9001, KILN_CONTENT_RECIPES));
    kc::record_recipe(def("lumen", "mod lumen", 0x1001, KILN_CONTENT_RECIPES));  // an id both ways: in both lists
    // never: a placeholder (a missing mod's), an orphan, Kiln's own null item, a server's sync, no id, no usable mod name, a recipe as an item
    {
        kc::Def ph = def("gone", "content-missing", 0x3001);
        ph.placeholder = true;
        kc::record_item(ph);
        kc::Def orphan = def("gone", "mod gone", 0x3002);
        orphan.orphan = true;
        kc::record_item(orphan);
        kc::Def internal = def("kiln", "kiln", 0x3003);
        internal.internal = true;
        kc::record_item(internal);
        kc::record_item(def("", "server sync", 0x3004));
        kc::record_item(def("sync", "mod sync", 0));
        kc::record_item(def("../escape", "mod ../escape", 0x3005));
        kc::record_item(def("recipes", "mod recipes", 0x3006, KILN_CONTENT_RECIPES));
        kc::record_item(def("", "kiln", 0x3007));
    }
    kc::flush_recipe_record();
    std::set<uint32_t> recipes, items;
    check(read(dir / "lumen.recipes.json", &recipes, &items) && recipes == (std::set<uint32_t>{0x9001u, 0x1001u}) &&
              items == (std::set<uint32_t>{0x1001u, 0x1002u, 0x1003u, 0x1004u}),
          "a mod's file: its recipes and its items, each in its own list");
    recipes.clear(), items.clear();
    check(read(dir / "pack-items.recipes.json", &recipes, &items) && recipes.empty() && items == (std::set<uint32_t>{0x2001u}),
          "a data pack with items only: an empty recipes list (an older reader needs it) and the items");
    size_t files = 0;
    for (const auto& e : fs::directory_iterator(dir)) files += e.path().extension() == ".json";
    check(files == 2 && !fs::exists(dir / "gone.recipes.json") && !fs::exists(dir / "recipes.recipes.json") && !fs::exists(dir / "sync.recipes.json"),
          "no placeholder, orphan, null item, sync, id 0 or bad name is written down, and no temporary file is left");
    {
        std::string text;
        rk::read(dir / "pack-items.recipes.json", &text);
        const auto doc = nlohmann::json::parse(text);
        check(doc["format"] == 1 && doc["recipes"].is_array() && doc["recipes"].empty() && doc["items"] == nlohmann::json::array({"0x00002001"}),
              "the file: format 1, recipes, items (hex ids)");
    }
    // nothing new: not written again
    const auto stamp = fs::last_write_time(dir / "lumen.recipes.json");
    kc::record_item(def("lumen", "mod lumen", 0x1002));
    kc::flush_recipe_record();
    check(fs::last_write_time(dir / "lumen.recipes.json") == stamp, "nothing new: the file is not written again");
    // an item beyond what the file has: written, and the file only grows (the earlier items stay)
    kc::record_item(def("lumen", "mod lumen", 0x1005));
    kc::flush_recipe_record();
    recipes.clear(), items.clear();
    check(read(dir / "lumen.recipes.json", &recipes, &items) && recipes == (std::set<uint32_t>{0x9001u, 0x1001u}) &&
              items == (std::set<uint32_t>{0x1001u, 0x1002u, 0x1003u, 0x1004u, 0x1005u}),
          "a new item: written with the rest");
    // a file of an earlier Kiln (recipes only): its recipes stay and the first item is added
    { std::ofstream(dir / "older.recipes.json") << rk::serialize({0x61u, 0x62u}); }
    kc::record_item(def("older", "mod older", 0x6001));
    kc::flush_recipe_record();
    recipes.clear(), items.clear();
    check(read(dir / "older.recipes.json", &recipes, &items) && recipes == (std::set<uint32_t>{0x61u, 0x62u}) && items == (std::set<uint32_t>{0x6001u}),
          "an older record: its recipes stay, the item is added");
    // a recipe alone after items were written: the items stay
    kc::record_recipe(def("older", "mod older", 0x63, KILN_CONTENT_RECIPES));
    kc::flush_recipe_record();
    recipes.clear(), items.clear();
    check(read(dir / "older.recipes.json", &recipes, &items) && recipes == (std::set<uint32_t>{0x61u, 0x62u, 0x63u}) && items == (std::set<uint32_t>{0x6001u}),
          "a new recipe: the written items stay");
    // a damaged record is repaired by the next write: this start's recipes and items
    { std::ofstream(dir / "dmgi.recipes.json") << "{\"format\": 1, \"recipes\": [\"0x1\"], \"items\": [\"0x2\""; }
    kc::record_item(def("dmgi", "mod dmgi", 0x71));
    kc::flush_recipe_record();
    recipes.clear(), items.clear();
    check(read(dir / "dmgi.recipes.json", &recipes, &items) && recipes.empty() && items == (std::set<uint32_t>{0x71u}), "a damaged record: written again with this start's");
    // a record at the bound: the recipes keep their room, the items get what is left, and every reader still takes the file
    {
        std::set<uint32_t> full;
        for (uint32_t i = 1; i < rk::kMaxPerMod; ++i) full.insert(i);
        { std::ofstream(dir / "fulli.recipes.json") << rk::serialize(full); }
        for (uint32_t id : {0x7f000001u, 0x7f000002u, 0x7f000003u}) kc::record_item(def("fulli", "mod fulli", id));
        kc::flush_recipe_record();
        recipes.clear(), items.clear();
        check(read(dir / "fulli.recipes.json", &recipes, &items) && recipes == full && items.size() == 1 &&
                  fs::file_size(dir / "fulli.recipes.json") <= rk::kMaxFileBytes,
              "at most kMaxPerMod ids in one record, recipes first: the file stays under kMaxFileBytes");
        std::string text;
        std::set<uint32_t> older;
        check(rk::read(dir / "fulli.recipes.json", &text) && rk::parse(text, &older) && older == full, "an older reader still takes it");
    }
    // from a world's Pre: the writer runs on a thread of its own, for items too
    kc::record_item(def("", "blocks:threadedi", 0x81));
    kc::flush_recipe_record_soon();
    for (int i = 0; i < 500 && (kc::g_recipe_record_writing.load() || !fs::exists(dir / "threadedi.recipes.json")); ++i) usleep(10000);
    recipes.clear(), items.clear();
    check(!kc::g_recipe_record_writing.load() && read(dir / "threadedi.recipes.json", &recipes, &items) && items == (std::set<uint32_t>{0x81u}),
          "flush_recipe_record_soon: an item is written by the thread too");
    // a write that fails is tried again, kRecipeRecordTries times in all, for an item as for a recipe
    {
        const fs::path blocked = fs::path(root) / "blocked";
        { std::ofstream(blocked) << "a file where the data folder should be"; }
        kc::g_data_dir = blocked.string();
        kc::record_item(def("stucki", "mod stucki", 0x91));
        int tries = 0;
        for (; tries < 10; ++tries) {
            {
                std::lock_guard lock(kc::g_recipe_record_mu);
                if (!kc::g_recipe_record_dirty.count("stucki")) break;
            }
            kc::flush_recipe_record();
        }
        check(tries == kc::kRecipeRecordTries, "a failed write: tried again, then left alone");
        kc::g_data_dir = root;
        kc::record_item(def("stucki", "mod stucki", 0x92));
        kc::flush_recipe_record();
        recipes.clear(), items.clear();
        check(read(dir / "stucki.recipes.json", &recipes, &items) && items == (std::set<uint32_t>{0x91u, 0x92u}), "a working folder again: both items written");
    }
    // the format both DLLs share
    std::set<uint32_t> got_recipes, got_items;
    check(rk::parse(R"({"format":1,"recipes":["0x1"],"items":["0x00000010","0XAB","0x","0x123456789","12",7,"0x0","0xzz"]})", &got_recipes, &got_items) &&
              got_recipes == (std::set<uint32_t>{1u}) && got_items == (std::set<uint32_t>{0x10u, 0xabu}),
          "parse: the items, well-formed ids only, never 0");
    got_recipes.clear(), got_items.clear();
    check(rk::parse(R"({"items":["0x5",["0x6"],{"k":"0x7"}],"format":1,"recipes":["0x1"]})", &got_recipes, &got_items) && got_items == (std::set<uint32_t>{5u}) &&
              got_recipes == (std::set<uint32_t>{1u}),
          "parse: items before recipes; only the list's own strings are ids");
    got_recipes.clear(), got_items.clear();
    check(rk::parse(R"({"format":1,"recipes":["0x1"]})", &got_recipes, &got_items) && got_items.empty() && got_recipes.size() == 1, "parse: an older file has no items");
    got_recipes.clear(), got_items.clear();
    check(rk::parse(R"({"format":1,"recipes":["0x1"],"items":{"a":"0x2"}})", &got_recipes, &got_items) && got_items.empty() && got_recipes.size() == 1,
          "parse: an items value that is no list: no items, the recipes stay");
    got_recipes.clear(), got_items.clear();
    check(rk::parse(R"({"format":1,"recipes":["0x1"],"items":["0x8"],"items":["0x9"]})", &got_recipes, &got_items) && got_items == (std::set<uint32_t>{9u}),
          "parse: a repeated items key, the last");
    got_recipes.clear(), got_items.clear();
    check(rk::parse(R"({"format":1,"recipes":["0x1"],"items":["0x8"],"items":7})", &got_recipes, &got_items) && got_items.empty(),
          "parse: the last items value is no list: none");
    got_recipes.clear(), got_items.clear();
    check(!rk::parse(R"({"format":1,"items":["0x8"]})", &got_recipes, &got_items) && got_items.empty(), "parse: items without the recipes list is no record (the writer always writes both)");
    got_recipes.clear(), got_items.clear();
    check(rk::parse(R"({"format":1,"recipes":["0x1"],"items":["0x8"]})", &got_recipes) && got_recipes.size() == 1, "parse: a caller that wants no items passes none");
    {
        std::string many = R"({"format":1,"recipes":[],"items":[)";
        char b[16];
        for (uint32_t i = 1; i <= rk::kMaxPerMod + 10; ++i) {
            std::snprintf(b, sizeof b, "\"0x%x\",", i);
            many += b;
        }
        many.back() = ']';
        many += "}";
        got_recipes.clear(), got_items.clear();
        check(rk::parse(many, &got_recipes, &got_items) && got_items.size() == rk::kMaxPerMod, "parse: at most kMaxPerMod items");
    }
    {
        std::string deep = R"({"format":1,"recipes":["0x1"],"items":[)";
        for (int i = 0; i < 40; ++i) deep += "[";
        for (int i = 0; i < 40; ++i) deep += "]";
        deep += "]}";
        got_recipes.clear(), got_items.clear();
        check(!rk::parse(deep, &got_recipes, &got_items), "parse: nested deeper than 16 is refused");
    }
    // serialize: no "items" key without items (an older writer's file, byte for byte), the list with them
    check(rk::serialize({0x10u}).find("\"items\":") == std::string::npos && rk::serialize({0x10u}, {}) == rk::serialize({0x10u}), "serialize: no items, no key");
    check(rk::serialize({}, {0x10u}).find("\"items\"") != std::string::npos, "serialize: items");
    fs::remove_all(root);
    kc::g_data_dir = "D:\\kiln\\data";
}

// kiln.craftmenu, since 0.2.0-dev.33.23: subcategories (headings) in a mod's own tab, by handle (set_add_to), by its index in the menu
// and with -1 after the tab; an index past the tabs and a full tab refused at the call, nothing landing in another tab; a refusal the
// rebuild finds said once under the mod's name; the tabs read (cm_tabs).
void craft_tabs() {
    std::printf("== crafting menu: Kiln tabs and their subcategories\n");
    auto& c = fake::craft;
    constexpr uint32_t kAlch = 0xc86873f9;
    const auto fill = [](uint8_t* g, uint8_t v) { std::memset(g, v, 16); };
    c.workshops.point_to(c.ws, 2);
    c.trees.point_to(c.tree, 2);
    c.tree[0].point_to(&c.tabs[0], 1);
    c.tree[1].point_to(&c.tabs[1], 2);
    for (int i = 0; i < 3; ++i) fill(c.tabs[i].id, uint8_t(0x10 + i)), fill(c.tabs[i].icon, uint8_t(0x20 + i)), fill(c.tabs[i].label, uint8_t(0x30 + i));
    for (int i = 0; i < 4; ++i) fill(c.sets[i].id, uint8_t(0x40 + i)), fill(c.sets[i].label, i == 1 ? 0 : uint8_t(0x50 + i));
    c.tabs[0].sets.point_to(&c.sets[0], 1);
    c.tabs[1].sets.point_to(&c.sets[1], 2);  // the Alchemist's first tab: an unnamed list and a named one
    c.tabs[2].sets.point_to(&c.sets[3], 1);
    for (int i = 0; i < 4; ++i) c.sets[i].entries.point_to(&c.entries[i], 1);
    const uintptr_t cfg = reinterpret_cast<uintptr_t>(&c);
    uintptr_t app = reinterpret_cast<uintptr_t>(&cfg);
    struct Restore {
        uintptr_t was_ui_app = kc::N.ui_app;
        bool was_menu = kc::N.menu;
        ~Restore() {
            kc::N.ui_app = was_ui_app, kc::N.menu = was_menu;
            kc::g_cm_adds.clear(), kc::g_cm_trees.clear(), kc::g_cm_recipes.clear(), kc::g_cm_headers.clear(), kc::g_cm_groups.clear();
        }
    } restore;
    kc::N.ui_app = reinterpret_cast<uintptr_t>(&app);
    kc::N.menu = true;
    kc::cm_layout();
    check(kc::CL.ok, "the menu's layout from the reflection");
    const auto txt = [](const char* s) { return KilnStr{s, std::strlen(s)}; };
    const auto ids = [](std::initializer_list<uint32_t> l) { return std::vector<uint32_t>(l); };
    std::vector<uint32_t> none;
    KilnHandle h = 0;
    const auto set = [&](KilnOwner o, int32_t tab, const char* label, std::vector<uint32_t> r) {
        h = 0;
        return kc::cm_set_add(o, kAlch, tab, txt(label), r.data(), static_cast<uint32_t>(r.size()), &h);
    };
    const auto set_to = [&](KilnOwner o, KilnHandle tab, const char* label, std::vector<uint32_t> r) {
        h = 0;
        return kc::cm_set_add_to(o, tab, txt(label), r.data(), static_cast<uint32_t>(r.size()), &h);
    };
    const auto tab = [&](KilnOwner o, const char* label, std::vector<uint32_t> r) {
        h = 0;
        return kc::cm_tab_add(o, kAlch, 0, txt(label), r.data(), static_cast<uint32_t>(r.size()), &h);
    };

    // red before 33.23: tab 5 of a menu of two tabs went into its last tab (the clamp); now refused at the call, nothing added
    check(set(7, 5, "Nowhere", ids({90})) == KILN_ERR_NOT_FOUND && h == 0 && kc::g_cm_adds.empty(), "an index past the tabs: NOT_FOUND, nothing added");
    check(set(7, -2, "Minus", ids({91})) == KILN_ERR_NOT_FOUND && h == 0 && kc::g_cm_adds.empty(), "-2: NOT_FOUND (only -1 means the last)");
    check(set(7, -1, "Old", ids({11})) == KILN_OK && h, "-1 with no Kiln tab: accepted");
    const KilnHandle old = h;
    check(tab(7, "Spells", none) == KILN_OK && h, "a tab with no recipes of its own");
    const KilnHandle spells = h;
    check(set_to(7, spells, "Core", ids({1, 2})) == KILN_OK && h, "heading 1 by the tab's handle");
    const KilnHandle core = h;
    check(set_to(7, spells, "Evocation", ids({3})) == KILN_OK && h, "heading 2 by the tab's handle");
    check(set(7, -1, "Last", ids({4})) == KILN_OK && h, "-1 after the tab");
    const KilnHandle last = h;
    check(set(7, 2, "ByIndex", ids({5})) == KILN_OK && h, "index 2: the Kiln tab, after the game's two");
    const KilnHandle by_index = h;
    check(set_to(7, spells, "Fifth", ids({6})) == KILN_ERR_UNAVAILABLE && h == 0, "a fifth list in a tab of a menu that holds four: UNAVAILABLE");
    check(tab(8, "Extra", ids({9})) == KILN_OK && h, "a second Kiln tab, with recipes of its own");
    const KilnHandle extra = h;
    check(set_to(8, extra, "ExtraOwn", ids({12})) == KILN_OK && h, "a heading in a tab with recipes of its own (the tab's mod)");
    check(set_to(7, extra, "ExtraGuest", ids({13})) == KILN_OK && h, "a heading from another mod in that tab");
    check(tab(8, "Third", none) == KILN_ERR_UNAVAILABLE && h == 0, "a fifth tab in a menu that holds four: UNAVAILABLE");
    check(set_to(7, old, "NotATab", none) == KILN_ERR_NOT_FOUND && set_to(7, 999, "Gone", none) == KILN_ERR_NOT_FOUND,
          "set_add_to with a subcategory's handle or an unknown one: NOT_FOUND");
    // one accepted while the UI was not up (no check possible), for a tab that is not there: the rebuild refuses it, once, by name
    uintptr_t no_cfg = 0, no_app = reinterpret_cast<uintptr_t>(&no_cfg);
    kc::N.ui_app = reinterpret_cast<uintptr_t>(&no_app);
    check(set(9, 7, "Late", ids({70})) == KILN_OK && h, "before the UI is up an index is taken on trust");
    kc::N.ui_app = reinterpret_cast<uintptr_t>(&app);
    const size_t lines_before = fake::lines.size();
    kc::cm_sync(static_cast<int32_t>(kAlch));
    const auto said = [&](const std::string& part) {
        size_t n = 0;
        for (size_t i = lines_before; i < fake::lines.size(); ++i) n += fake::lines[i].find(part) != std::string::npos;
        return n;
    };
    check(said("[owner 9] kiln.craftmenu: subcategory 'Late' for tab 7 of workshop 0xc86873f9 not shown: that menu has 4 tab(s)") == 1,
          "the rebuild says the refusal once, under the mod's name, naming the subcategory and the tab");

    // the menu as written: the game's two tabs, then Spells (its unnamed list, empty, and four headings) and Extra (its own list, two headings)
    const auto groups = kc::blob_at(reinterpret_cast<uintptr_t>(&c.tree[1]));
    check(groups.count == 4, "four tabs: the game's two, then Kiln's two");
    // the tabs as the header shows them now (each rebuild writes a new copy: never the first one's)
    const auto group = [&](uint32_t i) { return kc::blob_at(reinterpret_cast<uintptr_t>(&c.tree[1])).data + i * 0x38ull; };
    const auto sets_of = [&](uint32_t i) { return kc::blob_at(group(i) + 0x30); };
    const auto recipes_of = [&](uint32_t i, uint32_t k) {
        const auto e = kc::blob_at(sets_of(i).data + k * 0x28ull + 0x20);
        std::vector<uint32_t> v(e.count);
        if (e.count) std::memcpy(v.data(), reinterpret_cast<const void*>(e.data), e.count * 4ull);
        return v;
    };
    const auto label_of = [&](uint32_t i, uint32_t k) {
        std::array<uint8_t, 16> g{};
        std::memcpy(g.data(), reinterpret_cast<const void*>(sets_of(i).data + k * 0x28ull), 16);
        return g;
    };
    const auto add = [&](KilnHandle x) -> const kc::CmAdd* {
        for (const auto& a : kc::g_cm_adds)
            if (a.handle == x) return &a;
        return nullptr;
    };
    const auto same_label = [&](uint32_t i, uint32_t k, KilnHandle x) {
        const auto* a = add(x);
        return a && !std::memcmp(label_of(i, k).data(), a->label, 16);
    };
    check(sets_of(0).count == 2 && recipes_of(0, 0) == ids({502}) && recipes_of(0, 1) == ids({503}), "the game's first tab as it was");
    check(sets_of(1).count == 2 && recipes_of(1, 0) == ids({504}) && !std::memcmp(label_of(1, 0).data(), c.sets[3].label, 16) &&
              recipes_of(1, 1) == ids({11}) && same_label(1, 1, old),
          "-1 before any Kiln tab: the game's last tab, its own first list still in front");
    check(!std::memcmp(reinterpret_cast<const void*>(group(2) + 0x20), add(spells)->label, 16) &&
              !std::memcmp(reinterpret_cast<const void*>(group(2) + 0x10), c.tabs[1].icon, 16),
          "Spells: its label, the icon of the game's tab 0");
    // the game heads a tab's first list by its place, the tab's label alone or "<tab> — Unassorted", never by the list's own label
    // (client 27410447: walker 0xd787b0, headings 0xc08bf0), and draws nothing for a list without a recipe: a tab of headings keeps its
    // own unnamed list in front, empty, so that each heading stands under its own name; all four (the menu's limit) still fit
    const std::array<uint8_t, 16> unnamed{};
    check(sets_of(2).count == 5 && label_of(2, 0) == unnamed && recipes_of(2, 0).empty() && same_label(2, 1, core) &&
              recipes_of(2, 1) == ids({1, 2}) && recipes_of(2, 2) == ids({3}) && same_label(2, 3, last) && recipes_of(2, 3) == ids({4}) &&
              recipes_of(2, 4) == ids({5}),
          "Spells: an empty unnamed list, then Core, Evocation, Last (-1 after it), ByIndex (index 2), each under its own label");
    check(sets_of(3).count == 3 && recipes_of(3, 0) == ids({9}) && label_of(3, 0) == std::array<uint8_t, 16>{} && recipes_of(3, 1) == ids({12}) &&
              label_of(3, 1) != std::array<uint8_t, 16>{} && recipes_of(3, 2) == ids({13}),
          "Extra: its own unnamed list first, then its headings in add order");
    check(kc::g_cm_recipes == std::set<uint32_t>{1, 2, 3, 4, 5, 9, 11, 12, 13} && !kc::g_cm_recipes.count(70),
          "Kiln lists those recipes, and not the refused one's (no other tab took it)");
    {
        std::string d(8192, '\0');
        size_t n = 0;
        const bool read = kc::cm_describe(kAlch, d.data(), d.size(), &n) == KILN_OK;
        const kc::json dj = read ? kc::json::parse(d.c_str()) : kc::json::object();
        check(read && dj["kilnSubcategories"] == 8 && dj["kilnTabs"] == 2,
              "describe: eight lists (Old, Spells' four, Extra's own and its two), as before; Spells' empty one is not counted");
    }
    // a rebuild says nothing again; removing a tab tells the owner of another mod's heading in it, once, and nobody else
    check(kc::cm_remove(extra) == KILN_OK, "Extra removed");
    check(said("[owner 7] kiln.craftmenu: subcategory 'ExtraGuest' of workshop 0xc86873f9 removed: it was in tab 'Extra'") == 1 &&
              said("'ExtraOwn'") == 0,
          "the other mod hears that its heading went with Extra; Extra's own mod does not");
    kc::cm_sync(static_cast<int32_t>(kAlch));
    check(said("'Late'") == 1, "the refusal is said once, not at every rebuild");
    check(kc::blob_at(reinterpret_cast<uintptr_t>(&c.tree[1])).count == 3, "Extra removed: three tabs");

    // the tabs read
    std::string j;
    size_t len = 0;
    check(kc::cm_tabs(kAlch, nullptr, 0, &len) == KILN_ERR_BUFFER_TOO_SMALL && len > 0, "tabs: the length needed");
    const size_t need = len;
    j.resize(need);
    check(kc::cm_tabs(kAlch, j.data(), j.size(), &len) == KILN_ERR_BUFFER_TOO_SMALL && len == need, "tabs: no room for the end: too small, same length");
    j.resize(need + 1);
    check(kc::cm_tabs(kAlch, j.data(), j.size(), &len) == KILN_OK, "tabs: read");
    const kc::json t = kc::json::parse(j.c_str());
    const auto& tabs = t["tabs"];
    check(tabs.size() == 3 && tabs[0]["index"] == 0 && tabs[0]["kiln"] == 0 && tabs[0]["group"] == "11111111111111111111111111111111" &&
              tabs[0]["sets"].size() == 2 && tabs[0]["sets"][0]["labelTag"] == 0 && tabs[0]["sets"][1]["labelTag"] != 0,
          "tabs: the game's tab 0, its GUID bytes, an unnamed and a named list");
    check(tabs[2]["index"] == 2 && tabs[2]["kiln"] == spells && tabs[2]["label"] == "Spells" && tabs[2]["sets"].size() == 4 &&
              tabs[2]["sets"][0]["kiln"] == core && tabs[2]["sets"][0]["label"] == "Core",
          "tabs: Spells at index 2, by its handle, with its headings in order (the empty list the game doesn't show is not one)");
    check(t["refused"].size() == 1 && t["refused"][0]["why"].get<std::string>().find("'Late'") != std::string::npos && t["maxTabs"] == 4,
          "tabs: the refused one and why; the limits");
    check(kc::cm_tabs(0x1234, j.data(), j.size(), &len) == KILN_ERR_NOT_FOUND, "tabs: a workshop the menu has not: NOT_FOUND");

    // removing a tab takes its headings (by handle and -1) along; an index stays an index
    const size_t before_remove = fake::lines.size();
    check(kc::cm_remove(spells) == KILN_OK && kc::cm_remove(core) == KILN_ERR_NOT_FOUND && kc::cm_remove(last) == KILN_ERR_NOT_FOUND,
          "removing Spells removes Core and Last with it");
    check(fake::lines.size() == before_remove, "its own mod's headings go without a word");
    check(set_to(7, spells, "After", none) == KILN_ERR_NOT_FOUND, "set_add_to a removed tab: NOT_FOUND");
    const size_t before_rebuild = fake::lines.size();
    kc::cm_sync(static_cast<int32_t>(kAlch));
    bool by_index_said = false;
    for (size_t i = before_rebuild; i < fake::lines.size(); ++i)
        by_index_said |= fake::lines[i].find("[owner 7] kiln.craftmenu: subcategory 'ByIndex' for tab 2") != std::string::npos;
    check(kc::blob_at(reinterpret_cast<uintptr_t>(&c.tree[1])).count == 2 && by_index_said && sets_of(1).count == 2,
          "ByIndex's tab 2 is gone: refused and said, not put in the game's last tab");

    // a new tab at index 2 takes ByIndex (an index into mods' tabs moves); a tab of headings whose last heading goes keeps one list
    check(tab(7, "Bare", none) == KILN_OK && h, "a third Kiln tab, no recipes of its own");
    const KilnHandle bare = h;
    check(set_to(7, bare, "Only", ids({20})) == KILN_OK && h, "Bare: one heading");
    const KilnHandle only = h;
    kc::cm_sync(static_cast<int32_t>(kAlch));
    check(kc::blob_at(reinterpret_cast<uintptr_t>(&c.tree[1])).count == 3 && sets_of(2).count == 3 && recipes_of(2, 0).empty() &&
              label_of(2, 0) == unnamed && recipes_of(2, 1) == ids({5}) && same_label(2, 1, by_index) && same_label(2, 2, only),
          "Bare is tab 2 now: its empty unnamed list, ByIndex (index 2), then Bare's heading");
    check(kc::cm_remove(only) == KILN_OK && kc::cm_remove(by_index) == KILN_OK, "Bare's headings removed");
    kc::cm_sync(static_cast<int32_t>(kAlch));
    check(sets_of(2).count == 1 && label_of(2, 0) == std::array<uint8_t, 16>{} && recipes_of(2, 0).empty(),
          "Bare with no heading left: one unnamed list again, never a tab with no list");
    check(kc::cm_remove(bare) == KILN_OK, "Bare removed");

    // a recipe id 0 stays accepted (the game skips it while it fills a list): a mod whose tab's own list holds only that, in front of
    // its headings, gets the same menu as before
    check(tab(7, "Zero", ids({0})) == KILN_OK && h, "a tab with the recipe id 0: accepted");
    const KilnHandle zero = h;
    check(set_to(7, zero, "Under", ids({21})) == KILN_OK && h, "Zero: one heading");
    kc::cm_sync(static_cast<int32_t>(kAlch));
    check(sets_of(2).count == 2 && recipes_of(2, 0) == ids({0}) && label_of(2, 0) == unnamed && recipes_of(2, 1) == ids({21}),
          "Zero: its own list with the id 0 in front, then the heading; no second empty list");
    check(kc::cm_remove(zero) == KILN_OK, "Zero removed");
}

// A station's own menu made of placed recipes (menulayout.cpp, placements_tree) keeps a tab's first list in front, empty: the tabs a mod
// reads and the room in the tab are as without it, while the game gets it in front of what a mod adds.
void craft_tabs_station() {
    std::printf("== crafting menu: a station's own menu whose first list is kept in front, empty\n");
    static fake::Craft before;  // the other cases' menu
    auto& c = fake::craft;
    before = c;
    constexpr uint32_t kOwn = 0x5a5a0001;
    c.ws[1] = kOwn;
    c.max_groups = 4, c.max_sets = 2;
    c.used = 0;
    c.workshops.point_to(c.ws, 2);
    c.trees.point_to(c.tree, 2);
    c.tree[0].point_to(&c.tabs[0], 1);
    c.tree[1].point_to(&c.tabs[1], 1);
    c.tabs[0].sets.point_to(&c.sets[0], 1);
    c.tabs[1].sets.point_to(&c.sets[1], 2);
    std::memset(c.sets[1].label, 0, 16);
    kc::cm_guid(kc::ml::kKeptFirst, c.sets[1].id);
    std::memset(c.sets[2].label, 0x52, 16), std::memset(c.sets[2].id, 0x42, 16);
    c.sets[0].entries.point_to(&c.entries[0], 1);
    c.sets[1].entries.point_to(&c.entries[1], 0);
    c.sets[2].entries.point_to(&c.entries[2], 1);
    const uintptr_t cfg = reinterpret_cast<uintptr_t>(&c);
    uintptr_t app = reinterpret_cast<uintptr_t>(&cfg);
    struct Restore {
        uintptr_t was_ui_app = kc::N.ui_app;
        bool was_menu = kc::N.menu;
        ~Restore() {
            kc::N.ui_app = was_ui_app, kc::N.menu = was_menu;
            kc::g_cm_adds.clear(), kc::g_cm_trees.clear(), kc::g_cm_recipes.clear(), kc::g_cm_headers.clear(), kc::g_cm_groups.clear();
            fake::craft = before;
        }
    } restore;
    kc::N.ui_app = reinterpret_cast<uintptr_t>(&app);
    kc::N.menu = true;
    kc::cm_layout();
    const auto lists = [&] {
        std::string j(8192, '\0');
        size_t len = 0;
        if (kc::cm_tabs(kOwn, j.data(), j.size(), &len) != KILN_OK) return kc::json::array();
        return kc::json::parse(j.c_str())["tabs"][0]["sets"];
    };
    const auto is_named = [](const kc::json& s) { return s["id"] == "42424242424242424242424242424242" && s["labelTag"] != 0; };
    kc::json l = lists();
    check(l.size() == 1 && is_named(l[0]), "tabs: the list with the recipe is the tab's list 0; the empty one in front is not listed");
    const uint32_t recipe = 600, more = 601;
    KilnHandle h = 0;
    check(kc::cm_set_add(7, kOwn, 0, KilnStr{"Mine", 4}, &recipe, 1, &h) == KILN_OK && h, "a menu that holds two lists a tab: one more fits, the empty one takes no room");
    KilnHandle no = 0;
    check(kc::cm_set_add(7, kOwn, 0, KilnStr{"Full", 4}, &more, 1, &no) == KILN_ERR_UNAVAILABLE && !no, "a third: UNAVAILABLE");
    kc::cm_sync(static_cast<int32_t>(kOwn));
    l = lists();
    check(l.size() == 2 && is_named(l[0]) && l[1]["kiln"] == h, "tabs: then a mod's list at 1");
    const auto sets = kc::blob_at(kc::blob_at(reinterpret_cast<uintptr_t>(&c.tree[1])).data + 0x30);
    const auto entries = [&](uint32_t k) { return kc::blob_at(sets.data + k * 0x28ull + 0x20).count; };
    check(sets.count == 3 && entries(0) == 0 && entries(1) == 1 && entries(2) == 1, "the game still gets the empty list in front, then the two");
    // an empty first list of anybody else's (the game's data, a kiln.stationmenus layout) is listed as before
    std::memset(c.sets[1].id, 0, 16);
    c.max_sets = 4;
    l = lists();
    check(l.size() == 3 && l[0]["labelTag"] == 0, "tabs: an empty first list that is not that one is listed, as before");
}

// The loader's two size instructions where the game's code has them (client build 27410447), with these numbers.
void recipe_loader(uint32_t stride, uint32_t count, uint32_t max) {
    uint8_t* code = fake::recipe_code;
    std::memset(code, 0xCC, sizeof fake::recipe_code);
    const uint8_t a[] = {0x49, 0x69, 0xD0, 0, 0, 0, 0, 0x41, 0x83, 0xE2, 0x3F};
    const uint8_t b[] = {0x0F, 0xB7, 0x82, 0, 0, 0, 0, 0xB9, 0, 0, 0, 0, 0x66, 0x3B, 0xC1};
    std::memcpy(code + 0x1b7, a, sizeof a);
    std::memcpy(code + 0x1ba, &stride, 4);
    std::memcpy(code + 0x208, b, sizeof b);
    std::memcpy(code + 0x20b, &count, 4);
    std::memcpy(code + 0x210, &max, 4);
}

// A game hash map's header at `at` (Engine's hm_* offsets) over `bits`, `keys` and `values`.
void map_header(uint8_t* at, const uint64_t* bits, const uint32_t* keys, const void* values, uint64_t cap, uint32_t count) {
    const uintptr_t b = reinterpret_cast<uintptr_t>(bits), k = reinterpret_cast<uintptr_t>(keys),
                    v = reinterpret_cast<uintptr_t>(values);
    std::memcpy(at + kc::E.hm_bits, &b, 8);
    std::memcpy(at + kc::E.hm_cap, &cap, 8);
    std::memcpy(at + kc::E.hm_keys, &k, 8);
    std::memcpy(at + kc::E.hm_values, &v, 8);
    std::memcpy(at + kc::E.hm_count, &count, 4);
}

// Since 0.2.0-dev.33.31: a mod may make the game's list of recipes per workshop longer by rewriting the numbers in
// RecipeFinishLoading's code (recipe_list.h). kiln.content reads them there and writes into a list only when it checks out:
// a made-up recipe registry with lists 1,024 long, one with 700 recipes.
void recipe_lists() {
    std::printf("== longer recipe lists\n");
    struct Restore {  // the engine state as the other cases had it, on every way out
        int64_t recipes = kc::E.recipes_map, resource = kc::E.recipes_resource;
        int64_t map = kc::N.ws_map, stride = kc::N.ws_stride, count = kc::N.ws_count, max = kc::N.ws_max;
        ~Restore() {
            kc::E.recipes_map = recipes, kc::E.recipes_resource = resource;
            kc::N.ws_map = map, kc::N.ws_stride = stride, kc::N.ws_count = count, kc::N.ws_max = max;
            kc::g_ws[KILN_WORLD_CLIENT] = kc::WorldState{};
            kc::g_visibility.store(std::make_shared<const kc::registry::Visibility>());
            fake::recipe_rows = 0, fake::active = 0, fake::store_writes = false;
        }
    } restore;
    using Sizes = kiln::recipe_list::Sizes;
    const std::string unreadable_text = kiln::recipe_list::kUnreadable;
    constexpr size_t kStride = 0x2008, kCount = 0x2000;
    constexpr uint32_t kBig = 0x1000, kTwo = 0x2001, kThree = 0x3002, kFour = 0x4003, kNew = 0x5004, kMore = 0x6005;  // slots 0..5
    static uint8_t memory[0x30000];  // recipe records from a 64 KiB boundary on: what a wrong count offset reads is known
    uint8_t* const pool = reinterpret_cast<uint8_t*>((reinterpret_cast<uintptr_t>(memory) + 0xffff) & ~uintptr_t{0xffff});
    std::vector<uint8_t> lists(8 * kStride);
    uint64_t ws_bits[1] = {0x0F};
    uint32_t ws_keys[8] = {kBig, kTwo, kThree, kFour};
    std::vector<uint64_t> bits(16), values(1024);
    std::vector<uint32_t> keys(1024);
    uint32_t rows = 0;
    const auto recipe = [&](uint32_t workshop) {  // a record of `workshop`'s, in the recipe map
        uint8_t* at = pool + 0x1000 + rows * 0x40;
        const uint32_t id = 0x900000 + rows++;
        std::memcpy(at + kc::L.r_id, &id, 4);
        std::memcpy(at + kc::L.r_wid, &workshop, 4);
        uint32_t slot = id & 1023;
        while ((bits[slot >> 6] >> (slot & 63)) & 1) slot = (slot + 1) & 1023;
        bits[slot >> 6] |= 1ull << (slot & 63);
        keys[slot] = id;
        values[slot] = reinterpret_cast<uint64_t>(at);
        return reinterpret_cast<uint64_t>(at);
    };
    const auto fill = [&](size_t slot, uint32_t workshop, uint16_t n) {
        for (uint16_t i = 0; i < n; ++i) {
            const uint64_t r = recipe(workshop);
            std::memcpy(lists.data() + slot * kStride + i * 8, &r, 8);
        }
        std::memcpy(lists.data() + slot * kStride + kCount, &n, 2);
    };
    const auto entry = [&](size_t slot, size_t i) {
        uint64_t r = 0;
        std::memcpy(&r, lists.data() + slot * kStride + i * 8, 8);
        return r;
    };
    const auto length = [&](size_t slot) {
        uint16_t n = 0;
        std::memcpy(&n, lists.data() + slot * kStride + kCount, 2);
        return n;
    };
    fill(0, kBig, 700), fill(1, kTwo, 3), fill(2, kThree, 2), fill(3, kFour, 1);

    static uint8_t reg[0x300];  // the recipe registry: the resource at +0x20, the recipe map at +0x100, the workshop map at +0x200
    const uint64_t resource = 1;
    std::memcpy(reg + 0x20, &resource, 8);
    map_header(reg + 0x100, bits.data(), keys.data(), values.data(), 1024, rows);
    map_header(reg + 0x200, ws_bits, ws_keys, lists.data(), 8, 4);
    kc::E.recipes_resource = 0x20, kc::E.recipes_map = 0x100, kc::N.ws_map = 0x200;
    kc::N.ws_stride = 0x1008, kc::N.ws_count = 0x1000, kc::N.ws_max = 0x200;  // the build record's
    const uintptr_t first_list = reinterpret_cast<uintptr_t>(lists.data());

    recipe_loader(0x2008, 0x2000, 0x400);
    kc::WorldState& ws = kc::g_ws[KILN_WORLD_CLIENT];
    ws = kc::WorldState{};
    ws.world = 1, ws.rreg = reinterpret_cast<uintptr_t>(reg);
    const Sizes sizes = kc::list_sizes(ws);
    kc::list_sizes(ws);
    size_t said = 0;
    for (const auto& line : fake::lines)
        said += line.find("the recipe list per workshop holds 1024 here instead of 512") != std::string::npos;
    check(sizes == Sizes{0x2008, 0x2000, 0x400} && said == 1, "the running code's numbers, said once for the world");

    bool unreadable = false;
    check(kc::first_recipe_of(ws, kTwo, &unreadable) == entry(1, 0) && !unreadable, "a workshop's first recipe");
    const uintptr_t two = kc::ws_array(ws.rreg, kTwo, sizes);
    check(two == first_list + kStride, "the second list lies the longer stride on");
    std::string why;
    const uint64_t added = recipe(kTwo), first = entry(1, 0), second = entry(1, 1), third = entry(1, 2);
    std::vector<uint8_t> want = lists;
    std::memcpy(want.data() + kStride + 3 * 8, &added, 8);
    want[kStride + kCount] = 4;
    check(kc::ws_add(kc::ws_list(ws.rreg, kTwo, two, sizes), added, &why) == 1 && lists == want,
          "add: appended, nothing else touched");
    check(kc::ws_swap(kc::ws_list(ws.rreg, kTwo, two, sizes), second, 0, &why) && length(1) == 3 && entry(1, 0) == first &&
              entry(1, 1) == third && entry(1, 2) == added && entry(1, 3) == 0,
          "swap: taken out, the rest moved down");
    const uintptr_t fresh = kc::ws_create(ws.rreg, kNew, sizes, &why);
    check(fresh == first_list + 4 * kStride &&
              kc::ws_add(kc::ws_list(ws.rreg, kNew, fresh, sizes), recipe(kNew), &why) == 1 && length(4) == 1,
          "a new workshop's list, and a recipe in it: " + why);

    // the hidden recipes: one past the 512th
    fake::active = 1, fake::recipe_rows = rows, fake::store_writes = true;
    const uint64_t kept = entry(0, 599), hidden_recipe = entry(0, 600), after_it = entry(0, 601);
    uint32_t hidden_id = 0;
    std::memcpy(&hidden_id, reinterpret_cast<const uint8_t*>(hidden_recipe) + kc::L.r_id, 4);
    auto visibility = std::make_shared<kc::registry::Visibility>();
    visibility->recipes = {hidden_id};
    kc::g_visibility.store(visibility);
    why.clear();
    check(kc::nc_registry_apply_visibility(&why) && length(0) == 699 && entry(0, 599) == kept && entry(0, 600) == after_it &&
              entry(0, 699) == 0,
          "a recipe past the 512th is hidden: " + why);

    // A mod whose numbers Kiln can't read: the record's numbers over the longer lists. Nothing is written.
    std::memset(fake::recipe_code, 0xCC, sizeof fake::recipe_code);
    ws = kc::WorldState{};
    ws.world = 2, ws.rreg = reinterpret_cast<uintptr_t>(reg);
    const Sizes record = kc::list_sizes(ws);
    check(record == Sizes{0x1008, 0x1000, 0x200}, "no numbers in the code: the record's");
    const std::vector<uint8_t> before = lists;
    check(kc::first_recipe_of(ws, kBig, &unreadable) == 0 && unreadable, "no template out of a list that does not check out");
    const uintptr_t big = kc::ws_array(ws.rreg, kBig, record);
    why.clear();
    check(kc::ws_add(kc::ws_list(ws.rreg, kBig, big, record), added, &why) == 0 && why == unreadable_text, "add refuses");
    why.clear();
    check(!kc::ws_swap(kc::ws_list(ws.rreg, kBig, big, record), after_it, 0, &why) && why == unreadable_text, "swap refuses");
    why.clear();
    check(kc::ws_create(ws.rreg, kMore, record, &why) == 0 && why == unreadable_text, "no new workshop's count is written");
    why.clear();
    check(!kc::nc_registry_apply_visibility(&why) && why == unreadable_text, "hiding refuses");
    check(lists == before && ws_bits[0] == 0x1F && ws_keys[5] == 0, "not one byte of the lists or the map changed");

    // The unmodified game: as before 0.2.0-dev.33.31, whatever the lists hold (one list, another workshop's recipe alone in it).
    recipe_loader(0x1008, 0x1000, 0x200);
    const uint8_t start[] = {0x40, 0x57, 0x48, 0x83, 0xEC, 0x70, 0x48, 0x83, 0x79, 0x20, 0x00, 0x48, 0x8B, 0xF9, 0x0F, 0x85};
    std::memcpy(fake::recipe_code, start, sizeof start);
    std::fill(lists.begin(), lists.end(), uint8_t{0});
    const uint64_t foreign = recipe(kTwo);
    std::memcpy(lists.data(), &foreign, 8);
    lists[0x1000] = 1;
    ws_bits[0] = 1;
    map_header(reg + 0x200, ws_bits, ws_keys, lists.data(), 8, 1);
    ws = kc::WorldState{};
    ws.world = 3, ws.rreg = reinterpret_cast<uintptr_t>(reg);
    const Sizes stock = kc::list_sizes(ws);
    unreadable = false, why.clear();
    check(stock.untouched && kc::first_recipe_of(ws, kBig, &unreadable) == foreign && !unreadable,
          "the unmodified game: a list's first recipe, whosever it is");
    const uint64_t own = recipe(kBig);
    check(kc::ws_add(kc::ws_list(ws.rreg, kBig, first_list, stock), own, &why) == 1 && entry(0, 1) == own && lists[0x1000] == 2,
          "the unmodified game: add is not checked");
    const uintptr_t made = kc::ws_create(ws.rreg, kMore, stock, &why);
    check(made == first_list + 5 * 0x1008 && why.empty() && ws_bits[0] == 0x21 && ws_keys[5] == kMore,
          "the unmodified game: nor is a new workshop's list");
}

// Kiln's pieces can lie 3.5 GB apart (near_real.h: the real near allocator): the tabs' rows, their subcategory rows and the
// recipe lists are placed where each reaches the others and the game's lists.
void craft_tabs_far_apart() {
    std::printf("== crafting menu: Kiln's pieces 3.5 GB apart\n");
    fake::RealNear real;
    const uintptr_t t = fake::kGameData, below = t - fake::kBelow;
    // below the menu (the nearer piece): room for the two tab rows and nothing more; above it and further down: room
    if (!real.map(t, 1 << 17) || !real.map_piece(t + fake::kAbove, 1 << 16) || !real.map(below, 1 << 16) ||
        !real.map_piece(t - 0x78000000, 1 << 16))
        return;
    real.piece(below, 2 * 0x38);
    auto& c = *new (reinterpret_cast<void*>(t)) fake::Craft{};
    constexpr uint32_t kAlch = 0xc86873f9;
    c.workshops.point_to(c.ws, 2);
    c.trees.point_to(c.tree, 2);
    c.tree[0].point_to(&c.tabs[0], 1);
    c.tree[1].point_to(&c.tabs[1], 2);
    c.tabs[0].sets.point_to(&c.sets[0], 1);
    c.tabs[1].sets.point_to(&c.sets[1], 2);
    c.tabs[2].sets.point_to(&c.sets[3], 1);
    for (int i = 0; i < 4; ++i) c.sets[i].entries.point_to(&c.entries[i], 1);
    const uintptr_t cfg = t;
    uintptr_t app = reinterpret_cast<uintptr_t>(&cfg);
    struct Restore {
        uintptr_t was_ui_app = kc::N.ui_app;
        bool was_menu = kc::N.menu;
        ~Restore() {
            kc::N.ui_app = was_ui_app, kc::N.menu = was_menu;
            kc::g_cm_adds.clear(), kc::g_cm_trees.clear(), kc::g_cm_recipes.clear(), kc::g_cm_headers.clear(), kc::g_cm_groups.clear();
        }
    } restore;
    kc::N.ui_app = reinterpret_cast<uintptr_t>(&app);
    kc::N.menu = true;
    kc::cm_layout();
    const uint32_t recipe = 42;
    KilnHandle h = 0;
    kc::g_near_real = &real;
    const bool added = kc::cm_set_add(7, kAlch, 0, KilnStr{"Far", 3}, &recipe, 1, &h) == KILN_OK;
    kc::cm_sync(static_cast<int32_t>(kAlch));
    kc::g_near_real = nullptr;
    const auto groups = kc::blob_at(reinterpret_cast<uintptr_t>(&c.tree[1]));
    const auto sets = kc::blob_at(groups.data + 0x30);
    uint32_t got = 0, kept = 0;
    if (sets.count == 3) {
        const auto mine = kc::blob_at(sets.data + 2 * 0x28ull + 0x20), games = kc::blob_at(sets.data + 0x20);
        if (mine.count == 1) std::memcpy(&got, reinterpret_cast<const void*>(mine.data), 4);
        if (games.count == 1) std::memcpy(&kept, reinterpret_cast<const void*>(games.data), 4);
    }
    check(added && groups.data != reinterpret_cast<uintptr_t>(&c.tabs[1]) && got == recipe && kept == c.entries[1],
          "a heading is shown with its recipe, the game's list beside it, though Kiln's pieces lie 3.5 GB apart");
}

// The stations' trees are built through OwnIo: their rows point at each other too.
void own_trees_far_apart() {
    std::printf("== stations' menus: Kiln's pieces 3.5 GB apart\n");
    fake::RealNear real;
    const uintptr_t t = fake::kGameData, below = t - fake::kBelow;
    if (!real.map_piece(t + fake::kAbove, 1 << 16) || !real.map(below, 1 << 16) || !real.map_piece(t - 0x78000000, 1 << 16))
        return;
    real.piece(below, 2 * 0x38);
    kc::g_own_near = {};
    kc::OwnIo io;
    kc::g_near_real = &real;
    const void* rows = io.alloc(t, 2 * 0x38);  // t: the collection
    const void* lists = io.alloc(t, 64);
    kc::g_near_real = nullptr;
    kc::g_own_near = {};
    check(rows && lists && fake::rel32_holds(reinterpret_cast<uintptr_t>(rows), reinterpret_cast<uintptr_t>(lists)),
          "a tree's rows reach each other");
}

// Villager own workshops (1.0): WorkshopResource.isNpc, workshopNameTag, stationItem fallback, two mods, and reload updates.
void npc_workshop_registry() {
    std::printf("== npc workshops (wr_add & parse_def)\n");
    // Reset WR layout cache and set up a synthetic WorkshopRegistry containing Fisher (0xc4acc104).
    kc::WR = {};
    constexpr uint32_t kFisher = 0xc4acc104u;
    constexpr uint64_t kCap = 16;
    uint8_t reg[0x200] = {};
    uint64_t bits[1] = {};
    uint32_t keys[kCap] = {};
    alignas(8) uint8_t values[kCap * 0x38] = {};
    const uint64_t fisher_slot = kFisher & (kCap - 1);
    bits[0] |= 1ull << fisher_slot;
    keys[fisher_slot] = kFisher;
    uint8_t* fval = values + fisher_slot * 0x38;
    fval[0] = 1;  // isNpc
    fval[1] = 0;  // ignoreInJournalUi
    std::memcpy(fval + 0x14, &kFisher, 4);
    const uint32_t fisher_name = 0x11111111u;
    std::memcpy(fval + 0x18, &fisher_name, 4);
    map_header(reg + kc::kWrMap, bits, keys, values, kCap, 1);

    const uint32_t was_rows = fake::recipe_rows;
    fake::recipe_rows = 1;
    fake::workshop_reg = reinterpret_cast<uintptr_t>(reg);

    kc::WorldState ws{};
    ws.names_built = true;
    // Fake summon item for Baker (with ItemInfo.name GUID at offset L.i_name = 0x48 -> FNV-1a).
    const int64_t was_i_name = kc::L.i_name;
    kc::L.i_name = 0x48;
    uint8_t baker_item_info[0x80] = {};
    const uint8_t baker_name_guid[16] = {1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16};
    std::memcpy(baker_item_info + kc::L.i_name, baker_name_guid, 16);
    kc::NameRec baker_item{};
    baker_item.id = 0xaa11bb22u;
    std::memset(baker_item.guid, 0x5a, 16);
    baker_item.info = reinterpret_cast<uintptr_t>(baker_item_info);
    ws.names["bakery.baker.tool"] = baker_item;

    // 1. Mod A villager workshop with npcWorkshop = true and explicit workshopNameTag.
    kc::Def d1{};
    d1.station = "workshop:11111111-2222-4333-8444-555555555555";
    d1.menu_workshop = kFisher;
    d1.station_item = "bakery.baker.tool";
    d1.npc_workshop = true;
    d1.workshop_name_tag = 0x77778888u;
    uint8_t g1[16];
    kc::guid_parse("11111111-2222-4333-8444-555555555555", g1);
    const uint32_t wid1 = kc::fnv1a(g1, 16);
    kc::wr_add(ws, KILN_WORLD_CLIENT, 1, wid1, d1);

    // 2. Mod B villager workshop (second mod) without explicit workshopNameTag -> falls back to station_item's name tag, still isNpc = 1.
    kc::Def d2{};
    d2.station = "workshop:22222222-3333-4444-8555-666666666666";
    d2.menu_workshop = kFisher;
    d2.station_item = "bakery.baker.tool";
    d2.npc_workshop = true;
    uint8_t g2[16];
    kc::guid_parse("22222222-3333-4444-8555-666666666666", g2);
    const uint32_t wid2 = kc::fnv1a(g2, 16);
    kc::wr_add(ws, KILN_WORLD_CLIENT, 1, wid2, d2);

    // 3. Plain station workshop: isNpc = 0.
    kc::Def d3{};
    d3.station = "workshop:33333333-4444-4555-8666-777777777777";
    d3.menu_workshop = kFisher;
    d3.npc_workshop = false;
    uint8_t g3[16];
    kc::guid_parse("33333333-4444-4555-8666-777777777777", g3);
    const uint32_t wid3 = kc::fnv1a(g3, 16);
    kc::wr_add(ws, KILN_WORLD_CLIENT, 1, wid3, d3);

    auto find_rec = [&](uint32_t wid) -> const uint8_t* {
        for (uint64_t i = 0; i < kCap; ++i)
            if (((bits[0] >> i) & 1) && keys[i] == wid) return values + i * 0x38;
        return nullptr;
    };
    auto rd32 = [](const uint8_t* p) { uint32_t v; std::memcpy(&v, p, 4); return v; };

    const uint8_t* r1 = find_rec(wid1);
    const uint8_t* r2 = find_rec(wid2);
    const uint8_t* r3 = find_rec(wid3);
    check(r1 && r1[0] == 1 && r1[1] == 1 && rd32(r1 + 0x14) == wid1 && rd32(r1 + 0x18) == 0x77778888u &&
              rd32(r1 + 0x1c) == baker_item.id && !std::memcmp(r1 + 0x20, baker_item.guid, 16),
          "NPC workshop sets isNpc=1, ignoreInJournalUi=1, explicit workshopNameTag, and summon item ref");
    check(r2 && r2[0] == 1 && r2[1] == 1 && rd32(r2 + 0x18) == kc::fnv1a(baker_name_guid, 16) && rd32(r2 + 0x1c) == baker_item.id,
          "second mod's NPC workshop gets its own slot and falls back to stationItem name tag");
    check(r3 && r3[0] == 0 && r3[1] == 1 && rd32(r3 + 0x18) == fisher_name, "station workshop keeps isNpc=0");

    // 4. Reload update: Mod A updates its workshopNameTag in place without adding a duplicate slot.
    uint32_t count_before = 0;
    std::memcpy(&count_before, reg + kc::kWrMap + kc::E.hm_count, 4);
    d1.workshop_name_tag = 0x9999aaaau;
    kc::wr_add(ws, KILN_WORLD_CLIENT, 1, wid1, d1);
    uint32_t count_after = 0;
    std::memcpy(&count_after, reg + kc::kWrMap + kc::E.hm_count, 4);
    check(count_after == count_before && rd32(r1 + 0x18) == 0x9999aaaau && r1[0] == 1,
          "reload updates mod-owned workshop metadata in place without growing the registry");

    // 4b. Reload changing stationItem updates item, itemRef, and fallback name tag in place (for a workshop without explicit workshopNameTag).
    uint8_t tool_v2_info[0x80] = {};
    const uint8_t tool_v2_name[16] = {16, 15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1};
    std::memcpy(tool_v2_info + kc::L.i_name, tool_v2_name, 16);
    kc::NameRec tool_v2{};
    tool_v2.id = 0xcc33dd44u;
    std::memset(tool_v2.guid, 0x7c, 16);
    tool_v2.info = reinterpret_cast<uintptr_t>(tool_v2_info);
    ws.names["bakery.baker.tool.v2"] = tool_v2;
    d2.station_item = "bakery.baker.tool.v2";
    kc::wr_add(ws, KILN_WORLD_CLIENT, 1, wid2, d2);
    std::memcpy(&count_after, reg + kc::kWrMap + kc::E.hm_count, 4);
    check(count_after == count_before && rd32(r2 + 0x1c) == tool_v2.id && !std::memcmp(r2 + 0x20, tool_v2.guid, 16) &&
              rd32(r2 + 0x18) == kc::fnv1a(tool_v2_name, 16) && r2[0] == 1,
          "reload changing stationItem updates item, itemRef, and fallback name in place");

    // 4c. Late WorkshopRegistry load: a call before the registry has entries does not block a later retry.
    kc::Def d4{};
    d4.station = "workshop:77777777-8888-4999-8aaa-bbbbbbbbbbbb";
    d4.menu_workshop = kFisher;
    d4.station_item = "bakery.baker.tool";
    d4.npc_workshop = true;
    d4.workshop_name_tag = 0x42424242u;
    uint8_t g4[16];
    kc::guid_parse("77777777-8888-4999-8aaa-bbbbbbbbbbbb", g4);
    const uint32_t wid4 = kc::fnv1a(g4, 16);
    fake::workshop_reg = 0;
    kc::wr_add(ws, KILN_WORLD_CLIENT, 1, wid4, d4);
    check(!ws.wr_slots.count(wid4), "wr_add before WorkshopRegistry is ready does not cache a missing slot");
    fake::workshop_reg = reinterpret_cast<uintptr_t>(reg);
    kc::wr_add(ws, KILN_WORLD_CLIENT, 1, wid4, d4);
    const uint8_t* r4 = find_rec(wid4);
    check(r4 && r4[0] == 1 && rd32(r4 + 0x18) == 0x42424242u, "wr_add succeeds once WorkshopRegistry is ready");

    // Vanilla Fisher record untouched.
    check(rd32(fval + 0x18) == fisher_name && fval[0] == 1 && fval[1] == 0, "vanilla Fisher workshop record untouched");

    // 5. parse_def validation of npcWorkshop & workshopNameTag (valid with workshop:<guid>, refused without).
    const bool was_on = kc::N.on;
    kc::N.on = true;
    std::string report;
    const std::string ok_json = R"({"guid":"44444444-5555-4666-8777-888888888888","name":"test.npc_ws_recipe","station":"workshop:11111111-2222-4333-8444-555555555555","menu":"0xc4acc104","npcWorkshop":true,"workshopNameTag":"0x12345678","inputs":[{"item":"Material_T1_Wood_Logs","count":1}],"outputs":[{"item":"Material_T1_Wood_Logs","count":1}]})";
    check(kc::nc_define(11, KILN_CONTENT_RECIPES, ok_json, false, "test", &report) == KILN_OK,
          "nc_define accepts npcWorkshop and workshopNameTag with workshop:<guid>: " + report);
    const std::string ok_json_b = R"({"guid":"88888888-9999-4aaa-8bbb-cccccccccccc","name":"test.npc_ws_recipe_b","station":"workshop:22222222-3333-4444-8555-666666666666","menu":"0xc4acc104","npcWorkshop":true,"inputs":[{"item":"Material_T1_Wood_Logs","count":1}],"outputs":[{"item":"Material_T1_Wood_Logs","count":1}]})";
    check(kc::nc_define(12, KILN_CONTENT_RECIPES, ok_json_b, false, "test", &report) == KILN_OK,
          "second mod defines its own NPC workshop recipe: " + report);
    const std::string bad_npc = R"({"guid":"55555555-6666-4777-8888-999999999999","name":"test.bad_npc_ws","station":"0xc4acc104","npcWorkshop":true,"inputs":[{"item":"Material_T1_Wood_Logs","count":1}],"outputs":[{"item":"Material_T1_Wood_Logs","count":1}]})";
    check(kc::nc_define(11, KILN_CONTENT_RECIPES, bad_npc, false, "test", &report) == KILN_ERR_INVALID_ARGUMENT &&
              report.find("npcWorkshop") != std::string::npos,
          "nc_define refuses npcWorkshop without workshop:<guid>: " + report);
    const std::string bad_tag = R"({"guid":"66666666-7777-4888-8999-aaaaaaaaaaaa","name":"test.bad_ws_tag","station":"workshop:11111111-2222-4333-8444-555555555555","workshopNameTag":"0x0","inputs":[{"item":"Material_T1_Wood_Logs","count":1}],"outputs":[{"item":"Material_T1_Wood_Logs","count":1}]})";
    check(kc::nc_define(11, KILN_CONTENT_RECIPES, bad_tag, false, "test", &report) == KILN_ERR_INVALID_ARGUMENT &&
              report.find("workshopNameTag") != std::string::npos,
          "nc_define refuses zero workshopNameTag: " + report);

    // 6. Mod A unloaded while its crafting menu is open: shown_workshop must NOT fall back to Fisher (0xc4acc104)
    // for an orphaned workshop, while Mod B's live workshop stays unaffected; reloading Mod A restores it.
    fake::Craft c{};
    c.ws[0] = kFisher;
    c.workshops.point_to(c.ws, 1);
    const uintptr_t cfg = reinterpret_cast<uintptr_t>(&c);
    uintptr_t app = reinterpret_cast<uintptr_t>(&cfg);
    const uintptr_t was_ui_app = kc::N.ui_app;
    const bool was_menu = kc::N.menu;
    kc::N.ui_app = reinterpret_cast<uintptr_t>(&app);
    kc::N.menu = true;

    check(static_cast<uint32_t>(kc::shown_workshop(static_cast<int32_t>(wid1), false)) == kFisher,
          "live Mod A workshop falls back to its menu workshop before own_build publishes it");
    check(static_cast<uint32_t>(kc::shown_workshop(static_cast<int32_t>(wid2), false)) == kFisher,
          "live Mod B workshop falls back to its menu workshop before own_build publishes it");

    uint8_t rguid1[16];
    kc::guid_parse("44444444-5555-4666-8777-888888888888", rguid1);
    {
        std::lock_guard lock(kc::store_mutex());
        if (kc::DefPtr p = kc::find_def(KILN_CONTENT_RECIPES, rguid1)) p->orphan = true;
    }
    check(static_cast<uint32_t>(kc::shown_workshop(static_cast<int32_t>(wid1), false)) == wid1,
          "unloaded Mod A workshop open in UI does not leak Fisher's menu via shown_workshop");
    check(static_cast<uint32_t>(kc::shown_workshop(static_cast<int32_t>(wid2), false)) == kFisher,
          "Mod B stays unaffected while Mod A is unloaded");

    // Reload Mod A: re-defining adopts the orphaned definition and restores live lookup.
    check(kc::nc_define(11, KILN_CONTENT_RECIPES, ok_json, false, "test", &report) == KILN_OK,
          "Mod A reloads its NPC workshop recipe: " + report);
    check(static_cast<uint32_t>(kc::shown_workshop(static_cast<int32_t>(wid1), false)) == kFisher,
          "reloaded Mod A workshop is live again");

    kc::N.ui_app = was_ui_app;
    kc::N.menu = was_menu;
    kc::N.on = was_on;

    kc::L.i_name = was_i_name;
    fake::workshop_reg = 0;
    fake::recipe_rows = was_rows;
}

// A mod's own workshop (a recipe's "station": "workshop:<guid>" with "menu"): its open menu shows the lists of the workshop it
// names, but not any more once its mod is unloaded, while another mod's stays as it is.
void own_workshop_unloaded() {
    std::printf("== crafting menu: a mod's own workshop, its mod unloaded while the menu is open\n");
    constexpr uint32_t kFisher = 0xc4acc104;
    static fake::Craft c{};
    c.ws[0] = kFisher;
    c.workshops.point_to(c.ws, 1);
    const uintptr_t cfg = reinterpret_cast<uintptr_t>(&c);
    uintptr_t app = reinterpret_cast<uintptr_t>(&cfg);
    struct Restore {
        uintptr_t was_ui_app = kc::N.ui_app;
        bool was_on = kc::N.on, was_menu = kc::N.menu;
        ~Restore() { kc::N.ui_app = was_ui_app, kc::N.on = was_on, kc::N.menu = was_menu; }
    } restore;
    kc::N.ui_app = reinterpret_cast<uintptr_t>(&app);
    kc::N.on = kc::N.menu = true;
    const auto recipe = [](const char* guid, const char* workshop) {
        return std::string(R"({"guid":")") + guid + R"(","name":"test.)" + guid + R"(","station":"workshop:)" + workshop +
               R"(","menu":"0xc4acc104","inputs":[{"item":"Material_T1_Wood_Logs","count":1}],"outputs":[{"item":"Material_T1_Wood_Logs","count":1}]})";
    };
    const auto id_of = [](const char* workshop) {
        uint8_t g[16];
        kc::guid_parse(workshop, g);
        return kc::fnv1a(g, 16);
    };
    const char *rec_a = "44444444-5555-4666-8777-888888888888", *ws_a = "11111111-2222-4333-8444-555555555555";
    const char *rec_b = "88888888-9999-4aaa-8bbb-cccccccccccc", *ws_b = "22222222-3333-4444-8555-666666666666";
    const uint32_t a = id_of(ws_a), b = id_of(ws_b);
    const auto shown = [](uint32_t w) { return static_cast<uint32_t>(kc::shown_workshop(static_cast<int32_t>(w), false)); };
    std::string report;
    check(kc::nc_define(11, KILN_CONTENT_RECIPES, recipe(rec_a, ws_a), false, "test", &report) == KILN_OK, "mod A's recipe: " + report);
    check(kc::nc_define(12, KILN_CONTENT_RECIPES, recipe(rec_b, ws_b), false, "test", &report) == KILN_OK, "mod B's recipe: " + report);
    check(shown(a) == kFisher && shown(b) == kFisher, "both show the lists of the workshop they name");
    uint8_t g[16];
    kc::guid_parse(rec_a, g);
    {
        std::lock_guard lock(kc::store_mutex());
        if (kc::DefPtr p = kc::find_def(KILN_CONTENT_RECIPES, g)) p->orphan = true;  // its mod is unloaded
    }
    check(shown(a) == a, "mod A is unloaded: its open menu doesn't turn into the Fisher's");
    check(shown(b) == kFisher, "mod B's stays");
    check(kc::nc_define(11, KILN_CONTENT_RECIPES, recipe(rec_a, ws_a), false, "test", &report) == KILN_OK && shown(a) == kFisher,
          "mod A loaded again: as before: " + report);
}

// The picture beside a workshop's name in a recipe's requirements: the game scans the data's workshop records (content/WorkshopAll, not
// the registry's hash map the name comes from) for the workshop's id and draws the item that record names (client 27410447 0xc8cd65).
void own_workshop_picture() {
    std::printf("== a mod's own workshop: the item whose picture stands for it\n");
    namespace gf = kiln::gate::functions;
    static bool verified = false, resolved = true;
    static KilnGameFuncFn after = nullptr;
    KilnGateFunctionsApi gate{};
    gate.header.size = sizeof gate;
    gate.state = [](uint32_t id) -> uint32_t {
        return resolved && id == gf::content::workshopAll::kStableId ? KILN_GF_STATE_RESOLVED : 0;
    };
    gate.subscribe = [](KilnOwner, const KilnGameFuncSubDesc* desc, KilnGameFuncFn fn, void*, KilnHandle* h) -> KilnResult {
        if (desc->func_id != gf::content::workshopAll::kStableId || desc->phase != KILN_GF_PHASE_AFTER) return KILN_ERR_NOT_FOUND;
        after = fn;
        *h = 1;
        return KILN_OK;
    };
    const auto* was_gate = gf::bound();
    gf::bind(&gate);
    fake::api.feature = [](KilnStr) { return true; };  // even the unknown build matches the signature
    fake::api.build_info = [](KilnBuildInfo* b) -> KilnResult {
        b->side = fake::side(), b->verified = verified, b->hooks_enabled = 1;
        return KILN_OK;
    };
    auto& s = kc::nc_subs();
    const auto boot = [&](bool client, bool known, bool address) {
        s.workshop_all.reset();
        after = nullptr;
        fake::lines.clear();
        fake::client = client, verified = known, resolved = address;
        kc::install_workshop_list(s);
    };
    boot(false, true, true);
    check(!after && fake::lines.empty(), "no hook or warning on the dedicated server");
    boot(true, false, true);
    check(!after && fake::lines.size() == 1 && fake::logged("content.workshop_list"), "an unknown client even with a match: one warning and no hook");
    boot(true, true, false);
    check(!after && fake::lines.size() == 1 && fake::logged("content.workshop_list"), "no address: one warning and no hook");
    boot(true, true, true);
    check(after && fake::lines.empty(), "the verified client subscribes to the accessor");
    struct Rec {
        uint8_t npc, journal, pad[2], guid[16];
        uint32_t id, name, item;
        uint8_t ref[16];
        uint32_t masks[2];
    };
    static_assert(sizeof(Rec) == 0x38 && offsetof(Rec, id) == 0x14 && offsetof(Rec, item) == 0x1c && offsetof(Rec, masks) == 0x30);
    constexpr uint32_t kBench = 0x4da88f73, kBenchItem = 0x101, kForge = 0x8dca2c49, kForgeItem = 0x102;
    struct Registry {
        uint8_t head[0x40];
        uint8_t map[0x60];
        uint64_t bits[4];
        uint32_t keys[256];
        Rec values[256];
    };
    static Rec data[2];
    static Registry a, b;
    const auto fill = [&](Registry& r) {
        r = Registry{};
        const auto put = [&](int64_t at, auto v) { std::memcpy(r.map + at, &v, sizeof v); };
        put(kc::E.hm_bits, reinterpret_cast<uintptr_t>(r.bits)), put(kc::E.hm_cap, uint64_t(256));
        put(kc::E.hm_keys, reinterpret_cast<uintptr_t>(r.keys)), put(kc::E.hm_values, reinterpret_cast<uintptr_t>(r.values));
        put(kc::E.hm_count, uint32_t(2));
        for (const Rec& rec : data) {
            const uint32_t slot = rec.id & 255;
            r.bits[slot >> 6] |= 1ull << (slot & 63), r.keys[slot] = rec.id, r.values[slot] = rec;
        }
    };
    data[0] = Rec{}, data[0].id = kBench, data[0].name = 11, data[0].item = kBenchItem, data[0].masks[0] = 6;
    data[1] = Rec{}, data[1].id = kForge, data[1].name = 12, data[1].item = kForgeItem;
    fill(a), fill(b);

    struct Span {
        const Rec* data;
        uint64_t count;
    };
    // the game's accessor with Kiln's hook behind it
    const auto all = [&](Registry& r, uint32_t flags = 0) {
        Span s{data, 2};
        KilnCallFrame frame{};
        frame.gpr[0] = reinterpret_cast<uintptr_t>(&s), frame.gpr[1] = reinterpret_cast<uintptr_t>(&r);
        frame.rax = reinterpret_cast<uintptr_t>(&s);
        KilnGameFuncCall call{};
        call.size = sizeof call;
        call.func_id = kiln::gate::functions::content::workshopAll::kStableId;
        call.frame = &frame;
        call.flags = flags;
        if (after) after(&call, nullptr);
        return s;
    };
    const auto picture = [&](Registry& r, uint32_t id) {  // the requirement row: the first record with the id, else no item
        const Span s = all(r);
        for (uint64_t i = 0; i < s.count; ++i)
            if (s.data[i].id == id) return s.data[i].item;
        return 0u;
    };

    const int64_t was_name = kc::L.i_name;
    const uint32_t was_rows = fake::recipe_rows;
    kc::L.i_name = 0;
    fake::recipe_rows = 2;
    static uint8_t item[2][16] = {{1, 2, 3}, {4, 5, 6}};
    check(all(a).data == data && all(a).count == 2, "before the first world: the game's own pointer");
    kc::reset_ws(KILN_WORLD_CLIENT, 0x7000, 1);
    kc::WorldState& ws = kc::g_ws[KILN_WORLD_CLIENT];
    std::vector<kc::DefPtr> defs;
    const auto publish = [&] { kc::own_workshops_sync(ws, defs); };
    const auto station = [&](const char* name, uint32_t id, int i) {
        kc::NameRec r{id, {uint8_t(id)}, reinterpret_cast<uintptr_t>(item[i])};
        ws.names[name] = r, ws.names_built = true;
    };
    const auto own = [&](const char* guid, const char* item_name, bool sync = true) {
        kc::Def& d = *defs.emplace_back(std::make_shared<kc::Def>());
        d.id = static_cast<uint32_t>(defs.size());
        d.kind = KILN_CONTENT_RECIPES, d.station = std::string("workshop:") + guid, d.menu_workshop = kBench, d.station_item = item_name;
        uint8_t g[16];
        kc::guid_parse(guid, g);
        const uint32_t id = kc::fnv1a(g, 16);
        kc::wr_add(ws, KILN_WORLD_CLIENT, 0x7000, id, d);
        ws.listed[d.id] = 1, ws.recipe_ws[d.id] = id;
        if (sync) publish();
        return id;
    };
    fake::workshop_reg = reinterpret_cast<uintptr_t>(&a);
    check(all(a).data == data && all(a).count == 2, "no workshop of a mod's: the game's own list, untouched");
    station("signbench", 0x201, 0), station("brewery", 0x202, 1);
    const uint32_t sign = own("11111111-2222-4333-8444-555555555555", "signbench");
    bool found = false;
    kc::MapView m;
    check(kc::map_view(reinterpret_cast<uintptr_t>(a.map), &m) && kc::map_slot(m, sign, &found) >= 0 && found, "the workshop is in the registry's map: it has a name");
    check(picture(a, sign) == 0x201, "its picture is the station item's");
    const Span first = all(a);
    const auto lines = fake::lines.size();
    check(all(a).data == first.data && fake::logged("the client workshop list has 2 game and 1 added workshop(s)") &&
          fake::lines.size() == lines, "asked again: the same list, no repeated log");
    check(all(a, KILN_GF_CALL_UNWINDING).data == data && all(a, KILN_GF_CALL_CANCELLED).data == data, "no result to edit during unwind or cancellation");
    check(first.count == 3 && !first.data[2].npc && first.data[2].name == kc::fnv1a(item[0], 16) &&
          first.data[2].ref[0] == 1 && first.data[2].masks[0] == data[0].masks[0], "a station's name, reference and inherited upgrade masks");
    const uint32_t brew = own("22222222-3333-4444-8555-666666666666", "brewery");
    check(picture(a, brew) == 0x202 && picture(a, sign) == 0x201, "a second one: both have theirs");
    check(first.count == 3 && first.data[2].id == sign, "a list the game still holds stays as it was");
    const Span now = all(a);
    check(now.count == 4 && !std::memcmp(now.data, data, sizeof data), "the game's records come first, unchanged");
    check(picture(a, kBench) == kBenchItem && picture(a, kForge) == kForgeItem, "the game's workshops keep their pictures");
    check(now.count == 4 && now.data[2].journal == 1 && now.data[3].journal == 1, "the journal's crafting pages skip a mod's workshop");
    check(all(b).data == data && all(b).count == 2, "another registry's list is not touched");
    own("11111111-2222-4333-8444-555555555555", "brewery");
    check(all(a).count == 4 && picture(a, sign) == 0x201, "two mods share a workshop: first station wins, just one row");
    check(all(a).data[2].id == sign && all(a).data[2].name == kc::fnv1a(item[0], 16), "and the name goes with that station's picture");
    defs[0]->orphan = true;
    ws.listed.erase(1);
    publish();
    check(picture(a, sign) == 0x202 && all(a).count == 4, "first owner gone: use the remaining station's item");
    ws.listed.clear();
    publish();
    check(all(a).data == data && all(a).count == 2, "last listing removed: no stale stations in Player Bases");
    defs[0]->orphan = false, defs[0]->station_item = "brewery";
    ws.listed[1] = 1;
    publish();
    check(picture(a, sign) == 0x202 && all(a).count == 3, "reload changes the station item, though the registry already has the id");

    // Kiln's state of the world begins anew while the registry stays as it is, with the workshop in its map
    kc::reset_ws(KILN_WORLD_CLIENT, 0x7000, 2);
    defs.clear();
    station("signbench", 0x201, 0);
    own("11111111-2222-4333-8444-555555555555", "signbench");
    check(picture(a, sign) == 0x201 && all(a).count == 3, "a workshop already in the map keeps its picture");
    check(all(a).data == first.data, "rejoining with identical records reuses the published list");

    kc::reset_ws(KILN_WORLD_CLIENT, 0x7000, 3);
    defs.clear();
    fill(a);
    check(all(a).data == data && all(a).count == 2, "a new session starts with the game's list");
    station("signbench", 0x203, 0);
    own("11111111-2222-4333-8444-555555555555", "signbench");
    check(picture(a, sign) == 0x203 && all(a).count == 3, "and takes that session's workshops");
    for (unsigned i = 1; i < 200; ++i) {
        char guid[40];
        std::snprintf(guid, sizeof guid, "%08x-3333-4444-8555-666666666666", i);
        own(guid, "signbench", false);
    }
    publish();
    // The journal job takes a span, does other work, then reads it after the world thread has cleared the list.
    std::atomic<int> phase{0};
    bool intact = false;
    std::thread reader([&] {
        const Span many = all(a);
        phase.store(1);
        phase.notify_one();
        phase.wait(1);
        intact = many.count == 202 && many.data[201].item == 0x203 && !std::memcmp(many.data, data, sizeof data) && all(a).data == data;
    });
    phase.wait(0);
    kc::reset_ws(KILN_WORLD_CLIENT, 0, 0);
    phase.store(2);
    phase.notify_one();
    reader.join();
    check(intact, "a job can finish reading 200 registered stations behind the game's records across world teardown");
    check(all(a).data == data && first.count == 3 && first.data[2].item == 0x201,
          "back at the menu: the original pointer, earlier readers still see their own lists");
    defs.clear();
    kc::reset_ws(KILN_WORLD_CLIENT, 0x7000, 4);
    data[0].id = sign;  // a mod happens to name a workshop in the original list
    fill(a);
    own("11111111-2222-4333-8444-555555555555", "signbench");
    check(all(a).data == data && all(a).count == 2, "only a game workshop id: the exact game list");
    kc::reset_ws(KILN_WORLD_CLIENT, 0, 0);
    s.workshop_all.reset();
    gf::bind(was_gate);
    fake::api.feature = nullptr, fake::api.build_info = nullptr;
    fake::workshop_reg = 0, fake::recipe_rows = was_rows, kc::L.i_name = was_name;
}

}  // namespace

int main() {
    menu_groups();
    crafted();
    unlocked_by();
    recipe_record();
    recipe_record_robust();
    item_record();
    menu_order();
    craft_menu_tree();
    craft_tabs();
    craft_tabs_station();
    recipe_lists();
    craft_tabs_far_apart();
    own_trees_far_apart();
    npc_workshop_registry();
    own_workshop_unloaded();
    own_workshop_picture();
    std::printf(failures ? "menugroup-test: %d FAILED\n" : "menugroup-test: all passed\n", failures);
    return failures ? 1 : 0;
}

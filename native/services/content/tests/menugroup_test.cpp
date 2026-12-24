// SPDX-License-Identifier: MIT
// kiln.content, since 0.2.0-dev.30.5: a recipe definition's "menuGroup" (a tab of a crafting menu the game has, "0x<workshop>/<tab GUID>[/<list
// GUID>]", parse_menu_group) and "trackCrafted" (the game's "crafted once" completion query on the recipe's own id, crafted_query), on the host:
// newcontent.cpp over the fakes of itemfind_test.cpp, with the game's reflection of keen::KnowledgeQueryData and its enums (client 26430625)
// and an Alchemist menu for the registration order of new recipes (#356). Since 0.2.0-dev.33.23: kiln.craftmenu's tabs and
// subcategories (cm_plan, cm_build, cm_tabs) in a menu laid out as the game's keen::FbUiCraftingRecipeCollection.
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

KilnApi api = [] {
    KilnApi a{};
    a.size = sizeof a;
    a.log = &api_log;
    a.service = &service;
    a.symbol = &symbol;
    a.constant = &constant;
    a.side = &side;
    a.world = &world;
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
void* near_alloc(uintptr_t anchor, size_t n) {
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
uintptr_t active_world() { return 0; }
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
    if (t != "keen::KnowledgeQueryData") return -1;
    const std::string f(field);  // the game's reflection, client 26430625
    return f == "knowledgeOrQueryId" ? 0 : f == "compareValue" ? 4 : f == "compareOperator" ? 8 : f == "type" ? 9 : f == "isExplicitPlayerKnowledgeQuery" ? 10 : -1;
}
uint32_t type_size(const char* type) {
    const std::string t(type);
    return t == "keen::FbUiCraftingRecipeGroup" ? 0x38 : t == "keen::FbUiCraftingRecipeSet" ? 0x28 : 0;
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

    // the menu as written: the game's two tabs, then Spells (four headings, no unnamed list) and Extra (its own list)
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
    check(sets_of(1).count == 2 && recipes_of(1, 0) == ids({504}) && recipes_of(1, 1) == ids({11}) && same_label(1, 1, old),
          "-1 before any Kiln tab: the game's last tab");
    check(!std::memcmp(reinterpret_cast<const void*>(group(2) + 0x20), add(spells)->label, 16) &&
              !std::memcmp(reinterpret_cast<const void*>(group(2) + 0x10), c.tabs[1].icon, 16),
          "Spells: its label, the icon of the game's tab 0");
    check(sets_of(2).count == 4 && same_label(2, 0, core) && recipes_of(2, 0) == ids({1, 2}) && recipes_of(2, 1) == ids({3}) &&
              same_label(2, 2, last) && recipes_of(2, 2) == ids({4}) && recipes_of(2, 3) == ids({5}),
          "Spells: Core, Evocation, Last (-1 after it), ByIndex (index 2), each under its own label, no unnamed list");
    check(sets_of(3).count == 3 && recipes_of(3, 0) == ids({9}) && label_of(3, 0) == std::array<uint8_t, 16>{} && recipes_of(3, 1) == ids({12}) &&
              label_of(3, 1) != std::array<uint8_t, 16>{} && recipes_of(3, 2) == ids({13}),
          "Extra: its own unnamed list first, then its headings in add order");
    check(kc::g_cm_recipes == std::set<uint32_t>{1, 2, 3, 4, 5, 9, 11, 12, 13} && !kc::g_cm_recipes.count(70),
          "Kiln lists those recipes, and not the refused one's (no other tab took it)");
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
          "tabs: Spells at index 2, by its handle, with its headings in order");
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
    check(kc::blob_at(reinterpret_cast<uintptr_t>(&c.tree[1])).count == 3 && sets_of(2).count == 2 && recipes_of(2, 0) == ids({5}) &&
              same_label(2, 0, by_index) && same_label(2, 1, only),
          "Bare is tab 2 now: ByIndex (index 2) lands in it, then Bare's heading; no unnamed list");
    check(kc::cm_remove(only) == KILN_OK && kc::cm_remove(by_index) == KILN_OK, "Bare's headings removed");
    kc::cm_sync(static_cast<int32_t>(kAlch));
    check(sets_of(2).count == 1 && label_of(2, 0) == std::array<uint8_t, 16>{} && recipes_of(2, 0).empty(),
          "Bare with no heading left: one unnamed list again, never a tab with no list");
    check(kc::cm_remove(bare) == KILN_OK, "Bare removed");
}

}  // namespace

int main() {
    menu_groups();
    crafted();
    recipe_record();
    recipe_record_robust();
    item_record();
    menu_order();
    craft_menu_tree();
    craft_tabs();
    std::printf(failures ? "menugroup-test: %d FAILED\n" : "menugroup-test: all passed\n", failures);
    return failures ? 1 : 0;
}

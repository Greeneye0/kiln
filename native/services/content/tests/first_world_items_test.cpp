// SPDX-License-Identifier: MIT
// 33.41: an item a mod adds through the `items` registry in the first world of a process, on the host. A dedicated server has
// one world only, so what the first world refuses it never has. The steps are the server's: the game's item registry is loaded,
// the world's items are put into it (newcontent.cpp nc_world_ready), and only then kiln.gamedata reads the world's lists
// (gamedata_res.cpp build_sections), over lateref_test.cpp's fake game. The registration, the entry's first values
// (registry_live.cpp over the repository's regmap), the store, the config walk and the sections are the real files; the ItemInfo
// reflection (configs with their tooltip rows, the item's ability) is made up here, readable from the start as the game's is.
//  - a new item whose like item has a mapped config (armor's bonus.health): the item is in the first world, with its value,
//    and the like item keeps its own; the same in a client's first world and in a second world;
//  - one whose like item has a tooltip row the registry names (attackSpeedShown);
//  - one with a debuff of its own, a buff of the game, before the world's buffs are read (in every world);
//  - one whose like item has no config at all (what always worked);
//  - what is refused before the world's lists are read says so, and does not name the build.
// Each case runs in a child process: a process's first world is what they are about.
#define LATEREF_REAL_REGISTRY
#define main lateref_baseline_main
#include "lateref_test.cpp"
#undef main

#include "../gamedata.h"
#include "../registry/schema_ir.h"
#include "../registry_live.h"

namespace fw {
constexpr uint32_t kImpacts = 0x130, kUi = 0x140, kSequences = 0x148;  // the made-up ItemInfo's lists (free bytes of fake::kItemSize)
constexpr uint32_t kHealth = 0x9d74c0c0, kDebuff = 0x5adb2644;          // regmap/common/items.json: bonus.health, debuff
constexpr uint32_t kSpeedRow = 0xce1adcb5;                               // the attack speed row's loca id
constexpr uint32_t kHealthRow = 0xf38b388c;                              // the health row's, by the regmap
constexpr uint32_t kHealthHash = 0x1001, kRefHash = 0x1002;
constexpr uint8_t kHealthTag = 0x4c;  // the health config's loca tag: 16 of these bytes
using kc::gd::TType;
uintptr_t rec(const TType& t) { return reinterpret_cast<uintptr_t>(&t); }
TType u8, u32, s32, guid, buff_ref, variant, variants, configs, health, debuff, row, rows, sequence, sequences, item;

void types() {
    using namespace kc::gd;
    u8 = {.name = "keen::uint8", .brief = "uint8", .size = 1, .kind = K_U8};
    u32 = {.name = "keen::uint32", .brief = "uint32", .size = 4, .kind = K_U32};
    s32 = {.name = "keen::sint32", .brief = "sint32", .size = 4, .kind = K_S32};
    guid = {.name = "keen::Guid", .brief = "Guid", .size = 16, .kind = K_GUID};
    buff_ref = {.name = "keen::ObjectReference<keen::BuffType>", .brief = "ObjectReference", .hash = 0x1003, .size = 16, .kind = K_REF};
    variant = {.name = "variant", .size = 12, .kind = K_BLOBVAR};
    variants = {.name = "variants", .size = 8, .kind = K_BLOBARRAY, .inner_rec = rec(variant)};
    configs = {.name = "keen::impact::Configurations", .brief = "Configurations", .hash = 0x1004, .size = 16, .kind = K_STRUCT};
    configs.fields = {{"simple", rec(variants), 0}, {"scaled", rec(variants), 8}};
    health = {.name = "keen::impact::Sint32ImpactConfig", .brief = "Sint32ImpactConfig", .hash = kHealthHash, .size = 28, .kind = K_STRUCT};
    health.fields = {{"configId", rec(u32), 0}, {"value", rec(s32), 4}, {"locaTag", rec(guid), 8}, {"valueFormat", rec(u8), 24}};
    debuff = {.name = "keen::impact::BuffTypeImpactConfig", .brief = "BuffTypeImpactConfig", .hash = kRefHash, .size = 20, .kind = K_STRUCT};
    debuff.fields = {{"configId", rec(u32), 0}, {"value", rec(buff_ref), 4}};
    row = {.name = "keen::ImpactUiValue", .brief = "ImpactUiValue", .hash = 0x1005, .size = 12, .kind = K_STRUCT};
    row.fields = {{"locaId", rec(u32), 0}, {"value", rec(s32), 4}, {"valueFormat", rec(u8), 8}, {"isSigned", rec(u8), 9}};
    rows = {.name = "keen::BlobArray<keen::ImpactUiValue>", .size = 8, .kind = K_BLOBARRAY, .inner_rec = rec(row)};
    item = {.name = "keen::ItemInfo", .brief = "ItemInfo", .hash = 0x1006, .size = fake::kItemSize, .kind = K_STRUCT};
    item.fields = {{"itemId", rec(u32), 0}, {"objectId", rec(guid), 4}, {"impactValues", rec(configs), kImpacts}, {"uiValues", rec(rows), kUi}};
}
std::vector<const TType*> all() {
    return {&u8, &u32, &s32, &guid, &buff_ref, &variant, &variants, &configs, &health, &debuff, &row, &rows, &item};
}
}  // namespace fw

// ============================================================================================= the service's other files, for the real ones
namespace kc {
KilnContentValue decode(const Field& f, const uint8_t* b) {  // whole numbers
    KilnContentValue v{};
    if (f.vt != KILN_CV_INT || f.bytes > 8) return v;
    int64_t i = 0;
    std::memcpy(&i, b, f.bytes);
    if (f.is_signed && f.bytes == 4) i = static_cast<int32_t>(i);
    v.type = f.vt, v.i = i, v.f = static_cast<double>(i);
    return v;
}
double as_double(const KilnContentValue& v) { return v.f; }
std::string show(const Field&, const KilnContentValue& v) { return std::to_string(v.i); }
std::string ref_text(const uint8_t g[16]) { return guid_text(g); }
size_t write_batch(std::vector<Write>& writes, uintptr_t*) {
    for (const Write& w : writes) std::memcpy(reinterpret_cast<void*>(w.addr), w.bytes, w.n);
    return writes.size();
}
bool patch_code_byte(uintptr_t, uint8_t, uint8_t) { return false; }
RecipeLayout RL;  // no recipes and no drop tables here
std::unordered_map<uint32_t, std::vector<uint8_t>> g_category_guid;
bool walk_drop_table(uintptr_t, std::vector<DropStackRef>*) { return false; }
bool clones_registry_known(const uint8_t[16]) { return false; }
const registry::Schema& registry_schema() {
    static const registry::Schema s = registry::generated_schema();
    return s;
}
namespace gd {
void buff_guid_note(const uint8_t[16]) {}
const TType* type_hash(uint32_t h) {
    for (const TType* t : fw::all())
        if (t->hash && t->hash == h) return t;
    return nullptr;
}
const TType* type_named(const std::string& n) {
    for (const TType* t : fw::all())
        if (t->name == n) return t;
    return nullptr;
}
const TType* TType::resolved() const { return this; }
const TType* TType::inner() const { return reinterpret_cast<const TType*>(inner_rec); }
const TType* TField::type() const { return reinterpret_cast<const TType*>(type_rec); }
const TField* TType::field(const std::string& n) const {
    for (const auto& f : fields)
        if (f.name == n) return &f;
    return nullptr;
}
}  // namespace gd
}  // namespace kc

namespace {
template <class T>
void put(uintptr_t at, T v) { std::memcpy(reinterpret_cast<void*>(at), &v, sizeof v); }
template <class T>
T get(uintptr_t at) {
    T v{};
    std::memcpy(&v, reinterpret_cast<const void*>(at), sizeof v);
    return v;
}
void put_list(uintptr_t header, uintptr_t data, uint32_t n) { put(header, static_cast<int32_t>(data - header)), put(header + 4, n); }
uintptr_t list_at(uintptr_t header) {
    const int32_t rel = get<int32_t>(header);
    return rel ? header + static_cast<intptr_t>(rel) : 0;
}
uintptr_t block(size_t n) { return reinterpret_cast<uintptr_t>(fake::alloc(n)); }

constexpr int32_t kLikeRow = 41;  // what the like item's tooltip says of its health config 40
struct Like {
    bool health = false, speed_row = false, debuff = false;
    bool own_tag = true;  // false: the health config names no row; the item has the registry's own row for the field
};
// The like item's own lists: its health config 40 with the tooltip row that shows it, an attack speed row of 1000 ms, a debuff.
void give(uintptr_t item, const Like& l) {
    const uint32_t nc = l.health + l.debuff, nr = l.health + l.speed_row;
    if (nc) {
        const uintptr_t list = block(12 * nc);
        put_list(item + fw::kImpacts, list, nc);
        uintptr_t v = list;
        auto variant = [&](uint32_t hash, uint32_t size) {
            const uintptr_t data = block(size);
            put(v, hash), put(v + 4, static_cast<int32_t>(data - (v + 4))), put(v + 8, size);
            v += 12;
            return data;
        };
        if (l.health) {
            const uintptr_t c = variant(fw::kHealthHash, 28);
            put(c, fw::kHealth), put<int32_t>(c + 4, 40);
            if (l.own_tag) std::memset(reinterpret_cast<void*>(c + 8), fw::kHealthTag, 16);
        }
        if (l.debuff) {
            const uintptr_t c = variant(fw::kRefHash, 20);
            put(c, fw::kDebuff);
            std::memset(reinterpret_cast<void*>(c + 4), 0x77, 16);
        }
    }
    if (nr) {
        uintptr_t r = block(12 * nr);
        put_list(item + fw::kUi, r, nr);
        if (l.health) {
            uint8_t tag[16];
            std::memset(tag, fw::kHealthTag, 16);
            put(r, l.own_tag ? kc::fnv1a(tag, 16) : fw::kHealthRow), put<int32_t>(r + 4, kLikeRow);
            r += 12;
        }
        if (l.speed_row) put(r, fw::kSpeedRow), put<int32_t>(r + 4, 1000);
    }
}
// The value of an item's config, and of its tooltip row, as the game reads them (-1: none)
int32_t config_of(uintptr_t item, uint32_t id) {
    const uintptr_t list = list_at(item + fw::kImpacts);
    for (uint32_t i = 0; list && i < get<uint32_t>(item + fw::kImpacts + 4); ++i) {
        const uintptr_t v = list + 12 * i, c = v + 4 + static_cast<intptr_t>(get<int32_t>(v + 4));
        if (get<uint32_t>(c) == id) return get<int32_t>(c + 4);
    }
    return -1;
}
int32_t row_of(uintptr_t item, uint32_t loca) {
    const uintptr_t list = list_at(item + fw::kUi);
    for (uint32_t i = 0; list && i < get<uint32_t>(item + fw::kUi + 4); ++i)
        if (get<uint32_t>(list + 12 * i) == loca) return get<int32_t>(list + 12 * i + 4);
    return -1;
}
uint32_t health_row() {
    uint8_t tag[16];
    std::memset(tag, fw::kHealthTag, 16);
    return kc::fnv1a(tag, 16);
}

KilnResult KILN_CALL list_nothing(uint32_t, KilnAssetKey*, size_t, size_t* n) { return *n = 0, KILN_OK; }
KilnResult KILN_CALL no_data(const KilnAssetKey*, const void**, size_t*) { return KILN_ERR_NOT_FOUND; }

constexpr uint32_t kBurning = 0x0b0ff001;

// The process as it is when its first world begins: the mods' registry sections are staged, no world has been read.
void start(const Like& like) {
    boot();
    fw::types();
    kc::self_relative = {fw::kImpacts, fw::kImpacts + 8, fw::kUi};
    fake::assets.resource_list = &list_nothing, fake::assets.resource_data = &no_data;  // the game's resources are readable, and none here
    fake::api.on_world_thread = [](uint32_t) -> bool { return true; };
    kc::RegistryLive in;
    in.schema = std::make_shared<const kc::registry::Schema>(kc::registry_schema());
    auto map = std::make_shared<kc::registry::map::RegMap>();
    std::vector<std::string> errors;
    check(kc::registry::map::load_dir(KILN_REGMAP_DIR, "server", "f0d824be7fcd48ebfe2458ff5c28da26060c2074e3ec1fcac587e5a1d508aeb2", map.get(), &errors),
          "the repository's regmap loads" + (errors.empty() ? std::string() : ": " + errors[0]));
    in.regmap = map;
    in.on_world_thread = [](uint32_t) { return true; };
    in.nums["buffs|game:burning"] = kBurning;
    kc::registry_live_install(std::move(in));
    worlds(true, true);
    give(server_base, like);
}
// A definition as registry_entries.cpp makes one of an `items` add: the like item's effective values are its first values.
bool add(const char* fields) {
    return define_text(std::string(R"({"guid":")") + kBlade + R"(","name":"Mod_Item","base":")" + fake::kBase +
                       R"(","registryId":"test-items:item","registryKind":"items","registryFields":)" + fields + "}");
}
uintptr_t in_server() { return fake::server_reg.get(id_of_text(kBlade)); }
uintptr_t in_client() { return fake::client_reg.get(id_of_text(kBlade)); }
std::string refusal() {
    for (const auto& l : fake::lines)
        if (l.find("not registered in the") != std::string::npos) return " (" + l + ")";
    return {};
}
// content.cpp try_ready: a world's items first, then kiln.gamedata's lists
void items_go_in(uint32_t kind, uintptr_t world) { kc::nc_world_ready(world, kind); }
void lists_are_read(uintptr_t world) {
    std::string why;
    check(kc::gd::build_sections(world, &why), "kiln.gamedata reads the world's lists" + (why.empty() ? why : ": " + why));
}
// An earlier world of this process, over again (gamedata_api.cpp gd_world_reset): the lists are emptied, the next world's items go in first
void a_world_was_here() {
    lists_are_read(fake::server_world);
    for (uint32_t s = KILN_GD_TEMPLATES; s <= KILN_GD_BALANCE; ++s) kc::gd::greg(s).clear();
}
void numbers(uintptr_t item, uint32_t config, int32_t want, int32_t likes, const std::string& what) {
    const int32_t now = config_of(item, config), like = config_of(server_base, config);
    check(now == want && like == likes, what + ": " + std::to_string(now) + ", the like item's " + std::to_string(like));
}

// The number the item's tooltip has for the bonus; the like item's stays its own.
void shows(uintptr_t item, int32_t want, uint32_t row = health_row()) {
    check(row_of(item, row) == want && row_of(server_base, row) == kLikeRow,
          "its tooltip shows " + std::to_string(want) + ": " + std::to_string(row_of(item, row)) + ", the like item's " +
              std::to_string(row_of(server_base, row)));
}

void case_config_first_world() {
    start({.health = true});
    check(add(R"({"bonus.health":55})"), "a mod adds an item like one with a health bonus");
    items_go_in(KILN_WORLD_SERVER, fake::server_world);
    const uintptr_t it = in_server();
    check(it != 0, "the item is in the server's first world, before its lists are read" + refusal());
    if (!it) return;
    numbers(it, fw::kHealth, 55, 40, "it has its own bonus");
    shows(it, 55);
    lists_are_read(fake::server_world);
    items_go_in(KILN_WORLD_SERVER, fake::server_world);
    check(in_server() == it, "and it is still that one item once the lists are read");
}

void case_config_client_first_world() {
    start({.health = true});
    check(add(R"({"bonus.health":55})"), "a mod adds an item like one with a health bonus");
    items_go_in(KILN_WORLD_CLIENT, fake::client_world);
    check(in_client() != 0, "the item is in a client's first world" + refusal());
    if (in_client()) numbers(in_client(), fw::kHealth, 55, 40, "with its own bonus"), shows(in_client(), 55);
}

// A config that names no row of its own, on an item that has the field's row all the same.
void case_config_without_its_tag() {
    start({.health = true, .own_tag = false});
    check(add(R"({"bonus.health":55})"), "a mod adds an item like one with a health bonus");
    items_go_in(KILN_WORLD_SERVER, fake::server_world);
    check(in_server() != 0, "the item is in the world" + refusal());
    if (in_server()) numbers(in_server(), fw::kHealth, 55, 40, "it has its own bonus"), shows(in_server(), 55, fw::kHealthRow);
}

// The bonus the like item has too: the row stays the game's, whose number need not be the config's.
void case_same_config() {
    start({.health = true});
    check(add(R"({"bonus.health":40})"), "a mod adds an item with the like item's own health bonus");
    items_go_in(KILN_WORLD_SERVER, fake::server_world);
    check(in_server() != 0, "the item is in the world" + refusal());
    if (in_server()) numbers(in_server(), fw::kHealth, 40, 40, "it has the bonus"), shows(in_server(), kLikeRow);
}

void case_config_second_world() {
    start({.health = true});
    a_world_was_here();
    check(add(R"({"bonus.health":55})"), "a mod adds an item like one with a health bonus");
    items_go_in(KILN_WORLD_SERVER, fake::server_world);
    check(in_server() != 0, "the item is in a later world" + refusal());
    if (in_server()) numbers(in_server(), fw::kHealth, 55, 40, "with its own bonus"), shows(in_server(), 55);
}

void case_row_first_world() {
    start({.speed_row = true});
    check(add(R"({"attackSpeedShown":0.5})"), "a mod adds an item like one that shows its attack speed");
    items_go_in(KILN_WORLD_SERVER, fake::server_world);
    check(in_server() != 0, "the item is in the server's first world" + refusal());
    if (in_server())
        check(row_of(in_server(), fw::kSpeedRow) == 500 && row_of(server_base, fw::kSpeedRow) == 1000,
              "with its own row: " + std::to_string(row_of(in_server(), fw::kSpeedRow)) + " ms, the like item's " + std::to_string(row_of(server_base, fw::kSpeedRow)));
}

void debuff(bool later) {
    start({.debuff = true});
    if (later) a_world_was_here();
    check(add(R"({"debuff":"game:burning"})"), "a mod adds an item with a debuff of its own");
    items_go_in(KILN_WORLD_SERVER, fake::server_world);
    check(in_server() != 0, std::string("the item is in the server's ") + (later ? "later" : "first") + " world" + refusal());
    if (!in_server()) return;
    const uintptr_t v = list_at(in_server() + fw::kImpacts), c = v + 4 + static_cast<intptr_t>(get<int32_t>(v + 4));
    check(kc::fnv1a(reinterpret_cast<const void*>(c + 4), 16) == kBurning, "its reference names the buff");
}
void case_debuff_first_world() { debuff(false); }
void case_debuff_later_world() { debuff(true); }

void case_plain_first_world() {
    start({});
    check(add(R"({"maxStack":7})"), "a mod adds an item like one without configs");
    items_go_in(KILN_WORLD_SERVER, fake::server_world);
    check(in_server() != 0, "the item is in the server's first world" + refusal());
}

// An edit that adds a config to an item needs one of the game's own to build it from: before those are read the answer is "not yet"
void case_words() {
    start({.health = true});
    kc::Entry e;
    e.id = fake::kBaseId, e.addr = server_base, e.name = fake::kBase;
    kc::GdConfigAdd a;
    std::string why;
    bool made = kc::gd_item_config_add(e, "impactValues.0x727d7f78", 0, &a, &why);
    check(!made && why == "the game's items are not read yet in this world", "before the world's lists are read: " + why);
    lists_are_read(fake::server_world);
    made = kc::gd_item_config_add(e, "impactValues.0x727d7f78", 0, &a, &why);
    check(!made && why.find("is not set anywhere in the game data") != std::string::npos, "once they are (this game has none of it): " + why);
}
}  // namespace

int run_cases(const char* test, const std::pair<const char*, void (*)()>* cases, size_t n) {
    std::string failed;
    for (size_t i = 0; i < n; ++i) {
        const auto& [name, fn] = cases[i];
        std::printf("== %s\n", name);
        std::fflush(stdout);
        const pid_t pid = fork();
        if (pid == 0) {
            fn();
            std::fflush(stdout);
            _exit(failures ? 1 : 0);
        }
        int status = 0;
        waitpid(pid, &status, 0);
        if (WIFSIGNALED(status) || WEXITSTATUS(status) != 0) {
            if (WIFSIGNALED(status)) std::printf("  FAIL the case crashed (signal %d)\n", WTERMSIG(status));
            failed += std::string(failed.empty() ? "" : ", ") + name;
        }
    }
    if (!failed.empty()) return std::printf("%s: FAILED: %s\n", test, failed.c_str()), 1;
    std::printf("%s: ok\n", test);
    return 0;
}

#ifndef REFUSED_ITEMS_TEST  // refused_items_test.cpp has its own cases over this game
int main() {
    const std::pair<const char*, void (*)()> cases[] = {
        {"first world of a server: the like item has a config", &case_config_first_world},
        {"first world of a client: the like item has a config", &case_config_client_first_world},
        {"a later world: the like item has a config", &case_config_second_world},
        {"first world: the like item has the same config value", &case_same_config},
        {"first world: the like item's config names no tooltip row", &case_config_without_its_tag},
        {"first world: the like item has a tooltip row", &case_row_first_world},
        {"first world: a debuff of its own", &case_debuff_first_world},
        {"a later world: a debuff of its own", &case_debuff_later_world},
        {"first world: the like item has no config", &case_plain_first_world},
        {"the words before the world's lists are read", &case_words},
    };
    return run_cases("first-world-items-test", cases, std::size(cases));
}
#endif

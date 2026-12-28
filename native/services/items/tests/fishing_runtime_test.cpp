// SPDX-License-Identifier: MIT
// kiln.fishing as kiln-items.dll runs it: the real fishing.cpp (its hook callback, its table, its capability row) over a
// fake KilnApi, a fake kiln.types and a stack frame and item records laid out as the game's catch handout has them
// (docs/re/fishing.md 4). Host, ASan/UBSan; no game.
//
// kiln-items.dll starts before kiln-types.dll (the services load in name order), so nothing here may count on kiln.types
// in fishing_resolve(): the item fields that tell a fish from a boot are read in fishing_ready().
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <map>
#include <string>
#include <string_view>
#include <vector>

#include "../fishing.cpp"
#include "fake_types.h"
#include "gf_test_shim.h"

namespace {
int failures = 0;
void check(bool ok, const char* why) {
    std::printf("%s %s\n", ok ? "PASS" : "FAIL", why);
    failures += !ok;
}

// ---- the services kiln-items.dll looks up ----
constexpr KilnOwner kItems = 7, kMod = 21;
uint8_t g_code[1024];  // stands for the handout function: only addresses inside it are used
const KilnTypesApi* g_types = nullptr;
bool g_site = true;
int g_mid_installs = 0;
KilnMidFn g_mid = nullptr;
std::map<std::string, std::pair<uint32_t, std::string>> g_rows;
std::vector<std::string> g_log;

KilnHooksApi g_hooks{};
KilnCapsApi g_caps{};
KilnApi g_api_table{};

uintptr_t at(size_t offset) { return reinterpret_cast<uintptr_t>(g_code) + offset; }

void setup_services() {
    g_hooks.header = {sizeof g_hooks, KILN_HOOKS_VERSION};
    g_hooks.mid = [](KilnOwner, uintptr_t, int32_t, KilnMidFn fn, void*, KilnHandle* out) -> KilnResult {
        ++g_mid_installs;
        g_mid = fn;
        *out = 1;
        return KILN_OK;
    };
    g_caps.header = {sizeof g_caps, KILN_CAPS_VERSION};
    g_caps.report = [](KilnOwner, KilnStr name, uint32_t state, uint32_t, KilnStr text) -> KilnResult {
        g_rows[std::string(name.ptr, name.len)] = {state, std::string(text.ptr, text.len)};
        return KILN_OK;
    };
    g_api_table.size = sizeof g_api_table;
    g_api_table.feature = [](KilnStr) -> bool { return g_site; };
    g_api_table.on_tick_thread = []() -> bool { return true; };
    g_api_table.symbol = [](KilnStr name, uintptr_t* out) -> KilnResult {
        static const std::map<std::string_view, size_t> k = {{"fishing/WaitForLootFish", 0},
                                                             {"fishing/WaitForLootFishAddItemCall", 333},
                                                             {"fishing/WaitForLootFishCommit", 352},
                                                             {"fishing/WaitForLootFishCleanup", 386}};
        const auto it = k.find(std::string_view(name.ptr, name.len));
        if (!g_site || it == k.end()) return KILN_ERR_NOT_FOUND;
        *out = at(it->second);
        return KILN_OK;
    };
    g_api_table.constant = [](KilnStr name, int64_t* out) -> KilnResult {
        static const std::map<std::string_view, int64_t> k = {
            {"fishing/iter.server", 0x130},     {"fishing/iter.network", 0xa0},    {"fishing/iter.items", 0x1d8},
            {"fishing/network.item", 0x38},     {"fishing/ctx.transition", 0x18},  {"fishing/additem.count_sp", 0x28},
            {"fishing/additem.item_sp", 0x20},  {"fishing/additem.err_sp", 0x30},  {"fishing/additem.rem_sp", 0x38}};
        const auto it = k.find(std::string_view(name.ptr, name.len));
        if (it == k.end()) return KILN_ERR_NOT_FOUND;
        *out = it->second;
        return KILN_OK;
    };
    g_api_table.service = [](KilnStr name, uint32_t) -> const void* {
        const std::string_view n(name.ptr, name.len);
        if (n == KILN_TYPES_SERVICE) return g_types;
        if (n == KILN_HOOKS_SERVICE) return &g_hooks;
        if (n == KILN_CAPS_SERVICE) return &g_caps;
        return nullptr;
    };
}

// ---- the item fields on a build (server 27410843's offsets) ----
constexpr uint32_t kDebugName = 0x10, kFishable = 0x7e4, kSpawnTable = 0xcc;
struct BuildFields {
    bool fishable = true, entity = true, name = true, spawn = true;
};
fake_types::Catalog catalog(BuildFields f) {
    fake_types::Catalog c;
    c.add("keen::bool", 1, KILN_TYPE_BOOL);
    c.add("keen::BlobString", 8, KILN_TYPE_STRUCT);
    c.add("keen::ecs::TemplateReference", 16, KILN_TYPE_STRUCT);
    std::vector<fake_types::Field> setup = {{"isSet", "keen::bool", 0}};
    if (f.entity) setup.push_back({"minigameEntity", "keen::ecs::TemplateReference", 4});
    c.add_struct("keen::fishing::FishableItemSetup", 20, setup);
    std::vector<fake_types::Field> item;
    if (f.name) item.push_back({"debugName", "keen::BlobString", kDebugName});
    if (f.fishable) item.push_back({"fishableItemSetup", "keen::fishing::FishableItemSetup", kFishable});
    c.add_struct("keen::ItemInfo", 2092, item);
    std::vector<fake_types::Field> server;
    if (f.spawn) server.push_back({"selectedSpawnTable", "keen::ecs::TemplateReference", kSpawnTable});
    c.add_struct("keen::ecs::ServerFishing", 248, server);
    return c;
}

// ---- item records and the handout's frame ----
constexpr uint32_t kFish = 100, kBoot = 101, kRing = 102;
const kitems::fishing_core::Guid kFishTemplate{1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16};
const kitems::fishing_core::Guid kSpot{9, 9, 9, 9, 8, 8, 8, 8, 7, 7, 7, 7, 6, 6, 6, 6};

struct ItemRecord {
    alignas(16) uint8_t bytes[2200] = {};
    ItemRecord(const char* name, const kitems::fishing_core::Guid* minigame) {
        const int32_t rel = 2100 - static_cast<int32_t>(kDebugName);
        const uint32_t len = static_cast<uint32_t>(std::strlen(name));
        std::memcpy(bytes + kDebugName, &rel, 4);
        std::memcpy(bytes + kDebugName + 4, &len, 4);
        std::memcpy(bytes + 2100, name, len);
        if (minigame) {
            bytes[kFishable] = 1;
            std::memcpy(bytes + kFishable + 4, minigame->data(), 16);
        }
    }
};
ItemRecord g_fish("_Fish_T1_Carp", &kFishTemplate);
ItemRecord g_boot("_Material_TX_Damaged_FurBoot_Fishing", &kitems::fishing_core::kBootTemplate);
ItemRecord g_ring("Ring_T2_Amber", nullptr);

struct Frame {
    alignas(16) uint8_t stack[0x80] = {};
    alignas(16) uint8_t iter[0x200] = {};
    alignas(16) uint8_t server[248] = {};
    alignas(16) uint8_t registry[16] = {};
    alignas(16) uintptr_t ctx[4] = {};
    KilnRegisters regs{};
    Frame(KilnEntity player, uint32_t item) {
        const uintptr_t srv = reinterpret_cast<uintptr_t>(server), reg = reinterpret_cast<uintptr_t>(registry);
        std::memcpy(iter + 0x130, &srv, 8);
        std::memcpy(iter + 0x1d8, &reg, 8);
        std::memcpy(server + kSpawnTable, kSpot.data(), 16);
        ctx[1] = reinterpret_cast<uintptr_t>(iter);
        const uint32_t one = 1;
        std::memcpy(stack + 0x28, &one, 4);
        std::memcpy(stack + 0x20, &item, 4);
        regs.r8 = player;
        regs.rdi = item;
        regs.rsi = reinterpret_cast<uintptr_t>(ctx);
        regs.rsp = reinterpret_cast<uintptr_t>(stack);
        regs.rip = at(333);
    }
    void step() { g_mid(&regs, nullptr); }
    uint32_t count() const {
        uint32_t n = 0;
        std::memcpy(&n, stack + 0x28, 4);
        return n;
    }
    bool passed() const { return regs.rip == at(333); }
};

// Kiln's start on a build: every service's plugin main in name order (kiln-items before kiln-types), then the ready calls.
void start(fake_types::Catalog* c) {
    kitems::g_hooked = false;
    kitems::g_faulted = false;
    kitems::g_engine.clear_owner(kMod);
    kitems::g_engine.world_stop();
    g_mid_installs = 0;
    g_mid = nullptr;
    g_rows.clear();
    g_types = nullptr;
    kitems::fishing_resolve();
    static KilnTypesApi types;
    if (c) {
        types = fake_types::api(c);
        types.type_enum = [](const KilnType*, uint32_t, KilnStr*, int64_t*) -> KilnResult { return KILN_ERR_NOT_FOUND; };
        g_types = &types;
    }
    kitems::fishing_ready();
}

KilnFishingRule three_fish() {
    KilnFishingRule r{};
    r.size = sizeof r;
    r.kind_mask = KILN_FISHING_MASK_FISH;
    r.factor = 3.0f;
    r.override_count = -1;
    return r;
}
std::string detail() {
    KilnFishingStatus s{};
    s.size = sizeof s;
    kitems::kFishingTable.status(&s);
    return std::string(s.detail.ptr, s.detail.len);
}

void three_fish_per_catch() {
    std::printf("-- three fish per catch, not for boots and treasure\n");
    auto c = catalog({});
    start(&c);
    const auto& t = kitems::kFishingTable;
    check(t.available() == 1, "the catch count is on");
    check(g_rows["fishing.catch_count"].first == KILN_CAP_AVAILABLE, "its capability row says so");
    check(g_mid_installs == 0, "no hook while nothing uses it");
    uint64_t rule = 0;
    const auto r = three_fish();
    check(t.set_rule(kMod, &r, &rule) == KILN_OK && g_mid_installs == 1, "the first rule puts the hook in");
    if (!g_mid) return;
    Frame fish(1, kFish), boot(1, kBoot), ring(1, kRing);
    fish.step(), boot.step(), ring.step();
    check(fish.count() == 3 && fish.passed(), "a fish: three");
    check(boot.count() == 1 && boot.passed(), "the boot: one, as in the game");
    check(ring.count() == 1 && ring.passed(), "treasure: one, as in the game");
    t.remove_rule(rule);
    check(t.set_registry_factor(kFishTemplate.data(), 2.0f, kMod) == KILN_OK, "catchCountFactor on the fish's template");
    Frame two(1, kFish), same(1, kBoot);
    two.step(), same.step();
    check(two.count() == 2 && same.count() == 1, "it counts for that fish only");
    t.set_registry_factor(kFishTemplate.data(), -1.0f, 0);
}

void the_event_names_the_spot() {
    std::printf("-- the event: held for one step, with kind and spawn table\n");
    auto c = catalog({});
    start(&c);
    static KilnFishingCatchEvent seen;
    seen = {};
    uint64_t sub = 0;
    const auto& t = kitems::kFishingTable;
    check(t.subscribe_catch(kMod, [](KilnFishingCatchEvent* ev, void*) { seen = *ev; ev->count = 5; }, nullptr, &sub) == KILN_OK,
          "a handler is subscribed");
    if (!g_mid) return;
    Frame first(4, kFish);
    first.step();
    check(first.regs.rip == at(386) && first.count() == 1, "the first step hands out nothing and stays in the state");
    kitems::fishing_pre();
    check(seen.player == 4 && seen.item_id == kFish && seen.catch_kind == KILN_FISHING_KIND_FISH && seen.count == 1,
          "the handler sees who caught what, and that it is a fish");
    check(std::memcmp(seen.spawn_table_guid, kSpot.data(), 16) == 0, "and the spawn table of the spot");
    Frame second(4, kFish);
    second.step();
    check(second.passed() && second.count() == 5, "the next step hands out the handler's number");
}

// kiln.items.received v5: the catch's transaction says that it is a fresh reward, as long as somebody reads that.
void the_mark() {
    std::printf("-- the mark for the received rows\n");
    auto c = catalog({});
    start(&c);
    namespace g = kitems::gather;
    kitems::fishing_mark();
    check(g_mid_installs == 1, "the marks put the hook in without a rule");
    if (!g_mid) return;
    int tx = 0;
    Frame quiet(1, kFish);
    quiet.regs.rdx = reinterpret_cast<uintptr_t>(&tx);
    quiet.step();
    check(g::take_tx(&tx, 0, 12).reward == 0, "nobody reads them: no mark");
    g::g_marking = true;
    Frame fish(1, kFish);
    fish.regs.rdx = reinterpret_cast<uintptr_t>(&tx);
    fish.step();
    const auto m = g::take_tx(&tx, 55, 12);
    check(fish.passed() && fish.count() == 1 && m.reward && m.source == KILN_GATHER_FISHING && !m.ground, "a catch: marked, one fish as in the game");
    g::g_marking = false;
}

void off_with_a_reason() {
    std::printf("-- off, with a plain reason, where a fish cannot be told from a boot\n");
    const auto& t = kitems::kFishingTable;
    struct Case {
        BuildFields fields;
        bool types;
        const char* what;
    } cases[] = {{{.fishable = false}, true, "ItemInfo.fishableItemSetup is missing"},
                 {{.entity = false}, true, "FishableItemSetup.minigameEntity is missing"},
                 {{.name = false}, true, "ItemInfo.debugName is missing"},
                 {{}, false, "kiln.types is missing"}};
    for (const Case& k : cases) {
        std::printf("   %s\n", k.what);
        auto c = catalog(k.fields);
        start(k.types ? &c : nullptr);
        const auto r = three_fish();
        uint64_t h = 0;
        check(t.available() == 0, "not available");
        check(t.set_rule(kMod, &r, &h) == KILN_ERR_UNAVAILABLE && t.set_registry_factor(kFishTemplate.data(), 2.0f, kMod) == KILN_ERR_UNAVAILABLE,
              "a rule and a factor are refused");
        check(g_mid_installs == 0, "no hook");
        const auto& row = g_rows["fishing.catch_count"];
        check(row.first == KILN_CAP_UNAVAILABLE && row.second.find("fish cannot be told from boots and treasure") != std::string::npos,
              "the capability row says why");
        check(detail() == row.second, "and so does status");
    }
    auto c = catalog({.spawn = false});
    start(&c);
    check(t.available() == 1, "without the spot's spawn table field only SpawnTable is empty");
    g_site = false;
    auto whole = catalog({});
    start(&whole);
    check(t.available() == 0 && g_rows["fishing.catch_count"].second.find("did not resolve") != std::string::npos,
          "where the handout itself is not found, that is the reason");
    g_site = true;
}
}  // namespace

namespace kitems {
void items_log(int, const char* fmt, ...) {
    char b[512];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(b, sizeof b, fmt, ap);
    va_end(ap);
    g_log.emplace_back(b);
}
const KilnApi* items_api() { return &g_api_table; }
KilnOwner items_owner() { return kItems; }
uintptr_t items_server_world() { return 1; }
uint64_t current_step() { return 12; }
}  // namespace kitems

int main() {
    setup_services();
    gf_test_shim::reset();
    const auto find = kiln::gate::functions::content::itemRegistryFind::set_fake([](uint32_t id, void*) -> void* {
        return id == kFish ? g_fish.bytes : id == kBoot ? g_boot.bytes : id == kRing ? g_ring.bytes : nullptr;
    });
    three_fish_per_catch();
    the_event_names_the_spot();
    the_mark();
    off_with_a_reason();
    std::printf("%d failure(s)\n", failures);
    return failures ? 1 : 0;
}

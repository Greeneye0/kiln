// SPDX-License-Identifier: MIT
// kiln.items loot (loot.cpp) over a fake game (Win64 under Wine; no game): nothing is hooked until asked, two players
// whose passes run at the same time each get their own reach, a filter takes drops out of the pass's search only, a
// marked container is read as a copy, and what a mod or a world leaves behind goes. Counts what the world holds before
// and after.
#include <windows.h>

#include <atomic>
#include <cmath>
#include <cstdio>
#include <map>
#include <string>
#include <thread>
#include <utility>
#include <vector>

#include "fake_types.h"
#include "gf_test_shim.h"
#include "game_functions/players.g.h"

#include "../loot.cpp"

namespace {

namespace fns = kiln::gate::functions;
using kitems::loot_game::QueryList;

std::atomic<int> g_checks{0}, g_failed{0};
#define CHECK(c)                                                  \
    do {                                                          \
        ++g_checks;                                               \
        if (!(c)) {                                               \
            ++g_failed;                                           \
            std::printf("FAIL line %d: %s\n", __LINE__, #c);      \
        }                                                         \
    } while (0)

// ---- the fake world ----
constexpr uintptr_t kWorld = 0x40000000;
constexpr uintptr_t kStorageAt = 0x100;
constexpr uint32_t kWood = 100, kStone = 200, kSword = 300;
constexpr KilnOwner kMod = 7, kOtherMod = 8;

int g_job = 0;
struct Program {
    void* job;
} g_program{&g_job};

std::map<std::pair<uint32_t, uint32_t>, std::vector<uint8_t>> g_components;  // (type hash, entity)
uint32_t g_broken = 0;  // an entity whose components the game points at nowhere (reading one faults)
std::map<uint32_t, std::vector<std::pair<uint32_t, uint32_t>>> g_carried;    // player -> (item, count)
std::map<uint32_t, int> g_records;                                           // container -> its record
std::map<const void*, std::vector<uint32_t>> g_inventories;                  // record -> 8 stacks of {item, count, piece}
std::atomic<int> g_reads{0}, g_who{0};
thread_local uint32_t t_player = 0;

struct Drop {
    uint32_t entity;
    float distance2;
};
std::vector<Drop> g_ground;

void put(uint32_t hash, uint32_t entity, std::vector<uint8_t> bytes) { g_components[{hash, entity}] = std::move(bytes); }
void put_drop(uint32_t entity, uint32_t item, uint16_t amount, float distance2, uint8_t level = 0) {
    std::vector<uint8_t> b(8, 0);
    std::memcpy(b.data(), &item, 4);
    std::memcpy(b.data() + 4, &amount, 2);
    b[6] = level;
    put(kitems::loot_game::kHashRuntimePickup, entity, std::move(b));
    g_ground.push_back({entity, distance2});
}
void put_input(uint32_t player, bool auto_collect) {
    std::vector<uint8_t> b(32, 0);
    const uint16_t flags = auto_collect ? 1u << 2 : 0u;
    std::memcpy(b.data() + 8, &flags, 2);
    put(kitems::loot_game::kHashPlayerInput, player, std::move(b));
}
void put_offer(uint32_t entity, uint32_t guest) {
    std::vector<uint8_t> b(56, 0);
    std::memcpy(b.data() + 0x18, &guest, 4);
    put(kitems::loot_game::kHashOffer, entity, std::move(b));
}

// ---- hooks ----
struct Mid {
    KilnMidFn fn = nullptr;
    void* user = nullptr;
};
std::map<uintptr_t, Mid> g_mids;
std::map<std::string, void*> g_wraps;
constexpr uintptr_t kBoxSite = 0x1001, kRadiusSite = 0x1002, kPullSite = 0x1003;

void game_search(void*, void* out, void*, const void*, uint32_t, uint8_t) {
    auto* list = static_cast<QueryList*>(out);
    list->count = 0;
    for (const Drop& d : g_ground) {
        if (list->count >= list->capacity) break;
        uint8_t* row = list->data + list->count++ * 16;
        std::memset(row, 0, 16);
        std::memcpy(row, &d.entity, 4);
        std::memcpy(row + 4, &d.distance2, 4);
    }
}
void* game_source(void*, void* record, void*) {
    const auto it = g_inventories.find(record);
    return it == g_inventories.end() ? nullptr : it->second.data();
}

// ---- the game's loot pass ----
struct Seen {
    float box = 0, usual = 0, small = 0;
    bool flies = false;
    std::vector<uint32_t> list;
};
thread_local Seen t_seen;
std::atomic<int> g_arrived{0};
int g_together = 0;  // passes that must be in flight before any of them goes on

void mid(uintptr_t site, KilnRegisters& r) {
    const auto it = g_mids.find(site);
    if (it != g_mids.end()) it->second.fn(&r, it->second.user);
}
void set_f(KilnXmm& x, float v) { std::memcpy(x.bytes, &v, 4); }
float get_f(const KilnXmm& x) {
    float v;
    std::memcpy(&v, x.bytes, 4);
    return v;
}

void game_pass() {
    ++g_arrived;
    while (g_arrived.load() < g_together) SwitchToThread();
    KilnRegisters r{};
    set_f(r.xmm5, 3.5f);
    mid(kBoxSite, r);
    t_seen.box = get_f(r.xmm5);
    set_f(r.xmm13, 3.5f);
    set_f(r.xmm14, 2.0f);
    mid(kRadiusSite, r);
    t_seen.usual = get_f(r.xmm13);
    t_seen.small = get_f(r.xmm14);
    std::vector<uint8_t> rows(64 * 16);
    QueryList list{rows.data(), 0, 64};
    const auto wrap = g_wraps.find("items.areaLootSystem#lootSearch");
    const auto search = wrap == g_wraps.end() ? &game_search : reinterpret_cast<decltype(&game_search)>(wrap->second);
    search(nullptr, &list, nullptr, nullptr, 0, 0);
    t_seen.list.clear();
    for (uint64_t i = 0; i < list.count; ++i) {
        uint32_t entity;
        std::memcpy(&entity, rows.data() + i * 16, 4);
        t_seen.list.push_back(entity);
    }
    r.rflags = 0x1;  // comiss left CF: the jbe is taken and the drop flies to the player
    mid(kPullSite, r);
    t_seen.flies = (r.rflags & 0x41) != 0;
}

alignas(16) uint64_t g_context[256];
constexpr size_t kKeysAt = 0x280;
uint64_t g_keys[2] = {};
std::atomic<int> g_key_reads{0};

Seen pass(uint32_t player, bool collecting = true) {
    t_player = player;
    t_seen = {};
    const auto done = fns::items::areaLootSystem::invoke_for_test(g_context, collecting);
    CHECK(done.ok());
    return t_seen;
}

// what the game reads a container's loot from, through Kiln's wrapper when one is in
std::vector<uint32_t> read_container(uint32_t container) {
    const auto wrap = g_wraps.find("items.lootAction#sourceInventory");
    const auto source = wrap == g_wraps.end() ? &game_source : reinterpret_cast<decltype(&game_source)>(wrap->second);
    const auto* p = static_cast<const uint32_t*>(source(&g_program, &g_records[container], nullptr));
    return std::vector<uint32_t>(p, p + 24);
}
// Kiln is about to loot it: what it is told, and whether the next loot is judged.
struct Judged {
    KilnResult rc;
    uint32_t wanted = 9, left = 9;
};
Judged judge(KilnOwner owner, uint32_t container, uint32_t player, uint32_t take = 1) {
    Judged j{};
    j.rc = kitems::loot_game::t_judge_container(owner, container, player, KILN_LOOT_CORPSE, take, nullptr, 0, &j.wanted, &j.left);
    return j;
}
void put_piece(uint32_t entity, uint32_t item, uint8_t level) {
    std::vector<uint8_t> b(8, 0);
    std::memcpy(b.data(), &item, 4);
    b[5] = level;
    put(kitems::loot_game::kHashItemState, entity, std::move(b));
}
uint32_t units(const std::vector<uint32_t>& stacks) {
    uint32_t n = 0;
    for (size_t i = 0; i < 8; ++i)
        if (stacks[i * 3]) n += stacks[i * 3 + 1];
    return n;
}
void put_container(uint32_t container, std::vector<std::pair<uint32_t, uint32_t>> stacks, std::vector<uint32_t> pieces = {}) {
    std::vector<uint32_t> s(24, 0);
    for (size_t i = 0; i < stacks.size(); ++i) s[i * 3] = stacks[i].first, s[i * 3 + 1] = stacks[i].second;
    for (size_t i = 0; i < pieces.size(); ++i) s[i * 3 + 2] = pieces[i];
    std::vector<uint8_t> bytes(96);
    std::memcpy(bytes.data(), s.data(), bytes.size());
    put(kitems::loot_game::kHashInventory, container, std::move(bytes));
    g_inventories[&g_records[container]] = std::move(s);
}

// ---- the services ----
fake_types::Catalog g_catalog;
KilnTypesApi g_types{};
KilnHooksApi g_hooks{};
KilnGateFunctionsApi g_gate{};
KilnApi g_api{};
std::vector<fns::ScopedFake> g_fakes;

void build_types() {
    g_catalog.add("keen::u8", 1, KILN_TYPE_U8);
    g_catalog.add("keen::u16", 2, KILN_TYPE_U16);
    g_catalog.add("keen::u32", 4, KILN_TYPE_U32);
    g_catalog.add_struct("keen::ecs::PickupItemData", 8,
                         {{"itemId", "keen::u32", 0}, {"pickupAmount", "keen::u16", 4}, {"level", "keen::u8", 6},
                          {"rarity", "keen::u8", 7}});
    g_catalog.add_struct("keen::ecs::DynamicRuntimePickupItem", 8, {{"data", "keen::ecs::PickupItemData", 0}});
    g_catalog.add_struct("keen::ecs::ItemState", 8, {{"itemId", "keen::u32", 0}, {"itemRarityUi", "keen::u8", 4}, {"itemLevelUi", "keen::u8", 5}});
    g_catalog.add("keen::ecs::PlayerSettingFlags", 2, KILN_TYPE_BITMASK16, 1);
    g_catalog.add("keen::ecs::PlayerInputType", 1, KILN_TYPE_ENUM, 1);
    g_catalog.add_struct("keen::ecs::PlayerClientSettings", 2, {{"flags", "keen::ecs::PlayerSettingFlags", 0}});
    g_catalog.add_struct("keen::ecs::PlayerInput", 32, {{"fromClientSettings", "keen::ecs::PlayerClientSettings", 8}});
    g_types = fake_types::api(&g_catalog);
    g_types.type_count = []() -> uint32_t { return 10; };
    g_types.type_enum = [](const KilnType* type, uint32_t index, KilnStr* name, int64_t* value) -> KilnResult {
        if (index) return KILN_ERR_NOT_FOUND;
        if (type == g_types.type_by_name(KilnStr{"keen::ecs::PlayerInputType", 26})) {
            *name = KilnStr{"AreaLoot", 8};
            *value = 8;
            return KILN_OK;
        }
        *name = KilnStr{"AutoCollectLooseLoot", 20};
        *value = 2;
        return KILN_OK;
    };
}

void build_fakes() {
    namespace w = fns::world;
    namespace it = fns::items;
    g_fakes.push_back(it::areaLootSystem::set_fake([](void*, bool) { game_pass(); }));
    g_fakes.push_back(fns::players::buttonHeld::set_fake([](void* input, uint8_t button) {
        ++g_key_reads;
        CHECK(input == g_keys && button == 8);
        return (g_keys[1] & ~g_keys[0] & (1ull << 8)) != 0;
    }));
    g_fakes.push_back(it::lootAction::set_fake([](void*) {}));
    g_fakes.push_back(it::jobStorage::set_fake([](void*) { return reinterpret_cast<void*>(kWorld + kStorageAt); }));
    g_fakes.push_back(w::getComponent::set_fake([](void* out, void* world, uint32_t hash, uint32_t entity) {
        ++g_reads;
        auto* ps = static_cast<kitems::PtrSize*>(out);
        if (entity == g_broken && entity) {
            ps->ptr = reinterpret_cast<uint8_t*>(uintptr_t{0x10});
            ps->size = 4096;
            return out;
        }
        const auto found = g_components.find({hash, entity});
        const bool ok = world == reinterpret_cast<void*>(kWorld) && found != g_components.end();
        ps->ptr = ok ? found->second.data() : nullptr;
        ps->size = ok ? found->second.size() : 0;
        return out;
    }));
    g_fakes.push_back(w::getTemplateComponent::set_fake([](void*, uint32_t, uint32_t) { return static_cast<void*>(nullptr); }));
    g_fakes.push_back(w::knowledgeOps::set_fake([](void* ops, void*, uint64_t knowledge, uint32_t entity) {
        struct Out {
            uint32_t* entries;
            uint64_t count;
        };
        auto* out = static_cast<Out*>(ops);
        if (knowledge == 0xabc && entity == 2000) out->entries[0] = 11, out->entries[1] = 2, out->entries[2] = 33;
    }));
    g_fakes.push_back(w::currentEntityId::set_fake([](void*, void* out) {
        ++g_who;
        *static_cast<uint32_t*>(out) = t_player;
        return out;
    }));
    g_fakes.push_back(w::entityRecord::set_fake([](void*, uint32_t entity) {
        const auto found = g_records.find(entity);
        return found == g_records.end() ? static_cast<void*>(nullptr) : static_cast<void*>(&found->second);
    }));
}

void setup() {
    build_types();
    g_hooks.header = {sizeof g_hooks, KILN_HOOKS_VERSION};
    g_hooks.mid2_checked = [](KilnOwner, uintptr_t target, const KilnHookOrder*, KilnMidFn fn, void* user, KilnHandle* out,
                              uint32_t* unchecked) -> KilnResult {
        g_mids[target] = {fn, user};
        *out = 1;
        *unchecked = 0;
        return KILN_OK;
    };
    g_gate = *gf_test_shim::api();
    g_gate.wrap_call = [](KilnOwner, KilnStr name, const KilnHookOrder*, void* fn, void** original,
                          KilnHandle* out) -> KilnResult {
        const std::string n(name.ptr, name.len);
        g_wraps[n] = fn;
        *original = n == "items.areaLootSystem#lootSearch" ? reinterpret_cast<void*>(&game_search)
                                                           : reinterpret_cast<void*>(&game_source);
        *out = 1;
        return KILN_OK;
    };
    fns::bind(&g_gate);
    g_api.size = sizeof g_api;
    g_api.on_tick_thread = []() -> bool { return true; };
    g_api.world = [](uint32_t kind) -> uintptr_t { return kind == KILN_WORLD_SERVER ? kWorld : 0; };
    g_api.feature = [](KilnStr) -> bool { return true; };
    g_api.constant = [](KilnStr name, int64_t* out) -> KilnResult {
        const std::string n(name.ptr, name.len);
        if (n == "items/loot.ctx_knowledge") *out = 0x4b0;
        else if (n == "items/loot.ctx_input") *out = kKeysAt;
        else if (n == "taming/InteractionOfferRuntime.lastAcceptGuest") *out = 0x18;
        else return KILN_ERR_NOT_FOUND;
        return KILN_OK;
    };
    g_api.symbol = [](KilnStr name, uintptr_t* out) -> KilnResult {
        const std::string n(name.ptr, name.len);
        if (n == "items/AreaLootBoxSite") *out = kBoxSite;
        else if (n == "items/AreaLootRadiusSite") *out = kRadiusSite;
        else if (n == "items/AreaLootPullSite") *out = kPullSite;
        else return KILN_ERR_NOT_FOUND;
        return KILN_OK;
    };
    g_api.service = [](KilnStr name, uint32_t) -> const void* {
        const std::string n(name.ptr, name.len);
        if (n == KILN_TYPES_SERVICE) return &g_types;
        if (n == KILN_HOOKS_SERVICE) return &g_hooks;
        return nullptr;
    };
    kitems::E.world_storage = kStorageAt;
    g_context[0] = reinterpret_cast<uint64_t>(&g_program);
    g_context[0x4b0 / 8] = 0xabc;
    g_context[kKeysAt / 8] = reinterpret_cast<uint64_t>(g_keys);
    build_fakes();
}

bool hooked() {
    return gf_test_shim::entry_sub_count(fns::items::areaLootSystem::kStableId) || !g_mids.empty() || !g_wraps.empty();
}

KilnLootRule rule(const uint32_t* items, uint32_t item_count, uint32_t take_up_to = 0) {
    KilnLootRule r{};
    r.size = sizeof r;
    r.items = items;
    r.item_count = item_count;
    r.take_up_to = take_up_to;
    return r;
}
KilnLootPlayer reach(float metres, bool instant = false) {
    KilnLootPlayer p{};
    p.size = sizeof p;
    p.instant = instant;
    p.reach[0] = metres;
    return p;
}

}  // namespace

namespace kitems {
Engine E;
KilnResult items_item_info(uint32_t id, KilnItemInfo* out) {
    out->category = id == kWood ? 9 : 7;
    out->rarity = 0;
    return KILN_OK;
}
bool read_inventory(uintptr_t world, void*, KilnEntity entity, ReadOut* out, unsigned long*) {
    ++g_reads;
    if (world != kWorld) return false;
    out->written = 0;
    for (const auto& [item, count] : g_carried[entity]) {
        KilnItemsSlot s{};
        s.item = item;
        s.count = count;
        out->slots[out->written++] = s;
    }
    return true;
}
void items_log(int, const char*, ...) {}
}  // namespace kitems

int main() {
    namespace lg = kitems::loot_game;
    setup();
    lg::resolve(&g_api, 1);

    // ---- nobody uses it ----
    const uint32_t all = KILN_LOOT_CAN_FILTER_GROUND | KILN_LOOT_CAN_FILTER_CONTAINERS | KILN_LOOT_CAN_REACH |
                         KILN_LOOT_CAN_INSTANT | KILN_LOOT_CAN_KNOWLEDGE;
    CHECK(lg::t_status() == all);
    CHECK(!hooked());
    const KilnLootPlayer nothing = reach(0);
    CHECK(lg::t_player_set(kMod, 5, &nothing) == KILN_OK);
    CHECK(lg::t_player_set(kMod, 5, nullptr) == KILN_OK);
    CHECK(judge(kMod, 2000, 5).rc == KILN_ERR_NOT_FOUND);
    g_reads = 0;
    KilnLootLeft left[32];
    CHECK(lg::t_left(5, left, 32) == 0);
    CHECK(!hooked());
    put_drop(1001, kWood, 1, 1.0f);
    put_drop(1002, kStone, 1, 2.0f);
    Seen s = pass(5);
    CHECK(s.box == 3.5f && s.usual == 3.5f && s.small == 2.0f && s.flies && s.list.size() == 2);
    CHECK(g_who == 0 && g_reads == 0 && g_key_reads == 0);

    // ---- reach and instant pickup, two players in one step ----
    const KilnLootPlayer no_number = reach(std::nanf("")), no_end = reach(HUGE_VALF), below = reach(-1), far_away = reach(5000);
    CHECK(lg::t_player_set(kMod, 5, &no_number) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(lg::t_player_set(kMod, 5, &no_end) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(lg::t_player_set(kMod, 5, &below) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(lg::t_player_set(kMod, 5, &far_away) == KILN_OK && pass(5).usual == 5000);  // any distance is taken as asked
    const KilnLootPlayer near_instant = reach(12, true), distant = reach(40);
    CHECK(lg::t_player_set(kMod, 5, &near_instant) == KILN_OK);
    CHECK(lg::t_player_set(kMod, 6, &distant) == KILN_OK);
    CHECK(gf_test_shim::entry_sub_count(fns::items::areaLootSystem::kStableId) == 2);
    CHECK(g_mids.count(kBoxSite) && g_mids.count(kRadiusSite) && g_mids.count(kPullSite) && g_wraps.empty());
    for (int round = 0; round < 200; ++round) {
        Seen a, b, c;
        g_arrived = 0;
        g_together = 3;
        std::thread one([&] { a = pass(5); }), two([&] { b = pass(6); }), three([&] { c = pass(7); });
        one.join();
        two.join();
        three.join();
        if (a.box != 12 || a.usual != 12 || a.small != 12 || a.flies || b.box != 40 || b.usual != 40 || b.small != 40 ||
            !b.flies || c.box != 3.5f || c.usual != 3.5f || c.small != 2.0f || !c.flies) {
            CHECK(!"each pass of the step got its own numbers");
            break;
        }
    }
    g_together = 0;
    CHECK(g_reads == 0 && g_key_reads == 0);  // reach alone reads nothing of the world

    // ---- a filter on the ground ----
    const uint32_t wood = kWood, stone = kStone;
    const KilnLootRule no_wood = rule(&wood, 1);
    uint64_t handle = 0;
    CHECK(lg::t_filter_add(kMod, 5, &no_wood, 1, &handle) == KILN_OK && handle);
    CHECK(g_wraps.size() == 2);
    put_input(5, true);
    put_input(6, true);
    const auto world_before = g_components;
    CHECK(pass(5).list == std::vector<uint32_t>{1002});
    CHECK((pass(6).list == std::vector<uint32_t>{1001, 1002}));
    CHECK(g_components == world_before);  // nothing of the world is written
    CHECK(lg::t_left(5, left, 32) == 1 && left[0].item == kWood && left[0].source == KILN_LOOT_GROUND &&
          left[0].why == KILN_LOOT_LEFT_FILTER && left[0].filter == handle);
    CHECK(lg::t_left(6, left, 32) == 0);
    const int reads = g_reads;
    pass(7);
    CHECK(g_reads == reads);  // a player no filter names costs no reads
    // The option is on. Holding the key still takes the filtered wood, and releasing restores the filter.
    g_keys[1] = 1ull << 8;
    CHECK((pass(5, true).list == std::vector<uint32_t>{1001, 1002}));
    g_keys[1] = 0;
    CHECK(pass(5, true).list == std::vector<uint32_t>{1002});
    // Option off, only filtered wood around. The game still says no because the last search was empty.
    put_input(5, false);
    g_ground.pop_back();
    CHECK(pass(5, false).list.empty());
    g_keys[1] = 1ull << 8;
    CHECK(pass(5, false).list == std::vector<uint32_t>{1001});
    g_ground.push_back({1002, 2.0f});
    CHECK(pass(5, true).list.size() == 2);
    g_keys[1] = 0;
    CHECK(pass(5, false).list.size() == 1);
    // Older build or missing input: fall back to the old game's answer.
    g_context[kKeysAt / 8] = 0;
    CHECK(pass(5, true).list.size() == 2);
    put_input(5, true);
    CHECK(pass(5, true).list.size() == 1);
    g_context[kKeysAt / 8] = reinterpret_cast<uint64_t>(g_keys);
    // a read that faults in the middle of the list: the game gets its whole list, no drop missing and none twice
    put_drop(1005, kStone, 1, 2.5f);
    g_broken = 1005;
    CHECK((pass(5).list == std::vector<uint32_t>{1001, 1002, 1005}));
    g_broken = 0;
    CHECK((pass(5).list == std::vector<uint32_t>{1002, 1005}));
    g_ground.pop_back();
    CHECK(lg::t_filter_end(kOtherMod, handle) == KILN_ERR_NOT_FOUND);  // another mod can't end it
    CHECK(lg::t_filter_end(kMod, handle) == KILN_OK);
    CHECK(pass(5).list.size() == 2);

    // ---- take up to an amount ----
    g_ground.clear();
    put_drop(1003, kStone, 5, 1.0f);
    put_drop(1004, kStone, 5, 1.0f);
    g_carried[5] = {{kStone, 8}};
    const KilnLootRule ten = rule(&stone, 1, 10);
    CHECK(lg::t_filter_add(kMod, 0, &ten, 1, &handle) == KILN_OK);
    CHECK(pass(5).list == std::vector<uint32_t>{1003});  // 8 carried: one stack of 5 more, then no more
    CHECK(lg::t_left(5, left, 32) == 2 && left[1].item == kStone && left[1].why == KILN_LOOT_LEFT_LIMIT);

    // ---- gear below a level: by the piece's own level, loose and in a corpse; what has no level is not matched ----
    const auto ground = std::exchange(g_ground, {});
    KilnLootRule weak = rule(nullptr, 0);
    weak.below_level = 20;
    uint64_t weak_eight = 0;
    CHECK(lg::t_filter_add(kMod, 8, &weak, 1, &weak_eight) == KILN_OK);
    put_input(8, true);
    put_drop(1010, kStone, 1, 1.0f);
    put_drop(1011, kSword, 1, 1.0f, 19);
    put_drop(1012, kSword, 1, 1.0f, 20);
    CHECK((pass(8).list == std::vector<uint32_t>{1010, 1012}));
    put_piece(4001, kSword, 19);
    put_piece(4002, kSword, 20);
    put_container(2003, {{kSword, 1}, {kSword, 1}, {kStone, 2}}, {4001, 4002});
    Judged gear = judge(kMod, 2003, 8, 0);
    CHECK(gear.rc == KILN_OK && gear.wanted == 2 && gear.left == 1);
    // everything but the named items
    KilnLootRule swords = rule(nullptr, 0);
    const uint32_t sword = kSword;
    swords.except_count = 1;
    CHECK(lg::t_filter_add(kMod, 8, &swords, 1, &weak_eight) == KILN_ERR_INVALID_ARGUMENT);  // a count and no list
    swords.except = &sword;
    CHECK(lg::t_filter_add(kMod, 8, &swords, 1, &weak_eight) == KILN_OK);
    CHECK(pass(8).list == std::vector<uint32_t>{1012});
    g_ground = ground;

    // ---- a corpse, two players ----
    put_container(2000, {{kWood, 3}, {kStone, 4}});
    put_offer(2000, 5);
    const auto corpse_before = g_inventories[&g_records[2000]];
    uint64_t no_wood_five = 0;
    CHECK(lg::t_filter_add(kOtherMod, 5, &no_wood, 1, &no_wood_five) == KILN_OK);
    g_carried[5].clear();
    CHECK(units(read_container(2000)) == 7);  // not marked: the game reads the corpse itself
    Judged j = judge(kMod, 2000, 5, 0);
    CHECK(j.rc == KILN_OK && j.wanted == 1 && j.left == 1);
    CHECK(units(read_container(2000)) == 7);  // only asked: nothing is marked
    j = judge(kMod, 2000, 5);
    CHECK(j.rc == KILN_OK && j.wanted == 1 && j.left == 1);
    std::vector<uint32_t> seen = read_container(2000);
    CHECK(seen[0] == 0 && seen[3] == kStone && units(seen) == 4);
    CHECK(g_inventories[&g_records[2000]] == corpse_before && units(corpse_before) == 7);  // the wood stays in the corpse
    put_offer(2000, 6);  // the game let the other player in: theirs is not filtered by the first player's rules
    CHECK(units(read_container(2000)) == 7);
    put_offer(2000, 5);
    CHECK(units(read_container(2000)) == 4);
    put_container(2001, {{kWood, 2}});
    CHECK(units(read_container(2001)) == 2);  // another container is not the marked one
    // a corpse the filters leave all of: said so, and never marked, so the game is not asked to loot a corpse it sees empty
    j = judge(kMod, 2001, 5);
    CHECK(j.rc == KILN_OK && j.wanted == 0 && j.left == 1);
    CHECK(units(read_container(2001)) == 2);
    j = judge(kMod, 2001, 6);  // no filter leaves wood for the other player
    CHECK(j.rc == KILN_OK && j.wanted == 1 && j.left == 0);
    put_container(2002, {});
    j = judge(kMod, 2002, 5);
    CHECK(j.rc == KILN_OK && j.wanted == 0 && j.left == 0);  // not filled yet
    CHECK(judge(kMod, 2999, 5).rc == KILN_ERR_NOT_FOUND);
    // a plant: the game hands out all it gives or nothing, so one wanted item is enough to take it
    const uint32_t both[] = {kWood, kStone}, only_wood[] = {kWood};
    const auto plant = [](uint32_t who, const uint32_t* items, uint32_t count) {
        Judged p{};
        p.rc = kitems::loot_game::t_judge_container(kMod, 3000, who, KILN_LOOT_PLANT, 0, items, count, &p.wanted, &p.left);
        return p;
    };
    const uint32_t left_before = lg::t_left(5, left, 32);
    j = plant(5, both, 2);
    CHECK(j.rc == KILN_OK && j.wanted == 1 && j.left == 1 && lg::t_left(5, left, 32) == left_before);
    j = plant(5, only_wood, 1);
    CHECK(j.rc == KILN_OK && j.wanted == 0 && j.left == 1);
    CHECK(lg::t_left(5, left, 32) == left_before + 1 && left[left_before].source == KILN_LOOT_PLANT);
    j = plant(6, only_wood, 1);
    CHECK(j.rc == KILN_OK && j.wanted == 1 && j.left == 0);
    Sleep(600);
    CHECK(units(read_container(2000)) == 7);  // a mark ends by itself
    const int reads_after = g_reads;
    CHECK(units(read_container(2000)) == 7 && g_reads == reads_after);  // and costs nothing any more

    // ---- what a thing is needed for ----
    uint64_t ticket = 0;
    CHECK(lg::t_knowledge_ask(kMod, 5, 2000, &ticket) == KILN_OK && ticket);
    KilnLootKnowledge rows[32];
    uint32_t n = 0;
    CHECK(lg::t_knowledge_take(ticket, rows, 32, &n) == KILN_OK && n == KILN_LOOT_PENDING);
    pass(5);
    CHECK(lg::t_knowledge_take(ticket, rows, 32, &n) == KILN_OK && n == 1 && rows[0].knowledge == 11 && rows[0].value == 33);
    CHECK(lg::t_knowledge_take(ticket, rows, 32, &n) == KILN_ERR_NOT_FOUND);

    // ---- a mod unloads with a mark pending: its things go, the other mod's stay ----
    CHECK(judge(kMod, 2000, 5).rc == KILN_OK);
    lg::end_owner(kMod);
    CHECK(units(read_container(2000)) == 7);
    s = pass(6);
    CHECK(s.box == 3.5f && s.list.size() == 2 && s.flies);
    CHECK(judge(kOtherMod, 2000, 5).rc == KILN_OK);
    CHECK(units(read_container(2000)) == 4);

    // ---- a new world: what named a player goes, a filter for everyone stays ----
    const KilnLootRule no_stone = rule(&stone, 1);
    uint64_t everyone = 0;
    CHECK(lg::t_filter_add(kMod, 0, &no_stone, 1, &everyone) == KILN_OK);
    CHECK(lg::t_player_set(kMod, 5, &distant) == KILN_OK);
    lg::world_reset();
    CHECK(units(read_container(2000)) == 7);
    s = pass(5);
    CHECK(s.box == 3.5f && s.list.empty());
    CHECK(lg::t_left(6, left, 32) == 0);
    lg::end_owner(kMod);
    CHECK(pass(5).list.size() == 2);

    std::printf("loot_runtime_test: %d checks, %d failed\n", g_checks.load(), g_failed.load());
    return g_failed.load() ? 1 : 0;
}

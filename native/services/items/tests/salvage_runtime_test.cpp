// SPDX-License-Identifier: MIT
// kiln.items salvage (salvage.cpp) over a fake game (Win64 under Wine; no game): nothing is hooked until something is
// salvaged, the game's own Trash does the work, the player's own item action is never lost, and what the world holds is
// counted before and after.
#include <windows.h>

#include <algorithm>
#include <cstdio>
#include <functional>
#include <map>
#include <string>
#include <thread>
#include <utility>
#include <vector>

#include "fake_types.h"
#include "gf_test_shim.h"

#include "../salvage.cpp"

namespace {

namespace fns = kiln::gate::functions;
namespace sv = kitems::salvage;

int g_checks = 0, g_failed = 0;
#define CHECK(c)                                             \
    do {                                                     \
        ++g_checks;                                          \
        if (!(c)) {                                          \
            ++g_failed;                                      \
            std::printf("FAIL line %d: %s\n", __LINE__, #c); \
        }                                                    \
    } while (0)

constexpr uintptr_t kServer = 0x40000000, kClient = 0x50000000, kStorageAt = 0x100;
constexpr uint32_t kSword = 700, kRunes = 900, kBread = 300;
constexpr KilnOwner kMod = 7;
constexpr uint8_t kConsume = 1, kTrash = 2;
constexpr int64_t kSlotAt = 0x1e4, kVersionOff = 0x1f4, kTypeOff = 0x1f8, kConsumedAt = 0x80;
constexpr int64_t kMoveAt = 0x8, kMoveDone = 0x20, kSortAt = 0x70, kSortDone = 0x24;

// One piece of the system's run: the players it is for, 16 bytes apart, as the game's job lists them.
struct Job {
    uint64_t other = 0, count = 0;
    const uint32_t* ids = nullptr;
};
struct Piece {
    std::vector<uint32_t> rows;
    Job job;
    struct {
        void* job;
    } program;
    explicit Piece(const std::vector<uint32_t>& players) : rows(players.size() * 4) {
        for (size_t i = 0; i < players.size(); ++i) rows[i * 4] = players[i];
        job.count = players.size();
        job.ids = rows.data();
        program.job = &job;
    }
};
uintptr_t g_running_in = kServer;  // whose world the system's run is for

std::map<std::pair<uint32_t, uint32_t>, std::vector<uint8_t>> g_components;  // (type hash, entity)
std::map<uint32_t, std::vector<uint32_t>> g_pages;                           // player -> inventory entities
std::vector<std::pair<uint32_t, uint8_t>> g_ran;                             // (player, action type) the game ran
std::vector<uint32_t> g_worn;                                                // pieces the player wears
std::function<void()> g_move;                                                // what a player's pending move does
bool g_room = true;
uint32_t g_equipment_page = 0;  // an inventory entity whose slots are worn gear
constexpr uint8_t kEquipment = 7;

std::vector<uint8_t>& comp(uint32_t hash, uint32_t entity) { return g_components[{hash, entity}]; }
uint32_t get(const std::vector<uint8_t>& b, size_t at) {
    uint32_t v;
    std::memcpy(&v, b.data() + at, 4);
    return v;
}
void set(std::vector<uint8_t>& b, size_t at, uint32_t v) { std::memcpy(b.data() + at, &v, 4); }

void add_player(uint32_t player, uint32_t inventory) {
    comp(sv::kHashInput, player) = std::vector<uint8_t>(0x200, 0);
    comp(sv::kHashConsumed, player) = std::vector<uint8_t>(0x100, 0);
    comp(sv::kHashInventory, inventory) = std::vector<uint8_t>(96, 0);
    g_pages[player] = {inventory};
}
void put(uint32_t inventory, uint32_t index, uint32_t item, uint32_t count, uint32_t piece) {
    auto& b = comp(sv::kHashInventory, inventory);
    set(b, index * 12, item);
    set(b, index * 12 + 4, count);
    set(b, index * 12 + 8, piece);
}
uint32_t total(uint32_t inventory, uint32_t item) {
    const auto& b = comp(sv::kHashInventory, inventory);
    uint32_t n = 0;
    for (int i = 0; i < 8; ++i)
        if (get(b, i * 12) == item) n += get(b, i * 12 + 4);
    return n;
}
// The player's game sends an item action of its own.
void own_action(uint32_t player, uint8_t type) {
    auto& in = comp(sv::kHashInput, player);
    set(in, kSlotAt, 12345);
    in[kTypeOff] = type;
    set(in, kVersionOff, get(in, kVersionOff) + 1);
}

// The player moves or sorts something in their bags.
void own_move(uint32_t player, std::function<void()> does, int64_t at = kMoveAt) {
    auto& in = comp(sv::kHashInput, player);
    set(in, at, get(in, at) + 1);
    g_move = std::move(does);
}

std::vector<uint32_t> everyone() {
    std::vector<uint32_t> all;
    for (const auto& [player, pages] : g_pages) all.push_back(player);
    return all;
}

// What inventory_actions does with the moves, sorts and item actions of a piece's players.
void game(const std::vector<uint32_t>& players) {
    for (const uint32_t player : players) {
        auto& in = comp(sv::kHashInput, player);
        auto& done = comp(sv::kHashConsumed, player);
        for (const auto& [at, consumed] : {std::pair{kMoveAt, kMoveDone}, std::pair{kSortAt, kSortDone}}) {
            if (get(in, at) == get(done, consumed)) continue;
            set(done, consumed, get(in, at));
            if (g_move) g_move(), g_move = nullptr;
        }
        const uint32_t version = get(in, kVersionOff);
        if (version == get(done, kConsumedAt)) continue;
        const uint8_t type = in[kTypeOff];
        g_ran.push_back({player, type});
        set(done, kConsumedAt, version);
        if (type != kTrash) continue;
        const uint32_t inventory = get(in, kSlotAt), index = in[kSlotAt + 4];
        if (!g_room) continue;
        put(inventory, index, 0, 0, 0);
        put(inventory, 7, kRunes, total(inventory, kRunes) + 3, 0);
    }
}

std::function<void()> g_between;  // what arrives between Kiln's hook and the game's own code

KilnSystemHookFn g_before = nullptr, g_after = nullptr;
int g_hooked = 0;
void step() {
    Piece all(everyone());
    if (g_before) g_before(&all.program, nullptr);
    if (g_between) g_between(), g_between = nullptr;
    game(everyone());
    if (g_after) g_after(&all.program, nullptr);
}

fake_types::Catalog g_catalog;
KilnTypesApi g_types{};
KilnApi g_api{};
std::vector<fns::ScopedFake> g_fakes;

void setup() {
    g_catalog.add("keen::ItemActionType", 1, KILN_TYPE_ENUM, 1);
    g_catalog.add("keen::InventoryCategory", 1, KILN_TYPE_ENUM, 1);
    g_types = fake_types::api(&g_catalog);
    g_types.type_count = []() -> uint32_t { return 1; };
    g_types.type_enum = [](const KilnType* type, uint32_t index, KilnStr* name, int64_t* value) -> KilnResult {
        if (index) return KILN_ERR_NOT_FOUND;
        const bool page = fake_types::of(type)->name == "InventoryCategory";
        *name = page ? KilnStr{"Equipment", 9} : KilnStr{"Trash", 5};
        *value = page ? kEquipment : kTrash;
        return KILN_OK;
    };
    g_types.system_find = [](KilnStr name) -> int32_t {
        return std::string(name.ptr, name.len) == "inventory_actions" ? 4 : -1;
    };
    g_types.system_hook = [](KilnOwner, uint32_t index, KilnSystemHookFn before, KilnSystemHookFn after, void*,
                             KilnHandle* out) -> KilnResult {
        if (index != 4) return KILN_ERR_NOT_FOUND;
        ++g_hooked;
        g_before = before;
        g_after = after;
        *out = 9;
        return KILN_OK;
    };
    static KilnGateFunctionsApi gate = *gf_test_shim::api();
    fns::bind(&gate);
    g_api.size = sizeof g_api;
    g_api.on_tick_thread = []() -> bool { return true; };
    g_api.world = [](uint32_t kind) -> uintptr_t { return kind == KILN_WORLD_SERVER ? kServer : kClient; };
    g_api.constant = [](KilnStr name, int64_t* out) -> KilnResult {
        const std::string n(name.ptr, name.len);
        if (n == "gameplay/pi.item.slot") *out = kSlotAt;
        else if (n == "gameplay/pi.item.version") *out = kVersionOff;
        else if (n == "gameplay/pi.item.type") *out = kTypeOff;
        else if (n == "gameplay/scpi.item") *out = kConsumedAt;
        else if (n == "gameplay/pi.transfer.version") *out = kMoveAt;
        else if (n == "gameplay/scpi.transfer") *out = kMoveDone;
        else if (n == "gameplay/pi.sort.version") *out = kSortAt;
        else if (n == "gameplay/scpi.sort") *out = kSortDone;
        else if (n == "world/job.entity_list") *out = offsetof(Job, ids);
        else if (n == "world/job.entity_count") *out = offsetof(Job, count);
        else return KILN_ERR_NOT_FOUND;
        return KILN_OK;
    };
    g_api.service = [](KilnStr name, uint32_t) -> const void* {
        return std::string(name.ptr, name.len) == KILN_TYPES_SERVICE ? &g_types : nullptr;
    };
    kitems::E.world_storage = kStorageAt;
    g_fakes.push_back(fns::items::jobStorage::set_fake([](void*) { return reinterpret_cast<void*>(g_running_in + kStorageAt); }));
    g_fakes.push_back(fns::world::getComponent::set_fake([](void* out, void* world, uint32_t hash, uint32_t entity) {
        auto* ps = static_cast<kitems::PtrSize*>(out);
        const auto found = g_components.find({hash, entity});
        const bool ok = world == reinterpret_cast<void*>(kServer) && found != g_components.end();
        ps->ptr = ok ? found->second.data() : nullptr;
        ps->size = ok ? found->second.size() : 0;
        return out;
    }));
}

KilnSalvageResult take(uint64_t ticket, KilnResult want = KILN_OK) {
    KilnSalvageResult r{};
    r.size = sizeof r;
    CHECK(sv::t_salvage_take(ticket, &r) == want);
    return r;
}
uint64_t slot(uint32_t inventory, uint32_t index) { return inventory | (uint64_t(index) << 32); }

}  // namespace

namespace kitems {
Engine E;
bool read_inventory(uintptr_t world, void*, KilnEntity entity, ReadOut* out, unsigned long*) {
    if (world != kServer || !g_pages.count(entity)) return false;
    out->written = 0;
    for (const uint32_t page : g_pages[entity]) {
        const auto& b = comp(sv::kHashInventory, page);
        for (int i = 0; i < 8; ++i) {
            KilnItemsSlot s{};
            s.slot = KILN_SLOT_ID(page, i);
            s.item = get(b, i * 12);
            s.count = get(b, i * 12 + 4);
            if (std::find(g_worn.begin(), g_worn.end(), get(b, i * 12 + 8)) != g_worn.end()) s.flags = KILN_ITEMS_SLOT_EQUIPPED;
            if (page == g_equipment_page) s.category = kEquipment;
            out->slots[out->written++] = s;
        }
    }
    return true;
}
void items_log(int, const char*, ...) {}
}  // namespace kitems

int main() {
    setup();
    sv::resolve(&g_api, 1);
    add_player(5, 50);
    add_player(6, 60);

    // ---- nothing asked, nothing hooked ----
    CHECK(sv::t_status() == 1);
    CHECK(g_hooked == 0);
    uint64_t ticket = 0;
    CHECK(sv::t_salvage(kMod, 5, slot(50, 0), &ticket) == KILN_ERR_NOT_FOUND);  // empty slot
    put(50, 1, kBread, 4, 0);
    CHECK(sv::t_salvage(kMod, 5, slot(50, 1), &ticket) == KILN_ERR_INVALID_ARGUMENT);  // a plain stack
    CHECK(sv::t_salvage(kMod, 9, slot(50, 1), &ticket) == KILN_ERR_NOT_FOUND);         // no such player
    CHECK(sv::t_salvage(kMod, 5, slot(50, 8), &ticket) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(g_hooked == 0);

    // ---- a piece is salvaged; the player's input is as it was ----
    put(50, 0, kSword, 1, 1000);
    own_action(5, kConsume);
    step();  // their own earlier action, run and consumed
    const auto input = comp(sv::kHashInput, 5);
    const auto consumed = comp(sv::kHashConsumed, 5);
    g_ran.clear();
    CHECK(sv::t_salvage(kMod, 5, slot(50, 0), &ticket) == KILN_OK && ticket);
    CHECK(g_hooked == 1);
    uint64_t again = 0;
    CHECK(sv::t_salvage(kMod, 5, slot(50, 0), &again) == KILN_ERR_UNAVAILABLE);  // that piece already waits
    CHECK(take(ticket).state == KILN_SALVAGE_PENDING);
    step();
    KilnSalvageResult r = take(ticket);
    CHECK(r.state == KILN_SALVAGE_DONE && r.item == kSword && r.got_count == 1 && r.got[0].item == kRunes && r.got[0].count == 3);
    CHECK(total(50, kSword) == 0 && total(50, kRunes) == 3 && total(50, kBread) == 4);
    CHECK(comp(sv::kHashInput, 5) == input && comp(sv::kHashConsumed, 5) == consumed);
    CHECK(g_ran.size() == 1 && g_ran[0].second == kTrash);
    take(ticket, KILN_ERR_NOT_FOUND);
    g_ran.clear();
    step();
    CHECK(g_ran.empty());  // nothing is run twice

    // ---- the player's own action of that step is run, and the salvage after it ----
    put(50, 0, kSword, 1, 1001);
    CHECK(sv::t_salvage(kMod, 5, slot(50, 0), &ticket) == KILN_OK);
    own_action(5, kConsume);
    step();
    CHECK(g_ran.size() == 1 && g_ran[0].second == kConsume && total(50, kSword) == 1);
    CHECK(take(ticket).state == KILN_SALVAGE_PENDING);
    step();
    CHECK(g_ran.size() == 2 && g_ran[1].second == kTrash && take(ticket).state == KILN_SALVAGE_DONE);
    CHECK(total(50, kRunes) == 6);

    // ---- their action arrives after ours went in: theirs runs, ours waits for the next step ----
    g_ran.clear();
    put(50, 0, kSword, 1, 1002);
    CHECK(sv::t_salvage(kMod, 5, slot(50, 0), &ticket) == KILN_OK);
    g_between = [] { own_action(5, kConsume); };
    step();
    CHECK(g_ran.size() == 1 && g_ran[0].second == kConsume && total(50, kSword) == 1);
    CHECK(comp(sv::kHashInput, 5)[kTypeOff] == kConsume && get(comp(sv::kHashInput, 5), kSlotAt) == 12345);
    step();
    CHECK(take(ticket).state == KILN_SALVAGE_DONE && total(50, kRunes) == 9 && g_ran.size() == 2);

    // ---- no room: the game keeps the piece ----
    g_room = false;
    put(50, 0, kSword, 1, 1003);
    CHECK(sv::t_salvage(kMod, 5, slot(50, 0), &ticket) == KILN_OK);
    step();
    r = take(ticket);
    CHECK(r.state == KILN_SALVAGE_REFUSED && r.got_count == 0 && total(50, kSword) == 1 && total(50, kRunes) == 9);
    // the run settled it: a piece the player moves before the answer is taken was not salvaged
    CHECK(sv::t_salvage(kMod, 5, slot(50, 0), &ticket) == KILN_OK);
    step();
    put(50, 5, kSword, 1, get(comp(sv::kHashInventory, 50), 8));
    put(50, 0, 0, 0, 0);
    r = take(ticket);
    CHECK(r.state == KILN_SALVAGE_REFUSED && r.got_count == 0 && total(50, kSword) == 1 && total(50, kRunes) == 9);
    put(50, 0, kSword, 1, get(comp(sv::kHashInventory, 50), 5 * 12 + 8));
    put(50, 5, 0, 0, 0);
    g_room = true;

    // ---- the piece is gone by the time the game runs: nothing is asked of it ----
    CHECK(sv::t_salvage(kMod, 5, slot(50, 0), &ticket) == KILN_OK);
    put(50, 0, kSword, 1, 2222);  // another piece lies there now
    g_ran.clear();
    step();
    CHECK(take(ticket).state == KILN_SALVAGE_GONE && g_ran.empty() && total(50, kSword) == 1);

    // ---- a client's prediction run is left alone ----
    CHECK(sv::t_salvage(kMod, 5, slot(50, 0), &ticket) == KILN_OK);
    g_running_in = kClient;
    const auto before_client = g_components;
    Piece predicted(everyone());
    if (g_before) g_before(&predicted.program, nullptr);
    CHECK(g_components == before_client);
    if (g_after) g_after(&predicted.program, nullptr);
    g_running_in = kServer;

    // ---- the mod unloads before the game ran it ----
    sv::end_owner(kMod);
    g_ran.clear();
    step();
    CHECK(g_ran.empty() && total(50, kSword) == 1);
    take(ticket, KILN_ERR_NOT_FOUND);

    // ---- it unloads in the middle of the run: the input is put back all the same ----
    CHECK(sv::t_salvage(kMod, 5, slot(50, 0), &ticket) == KILN_OK);
    const auto input_then = comp(sv::kHashInput, 5);
    g_between = [] { sv::end_owner(kMod); };
    step();
    CHECK(comp(sv::kHashInput, 5) == input_then && total(50, kSword) == 0 && total(50, kRunes) == 12);

    // ---- two players in one run ----
    put(50, 0, kSword, 1, 1004);
    put(60, 0, kSword, 1, 1005);
    uint64_t other = 0;
    CHECK(sv::t_salvage(kMod, 5, slot(50, 0), &ticket) == KILN_OK);
    CHECK(sv::t_salvage(kMod, 6, slot(60, 0), &other) == KILN_OK);
    step();
    CHECK(take(ticket).state == KILN_SALVAGE_DONE && take(other).state == KILN_SALVAGE_DONE);
    CHECK(total(50, kRunes) == 15 && total(60, kRunes) == 3 && total(50, kSword) + total(60, kSword) == 0);

    // ---- the run in two pieces on two workers: a request touches no player of another piece ----
    put(50, 0, kSword, 1, 1010);
    put(60, 0, kSword, 1, 1011);
    CHECK(sv::t_salvage(kMod, 5, slot(50, 0), &ticket) == KILN_OK);
    CHECK(sv::t_salvage(kMod, 6, slot(60, 0), &other) == KILN_OK);
    {
        Piece first({5}), second({6});
        const auto sixth = comp(sv::kHashInput, 6);
        g_ran.clear();
        g_before(&first.program, nullptr);
        CHECK(comp(sv::kHashInput, 6) == sixth);  // the other worker may be reading it now
        std::thread worker([&] {
            const auto fifth = comp(sv::kHashInput, 5);
            g_before(&second.program, nullptr);
            CHECK(comp(sv::kHashInput, 5) == fifth);
            game({6});
            g_after(&second.program, nullptr);
        });
        worker.join();
        CHECK(comp(sv::kHashInput, 6) == sixth);
        game({5});
        g_after(&first.program, nullptr);
        CHECK(g_ran.size() == 2 && g_ran[0].first == 6 && g_ran[1].first == 5);
    }
    CHECK(take(ticket).state == KILN_SALVAGE_DONE && take(other).state == KILN_SALVAGE_DONE);
    CHECK(total(50, kSword) + total(60, kSword) == 0);

    // ---- the player moves another piece into that slot in the same step: theirs first, and the other piece stays ----
    put(50, 0, kSword, 1, 1012);
    put(50, 3, kSword, 1, 1013);
    CHECK(sv::t_salvage(kMod, 5, slot(50, 0), &ticket) == KILN_OK);
    own_move(5, [] { put(50, 0, kSword, 1, 1013), put(50, 3, kSword, 1, 1012); });
    step();
    CHECK(total(50, kSword) == 2);
    step();
    CHECK(take(ticket).state == KILN_SALVAGE_GONE && total(50, kSword) == 2);
    // ---- they sort the bags: the piece is elsewhere, not salvaged ----
    CHECK(sv::t_salvage(kMod, 5, slot(50, 0), &ticket) == KILN_OK);
    own_move(5, [] { put(50, 5, kSword, 1, 1013), put(50, 0, 0, 0, 0); }, kSortAt);
    step();
    r = take(ticket);
    CHECK(r.state == KILN_SALVAGE_GONE && r.got_count == 0 && total(50, kSword) == 2);
    put(50, 5, 0, 0, 0);

    // ---- a worn piece, and a slot that is not this player's ----
    put(50, 3, kSword, 1, 1014);
    g_worn = {1014};
    g_ran.clear();
    CHECK(sv::t_salvage(kMod, 5, slot(50, 3), &ticket) == KILN_OK);
    step();
    CHECK(take(ticket).state == KILN_SALVAGE_WORN && g_ran.empty() && total(50, kSword) == 1);
    g_worn.clear();
    CHECK(sv::t_salvage(kMod, 5, slot(50, 3), &ticket) == KILN_OK);
    g_worn = {1014};  // put on after the request
    step();
    CHECK(take(ticket).state == KILN_SALVAGE_WORN && g_ran.empty() && total(50, kSword) == 1);
    g_worn.clear();
    CHECK(sv::t_salvage(kMod, 6, slot(50, 3), &ticket) == KILN_ERR_NOT_FOUND);
    g_equipment_page = 50;
    CHECK(sv::t_salvage(kMod, 5, slot(50, 3), &ticket) == KILN_OK);
    step();
    CHECK(take(ticket).state == KILN_SALVAGE_WORN && g_ran.empty() && total(50, kSword) == 1);
    g_equipment_page = 0;
    put(50, 3, 0, 0, 0);

    // ---- their own actions keep coming: given up, nothing done ----
    put(50, 0, kSword, 1, 1006);
    CHECK(sv::t_salvage(kMod, 5, slot(50, 0), &ticket) == KILN_OK);
    own_action(5, kConsume);
    step();
    own_action(5, kConsume);
    Sleep(2100);
    CHECK(take(ticket).state == KILN_SALVAGE_NOT_RUN && total(50, kSword) == 1);

    // ---- a new world ----
    CHECK(sv::t_salvage(kMod, 5, slot(50, 0), &ticket) == KILN_OK);
    sv::world_reset();
    take(ticket, KILN_ERR_NOT_FOUND);
    CHECK(g_hooked == 1);
    step();  // their last own action, run and consumed

    // ---- a save in the middle of the run: the saved inventory still holds the piece, once, and nothing else changed ----
    put(50, 0, kSword, 1, 1007);
    CHECK(sv::t_salvage(kMod, 5, slot(50, 0), &ticket) == KILN_OK);
    static std::vector<uint8_t> at_call;
    static bool same = false;
    at_call = comp(sv::kHashInventory, 50);
    g_between = [] { same = comp(sv::kHashInventory, 50) == at_call; };
    step();
    CHECK(same && take(ticket).state == KILN_SALVAGE_DONE && total(50, kSword) == 0);

    // ---- the player leaves while it waits: nothing is asked of the game and the saved piece stays ----
    put(60, 0, kSword, 1, 1008);
    CHECK(sv::t_salvage(kMod, 6, slot(60, 0), &ticket) == KILN_OK);
    const auto pages = g_pages[6];
    g_pages.erase(6);
    g_components.erase({sv::kHashInput, 6});
    g_ran.clear();
    step();
    CHECK(take(ticket).state == KILN_SALVAGE_GONE && g_ran.empty() && total(60, kSword) == 1);
    g_pages[6] = pages;

    std::printf("salvage_runtime_test: %d checks, %d failed\n", g_checks, g_failed);
    return g_failed ? 1 : 0;
}

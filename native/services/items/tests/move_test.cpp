// SPDX-License-Identifier: MIT
// Host test of kiln.items' moves, ledger, transfer rules, handlers, reports and hooks, with a fake inventory world in
// place of the game (no game, runs under plain Wine: native/services/items/tests/run.sh).
//
// What this proves is the service's own logic and the hook's chaining mechanics; not the game's behaviour (that is
// the lab: mods/tests/items-test). Modes: no argument = everything; "chain-before" / "chain-after" = the hook chain
// with another loader's hook installed before / after ours (hooks are never removed, so each needs its own process).
#include <windows.h>

#include <array>
#include <cstddef>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <map>
#include <string>
#include <thread>
#include <vector>

#include "hooks_shim.h"
#include "../engine.cpp"
#include "../storage_guard.h"
#include "../moves.cpp"
#include "../names.cpp"
#include "../xfer.cpp"
#include "../stamps.cpp"
#include "../instances.cpp"
#include "services/kiln_gather.h"
#include "../received.cpp"
#include "../deposit.cpp"
#include "../containers.cpp"

const uint8_t* g_test_storage();  // the fake world's entity storage (kiln.items' server world lies E.world_storage before it)

// Count array allocations made by a short-lived history-only commit thread, including their destruction at thread exit.
// An allocation header keeps the counter correct even though the thread-local test flag is already false by then.
thread_local bool count_history_arrays = false;
std::atomic<int> live_history_arrays{0};
struct alignas(std::max_align_t) ArrayHeader { bool counted; };
void* operator new[](size_t n) {
    auto* h = static_cast<ArrayHeader*>(std::malloc(sizeof(ArrayHeader) + n));
    if (!h) throw std::bad_alloc();
    h->counted = count_history_arrays;
    if (h->counted) ++live_history_arrays;
    return h + 1;
}
void* operator new[](size_t n, const std::nothrow_t&) noexcept {
    try { return ::operator new[](n); } catch (...) { return nullptr; }
}
void operator delete[](void* p) noexcept {
    if (!p) return;
    auto* h = static_cast<ArrayHeader*>(p) - 1;
    if (h->counted) --live_history_arrays;
    std::free(h);
}
void operator delete[](void* p, size_t) noexcept { ::operator delete[](p); }
void operator delete[](void* p, const std::nothrow_t&) noexcept { ::operator delete[](p); }

namespace kitems {
uint32_t filter_chest_incarnation = 1;
uint32_t stations_incarnation(KilnEntity) { return filter_chest_incarnation; }
// containers.cpp hands the crafting stock settings of a placed container on: basestock_runtime_test.cpp
KilnResult basestock_set_placed(uint32_t, int32_t, int32_t) { return KILN_ERR_UNAVAILABLE; }
KilnResult basestock_placed_lists(uint32_t*, uint32_t, uint32_t*, uint32_t*, uint32_t, uint32_t*) { return KILN_ERR_UNAVAILABLE; }
KilnResult basestock_set_remote_placed(const uint32_t*, uint32_t, const uint32_t*, uint32_t) { return KILN_ERR_UNAVAILABLE; }
uint32_t basestock_placed_status(char*, uint32_t, uint32_t*) { return 0; }
namespace upgrades {  // what containers can be upgraded to: container_upgrade_test.cpp
KilnResult set(const uint8_t*, const KilnContainerOffer*, const KilnContainerOffer*) { return KILN_ERR_UNAVAILABLE; }
KilnResult drop(const uint8_t*) { return KILN_ERR_UNAVAILABLE; }
uint32_t take(KilnContainerUpgrade*, uint32_t) { return 0; }
uint32_t status(char*, uint32_t) { return 0; }
}  // namespace upgrades
uintptr_t items_server_world() { return reinterpret_cast<uintptr_t>(g_test_storage()) - static_cast<uintptr_t>(E.world_storage); }
void items_log(int level, const char* fmt, ...) {
    char b[512];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(b, sizeof b, fmt, ap);
    va_end(ap);
    std::printf("  log[%d] %s\n", level, b);
}
const KilnApi* deposit_api = nullptr;
uint64_t items_next_ticket() { static std::atomic<uint64_t> next{1}; return next++; }
const KilnApi* items_api() { return deposit_api ? deposit_api : hooks_shim::api(); }
bool chest_present = true, player_present = true, second_chest = false;
bool deposit_base(KilnEntity, KilnEntity, int32_t* index, uint32_t* session, std::vector<KilnEntity>* chests) {
    *session = 10;
    *chests = {200};
    if (second_chest) chests->push_back(300);
    return *index == 0 && player_present;
}
bool deposit_access(KilnEntity, uint32_t session) { return player_present && session == 10; }
bool deposit_accepts(KilnEntity, KilnEntity chest) { return chest_present && (chest == 200 || (second_chest && chest == 300)); }
// The station service's answers are exercised separately over BasicPlayerInfos in respec_sources_test.
bool chest_open = false, chest_right = true, chest_online = true;
uint64_t chest_life = 0;
int chest_reads = 0, chest_commits = 0;
int32_t check_chest_move(const KilnItemsChestWitness& w, KilnEntity chest, const char** why) {
    ++chest_reads;
    if (!chest_open || !chest_life) return *why = "world unavailable", KILN_ITEMS_UNAVAILABLE;
    if (!chest_online || w.player != 1 || w.handle != 64 || w.joined_step != 20)
        return *why = "player left", KILN_ITEMS_REFUSED;
    if (chest != 2100 || w.chest_serial != chest_life) return *why = "chest changed", KILN_ITEMS_SLOT_CHANGED;
    if (!chest_right) return *why = "permission lost", KILN_ITEMS_REFUSED;
    return KILN_ITEMS_DONE;
}
// received.cpp reads a delivered piece of gear's level and rarity through gear.cpp (not in this test): item entity 9001 is
// a level 20 Epic sword, anything else has no gear to read
KilnResult gear_read(KilnEntity entity, uint32_t, KilnItemsGearState* out) {
    *out = KilnItemsGearState{};
    if (entity != 9001) return KILN_ERR_NOT_FOUND;
    out->item = 7;
    out->flags = KILN_ITEMS_GEAR_HAS_LEVEL;
    out->level = 20;
    out->rarity = 3;
    return KILN_OK;
}
KilnOwner items_owner() { return 7; }
uint64_t g_test_step = 1;
uint64_t current_step() { return g_test_step; }  // v4: an entry's age (instances.cpp)
// engine.cpp's give path calls these; this test never gives, and pide.cpp has its own test (pide_test.cpp)
void pide_commit(void* tx, void(KILN_CALL* commit)(void*), uint32_t, uint8_t, uint32_t) { commit(tx); }
bool g_initial_equipped=false;
void pide_commit(void* tx, void(KILN_CALL* commit)(void*), const PideOptions& o) {
    const bool previous=g_initial_equipped;
    g_initial_equipped=o.equipped && o.equipped_slot;
    __try { commit(tx); } __finally { g_initial_equipped=previous; }
}
}  // namespace kitems

using namespace kitems;

namespace {

constexpr uint32_t kOpStride = 0x34;  // the fake transaction format, never a runtime fallback

int failures = 0;
void check(bool ok, const char* text) {
    std::printf("%s %s\n", ok ? "PASS" : "FAIL", text);
    failures += !ok;
}

// ---------------------------------------------------------------------------------------------- the fake world ----
enum { T_FUEL = 1, T_INV, T_EMPTY, T_SETUP, T_ITEMSTATE, T_OWNER, T_SEL, T_GEM };  // T_GEM: WeaponGemSlot (gem-slot-replace)
uint16_t g_type[9];
bool g_has_gem_type = true;
bool g_fault_gem_once = false, g_unreadable_gem_once = false;
std::string g_trace;  // gem-slot-replace: the order of a replacement's game calls (i tx init, s gem slot read, r remove)
uint8_t g_registry_bytes[64];
uint8_t g_storage_bytes[64];
uint8_t g_item_bytes[8][0x700];
std::map<std::pair<uint32_t, uint32_t>, std::vector<uint8_t>> g_comps;
int g_vanilla_calls = 0;
uint32_t g_fault_inventory_once = 0;
const void* g_readonly_inventory = nullptr;
bool g_vanilla_sees_kept = false;
std::vector<std::string> g_order;

constexpr uint32_t WOOD = 10, IRON = 11, SWORD = 7;
constexpr uint32_t A = 100, A2 = 101, B = 200, B2 = 201, P = 1, PBAR = 2;

std::vector<uint8_t>& comp(uint32_t type, uint32_t entity, size_t size) {
    auto& v = g_comps[{type, entity}];
    if (v.size() < size) v.resize(size, 0);
    return v;
}
uint8_t* stack(uint32_t inventory, uint32_t k) { return comp(T_INV, inventory, 96).data() + 12 * k; }
void put(uint32_t inventory, uint32_t k, uint32_t item, uint32_t count, uint32_t pide = 0) {
    uint8_t* s = stack(inventory, k);
    std::memcpy(s, &item, 4);
    std::memcpy(s + 4, &count, 4);
    std::memcpy(s + 8, &pide, 4);
}
uint32_t item_at(uint32_t inv, uint32_t k) { return *reinterpret_cast<uint32_t*>(stack(inv, k)); }
uint32_t count_at(uint32_t inv, uint32_t k) { return *reinterpret_cast<uint32_t*>(stack(inv, k) + 4); }
uint32_t pide_at(uint32_t inv, uint32_t k) { return *reinterpret_cast<uint32_t*>(stack(inv, k) + 8); }
uint32_t total(uint32_t item, std::initializer_list<uint32_t> invs) {
    uint32_t n = 0;
    for (uint32_t inv : invs)
        for (uint32_t k = 0; k < 8; ++k)
            if (item_at(inv, k) == item) n += count_at(inv, k);
    return n;
}
void make_setup(uint32_t entity, std::initializer_list<uint32_t> links) {
    auto& s = comp(T_SETUP, entity, kSetupSize);
    uint32_t i = 0;
    for (uint32_t l : links) {
        std::memcpy(s.data() + 4 * i, &l, 4);
        s[0x40 + i] = 4;
        ++i;
    }
    s[0x53] = 1;
    for (uint32_t l : links) comp(T_INV, l, 96);
}
void reset_world() {
    g_comps.clear();
    make_setup(A, {A, A2});
    make_setup(B, {B, B2});
    make_setup(P, {P, PBAR});
    auto& sel = comp(T_SEL, P, 216);
    std::memset(sel.data(), 0, sel.size());
    const uint32_t bar = PBAR;
    std::memcpy(sel.data() + 0xa0, &bar, 4);
    const uint32_t eq_entity = P;  // equipment[0]: slot 7 of the backpack
    std::memcpy(sel.data(), &eq_entity, 4);
    sel[4] = 7;
}

// ---------------------------------------------------------------------------------------------- fake game code ----
// Reads through a null accessor word (the game would fault on it) and of the Fuel component (a quick stack or move all
// never needs a container's water): the station-fuel mode checks neither happens on a transaction without Fuel.
int g_null_accessor_reads = 0, g_fuel_reads = 0;
PtrSize* __fastcall fake_read_other(PtrSize* out, void*, uint64_t accessor, uint32_t entity) {
    if (!accessor) {
        ++g_null_accessor_reads;
        RaiseException(EXCEPTION_ACCESS_VIOLATION, 0, 0, nullptr);  // what the game's read does with it
    }
    const uint16_t type = *reinterpret_cast<const uint16_t*>(accessor);
    if (type == T_FUEL) ++g_fuel_reads;
    if (type == T_GEM) {
        g_trace += 's';
        if (g_fault_gem_once) {
            g_fault_gem_once = false;
            RaiseException(EXCEPTION_ACCESS_VIOLATION, 0, 0, nullptr);
        }
        if (g_unreadable_gem_once) {
            g_unreadable_gem_once = false;
            out->ptr = reinterpret_cast<void*>(1);
            out->size = 12;
            return out;
        }
    }
    if (type == T_INV && entity == g_fault_inventory_once) {
        g_fault_inventory_once = 0;
        RaiseException(EXCEPTION_ACCESS_VIOLATION, 0, 0, nullptr);
    }
    auto it = g_comps.find({type, entity});
    out->ptr = it == g_comps.end() ? nullptr : it->second.data();
    out->size = it == g_comps.end() ? 0 : it->second.size();
    if (type == T_INV && entity == A2 && g_readonly_inventory) out->ptr = const_cast<void*>(g_readonly_inventory);
    return out;
}
void* __fastcall fake_job_storage(void*) { return g_storage_bytes; }
uint16_t* __fastcall fake_component_map_find(void*, const uint32_t* hash) {
    for (int i = 0; i < A_COUNT; ++i)
        if (kAccHashes[i] == *hash) return &g_type[i + 1];
    if (g_has_gem_type && *hash == kHashWeaponGemSlot) return &g_type[T_GEM];
    return nullptr;
}
void* __fastcall fake_item_find(uint32_t id, void*) {
    const bool known = id == WOOD || id == IRON || id == SWORD || id == 12 || id == 13 || id == 14 || id == 8 || id == 9;  // + issue #109's items
    return known ? g_item_bytes[id % 8] : nullptr;
}

// The game's transaction keeps one {src, dst} pair per slot transfer call in an array of 128 that cannot grow
// (docs/re/items.md section 31): the call after that is error 0x27, before anything is taken. A merge that moves nothing
// pops its pair again. A new FakeTx starts at none.
constexpr uint32_t kGamePairs = 128;
uint32_t g_pair_limit = kGamePairs;
std::map<const void*, uint32_t> g_pairs;
bool push_pair(const void* tx) {
    if (!tx) return true;
    if (g_pairs[tx] >= g_pair_limit) return false;
    ++g_pairs[tx];
    return true;
}
void pop_pair(const void* tx) {
    if (tx) --g_pairs[tx];
}

// The game's slot transfer: mode 0 moves what fits of the whole stack (item entity and all), 2 moves one item.
Result12* __fastcall fake_transfer(Result12* out, void* tx, uint64_t dst, uint64_t src, int32_t mode) {
    std::memset(out, 0, 12);
    uint8_t* d = stack(static_cast<uint32_t>(dst), static_cast<uint32_t>(dst >> 32));
    uint8_t* s = stack(static_cast<uint32_t>(src), static_cast<uint32_t>(src >> 32));
    uint32_t sitem, scount, spide, ditem, dcount, dpide;
    std::memcpy(&sitem, s, 4);
    std::memcpy(&scount, s + 4, 4);
    std::memcpy(&spide, s + 8, 4);
    std::memcpy(&ditem, d, 4);
    std::memcpy(&dcount, d + 4, 4);
    std::memcpy(&dpide, d + 8, 4);
    if (scount == 0) return out;
    const uint32_t max = *reinterpret_cast<uint16_t*>(g_item_bytes[sitem % 8] + 0x14);
    if (!push_pair(tx)) return out->error = 0x27, out;
    if (dcount != 0 && (ditem != sitem || spide != 0 || dpide != 0)) return out->error = 0x15, out;
    uint32_t n = std::min(scount, max - dcount);
    if (mode == 2) n = std::min(n, 1u);
    if (n == 0) return pop_pair(tx), out;
    const uint32_t ncount = dcount + n, rest = scount - n;
    std::memcpy(d, &sitem, 4);
    std::memcpy(d + 4, &ncount, 4);
    std::memcpy(d + 8, &spide, 4);
    std::memcpy(s + 4, &rest, 4);
    if (rest == 0) std::memset(s, 0, 12);
    out->value = n;
    return out;
}

// The custom amount call, as server 26430253 0x1b4950 does it: min(amount, the destination's room, the source's count) in
// one take and one put, one pair, value 0 also on success. Another item in the destination is 0x1d. With amount 0 it
// still writes (an empty cell ends with the item id and no count), so kiln.items must never pass 0. The put writes a count
// of 1 for an item with HasPIDE, whatever was taken, and reports success: the rest would be gone.
uint32_t g_amount_calls = 0, g_amount_zero = 0, g_amount_eats = 0;
Result12* __fastcall fake_amount(Result12* out, void* tx, uint64_t dst, uint64_t src, uint16_t amount) {
    std::memset(out, 0, 12);
    ++g_amount_calls;
    if (!amount) ++g_amount_zero;
    if (dst == src) return out;
    uint8_t* d = stack(KILN_SLOT_INVENTORY(dst), KILN_SLOT_INDEX(dst));
    uint8_t* s = stack(KILN_SLOT_INVENTORY(src), KILN_SLOT_INDEX(src));
    uint32_t si, sc, sp, di, dc, dp;
    std::memcpy(&si, s, 4), std::memcpy(&sc, s + 4, 4), std::memcpy(&sp, s + 8, 4);
    std::memcpy(&di, d, 4), std::memcpy(&dc, d + 4, 4), std::memcpy(&dp, d + 8, 4);
    if (!push_pair(tx)) return out->error = 0x27, out;
    const bool d_empty = di == 0 || dc == 0, same = si == di && sp == dp;
    if (!same && !d_empty) return out->error = 0x1d, out;
    if (si == 0 || sc == 0) return out->error = 0x15, out;
    const uint32_t max = *reinterpret_cast<uint16_t*>(g_item_bytes[si % 8] + 0x14);
    const bool gear = (*reinterpret_cast<uint32_t*>(g_item_bytes[si % 8] + 0x5d8) & 2u) != 0;
    const uint32_t room = d_empty ? max : gear ? 0 : max - dc;  // unsigned, as the game: it does not clamp at 0
    const uint32_t n = std::min({uint32_t(amount), room, sp ? 1u : sc});
    const uint32_t rest = sc - n, has = gear ? 1 : d_empty ? n : dc + n;
    std::memcpy(s + 4, &rest, 4);
    if (rest == 0) std::memset(s, 0, 12);
    if (g_amount_eats) return out->error = 0x15, out;  // taken, then refused by the put (the caller rolls back)
    std::memcpy(d, &si, 4), std::memcpy(d + 4, &has, 4), std::memcpy(d + 8, &sp, 4);
    return out;
}

// One whole-inventory move: from's stacks into to's, only the items to already has (quick stack), or all.
__declspec(noinline) uint32_t move_inventory(uint32_t from, uint32_t to, bool only_known) {
    uint32_t moved = 0;
    for (uint32_t fi : {from, from + 1}) {
        for (uint32_t k = 0; k < 8; ++k) {
            if (count_at(fi, k) == 0) continue;  // hidden stacks read as empty
            const uint32_t item = item_at(fi, k);
            if (only_known && total(item, {to, to + 1}) == 0) continue;
            for (uint32_t ti : {to, to + 1}) {
                for (uint32_t j = 0; j < 8 && count_at(fi, k) != 0; ++j) {
                    Result12 r[3] = {};
                    fake_transfer(&r[0], nullptr, KILN_SLOT_ID(ti, j), KILN_SLOT_ID(fi, k), 0);
                    moved += r[0].value;
                }
            }
        }
    }
    return moved;
}

__declspec(noinline) Result12* __fastcall fake_quick_stack(Result12* out, void* tx, uint32_t to, uint32_t from, void*) {
    ++g_vanilla_calls;
    g_order.push_back("orig");
    volatile uint32_t sink = to ^ from ^ static_cast<uint32_t>(reinterpret_cast<uintptr_t>(tx));
    (void)sink;
    std::memset(out, 0, 12);
    out->value = move_inventory(from, to, true);
    return out;
}
__declspec(noinline) Result12* __fastcall fake_move_all(Result12* out, void* tx, uint32_t from, uint32_t to, uint32_t mode, uint8_t flag) {
    ++g_vanilla_calls;
    g_order.push_back("orig");
    volatile uint32_t sink = to ^ from ^ mode ^ flag ^ static_cast<uint32_t>(reinterpret_cast<uintptr_t>(tx));
    (void)sink;
    std::memset(out, 0, 12);
    out->value = move_inventory(from, to, false);
    return out;
}

// The game's transaction as the hooks read it.
struct FakeTx {
    void* words[0x30] = {};
    void* job_holder[2] = {};
    FakeTx() {
        g_pairs.erase(this);
        job_holder[0] = g_storage_bytes;  // *ctx = the job; job_storage ignores it
        words[0] = job_holder;
        words[1] = g_item_bytes;
        words[2] = g_item_bytes;
        words[0xF] = g_item_bytes;
        words[7] = &g_type[T_FUEL];
        words[4] = &g_type[T_INV];
        words[0x14] = &g_type[T_EMPTY];
        words[3] = &g_type[T_SETUP];
        words[5] = &g_type[T_ITEMSTATE];
        words[0x12] = &g_type[T_OWNER];
        words[0x1D] = &g_type[T_SEL];
    }
};

struct MoveTestFakes {
    kiln::gate::functions::ScopedFake read_other;
    kiln::gate::functions::ScopedFake job_storage;
    kiln::gate::functions::ScopedFake component_map_find;
    kiln::gate::functions::ScopedFake item_find;
    kiln::gate::functions::ScopedFake slot_transfer;
    kiln::gate::functions::ScopedFake slot_transfer_amount;
    kiln::gate::functions::ScopedFake quick_stack;
    kiln::gate::functions::ScopedFake move_all;
    kiln::gate::functions::ScopedFake tx_ctor;
    kiln::gate::functions::ScopedFake tx_init;
    kiln::gate::functions::ScopedFake commit;
    kiln::gate::functions::ScopedFake rollback;
    kiln::gate::functions::ScopedFake free_arrays;
    kiln::gate::functions::ScopedFake remove_items;
    kiln::gate::functions::ScopedFake add_items;
    kiln::gate::functions::ScopedFake equip_item;
    kiln::gate::functions::ScopedFake select_equipment;
    kiln::gate::functions::ScopedFake equip_location_kind;
    kiln::gate::functions::ScopedFake get_component;
} g_fakes;

using ReadOtherTestFn = PtrSize*(__fastcall*)(PtrSize*, void*, uint64_t, uint32_t);
using JobStorageTestFn = void*(__fastcall*)(void*);
using ComponentMapFindTestFn = uint16_t*(__fastcall*)(void*, const uint32_t*);
using ItemFindTestFn = void*(__fastcall*)(uint32_t, void*);
using SlotTransferTestFn = Result12*(__fastcall*)(Result12*, void*, uint64_t, uint64_t, int32_t);
using QuickStackTestFn = Result12*(__fastcall*)(Result12*, void*, uint32_t, uint32_t, void*);
using MoveAllTestFn = Result12*(__fastcall*)(Result12*, void*, uint32_t, uint32_t, uint32_t, uint8_t);
using TxCtorTestFn = void*(__fastcall*)(void*);
using TxInitTestFn = void(__fastcall*)(void*, const void*);
using TxVoidTestFn = void(__fastcall*)(void*);
using RemoveItemsTestFn = Result12*(__fastcall*)(Result12*, void*, uint32_t, uint32_t, uint64_t, uint32_t);
using AddItemsTestFn = Result12*(__fastcall*)(Result12*, void*, uint32_t, uint64_t, uint32_t, uint32_t, OptU32*, OptU8*, OptF32*);
using SelectEquipTestFn = Result12*(__fastcall*)(Result12*, void*, uint8_t, uint32_t, const void*, uint8_t, uint64_t, const void*, uint32_t);
using EquipKindTestFn = uint8_t(__fastcall*)(const void*);
using GetComponentTestFn = PtrSize*(__fastcall*)(PtrSize*, uintptr_t, uint32_t, uint32_t);

void set_read_other(ReadOtherTestFn fn) {
    if (!fn) { g_fakes.read_other.reset(); return; }
    g_fakes.read_other = kiln::gate::functions::world::readOther::set_fake(
        [fn](void* out, void* st, uint64_t acc, uint32_t e) -> void* { return fn(static_cast<PtrSize*>(out), st, acc, e); });
}
void set_job_storage(JobStorageTestFn fn) {
    if (!fn) { g_fakes.job_storage.reset(); return; }
    g_fakes.job_storage = kiln::gate::functions::items::jobStorage::set_fake([fn](void* j) -> void* { return fn(j); });
}
void set_component_map_find(ComponentMapFindTestFn fn) {
    if (!fn) { g_fakes.component_map_find.reset(); return; }
    g_fakes.component_map_find = kiln::gate::functions::items::componentMapFind::set_fake(
        [fn](void* m, const void* h) -> void* { return fn(m, static_cast<const uint32_t*>(h)); });
}
void set_item_find(ItemFindTestFn fn) {
    if (!fn) { g_fakes.item_find.reset(); return; }
    g_fakes.item_find = kiln::gate::functions::content::itemRegistryFind::set_fake(
        [fn](uint32_t id, void* reg) -> void* { return fn(id, reg); });
}
void set_slot_transfer(SlotTransferTestFn fn) {
    if (!fn) { g_fakes.slot_transfer.reset(); return; }
    g_fakes.slot_transfer = kiln::gate::functions::items::slotTransfer::set_fake(
        [fn](void* out, void* tx, uint64_t dst, uint64_t src, int32_t mode) -> void* {
            return fn(static_cast<Result12*>(out), tx, dst, src, mode);
        });
}
using SlotTransferAmountTestFn = Result12*(__fastcall*)(Result12*, void*, uint64_t, uint64_t, uint16_t);
void set_slot_transfer_amount(SlotTransferAmountTestFn fn) {  // null: a build without it
    if (!fn) { g_fakes.slot_transfer_amount.reset(); return; }
    g_fakes.slot_transfer_amount = kiln::gate::functions::items::slotTransferAmount::set_fake(
        [fn](void* out, void* tx, uint64_t dst, uint64_t src, uint16_t amount) -> void* {
            return fn(static_cast<Result12*>(out), tx, dst, src, amount);
        });
}
void set_quick_stack(QuickStackTestFn fn) {
    if (!fn) { g_fakes.quick_stack.reset(); return; }
    g_fakes.quick_stack = kiln::gate::functions::items::quickStack::set_fake(
        [fn](void* out, void* tx, uint32_t to, uint32_t from, void* fb) -> void* {
            return fn(static_cast<Result12*>(out), tx, to, from, fb);
        });
}
void set_move_all(MoveAllTestFn fn) {
    if (!fn) { g_fakes.move_all.reset(); return; }
    g_fakes.move_all = kiln::gate::functions::items::moveAll::set_fake(
        [fn](void* out, void* tx, uint32_t from, uint32_t to, uint32_t mode, uint8_t flag) -> void* {
            return fn(static_cast<Result12*>(out), tx, from, to, mode, flag);
        });
}
void set_tx_ctor(TxCtorTestFn fn) {
    if (!fn) { g_fakes.tx_ctor.reset(); return; }
    g_fakes.tx_ctor = kiln::gate::functions::items::inventoryTxCtor::set_fake([fn](void* p) -> void* { return fn(p); });
}
void set_tx_init(TxInitTestFn fn) {
    if (!fn) { g_fakes.tx_init.reset(); return; }
    g_fakes.tx_init = kiln::gate::functions::items::inventoryTxInit::set_fake([fn](void* tx, const void* s) { fn(tx, s); });
}
void set_commit(TxVoidTestFn fn) {
    if (!fn) { g_fakes.commit.reset(); return; }
    g_fakes.commit = kiln::gate::functions::items::inventoryCommit::set_fake([fn](void* tx) { fn(tx); });
}
void set_rollback(TxVoidTestFn fn) {
    if (!fn) { g_fakes.rollback.reset(); return; }
    g_fakes.rollback = kiln::gate::functions::items::inventoryRollback::set_fake([fn](void* tx) { fn(tx); });
}
void set_free_arrays(TxVoidTestFn fn) {
    if (!fn) { g_fakes.free_arrays.reset(); return; }
    g_fakes.free_arrays = kiln::gate::functions::items::inventoryFreeArrays::set_fake([fn](void* tx) { fn(tx); });
}
void set_remove_items(RemoveItemsTestFn fn) {
    if (!fn) { g_fakes.remove_items.reset(); return; }
    g_fakes.remove_items = kiln::gate::functions::items::inventoryRemoveItems::set_fake(
        [fn](void* out, void* tx, uint32_t owner, uint32_t item, uint64_t slot, uint32_t count) -> void* {
            return fn(static_cast<Result12*>(out), tx, owner, item, slot, count);
        });
}
void set_add_items(AddItemsTestFn fn) {
    if (!fn) { g_fakes.add_items.reset(); return; }
    g_fakes.add_items = kiln::gate::functions::items::inventoryAddItems::set_fake(
        [fn](void* out, void* tx, uint32_t owner, uint64_t slot, uint32_t item, uint32_t count, void* a, void* b, void* c) -> void* {
            return fn(static_cast<Result12*>(out), tx, owner, slot, item, count, static_cast<OptU32*>(a), static_cast<OptU8*>(b),
                      static_cast<OptF32*>(c));
        });
}
void set_select_equipment(SelectEquipTestFn fn) {
    if (!fn) { g_fakes.select_equipment.reset(); return; }
    g_fakes.select_equipment = kiln::gate::functions::items::selectEquipment::set_fake(
        [fn](void* out, void* tx, uint8_t remove, uint32_t holder, const void* sel, uint8_t slot, uint64_t cell, const void* info,
             uint32_t pide) -> void* { return fn(static_cast<Result12*>(out), tx, remove, holder, sel, slot, cell, info, pide); });
}
void set_equip_location_kind(EquipKindTestFn fn) {
    if (!fn) { g_fakes.equip_location_kind.reset(); return; }
    g_fakes.equip_location_kind = kiln::gate::functions::items::equipLocationKind::set_fake(
        [fn](const void* info) -> uint8_t { return fn(info); });
}
void set_get_component(GetComponentTestFn fn) {
    if (!fn) { g_fakes.get_component.reset(); return; }
    g_fakes.get_component = kiln::gate::functions::world::getComponent::set_fake(
        [fn](void* out, void* w, uint32_t hash, uint32_t e) -> void* {
            return fn(static_cast<PtrSize*>(out), reinterpret_cast<uintptr_t>(w), hash, e);
        });
}
void call_commit(void* tx) { kiln::gate::functions::items::inventoryCommit::call(items_owner(), tx); }

void setup_engine() {
    gf_test_shim::bind();
    E.tx_layout_ok = true;
    E.op_layout_ok = true;
    E.tx_attributes = 0x78; E.tx_owner = 0x90; E.tx_slot_selection = 0xe8; E.tx_empty_state = 0xa0;
    E.op_type = 0x26; E.op_item = 8; E.op_pide = 0x20; E.op_amount = 0x24; E.op_stride = kOpStride; E.op_emptied = 0x30;
    for (int i = 0; i < 9; ++i) g_type[i] = static_cast<uint16_t>(i);  // a component's type index = its enum value
    // A_FUEL..A_SLOTSEL are in kAccNames order: Fuel, Inventory, InventoryEmptyState, InventorySetup, ItemState,
    // OwnerRelationship, SlotSelection = types 1..7 by construction of fake_component_map_find
    std::memset(g_storage_bytes, 0, sizeof g_storage_bytes);
    *reinterpret_cast<void**>(g_storage_bytes) = g_registry_bytes;
    for (auto& i : g_item_bytes) std::memset(i, 0, sizeof i);
    E.item_max_stack = 0x14;
    E.item_flags = 0x5d8;
    E.setup_initialized = 0x53;
    E.world_storage = 0;
    E.registry_components = 0;
    E.hmap_bits = 8;
    *reinterpret_cast<uint16_t*>(g_item_bytes[WOOD % 8] + 0x14) = 250;
    *reinterpret_cast<uint16_t*>(g_item_bytes[IRON % 8] + 0x14) = 100;
    *reinterpret_cast<uint16_t*>(g_item_bytes[SWORD % 8] + 0x14) = 1;
    *reinterpret_cast<uint32_t*>(g_item_bytes[SWORD % 8] + 0x5d8) = 2;  // HasPIDE
    set_read_other(&fake_read_other);
    set_job_storage(&fake_job_storage);
    set_component_map_find(&fake_component_map_find);
    set_item_find(&fake_item_find);
    set_slot_transfer(&fake_transfer);
    set_quick_stack(&fake_quick_stack);
    set_move_all(&fake_move_all);
    E.transfer_ok = true;
    E.move_ok = true;
    reset_world();
}

// ---------------------------------------------------------------------------------------------- pure logic ----
Page page(uint32_t entity, std::initializer_list<std::array<uint32_t, 3>> stacks) {
    Page p;
    p.entity = entity;
    uint32_t k = 0;
    for (auto s : stacks) {
        p.s[k] = Stack{KILN_SLOT_ID(entity, k), s[0], s[1], s[2]};
        ++k;
    }
    for (; k < 8; ++k) p.s[k].slot = KILN_SLOT_ID(entity, k);
    return p;
}

void logic_tests() {
    // destination
    {
        Page to[2] = {page(200, {{WOOD, 250, 0}, {IRON, 99, 0}, {WOOD, 100, 0}}), page(201, {})};
        uint64_t d = 0;
        check(find_destination(to, 2, WOOD, 250, false, nullptr, 0, 0, &d) && d == KILN_SLOT_ID(200, 2), "a partial stack of the item is chosen before an empty slot");
        check(find_destination(to, 2, IRON, 100, false, nullptr, 0, 0, &d) && d == KILN_SLOT_ID(200, 1), "a partial iron stack takes iron");
        check(find_destination(to, 2, 99, 10, false, nullptr, 0, 0, &d) && d == KILN_SLOT_ID(200, 3), "an unknown item goes to the first empty slot");
        const uint32_t skip[1] = {200};
        check(find_destination(to, 2, 99, 10, false, skip, 1, 0, &d) && d == KILN_SLOT_ID(201, 0), "a skipped page (a player's action bar) is never chosen");
        check(find_destination(to, 2, WOOD, 250, false, nullptr, 0, KILN_SLOT_ID(201, 4), &d) && d == KILN_SLOT_ID(201, 4), "a preferred empty slot is taken first");
        check(find_destination(to, 2, WOOD, 250, false, nullptr, 0, KILN_SLOT_ID(200, 0), &d) && d == KILN_SLOT_ID(200, 2), "a preferred full stack is not");
        check(find_destination(to, 2, SWORD, 1, true, nullptr, 0, 0, &d) && d == KILN_SLOT_ID(200, 3), "gear only ever goes to an empty slot");
        Page full[1] = {page(300, {{WOOD, 250, 0}, {WOOD, 250, 0}, {WOOD, 250, 0}, {WOOD, 250, 0}, {WOOD, 250, 0}, {WOOD, 250, 0}, {WOOD, 250, 0}, {WOOD, 250, 0}})};
        check(!find_destination(full, 1, WOOD, 250, false, nullptr, 0, 0, &d), "a full inventory has no destination");
    }
    // ledger
    {
        Page fb[1] = {page(100, {{WOOD, 9, 0}, {IRON, 5, 0}, {SWORD, 1, 77}})};
        Page fa[1] = {page(100, {{IRON, 5, 0}})};
        fa[0].s[0] = Stack{KILN_SLOT_ID(100, 0), 0, 0, 0};
        fa[0].s[1] = Stack{KILN_SLOT_ID(100, 1), IRON, 5, 0};
        fa[0].s[2] = Stack{KILN_SLOT_ID(100, 2), 0, 0, 0};
        Page tb[1] = {page(200, {{WOOD, 200, 0}})};
        Page ta[1] = {page(200, {{WOOD, 209, 0}, {SWORD, 1, 77}})};
        Change ch[8];
        LedgerTotals t;
        const size_t n = build_ledger(fb, fa, 1, tb, ta, 1, ch, 8, &t);
        check(n == 2 && t.done == 10 && t.stacks == 2 && t.lost == 0 && t.gained == 0, "the ledger pairs 9 wood into a stack and one sword, nothing lost or gained");
        check(ch[0].from_slot == KILN_SLOT_ID(100, 0) && ch[0].to_slot == KILN_SLOT_ID(200, 0) && ch[0].amount == 9 && ch[0].pide == 0, "wood: slot to slot, 9, no item entity");
        check(ch[1].from_slot == KILN_SLOT_ID(100, 2) && ch[1].to_slot == KILN_SLOT_ID(200, 1) && ch[1].amount == 1 && ch[1].pide == 77, "gear: the same item entity 77 arrives");
        // a stack split over two targets, two sources into one
        Page fb2[1] = {page(100, {{WOOD, 100, 0}, {WOOD, 50, 0}})};
        Page fa2[1] = {page(100, {})};
        Page tb2[1] = {page(200, {{WOOD, 200, 0}})};
        Page ta2[1] = {page(200, {{WOOD, 250, 0}, {WOOD, 100, 0}})};
        const size_t m = build_ledger(fb2, fa2, 1, tb2, ta2, 1, ch, 8, &t);
        check(m == 3 && t.done == 150 && t.stacks == 2 && ch[0].amount == 50 && ch[1].amount == 50 && ch[2].amount == 50 && ch[1].from_slot == KILN_SLOT_ID(100, 0) && ch[2].from_slot == KILN_SLOT_ID(100, 1),
              "a 100-stack and a 50-stack into one 200-stack that had 50 room and a new slot: three pieces in slot order");
        // lost and gained show up
        Page fa3[1] = {page(100, {{WOOD, 90, 0}})};
        Page fb3[1] = {page(100, {{WOOD, 100, 0}})};
        Page tb3[1] = {page(200, {})};
        Page ta3[1] = {page(200, {{IRON, 4, 0}})};
        build_ledger(fb3, fa3, 1, tb3, ta3, 1, ch, 8, &t);
        check(t.done == 0 && t.lost == 10 && t.gained == 4, "items that left without arriving, and arrivals from nowhere, are counted");
        // capacity: written is cut, totals are not
        const size_t c = build_ledger(fb2, fa2, 1, tb2, ta2, 1, ch, 1, &t);
        check(c == 1 && t.done == 150, "the ledger is cut at the capacity, its totals are not");
    }
    // rules
    {
        Page from[1] = {page(100, {{WOOD, 9, 0}, {IRON, 5, 0}, {WOOD, 4, 0}})};
        Verdict v;
        RuleView rules[] = {{KILN_TRANSFER_KEEP_SLOT, 0, 0, 0, KILN_SLOT_ID(100, 1)}, {KILN_TRANSFER_KEEP_SLOT, 0, 0, 0, KILN_SLOT_ID(999, 0)},
                            {KILN_TRANSFER_KEEP_ITEM, KILN_TRANSFER_MOVE_ALL, 0, WOOD, 0}};
        apply_rules(rules, 3, KILN_TRANSFER_QUICK_STACK, 100, 200, from, 1, &v);
        check(!v.deny && v.keep_count == 1 && v.keep[0] == KILN_SLOT_ID(100, 1), "a locked slot is kept; a slot of another inventory and a rule for the other kind are not");
        Verdict w;
        apply_rules(rules, 3, KILN_TRANSFER_MOVE_ALL, 100, 200, from, 1, &w);
        check(w.keep_count == 3, "keep item: both wood stacks and the locked iron stack for a move all");
        RuleView own[] = {{KILN_TRANSFER_KEEP_ITEM, 0, 5, WOOD, 0}};
        Verdict x;
        apply_rules(own, 1, KILN_TRANSFER_QUICK_STACK, 100, 200, from, 1, &x);
        check(x.keep_count == 0, "keep item with an owner applies only when that entity is the source");
        RuleView deny[] = {{KILN_TRANSFER_DENY, KILN_TRANSFER_QUICK_STACK, 200, 0, 0}};
        Verdict y, z;
        apply_rules(deny, 1, KILN_TRANSFER_QUICK_STACK, 100, 200, from, 1, &y);
        apply_rules(deny, 1, KILN_TRANSFER_QUICK_STACK, 200, 100, from, 1, &z);
        Verdict q;
        apply_rules(deny, 1, KILN_TRANSFER_MOVE_ALL, 100, 200, from, 1, &q);
        check(y.deny && z.deny && !q.deny, "deny cancels a transfer into or out of the container, for its kinds only");
    }
    // names
    {
        check(fnv1a64(nullptr, 0) == 0xcbf29ce484222325ull && fnv1a64(reinterpret_cast<const uint8_t*>("a"), 1) == 0xaf63dc4c8601ec8cull, "FNV-1a 64 matches the reference vectors");
        alignas(8) uint8_t rec[0x28 + 0x100 + 0x40] = {};
        const char* name = "Ores";
        const uint64_t key = fnv1a64(reinterpret_cast<const uint8_t*>(name), 4);
        auto build = [&](size_t off) {
            std::memset(rec, 0, sizeof rec);
            const uint64_t ptr = reinterpret_cast<uintptr_t>(rec) + off + 0x28, cap = 0x100;
            const uint32_t len = 4;
            std::memcpy(rec + off, &key, 8);
            std::memcpy(rec + off + 8, &ptr, 8);
            std::memcpy(rec + off + 0x10, &len, 4);
            std::memcpy(rec + off + 0x18, &cap, 8);
            std::memcpy(rec + off + 0x28, name, 5);
        };
        char out[64];
        uint32_t len = 0;
        size_t off = 99;
        build(0);
        check(parse_name_record(rec, sizeof rec, reinterpret_cast<uintptr_t>(rec), key, 0x38, out, sizeof out, &len, &off) && !std::strcmp(out, "Ores") && len == 4 && off == 0,
              "a name record is read: key, self-pointer, capacity, length and the text's hash all agree");
        build(0x10);
        check(parse_name_record(rec, sizeof rec, reinterpret_cast<uintptr_t>(rec), key, 0x38, out, sizeof out, &len, &off) && off == 0x10, "the record is found at an offset inside what the table points at");
        check(!parse_name_record(rec, sizeof rec, reinterpret_cast<uintptr_t>(rec), key ^ 1, 0x38, out, sizeof out, &len, &off), "another key finds nothing");
        rec[0x10 + 0x28] = 'X';
        check(!parse_name_record(rec, sizeof rec, reinterpret_cast<uintptr_t>(rec), key, 0x38, out, sizeof out, &len, &off), "a text whose hash is not the key is refused");
        build(0);
        const uint64_t bad_ptr = 0x1234;
        std::memcpy(rec + 8, &bad_ptr, 8);
        check(!parse_name_record(rec, sizeof rec, reinterpret_cast<uintptr_t>(rec), key, 0x38, out, sizeof out, &len, &off), "a record whose text pointer is not its own is refused");
        build(0);
        char small[3];
        check(parse_name_record(rec, sizeof rec, reinterpret_cast<uintptr_t>(rec), key, 0x38, small, sizeof small, &len, &off) && len == 4 && !std::strcmp(small, "Or"),
              "a short buffer gets the cut text and the full length");
        // v9: a 256-byte name fills the record (the game's maximum; the zeroed tail ends it), 257 is no record of the game
        {
            alignas(8) uint8_t big[0x28 + 0x100 + 0x40] = {};
            const std::string text(256, 'q');
            const uint64_t k = fnv1a64(reinterpret_cast<const uint8_t*>(text.data()), text.size());
            const uint64_t ptr = reinterpret_cast<uintptr_t>(big) + 0x28, cap = 0x100;
            uint32_t n = 256;
            std::memcpy(big, &k, 8);
            std::memcpy(big + 8, &ptr, 8);
            std::memcpy(big + 0x10, &n, 4);
            std::memcpy(big + 0x18, &cap, 8);
            std::memcpy(big + 0x28, text.data(), 256);
            char whole[300];
            check(parse_name_record(big, sizeof big, reinterpret_cast<uintptr_t>(big), k, 0x38, whole, sizeof whole, &len, &off) && len == 256 &&
                      text == whole,
                  "a 256-byte name (the game's maximum) is read whole");
            n = 257;
            std::memcpy(big + 0x10, &n, 4);
            check(!parse_name_record(big, sizeof big, reinterpret_cast<uintptr_t>(big), k, 0x38, whole, sizeof whole, &len, &off),
                  "a length past the record's 256 bytes is refused");
        }
    }
}

// ---------------------------------------------------------------------------------------------- engine, fake world ----
void engine_tests() {
    reset_world();
    FakeTx tx;
    Access a;
    check(access_from_tx(&tx, &a) && a.storage == g_storage_bytes, "the game's transaction words check out against the component map");
    FakeTx broken;
    broken.words[4] = &g_type[T_FUEL];  // the Inventory accessor of another type
    Access b;
    // up to 32.38 this passed: the first transaction that checked out cached the registry and later ones skipped the check
    check(!access_from_tx(&broken, &b), "a transaction whose Inventory accessor is another component's type is refused, after one checked out");
    // read_pages / guards
    put(A, 0, WOOD, 9);
    put(A, 3, IRON, 5);
    put(A2, 1, SWORD, 1, 77);
    PageSet ps;
    bool init = false;
    check(read_pages(a, A, &ps, &init) && init && ps.n == 2 && ps.p[0].entity == A && ps.p[0].s[0].count == 9 && ps.p[1].s[1].pide == 77, "pages of an entity are read in link order");
    PlayerGuard pg;
    player_guard(a, P, &pg);
    check(pg.is_player && pg.actionbar[0] == PBAR && pg.protects(KILN_SLOT_ID(P, 7)) && !pg.protects(KILN_SLOT_ID(P, 6)), "a player's selection gives the action bar and the equipped slot");
    player_guard(a, A, &pg);
    check(!pg.is_player, "a chest has no selection");
    // move_stack
    MoveOutcome mo;
    uint32_t moved = move_stack_in(a, &tx, A, KILN_SLOT_ID(A, 0), B, 0, 0, false, false, &mo);
    check(moved == 9 && mo.status == KILN_ITEMS_DONE && total(WOOD, {B, B2}) == 9 && total(WOOD, {A, A2}) == 0, "move_stack: a whole stack moves");
    put(B, 5, WOOD, 3);
    moved = move_stack_in(a, &tx, B, KILN_SLOT_ID(B, 5), A, 2, 0, false, false, &mo);
    check(moved == 2 && mo.status == KILN_ITEMS_DONE && count_at(B, 5) == 1 && total(WOOD, {A, A2}) == 2, "move_items: part of a stack moves, one item at a time");
    moved = move_stack_in(a, &tx, B, KILN_SLOT_ID(B, 5), A, 5, 0, false, false, &mo);
    check(moved == 0 && mo.status == KILN_ITEMS_NOT_ENOUGH, "more than the stack holds is refused");
    moved = move_stack_in(a, &tx, A, KILN_SLOT_ID(A2, 1), B, 0, 0, false, false, &mo);
    std::printf("INFO gear move: moved %u status %d error %u why '%s'\n", moved, mo.status, mo.error, mo.why);
    check(moved == 1 && mo.status == KILN_ITEMS_DONE && item_at(A2, 1) == 0 && total(SWORD, {B, B2}) == 1, "gear moves whole with its item entity");
    uint32_t pide_in_b = 0;
    for (uint32_t k = 0; k < 8; ++k) if (item_at(B, k) == SWORD) pide_in_b = pide_at(B, k);
    check(pide_in_b == 77, "the item entity 77 is the same one in the target slot");
    moved = move_stack_in(a, &tx, A, KILN_SLOT_ID(A, 7), B, 0, 0, false, false, &mo);
    check(moved == 0 && mo.status == KILN_ITEMS_SLOT_CHANGED, "an empty slot is refused");
    moved = move_stack_in(a, &tx, A, KILN_SLOT_ID(999, 0), B, 0, 0, false, false, &mo);
    check(moved == 0 && mo.status == KILN_ITEMS_SLOT_CHANGED, "a slot of another entity is refused");
    moved = move_stack_in(a, &tx, A, KILN_SLOT_ID(A, 3), 12345, 0, 0, false, false, &mo);
    check(moved == 0 && mo.status == KILN_ITEMS_NO_INVENTORY, "a target without an inventory is refused");
    // a player's own stacks
    put(P, 7, SWORD, 1, 88);
    put(P, 6, IRON, 3);
    put(PBAR, 0, IRON, 4);
    moved = move_stack_in(a, &tx, P, KILN_SLOT_ID(P, 7), A, 0, 0, false, false, &mo);
    check(moved == 0 && mo.status == KILN_ITEMS_REFUSED, "an equipped slot is refused");
    moved = move_stack_in(a, &tx, P, KILN_SLOT_ID(PBAR, 0), A, 0, 0, false, false, &mo);
    check(moved == 0 && mo.status == KILN_ITEMS_REFUSED, "a stack on the action bar is refused");
    moved = move_stack_in(a, &tx, P, KILN_SLOT_ID(PBAR, 0), A, 0, 0, false, true, &mo);
    check(moved == 4 && mo.status == KILN_ITEMS_DONE, "...unless the action bar is allowed");
    for (uint32_t k = 0; k < 8; ++k) put(A, k, WOOD, 250);
    for (uint32_t k = 0; k < 8; ++k) put(A2, k, WOOD, 250);
    moved = move_stack_in(a, &tx, P, KILN_SLOT_ID(P, 6), A, 0, 0, false, false, &mo);
    check(moved == 0 && mo.status == KILN_ITEMS_NO_ROOM, "a full target is NO_ROOM and nothing moves");
    // a player's action bar is never filled
    for (uint32_t k = 0; k < 8; ++k) { put(B, k, WOOD, 250); put(B2, k, WOOD, 250); }
    reset_world();
    put(A, 0, IRON, 5);
    for (uint32_t k = 0; k < 8; ++k) put(P, k, WOOD, 250);
    moved = move_stack_in(a, &tx, A, KILN_SLOT_ID(A, 0), P, 0, 0, false, false, &mo);
    check(moved == 0 && mo.status == KILN_ITEMS_NO_ROOM && item_at(PBAR, 0) == 0, "a player's action bar is not used as room");
    moved = move_stack_in(a, &tx, A, KILN_SLOT_ID(A, 0), P, 0, 0, false, true, &mo);
    check(moved == 5 && item_at(PBAR, 0) == IRON, "...unless it is allowed");
    reset_world();
}

// ---------------------------------------------------------------------------------------------- hooks ----
// The hooks sit on fake_quick_stack / fake_move_all. Hooks are never removed, so this runs once per process.
struct SeenEvent {
    int calls = 0;
    uint32_t kind = 0, from = 0, to = 0, player = 0, flags = 0;
};
SeenEvent g_seen;
std::vector<KilnItemsTransferReport> g_reports;

void KILN_CALL on_report(const KilnItemsTransferReport* r, void*) { g_reports.push_back(*r); }

// A handler that keeps a slot, moves one stack itself and reads inventories.
uint32_t g_handler_moved = 0, g_handler_read = 0, g_handler_count = 0;  // count: of the stack it moves, 0 = all of it
KilnSlotId g_handler_keep = 0, g_handler_move = 0;
bool g_handler_cancel = false;
void KILN_CALL native_handler(const KilnItemsTransferEvent* ev, const KilnItemsTransferHost* host, void*) {
    ++g_seen.calls;
    g_seen.kind = ev->kind;
    g_seen.from = ev->from;
    g_seen.to = ev->to;
    g_seen.player = ev->player;
    g_seen.flags = ev->flags;
    KilnItemsSlot slots[32];
    g_handler_read = host->read(ev->ctx, ev->from, slots, 32);
    if (g_handler_keep) host->keep(ev->ctx, g_handler_keep);
    if (g_handler_move) g_handler_moved = host->move(ev->ctx, g_handler_move, ev->to, g_handler_count);
    if (g_handler_cancel) host->cancel(ev->ctx);
}
void KILN_CALL faulting_handler(const KilnItemsTransferEvent*, const KilnItemsTransferHost*, void*) {
    *static_cast<volatile int*>(nullptr) = 1;
}

Result12* call_qs(uint32_t to, uint32_t from, FakeTx& tx, Result12* out) {
    const auto r = kiln::gate::functions::items::quickStack::invoke_for_test(out, &tx, to, from, nullptr);
    return r.ok() ? static_cast<Result12*>(r.value) : out;
}
Result12* call_ma(uint32_t from, uint32_t to, FakeTx& tx, Result12* out) {
    const auto r = kiln::gate::functions::items::moveAll::invoke_for_test(out, &tx, from, to, 1u, uint8_t(1));
    return r.ok() ? static_cast<Result12*>(r.value) : out;
}

void set_item(uint32_t id, uint16_t max_stack, bool gear, uint8_t equip_type, uint8_t category) {
    uint8_t* b = g_item_bytes[id % 8];
    std::memset(b, 0, 0x700);
    std::memcpy(b + 0x14, &max_stack, 2);
    const uint32_t flags = gear ? 2u : 0u;
    std::memcpy(b + 0x5d8, &flags, 4);
    b[0x104] = equip_type;
    b[0xCC] = category;
}

void fill_for_transfer() {
    reset_world();
    put(A, 0, WOOD, 9);
    put(A, 1, IRON, 5);
    put(A, 2, WOOD, 4);
    put(A2, 0, SWORD, 1, 77);
    put(B, 0, WOOD, 100);
    put(B, 1, IRON, 1);
}

void hook_tests() {
    FakeTx tx;
    Result12 out[3] = {};
    // nothing registered: untouched, and nothing hooked
    fill_for_transfer();
    g_vanilla_calls = 0;
    call_qs(B, A, tx, out);
    KilnItemsStatus2 st{};
    st.size = sizeof st;
    xfer_status(&st);
    check(out[0].value == 18 && g_vanilla_calls == 1 && !st.hooks_installed &&
              gf_test_shim::entry_sub_count(kiln::gate::functions::items::quickStack::kStableId) == 0,
          "nothing registered: the game's function is untouched and not hooked");

    // a rule installs the hooks; keep a slot
    fill_for_transfer();
    uint64_t keep_rule = 0, deny_rule = 0, reporter = 0, handler = 0, fault = 0;
    KilnItemsTransferRule kr{sizeof kr, KILN_TRANSFER_KEEP_SLOT, 0, 0, 0, 0, KILN_SLOT_ID(A, 2)};
    check(xfer_add_rule(7, &kr, &keep_rule) == KILN_OK, "the first rule installs the hooks");
    xfer_status(&st);
    check(st.hooks_installed && st.rules == 1, "the hooks are installed and one rule is active");
    check(xfer_add_reporter(7, &on_report, nullptr, &reporter) == KILN_OK, "a report listener registers");
    g_vanilla_calls = 0;
    call_qs(B, A, tx, out);
    check(out[0].error == 0 && out[0].value == 14 && count_at(A, 2) == 4 && item_at(A, 2) == WOOD && count_at(A, 0) == 0 && total(WOOD, {B, B2}) == 109,
          "keep: the locked wood stack (4) stayed in the source, the 9 beside it moved; the game's own function ran once");
    check(g_vanilla_calls == 1, "the game's function ran exactly once");
    xfer_deliver();
    check(g_reports.size() == 1 && g_reports[0].kept == 1 && g_reports[0].moved == 14 && g_reports[0].kind == KILN_TRANSFER_QUICK_STACK && g_reports[0].from == A && g_reports[0].to == B &&
              !(g_reports[0].flags & KILN_TRANSFER_CANCELED),
          "report: one record on the tick thread, from, to, kept and moved");
    g_reports.clear();

    // EMBER #1: a hosting client's prediction world runs the player's quick stack too (its storage kind byte is 1). That
    // copy passes straight through and the hooks stay on: the server world's quick stack after it still keeps the slot.
    // (Before: the hooks took it for a broken layout and passed everything through from then on.)
    fill_for_transfer();
    g_storage_bytes[8] = 1;
    g_vanilla_calls = 0;
    call_qs(B, A, tx, out);
    g_storage_bytes[8] = 0;
    xfer_status(&st);
    check(g_vanilla_calls == 1 && count_at(A, 2) == 0 && st.transfer_hooks == 1 && !std::strstr(st.detail, "pass through"),
          "EMBER #1: the prediction world's copy of a quick stack passes through untouched and the hooks stay on");
    check(std::strstr(st.detail, "a sort ignores the keep rules") != nullptr,
          "a build without the sort's hook points says so in the status (the fake has none)");
    xfer_deliver();
    check(g_reports.empty(), "EMBER #1: the prediction world's copy is not reported");
    fill_for_transfer();
    call_qs(B, A, tx, out);
    check(count_at(A, 2) == 4 && item_at(A, 2) == WOOD && count_at(A, 0) == 0,
          "EMBER #1: the server world's quick stack after it still keeps the locked slot");
    xfer_deliver();
    check(g_reports.size() == 1 && g_reports[0].kept == 1, "EMBER #1: and that one is reported, with its kept stack");
    g_reports.clear();
    {
        KilnItemsTransferRule sort_only{sizeof sort_only, KILN_TRANSFER_KEEP_SLOT, KILN_TRANSFER_SORT, 0, 0, 0, KILN_SLOT_ID(A, 0)};
        KilnItemsTransferRule sort_deny{sizeof sort_deny, KILN_TRANSFER_DENY, KILN_TRANSFER_SORT, B, 0, 0, 0};
        KilnItemsTransferRule bad_kind{sizeof bad_kind, KILN_TRANSFER_KEEP_SLOT, 8, 0, 0, 0, KILN_SLOT_ID(A, 0)};
        uint64_t h1 = 0, h2 = 0, h3 = 0;
        check(xfer_add_rule(7, &sort_only, &h1) == KILN_OK && xfer_add_rule(7, &sort_deny, &h2) == KILN_ERR_INVALID_ARGUMENT &&
                  xfer_add_rule(7, &bad_kind, &h3) == KILN_ERR_INVALID_ARGUMENT,
              "the sort kind: a keep of the sort registers; a deny of the sort alone and an unknown kind bit are refused");
        fill_for_transfer();
        call_qs(B, A, tx, out);
        check(count_at(A, 0) == 0, "a keep of the sort alone does not keep a stack in a quick stack");
        xfer_deliver();
        g_reports.clear();
        xfer_end(h1);
    }

    // deny cancels
    fill_for_transfer();
    KilnItemsTransferRule dr{sizeof dr, KILN_TRANSFER_DENY, KILN_TRANSFER_QUICK_STACK, B, 0, 0, 0};
    check(xfer_add_rule(7, &dr, &deny_rule) == KILN_OK, "a deny rule registers");
    g_vanilla_calls = 0;
    out[0].value = 99;
    call_qs(B, A, tx, out);
    check(out[0].error == 0 && out[0].value == 0 && g_vanilla_calls == 0 && count_at(A, 0) == 9, "cancel: the game's function does not run, the caller sees ok and 0 moved");
    xfer_deliver();
    check(g_reports.size() == 1 && (g_reports[0].flags & KILN_TRANSFER_CANCELED), "the report says canceled");
    g_reports.clear();
    call_ma(A, B, tx, out);
    check(g_vanilla_calls == 1 && out[0].value > 0, "the rule names quick stack: move all runs");
    xfer_deliver();
    g_reports.clear();
    check(xfer_end(deny_rule) == KILN_OK && xfer_end(deny_rule) == KILN_ERR_NOT_FOUND, "a rule ends once");

    // a silent kiln.items move sees no rules; a marked one is BY_MOD
    fill_for_transfer();
    check(xfer_end(keep_rule) == KILN_OK, "end the keep rule");
    KilnItemsTransferRule dr2{sizeof dr2, KILN_TRANSFER_DENY, 0, B, 0, 0, 0};
    check(xfer_add_rule(7, &dr2, &deny_rule) == KILN_OK, "deny both kinds");
    g_vanilla_calls = 0;
    xfer_mod_begin(true);
    call_qs(B, A, tx, out);
    const bool silent_canceled = xfer_mod_end();
    check(g_vanilla_calls == 1 && !silent_canceled && out[0].value > 0, "silent: neither rules nor reports see it");
    fill_for_transfer();
    g_vanilla_calls = 0;
    xfer_mod_begin(false);
    call_qs(B, A, tx, out);
    const bool by_mod_canceled = xfer_mod_end();
    xfer_deliver();
    std::printf("INFO by-mod cancel: vanilla %d canceled %d reports %zu flags %x\n", g_vanilla_calls, by_mod_canceled, g_reports.size(), g_reports.empty() ? 0 : g_reports[0].flags);
    check(g_vanilla_calls == 0 && by_mod_canceled && g_reports.size() == 1 && (g_reports[0].flags & KILN_TRANSFER_BY_MOD), "a kiln.items move that a rule cancels is told so, and reported BY_MOD");
    g_reports.clear();
    xfer_end(deny_rule);

    // a native handler: reads, keeps, moves a stack itself first, and the count adds up
    fill_for_transfer();
    check(xfer_add_handler(9, &native_handler, nullptr, &handler) == KILN_OK, "a handler registers");
    g_handler_keep = KILN_SLOT_ID(A, 1);
    g_handler_move = KILN_SLOT_ID(A, 2);
    g_handler_moved = 0;
    g_seen = {};
    g_vanilla_calls = 0;
    call_qs(B, A, tx, out);
    xfer_deliver();
    check(g_seen.calls == 1 && g_seen.kind == KILN_TRANSFER_QUICK_STACK && g_seen.from == A && g_seen.to == B && g_seen.player == 0 && g_handler_read == 16,
          "the handler saw the event: kind, from, to, no player, 16 slots read");
    check(g_handler_moved == 4 && count_at(A, 1) == 5 && item_at(A, 1) == IRON && count_at(A, 2) == 0 && total(WOOD, {B, B2}) == 100 + 4 + 9,
          "the handler's own move (4 wood) ran first and the kept iron stack stayed");
    check(out[0].value == 4 + 9 && g_reports.size() == 1 && g_reports[0].moved == 13 && g_reports[0].kept == 1, "the game's count and the report include what the handler moved");
    g_reports.clear();
    // a handler cancels: only its own moves count
    fill_for_transfer();
    g_handler_keep = 0;
    g_handler_cancel = true;
    g_vanilla_calls = 0;
    call_qs(B, A, tx, out);
    check(g_vanilla_calls == 0 && out[0].value == 4 && count_at(A, 0) == 9, "a handler's cancel skips the game's function; its own move still counts");
    // a handler that moves part of a stack (kiln#415). Its move is in the game's transaction, which Kiln never rolls back:
    // what it is told moved must have arrived.
    g_handler_move = KILN_SLOT_ID(A, 0);
    set_item(WOOD, 1000, false, 0, 0);
    set_item(IRON, 10, true, 0, 0);  // HasPIDE, and no item entity in the slot (broken data)
    for (const bool present : {true, false}) {
        set_slot_transfer_amount(present ? &fake_amount : nullptr);
        FakeTx part;
        fill_for_transfer();
        put(A, 0, WOOD, 1000);
        g_handler_count = 610;
        g_handler_moved = g_amount_calls = 0;
        call_qs(B, A, part, out);
        const uint32_t n = present ? 610 : 128;
        const bool part_ok = g_handler_moved == n && out[0].value == n && count_at(A, 0) == 1000 - n && count_at(B, 0) == 100 + n &&
                             g_pairs[&part] == (present ? 1u : 128u) && g_amount_calls == (present ? 1u : 0u);
        check(part_ok, present ? "a handler moves 610 of a stack of 1,000: all of it, one of the transaction's 128 transfers"
                               : "...without the game's amount call: 128, and it is told so");
        if (!part_ok) std::printf("  (moved %u, value %u, source %u, target %u, %u pair(s))\n", g_handler_moved, out[0].value,
                                  count_at(A, 0), count_at(B, 0), g_pairs[&part]);
        FakeTx gear;
        fill_for_transfer();
        put(A, 0, IRON, 5);
        put(A, 1, 0, 0);
        put(B, 1, 0, 0);
        g_handler_count = 3;
        g_handler_moved = 0;
        call_ma(A, B, gear, out);
        const bool gear_ok = g_handler_moved == 3 && count_at(A, 0) == 2 && total(IRON, {B, B2}) == 3;
        check(gear_ok, "a handler moves 3 of 5 pieces of gear without an item entity: 3 arrive, none is lost");
        if (!gear_ok) std::printf("  (moved %u, source %u, target %u)\n", g_handler_moved, count_at(A, 0), total(IRON, {B, B2}));
    }
    set_slot_transfer_amount(nullptr);
    set_item(WOOD, 250, false, 0, 0);
    set_item(IRON, 100, false, 0, 0);
    g_handler_count = 0;
    xfer_deliver();
    g_reports.clear();
    g_handler_cancel = false;
    g_handler_move = 0;
    // a handler that faults is skipped; the transfer goes on
    fill_for_transfer();
    check(xfer_end(handler) == KILN_OK && xfer_add_handler(9, &faulting_handler, nullptr, &fault) == KILN_OK, "a faulting handler registers");
    g_vanilla_calls = 0;
    call_qs(B, A, tx, out);
    check(g_vanilla_calls == 1 && out[0].value == 18, "a handler that faults is isolated: the game's function still runs");
    xfer_end_owner(9);
    xfer_status(&st);
    check(st.handlers == 0 && st.rules == 0 && st.reporters == 1, "end_owner(9) ends the handlers only: owner 7's report listener stays");
    // the registry is empty again: the hooks stay but pass through
    xfer_end_owner(7);
    xfer_status(&st);
    fill_for_transfer();
    g_vanilla_calls = 0;
    call_qs(B, A, tx, out);
    check(st.rules == 0 && st.reporters == 0 && st.hooks_installed && g_vanilla_calls == 1 && out[0].value == 18, "with nothing registered the installed hook passes straight through");
    // cost of the pass-through
    LARGE_INTEGER f, t0, t1;
    QueryPerformanceFrequency(&f);
    fill_for_transfer();
    QueryPerformanceCounter(&t0);
    for (int i = 0; i < 200000; ++i) {
        out[0].value = 0;
        call_qs(B2 + 100, A2 + 100, tx, out);  // inventories nobody has: the fake does nothing
    }
    QueryPerformanceCounter(&t1);
    const double ns = (t1.QuadPart - t0.QuadPart) * 1e9 / f.QuadPart / 200000;
    std::printf("INFO a hooked quick stack with nothing registered: %.0f ns per call (fake work included)\n", ns);
    check(ns < 2000, "the pass-through costs well under 2 microseconds per call");

    // last (the hooks stay off for the process): a server-world transaction whose layout does not check out turns them
    // off, the status says so and names the check (Items.Transfers.Available follows transfer_hooks), and new rules
    // are refused with KILN_ERR_UNAVAILABLE
    uint64_t late = 0;
    KilnItemsTransferRule kr2{sizeof kr2, KILN_TRANSFER_KEEP_SLOT, 0, 0, 0, 0, KILN_SLOT_ID(A, 2)};
    check(xfer_add_rule(8, &kr2, &late) == KILN_OK, "broken layout: a rule registers before");
    FakeTx bad;
    bad.words[4] = &g_type[T_FUEL];  // the Inventory accessor of another component type
    fill_for_transfer();
    g_vanilla_calls = 0;
    call_qs(B, A, bad, out);
    xfer_status(&st);
    std::printf("INFO broken: hooks %u detail '%s'\n", st.transfer_hooks, st.detail);
    check(g_vanilla_calls == 1 && count_at(A, 2) == 0 && st.transfer_hooks == 0 && std::strstr(st.detail, "Inventory accessor") &&
              !(st.reserved & KILN_ITEMS_HAS_SORT_KEEP),
          "broken layout: the call passes through, transfer_hooks is 0 and the detail names the Inventory accessor");
    fill_for_transfer();
    call_qs(B, A, tx, out);
    uint64_t refused = 0;
    check(count_at(A, 2) == 0 && xfer_add_rule(8, &kr2, &refused) == KILN_ERR_UNAVAILABLE,
          "broken layout: the hooks pass through until a restart, and a new rule is refused");
    xfer_end_owner(8);
}

// ---------------------------------------------------------------------------------------------- a transfer without Fuel ----
// KR-3B7E (32.38): the game builds its own quick stack and move all transactions without a Fuel accessor (the setup's
// +0x70 stays 0 and InventoryTxInit copies it to tx[7]: the Quick Stack Station's deposit, S 0x89940, and the player's
// quick stack and move all, S 0x1a1e19 / 0x1a21e9, on server 27235125; docs/re/items.md section 13). Up to 32.38 the
// first such transfer with active rules turned the hooks off unless a full transaction had already passed for that
// registry. This test runs in its own process because the last case turns the hooks off until restart.
void sort_without_fuel() {
    namespace sort = kiln::gate::functions::gameplay::inventorySort;
    // Exercise the three registered taps on a sort frame. A sort needs only Setup and Inventory.
    struct Frame {
        const uint32_t* const* pages;
        uint64_t count;
        FakeTx tx;
    };
    const uint32_t* pages[] = {&A, &A2};
    Frame frame{pages, 2, {}};
    frame.tx.words[7] = frame.tx.words[0xF] = frame.tx.words[0x12] = nullptr;
    E.sort_pages = offsetof(Frame, pages);
    E.sort_tx = offsetof(Frame, tx);
    E.sort_input = E.sort_target = 0;
    E.sort_take_next = 0xabc;
    const uint32_t* target = &A;
    KilnRegisters regs{};
    regs.rbp = reinterpret_cast<uintptr_t>(&frame);
    regs.r14 = reinterpret_cast<uintptr_t>(&target);
    regs.rbx = A;
    regs.rdi = regs.r15 = 2;
    regs.rax = KILN_SLOT_ID(A, 2);
    check(sort::tap_sortTxReady::trigger_for_test(regs) == KILN_OK &&
              sort::tap_sortTake::trigger_for_test(regs) == KILN_OK && regs.rip == E.sort_take_next &&
              sort::tap_sortPut::trigger_for_test(regs) == KILN_OK && regs.rax == KILN_SLOT_ID(A, 3),
          "no Fuel: a server sort skips the kept slot on both take and put");
    g_storage_bytes[8] = 1;
    regs.rip = 0;
    check(sort::tap_sortTxReady::trigger_for_test(regs) == KILN_OK &&
              sort::tap_sortTake::trigger_for_test(regs) == KILN_OK && regs.rip == 0,
          "no Fuel: a predicted sort does not inherit the server sort's keep");
    g_storage_bytes[8] = 0;
}

void station_fuel_test() {
    FakeTx full;  // every accessor, Fuel too (a kiln.items move's own transaction)
    // FakeTx::words[0] points into the object itself. Construct each transaction in its final location.
    FakeTx station;
    station.words[7] = station.words[0xF] = nullptr;  // neither Fuel nor AttributeRegistry
    E.sort_ok = true;
    Result12 out[3] = {};
    KilnItemsStatus2 st{};
    st.size = sizeof st;
    uint64_t keep_rule = 0, reporter = 0, handler = 0;
    KilnItemsTransferRule kr{sizeof kr, KILN_TRANSFER_KEEP_SLOT, 0, 0, 0, 0, KILN_SLOT_ID(A, 2)};
    check(xfer_add_rule(7, &kr, &keep_rule) == KILN_OK && xfer_add_reporter(7, &on_report, nullptr, &reporter) == KILN_OK,
          "no Fuel: a keep rule and a report listener register (the hooks install)");
    g_null_accessor_reads = g_fuel_reads = 0;

    // 1. a transaction without Fuel is the first one the hooks see (the Quick Stack Station right after the world loads)
    fill_for_transfer();
    g_vanilla_calls = 0;
    call_qs(B, A, station, out);
    xfer_status(&st);
    std::printf("INFO no Fuel first: hooks %u detail '%s'\n", st.transfer_hooks, st.detail);
    check(g_vanilla_calls == 1 && count_at(A, 2) == 4 && item_at(A, 2) == WOOD && count_at(A, 0) == 0 &&
              total(WOOD, {B, B2}) == 109 && st.transfer_hooks == 1,
          "no Fuel, first transfer: the kept stack stays, the rest moves and the hooks stay on");
    xfer_deliver();
    check(g_reports.size() == 1 && g_reports[0].kept == 1 && g_reports[0].moved == 14 && g_reports[0].kind == KILN_TRANSFER_QUICK_STACK,
          "no Fuel, first transfer: reported with its kept stack");
    g_reports.clear();

    sort_without_fuel();
    for (uint8_t kind : {1, 2}) {
        fill_for_transfer();
        g_storage_bytes[8] = kind;
        g_vanilla_calls = 0;
        call_qs(B, A, station, out);
        g_storage_bytes[8] = 0;
        xfer_deliver();
        xfer_status(&st);
        check(g_vanilla_calls == 1 && count_at(A, 2) == 0 && g_reports.empty() && st.transfer_hooks == 1,
              "no Fuel: a hosting client's prediction and client copies pass through without a report");
    }

    // 2. a transaction with every accessor after it
    fill_for_transfer();
    call_qs(B, A, full, out);
    xfer_status(&st);
    check(count_at(A, 2) == 4 && count_at(A, 0) == 0 && st.transfer_hooks == 1,
          "with Fuel, after one without: the kept stack stays and the hooks stay on");

    // 3. one without Fuel again, now after one with it
    fill_for_transfer();
    call_qs(B, A, station, out);
    xfer_status(&st);
    check(count_at(A, 2) == 4 && count_at(A, 0) == 0 && st.transfer_hooks == 1,
          "no Fuel, after one with Fuel: the kept stack stays and the hooks stay on");

    // 4. move all without Fuel (the player's move all is set up the same way)
    fill_for_transfer();
    call_ma(A, B, station, out);
    xfer_status(&st);
    check(count_at(A, 2) == 4 && count_at(A, 0) == 0 && count_at(A, 1) == 0 && count_at(A2, 0) == 0 && st.transfer_hooks == 1,
          "move all without Fuel: the kept stack stays, everything else moves, the hooks stay on");
    xfer_deliver();
    g_reports.clear();

    // 5. a handler reads the source and moves a stack itself inside a transaction without Fuel
    check(xfer_add_handler(7, &native_handler, nullptr, &handler) == KILN_OK, "no Fuel: a handler registers");
    fill_for_transfer();
    g_seen = {};
    g_handler_move = KILN_SLOT_ID(A, 1);
    g_handler_moved = 0;
    g_handler_read = 0;
    call_qs(B, A, station, out);
    g_handler_move = 0;
    xfer_status(&st);
    check(g_seen.calls == 1 && g_handler_read == 16 && g_handler_moved == 5 && count_at(A, 1) == 0 && count_at(B, 1) == 6 &&
              count_at(A, 2) == 4 && count_at(A, 0) == 0 && st.transfer_hooks == 1,
          "no Fuel: a handler reads 16 slots and moves the iron itself, the rule keeps its stack, the hooks stay on");
    xfer_end(handler);
    xfer_deliver();
    g_reports.clear();
    check(g_null_accessor_reads == 0 && g_fuel_reads == 0,
          "no Fuel: nothing read through the missing Fuel accessor, and no Fuel component read at all");

    // 6. the check itself, in any order: only Fuel may be missing, and a Fuel accessor that is there is still checked
    Access a;
    TxWhy why;
    check(access_from_tx(&station, &a, &why) && why.check == TxCheck::Ok && a.acc[A_FUEL] == 0 && a.acc[A_INVENTORY] != 0,
          "access_from_tx: a transaction without Fuel checks out, its Access has no Fuel accessor (0)");
    KilnItemsFuelResult water{};
    KilnItemsFuelRequest request{};
    request.entity = A;
    check(!other(a, A_FUEL, A) && !other_sized(a, A_FUEL, A, 1) && !fuel_one(a, request, A, 0, 0, &water),
          "readers refuse a missing Fuel accessor before calling the game");
    run_fuel_impl(a, request, &water);
    check(water.status == KILN_ITEMS_UNAVAILABLE && !water.matched && !g_null_accessor_reads && !g_fuel_reads,
          "a Fuel request without its accessor is unavailable and never reaches the game");
    alignas(16) uint8_t setup[kSetupBlock];
    fill_setup_for(a, 0, 0, setup);
    check(rd<uint64_t>(setup, 0x70) == 0 && rd<uint64_t>(setup, 0x30) == a.acc[A_INVENTORY],
          "a missing Fuel accessor copies as zero, with Inventory intact");
    check(access_from_tx(&full, &a, &why) && a.acc[A_FUEL] != 0, "access_from_tx: one with every accessor checks out");
    fill_setup_for(a, 0, 0, setup);
    check(rd<uint64_t>(setup, 0x70) == a.acc[A_FUEL], "a full setup keeps the program's Fuel accessor");
    FakeTx wrong_fuel;
    wrong_fuel.words[7] = &g_type[T_INV];  // a Fuel word of another component type
    check(!access_from_tx(&wrong_fuel, &a, &why) && why.check == TxCheck::Accessor && why.accessor == A_FUEL,
          "a Fuel accessor of another component type is refused, after transactions that checked out");
    FakeTx wrong_owner;
    wrong_owner.words[7] = nullptr;
    wrong_owner.words[0x12] = &g_type[T_SEL];
    check(!access_from_tx(&wrong_owner, &a, &why) && why.check == TxCheck::Accessor && why.accessor == A_OWNER,
          "without Fuel the other accessors are still checked: an OwnerRelationship of another type is refused");
    for (const auto [word, acc] : {std::pair{4, A_INVENTORY}, std::pair{0x14, A_EMPTY}, std::pair{3, A_SETUP},
                                   std::pair{5, A_ITEMSTATE}, std::pair{0x12, A_OWNER}, std::pair{0x1D, A_SLOTSEL}}) {
        FakeTx missing;
        missing.words[7] = nullptr;
        missing.words[word] = nullptr;
        const bool refused = !access_from_tx(&missing, &a, &why) && why.check == TxCheck::NullAccessor && why.accessor == acc;
        check(refused, (std::string("only Fuel may be missing: a transaction without ") + kAccNames[acc] + " is refused").c_str());
    }

    // A reload changes the component map. Check the type, including when the address of the word is reused.
    uint16_t new_owner = 91;
    auto** registry = reinterpret_cast<void**>(g_storage_bytes);
    *registry = &new_owner;
    set_component_map_find(+[](void* map, const uint32_t* hash) -> uint16_t* {
        return *hash == kAccHashes[A_OWNER] ? static_cast<uint16_t*>(map) : fake_component_map_find(map, hash);
    });
    check(!access_from_tx(&station, &a, &why) && why.check == TxCheck::Accessor && why.accessor == A_OWNER,
          "a reload rejects a stale accessor against the new registry");
    uint16_t word = new_owner;
    station.words[0x12] = &word;
    check(access_from_tx(&station, &a, &why), "a reload accepts the new registry's type without Fuel");
    word = T_INV;
    check(!access_from_tx(&station, &a, &why) && why.check == TxCheck::Accessor && why.accessor == A_OWNER,
          "a changed type at the same address is checked again");
    *registry = g_registry_bytes;
    set_component_map_find(&fake_component_map_find);

    // 7. last (the hooks stay off for the process): a quick stack whose Fuel accessor is another component's type
    fill_for_transfer();
    g_vanilla_calls = 0;
    call_qs(B, A, wrong_fuel, out);
    xfer_status(&st);
    std::printf("INFO wrong Fuel: hooks %u detail '%s'\n", st.transfer_hooks, st.detail);
    check(g_vanilla_calls == 1 && count_at(A, 2) == 0 && st.transfer_hooks == 0 && std::strstr(st.detail, "Fuel accessor is not the world") &&
              g_null_accessor_reads == 0,
          "a quick stack with a wrong Fuel accessor is refused: it passes through, the hooks go off and the detail names Fuel");
    xfer_end_owner(7);
}

Result12* no_transfer(void* p) { return static_cast<Result12*>(p); }

bool hidden_call_survives(Call* call, Result12* result) {
    __try {
        call_hidden(call, &no_transfer, result);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

void hide_fault_test() {
    reset_world();
    put(A, 0, WOOD, 9);
    put(A2, 0, IRON, 4);
    FakeTx tx;
    Call call;
    check(access_from_tx(&tx, &call.a), "hide fault: the transaction accessors check out");
    check(read_pages(call.a, A, &call.from_pages, nullptr), "hide fault: the source inventory membership is known");
    keep_slot(&call.verdict, KILN_SLOT_ID(A, 0));
    keep_slot(&call.verdict, KILN_SLOT_ID(A2, 0));
    g_fault_inventory_once = A2;
    Result12 result{};
    call_hidden(&call, &no_transfer, &result);
    check(count_at(A, 0) == 9 && count_at(A2, 0) == 4,
          "hide fault: a fault on the second stack still restores the first stack's count");
    auto* readonly = VirtualAlloc(nullptr, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    check(readonly != nullptr, "hide fault: the read-only component fixture allocates");
    if (!readonly) return;
    std::memcpy(readonly, comp(T_INV, A2, 96).data(), 96);
    DWORD old = 0;
    VirtualProtect(readonly, 4096, PAGE_READONLY, &old);
    g_readonly_inventory = readonly;
    const bool survived = hidden_call_survives(&call, &result);
    g_readonly_inventory = nullptr;
    VirtualFree(readonly, 0, MEM_RELEASE);
    check(survived && count_at(A, 0) == 9 && count_at(A2, 0) == 4,
          "hide fault: a failed write does not try to restore an unchanged read-only stack or lose earlier counts");
}

void partial_install_test() {
    namespace gf = kiln::gate::functions;
    gf_test_shim::state().fail_nth_sub = 2;
    check(!install_locked(), "partial install: a failed second hook leaves the feature unavailable");
    gf_test_shim::state().fail_nth_sub = 0;
    const bool has_qs = gf_test_shim::entry_sub_count(gf::items::quickStack::kStableId) == 1;
    const bool has_ma = gf_test_shim::entry_sub_count(gf::items::moveAll::kStableId) == 1;
    check(has_qs && !has_ma, "partial install: the quick-stack hook keeps its link, move all has none");
    // Do not call through a missing continuation on a broken build: the assertion above exposes the actual bug.
    if (has_qs) {
        fill_for_transfer();
        FakeTx tx;
        Result12 out[3] = {};
        g_vanilla_calls = 0;
        call_qs(B, A, tx, out);
        check(g_vanilla_calls == 1 && out[0].value == 18,
              "partial install: the installed hook passes through safely with no registrations");
    }
}

// the hooks are placed through kiln.gate.functions: one link per function, labelled with its sigdb name
void link_test() {
    namespace gf = kiln::gate::functions;
    check(gf_test_shim::state().entry_sub_attempts == 0, "kiln.gate.functions links: nothing is hooked before the first registration");
    KilnItemsTransferRule kr{sizeof kr, KILN_TRANSFER_KEEP_SLOT, 0, 0, 0, 0, KILN_SLOT_ID(A, 2)};
    uint64_t rule = 0;
    check(xfer_add_rule(7, &kr, &rule) == KILN_OK && gf_test_shim::state().entry_sub_attempts == 2 &&
              gf_test_shim::entry_sub_count(gf::items::quickStack::kStableId) == 1 &&
              gf_test_shim::entry_sub_count(gf::items::moveAll::kStableId) == 1,
          "kiln.gate.functions links: the first registration places two links (quick stack, move all)");
    uint64_t rule2 = 0;
    check(xfer_add_rule(7, &kr, &rule2) == KILN_OK && gf_test_shim::state().entry_sub_attempts == 2,
          "kiln.gate.functions links: a second registration places no further link");
    xfer_end(rule);
    xfer_end(rule2);
}

// ---------------------------------------------------------------------------------------------- review regressions ----
struct EndingCallback {
    uint64_t handle = 0;
    uint64_t target = 0;
    KilnOwner owner = 0;
    uint32_t calls = 0;
};
void KILN_CALL ending_reporter(const KilnItemsTransferReport*, void* user) {
    auto* p = static_cast<EndingCallback*>(user);
    ++p->calls;
    if (p->owner) xfer_end_owner(p->owner);
    else xfer_end(p->target ? p->target : p->handle);
}
void KILN_CALL ending_handler(const KilnItemsTransferEvent*, const KilnItemsTransferHost*, void* user) {
    auto* p = static_cast<EndingCallback*>(user);
    ++p->calls;
    if (p->owner) xfer_end_owner(p->owner);
    else xfer_end(p->target);
}
void KILN_CALL counting_handler(const KilnItemsTransferEvent*, const KilnItemsTransferHost*, void* user) {
    ++*static_cast<uint32_t*>(user);
}

struct BlockingCallback { HANDLE entered, release; uint64_t end_self = 0; };
void KILN_CALL blocking_handler(const KilnItemsTransferEvent*, const KilnItemsTransferHost*, void* user) {
    auto* p = static_cast<BlockingCallback*>(user);
    if (p->end_self) xfer_end(p->end_self);
    SetEvent(p->entered);
    WaitForSingleObject(p->release, 5000);
}

std::map<std::pair<uint32_t, uint32_t>, std::vector<uint8_t>> g_tx_before;
void* __fastcall fake_tx_ctor(void* p) {
    new (p) FakeTx();
    g_tx_before = g_comps;
    return p;
}
void __fastcall fake_tx_init(void*, const void*) { }
void __fastcall fake_tx_noop(void*) { }
void __fastcall fake_tx_rollback(void*) { g_comps = g_tx_before; }

// v4: a move's ledger and a handler's read carry the item entity's stamp; it stays with the item entity through the move,
// and another item entity gets another one. Off (items.instances off): 0 everywhere, as an older service.
void stamps_mode_test() {
    set_tx_ctor(&fake_tx_ctor);
    set_tx_init(&fake_tx_init);
    set_commit(&fake_tx_noop);
    set_rollback(&fake_tx_rollback);
    set_free_arrays(&fake_tx_noop);
    FakeTx tx;
    Access access;
    check(access_from_tx(&tx, &access), "stamps: transaction accessors check out");
    auto move_gear = [&](uint32_t from, uint64_t slot, uint32_t to, uint32_t flags) {
        MoveJob job;
        job.r.size = sizeof(KilnItemsMoveRequest);
        job.r.kind = KILN_MOVE_STACK;
        job.r.from = from;
        job.r.to = to;
        job.r.slot = slot;
        job.r.flags = flags;
        KilnItemsMoveResult res{};
        unsigned long code = 0;
        run_move(access, job, reinterpret_cast<uint8_t*>(&tx), &res, &code);
        return res;
    };
    E.instances_ok = false;
    reset_world();
    put(A2, 1, SWORD, 1, 3077);
    KilnItemsMoveResult off = move_gear(A, KILN_SLOT_ID(A2, 1), B, 0);
    check(off.status == KILN_ITEMS_DONE && off.change_count == 1 && off.changes[0].pide == 3077 && off.changes[0].reserved == 0,
          "stamps off: a move's ledger carries the item entity and stamp 0 (as an older service)");
    E.instances_ok = true;
    stamps().reset();
    reset_world();
    put(A2, 1, SWORD, 1, 3077);
    put(A2, 2, SWORD, 1, 3078);
    put(A, 0, WOOD, 9);
    KilnItemsMoveResult r1 = move_gear(A, KILN_SLOT_ID(A2, 1), B, 0);
    const uint32_t s1 = r1.change_count == 1 ? r1.changes[0].reserved : 0;
    check(r1.status == KILN_ITEMS_DONE && r1.changes[0].pide == 3077 && s1 != 0 && s1 == stamps().peek(3077),
          "stamps on: the ledger carries the item entity's stamp, the one the table holds");
    KilnItemsSlot slots[64];
    const uint32_t n = read_slots(access, B, slots, 64);
    uint32_t seen = 0;
    for (uint32_t i = 0; i < n; ++i) if (slots[i].pide == 3077) seen = slots[i].reserved;
    check(seen == s1, "a read of the target (a transfer handler's read) gives the same stamp for the same item entity");
    uint64_t back_slot = 0;
    for (uint32_t i = 0; i < n; ++i) if (slots[i].pide == 3077) back_slot = slots[i].slot;
    KilnItemsMoveResult r2 = move_gear(B, back_slot, A, 0);
    check(r2.status == KILN_ITEMS_DONE && r2.changes[0].pide == 3077 && r2.changes[0].reserved == s1,
          "moved back: still the same item entity, still the same stamp");
    KilnItemsMoveResult r3 = move_gear(A, KILN_SLOT_ID(A2, 2), B, KILN_ITEMS_MOVE_DRY_RUN);
    check(r3.changes[0].pide == 3078 && r3.changes[0].reserved != 0 && r3.changes[0].reserved != s1,
          "another item entity has another stamp (a dry run names it too)");
    KilnItemsMoveResult r4 = move_gear(A, KILN_SLOT_ID(A, 0), B, 0);
    check(r4.status == KILN_ITEMS_DONE && r4.changes[0].pide == 0 && r4.changes[0].reserved == 0,
          "a plain stack has no item entity and no stamp");
    stamps().reset();  // the world closed
    KilnItemsSlot after[64];
    const uint32_t m = read_slots(access, A, after, 64);
    uint32_t again = 0;
    for (uint32_t i = 0; i < m; ++i) if (after[i].pide == 3077) again = after[i].reserved;
    check(again != 0 && again != s1, "after a world reset the same id gets a new stamp, never the old one");
    E.instances_ok = false;
}

void review_tests() {
    FakeTx tx;
    Result12 result[3]{};
    uint64_t handle = 0;
    reset_world();
    put(A, 0, WOOD, 9);
    put(B, 0, IRON, 5);
    g_handler_keep = KILN_SLOT_ID(B, 0);
    g_handler_move = 0;
    check(xfer_add_handler(90, &native_handler, nullptr, &handle) == KILN_OK, "review: destination-keep handler registers");
    call_ma(A, B, tx, result);
    check(total(WOOD, {A, A2, B, B2}) == 9 && total(IRON, {A, A2, B, B2}) == 5 &&
          item_at(B, 0) == IRON && count_at(B, 0) == 5,
          "review: keeping destination B:0 is ignored; different source/destination items are conserved");
    xfer_end(handle);
    g_handler_keep = 0;

    EndingCallback self;
    check(xfer_add_reporter(91, &ending_reporter, &self, &self.handle) == KILN_OK, "review: self-ending reporter registers");
    fill_for_transfer(); call_qs(B, A, tx, result);
    fill_for_transfer(); call_qs(B, A, tx, result);
    xfer_deliver();
    check(self.calls == 1, "review: a reporter ending itself receives no later report from the same delivery batch");

    for (bool by_owner : {false, true}) {
        EndingCallback first;
        uint32_t second_calls = 0;
        uint64_t second = 0;
        check(xfer_add_handler(92, &ending_handler, &first, &first.handle) == KILN_OK &&
              xfer_add_handler(93, &counting_handler, &second_calls, &second) == KILN_OK,
              "review: ordered cancellation handlers register");
        first.target = second;
        first.owner = by_owner ? 93 : 0;
        fill_for_transfer(); call_qs(B, A, tx, result);
        check(first.calls == 1 && second_calls == 0, by_owner
            ? "review: owner invalidation skips a later handler already captured by a registry snapshot"
            : "review: handler A ending B skips B already captured by a registry snapshot");
        xfer_end_owner(92); xfer_end_owner(93);
    }

    for (int mode : {0, 1, 2, 3}) {
        BlockingCallback block{CreateEventW(nullptr, TRUE, FALSE, nullptr), CreateEventW(nullptr, TRUE, FALSE, nullptr)};
        HANDLE ended = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        HANDLE cancel_started = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        check(xfer_add_handler(94, &blocking_handler, &block, &handle) == KILN_OK, "review: blocking handler registers");
        if (mode == 2) block.end_self = handle;
        fill_for_transfer();
        std::thread invoke([&] { call_qs(B, A, tx, result); });
        check(WaitForSingleObject(block.entered, 2000) == WAIT_OBJECT_0, "review: the callback entered before cancellation");
        std::thread cancel([&] {
            SetEvent(cancel_started);
            if (mode == 3) kiln::retire::mark(94);
            if (mode) xfer_end_owner(94, mode != 3);
            else xfer_end(handle);
            SetEvent(ended);
        });
        check(WaitForSingleObject(cancel_started, 2000) == WAIT_OBJECT_0, "review: cancellation starts while the callback is blocked");
        const bool as_expected = mode == 3 ? WaitForSingleObject(ended, 2000) == WAIT_OBJECT_0
                                           : WaitForSingleObject(ended, 50) == WAIT_TIMEOUT;
        SetEvent(block.release);
        invoke.join(); cancel.join();
        check(as_expected && WaitForSingleObject(ended, 2000) == WAIT_OBJECT_0, mode == 3
            ? "review: retirement closes the registry without waiting for the blocked handler"
            : mode == 0
            ? "review: external transfer_end drains an already-running callback before returning"
            : mode == 1 ? "review: external end_owner drains an already-running callback before returning"
            : "review: external end_owner also drains a callback already invalidated by reentrant self-cancellation");
        CloseHandle(block.entered); CloseHandle(block.release); CloseHandle(ended); CloseHandle(cancel_started);
    }

    check(xfer_add_handler(94, &blocking_handler, nullptr, &handle) == KILN_ERR_REVOKED,
          "review: a retired transfer owner cannot register again");

    check(xfer_add_reporter(95, &on_report, nullptr, &handle) == KILN_OK, "review: dry-run reporter registers");
    uint64_t dry_handler = 0;
    g_handler_keep = g_handler_move = 0;
    g_handler_cancel = false;
    check(xfer_add_handler(96, &native_handler, nullptr, &dry_handler) == KILN_OK, "review: dry-run handler registers");
    set_tx_ctor(&fake_tx_ctor);
    set_tx_init(&fake_tx_init);
    set_commit(&fake_tx_noop);
    set_rollback(&fake_tx_rollback);
    set_free_arrays(&fake_tx_noop);
    for (uint32_t kind : {KILN_MOVE_QUICK_STACK, KILN_MOVE_ALL}) {
        g_reports.clear();
        reset_world(); put(A, 0, WOOD, 9); put(B, 0, WOOD, 2);
        Access access;
        check(access_from_tx(&tx, &access), "review: dry-run transaction accessors check out");
        MoveJob job;
        job.r.size = sizeof(KilnItemsMoveRequest);
        job.r.kind = kind;
        job.r.from = A;
        job.r.to = B;
        job.r.flags = KILN_ITEMS_MOVE_DRY_RUN;
        KilnItemsMoveResult moved{};
        unsigned long code = 0;
        g_seen = SeenEvent{};
        bool ok = run_move(access, job, reinterpret_cast<uint8_t*>(&tx), &moved, &code);
        xfer_deliver();
        check(g_seen.calls == 1 && (g_seen.flags & KILN_TRANSFER_DRY_RUN) && (g_seen.flags & KILN_TRANSFER_BY_MOD),
              kind == KILN_MOVE_QUICK_STACK ? "review: a dry-run quick stack tells handlers (KILN_TRANSFER_DRY_RUN)"
                                            : "review: a dry-run move all tells handlers (KILN_TRANSFER_DRY_RUN)");
        g_seen = SeenEvent{};
        reset_world(); put(A, 0, WOOD, 9); put(B, 0, WOOD, 2);
        job.r.flags = 0;
        KilnItemsMoveResult real{};
        run_move(access, job, reinterpret_cast<uint8_t*>(&tx), &real, &code);
        xfer_deliver();
        check(g_seen.calls == 1 && !(g_seen.flags & KILN_TRANSFER_DRY_RUN) && (g_seen.flags & KILN_TRANSFER_BY_MOD),
              "review: a real mod move has no dry-run flag");
        g_reports.clear();
        reset_world(); put(A, 0, WOOD, 9); put(B, 0, WOOD, 2);
        job.r.flags = KILN_ITEMS_MOVE_DRY_RUN;
        ok = run_move(access, job, reinterpret_cast<uint8_t*>(&tx), &moved, &code);
        xfer_deliver();
        check(ok && moved.done == 9 && total(WOOD, {A, A2}) == 9 && total(WOOD, {B, B2}) == 2,
              "review: dry-run uses the real move path and rolls its inventory writes back");
        check(g_reports.empty(), kind == KILN_MOVE_QUICK_STACK
            ? "review: dry-run quick stack emits no committed transfer report"
            : "review: dry-run move all emits no committed transfer report");
    }
    xfer_end_owner(95);
    xfer_end_owner(96);
}

// items.move and items.transfer off: the game's slot transfer, quick stack and move all, counted.
int g_off_game_calls = 0;
Result12* __fastcall off_transfer(Result12* out, void* tx, uint64_t dst, uint64_t src, int32_t mode) {
    ++g_off_game_calls;
    return fake_transfer(out, tx, dst, src, mode);
}
Result12* __fastcall off_quick_stack(Result12* out, void* tx, uint32_t to, uint32_t from, void* feedback) {
    ++g_off_game_calls;
    return fake_quick_stack(out, tx, to, from, feedback);
}
Result12* __fastcall off_move_all(Result12* out, void* tx, uint32_t from, uint32_t to, uint32_t mode, uint8_t flag) {
    ++g_off_game_calls;
    return fake_move_all(out, tx, from, to, mode, flag);
}

// items.move off, items.transfer on (dev.20 review): the transfer hooks still work, mods' moves are refused cleanly.
void move_off_test() {
    // Both off: no function pointer is blanked any more (kiln.gate.functions owns the game's functions), so the
    // engine's own gates must keep every one of them uncalled: a mod's stack move, quick stack and move all are refused.
    setup_engine();
    E.move_ok = false;
    E.transfer_ok = false;
    gate_features();
    set_slot_transfer(&off_transfer);
    set_quick_stack(&off_quick_stack);
    set_move_all(&off_move_all);
    // a working transaction, so nothing but the engine's gate stands between the request and the game's functions
    set_tx_ctor(&fake_tx_ctor);
    set_tx_init(&fake_tx_init);
    set_commit(&fake_tx_noop);
    set_rollback(&fake_tx_rollback);
    set_free_arrays(&fake_tx_noop);
    g_off_game_calls = 0;
    {
        FakeTx tx;
        Access a;
        check(access_from_tx(&tx, &a), "move off, transfer off: the transaction accessors check out");
        fill_for_transfer();
        MoveOutcome mo;
        const bool stack_refused = move_stack_in(a, &tx, A, KILN_SLOT_ID(A, 0), B, 0, 0, false, false, &mo) == 0 &&
                                   mo.status == KILN_ITEMS_UNAVAILABLE;
        bool whole_refused = true;
        for (const auto kind : {KILN_MOVE_QUICK_STACK, KILN_MOVE_ALL}) {
            MoveJob job;
            job.r.size = sizeof(KilnItemsMoveRequest);
            job.r.kind = kind;
            job.r.from = A;
            job.r.to = B;
            KilnItemsMoveResult res{};
            unsigned long code = 0;
            run_move(a, job, reinterpret_cast<uint8_t*>(&tx), &res, &code);
            whole_refused = whole_refused && res.status == KILN_ITEMS_UNAVAILABLE;
        }
        check(stack_refused && whole_refused && g_off_game_calls == 0 && total(WOOD, {A, A2}) == 13,
              "move off, transfer off: a mod's stack move, quick stack and move all are refused and no game function is called");
    }
    set_tx_ctor(nullptr);
    set_tx_init(nullptr);
    set_commit(nullptr);
    set_rollback(nullptr);
    set_free_arrays(nullptr);
    setup_engine();
    E.move_ok = false;
    E.transfer_ok = true;
    gate_features();
    check(!E.move_ok && E.transfer_ok,
          "move off, transfer on: slot transfer moves stay gated off while quick stack and move all hooks stay available");
    FakeTx tx;
    Access a;
    check(access_from_tx(&tx, &a), "move off: the transaction accessors check out");
    fill_for_transfer();
    MoveOutcome mo;
    check(move_stack_in(a, &tx, A, KILN_SLOT_ID(A, 0), B, 0, 0, false, false, &mo) == 0 && mo.status == KILN_ITEMS_UNAVAILABLE &&
              total(WOOD, {A, A2}) == 13,
          "move off: a mod's stack move is refused as unavailable and nothing moves");
    MoveJob job;
    job.r.size = sizeof(KilnItemsMoveRequest);
    job.r.kind = KILN_MOVE_QUICK_STACK;
    job.r.from = A;
    job.r.to = B;
    KilnItemsMoveResult res{};
    unsigned long code = 0;
    run_move(a, job, reinterpret_cast<uint8_t*>(&tx), &res, &code);
    check(res.status == KILN_ITEMS_UNAVAILABLE, "move off: a mod's quick stack is refused as unavailable");
    uint64_t keep_rule = 0;
    KilnItemsTransferRule kr{sizeof kr, KILN_TRANSFER_KEEP_SLOT, 0, 0, 0, 0, KILN_SLOT_ID(A, 2)};
    check(xfer_add_rule(7, &kr, &keep_rule) == KILN_OK, "move off: a transfer rule still installs the hooks");
    fill_for_transfer();
    Result12 out[3] = {};
    g_vanilla_calls = 0;
    call_qs(B, A, tx, out);
    check(out[0].error == 0 && out[0].value == 14 && count_at(A, 2) == 4 && g_vanilla_calls == 1,
          "move off: the game's quick stack runs through the hook and the keep rule holds the locked stack");
    xfer_end(keep_rule);
}

// ---------------------------------------------------------------------------------------------- chaining ----
void other_qs_override(kiln::gate::functions::items::quickStack::OverrideEvent& ev) {
    g_order.push_back("other");
    ev.call_original();
}

void chain_test(bool other_first) {
    namespace gf = kiln::gate::functions;
    FakeTx tx;
    Result12 out[3] = {};
    fill_for_transfer();
    gf::Subscription other_sub;
    if (other_first) other_sub = gf::items::quickStack::override_fn(99, &other_qs_override, 0, 0, "other/QuickStack");
    check(!other_first || other_sub.ok(), "(another hook is on quick stack first)");
    KilnItemsTransferRule kr{sizeof kr, KILN_TRANSFER_KEEP_SLOT, 0, 0, 0, 0, KILN_SLOT_ID(A, 2)};
    uint64_t rule = 0;
    check(xfer_add_rule(7, &kr, &rule) == KILN_OK, "ours installs");
    if (!other_first) other_sub = gf::items::quickStack::override_fn(99, &other_qs_override, 0, 0, "other/QuickStack");
    check(other_sub.ok(), other_first ? "(ours sits on top of the other hook)" : "(the other hook is installed after ours)");
    g_order.clear();
    g_vanilla_calls = 0;
    call_qs(B, A, tx, out);
    std::string order;
    for (auto& s : g_order) order += s + " ";
    std::printf("INFO call order: %s\n", order.c_str());
    check(g_vanilla_calls == 1, "the game's function runs exactly once with both hooks on it");
    check(g_order.size() == 2 && g_order[0] == "other" && g_order[1] == "orig", "the other hook runs once, then the original");
    check(count_at(A, 2) == 4 && out[0].value == 14, "our rule still applied (the kept stack stayed, the rest moved)");
    // ours stays installed whatever the other does: it is never uninstalled by us
    xfer_end(rule);
    fill_for_transfer();
    g_order.clear();
    call_qs(B, A, tx, out);
    check(g_order.size() == 2 && out[0].value == 18, "with our rule ended, both hooks still chain and pass through");
}

}  // namespace

// v7 (the gem wave): KILN_ITEMS_REPLACE, a give that first takes one item entity out of its slot on the same
// transaction (Gems.AddSocket re-creates gear this way). Fake addItems / removeItems on the fake world record the
// game's commit ops (op 0 put, op 1 take) where the engine reads them.
std::vector<uint8_t> g_ops;  // kOpStride records
struct OpList { const uint8_t* p; uint64_t n; };
OpList* g_oplist = nullptr;
uint32_t g_next_pide = 900;
bool g_add_fails = false;
void push_op(uint8_t kind, uint64_t slot, uint32_t item, uint16_t amount, uint32_t pide) {
    const size_t at = g_ops.size();
    g_ops.resize(at + kOpStride, 0);
    uint8_t* op = g_ops.data() + at;
    std::memcpy(op, &slot, 8);
    std::memcpy(op + 8, &item, 4);
    std::memcpy(op + 0x20, &pide, 4);
    std::memcpy(op + 0x24, &amount, 2);
    op[0x26] = kind;
    op[0x30] = pide ? 1 : 0;
    g_oplist->p = g_ops.data();
    g_oplist->n = g_ops.size() / kOpStride;
}
uint32_t links_of(uint32_t owner, uint32_t* out) {
    auto it = g_comps.find({T_SETUP, owner});
    uint32_t n = 0;
    for (int k = 0; it != g_comps.end() && k < 16; ++k) {
        uint32_t l;
        std::memcpy(&l, it->second.data() + 4 * k, 4);
        if (l) out[n++] = l;
    }
    return n;
}
Result12* __fastcall fake_remove(Result12* out, void*, uint32_t owner, uint32_t item, uint64_t slot, uint32_t count) {
    *out = {};
    g_trace += 'r';
    uint32_t links[16];
    const uint32_t n = links_of(owner, links);
    auto take_from = [&](uint32_t inv, uint32_t k) {
        if (!count || item_at(inv, k) != item) return;
        const uint32_t have = count_at(inv, k), pide = pide_at(inv, k), t = have < count ? have : count;
        push_op(1, KILN_SLOT_ID(inv, k), item, static_cast<uint16_t>(t), pide);
        put(inv, k, have - t ? item : 0, have - t, have - t ? pide : 0);
        count -= t;
    };
    if (slot) take_from(KILN_SLOT_INVENTORY(slot), KILN_SLOT_INDEX(slot));
    for (uint32_t i = 0; i < n; ++i)
        for (uint32_t k = 0; k < 8; ++k) take_from(links[i], k);
    out->value = count;
    return out;
}
Result12* __fastcall fake_add(Result12* out, void*, uint32_t owner, uint64_t slot, uint32_t item, uint32_t count, OptU32*,
                              OptU8*, OptF32*) {
    *out = {};
    if (g_add_fails) {
        out->error = 0x27;
        return out;
    }
    uint32_t links[16];
    const uint32_t n = links_of(owner, links);
    auto put_into = [&](uint32_t inv, uint32_t k) {
        if (!count || item_at(inv, k) != 0) return;
        push_op(0, KILN_SLOT_ID(inv, k), item, 1, 0);
        put(inv, k, item, 1, g_next_pide++);  // the item entity the commit creates (the engine reads it after)
        --count;
    };
    if (slot) put_into(KILN_SLOT_INVENTORY(slot), KILN_SLOT_INDEX(slot));
    for (uint32_t i = 0; i < n; ++i)
        for (uint32_t k = 0; k < 8; ++k) put_into(links[i], k);
    out->value = count;
    return out;
}

void replace_test() {
    set_tx_ctor(&fake_tx_ctor);
    set_tx_init(&fake_tx_init);
    set_commit(&fake_tx_noop);
    set_rollback(&fake_tx_rollback);
    set_free_arrays(&fake_tx_noop);
    set_remove_items(&fake_remove);
    set_add_items(&fake_add);
    E.tx_ops = 0x100;  // FakeTx.words[0x20..0x21]
    FakeTx tx;
    Access a;
    check(access_from_tx(&tx, &a), "replace: transaction accessors check out");
    auto run = [&](uint32_t item, uint64_t slot, uint32_t pide, uint32_t flags) {
        g_ops.clear();
        new (&tx) FakeTx();
        g_oplist = reinterpret_cast<OpList*>(reinterpret_cast<uint8_t*>(&tx) + 0x100);
        *g_oplist = {};
        Job job;
        job.r.size = sizeof(KilnItemsRequest);
        job.r.flags = KILN_ITEMS_REPLACE | flags;
        job.r.entity = A;
        job.r.item = item;
        job.r.count = 1;
        job.r.slot = slot;
        job.r.pide = pide;
        KilnItemsResult res{};
        unsigned long code = 0;
        check(run_job(a, job, reinterpret_cast<uint8_t*>(&tx), &res, &code), "replace: the job runs without a fault");
        return res;
    };
    // every item entity the game makes has an ItemState (createPide); a re-creation reads it (the review's guard below)
    auto item_state = [](uint32_t pide, uint16_t bits) {
        auto& is = comp(T_ITEMSTATE, pide, kItemStateSize);
        std::memcpy(is.data() + 0x0E, &bits, 2);
    };
    put(A, 2, SWORD, 1, 77);
    item_state(77, 1u << 4);
    put(A, 0, WOOD, 9);
    auto r = run(SWORD, KILN_SLOT_ID(A, 2), 77, KILN_ITEMS_GEM_SLOT | KILN_ITEMS_GEM_SLOT_ANY);
    check(r.status == KILN_ITEMS_DONE && r.done == 1 && item_at(A, 2) == SWORD && pide_at(A, 2) == 900 &&
              r.change_count == 1 && r.changes[0].slot == KILN_SLOT_ID(A, 2) && r.changes[0].pide == 900 &&
              g_ops.size() == 2 * kOpStride && g_ops[0x26] == 1 && g_ops[kOpStride + 0x26] == 0,
          "replace: one transaction takes item entity 77 out of its slot, then creates the new one in the same slot");
    r = run(SWORD, KILN_SLOT_ID(A, 2), 77, 0);
    check(r.status == KILN_ITEMS_SLOT_CHANGED && pide_at(A, 2) == 900 && g_ops.empty(),
          "replace: a slot that no longer holds that item entity is refused before the transaction");
    r = run(WOOD, KILN_SLOT_ID(A, 0), 77, 0);
    check(r.status == KILN_ITEMS_REFUSED && count_at(A, 0) == 9, "replace: an item without an item entity is refused");
    put(A, 4, SWORD, 1, 55);
    item_state(55, 1u << 4);
    g_add_fails = true;
    r = run(SWORD, KILN_SLOT_ID(A, 4), 55, 0);
    g_add_fails = false;
    check(r.status == KILN_ITEMS_REFUSED && item_at(A, 4) == SWORD && pide_at(A, 4) == 55,
          "replace: when the game refuses the new item, the take is rolled back with it (the old item stays)");
    for (uint32_t k = 0; k < 8; ++k) if (k != 4) put(A, k, IRON, 1);
    for (uint32_t k = 0; k < 8; ++k) put(A2, k, IRON, 1);
    r = run(SWORD, KILN_SLOT_ID(A, 4), 55, KILN_ITEMS_DRY_RUN);
    check(r.status == KILN_ITEMS_DONE && item_at(A, 4) == SWORD && pide_at(A, 4) == 55,
          "replace: a dry run in a full inventory says it would work (the freed slot) and changes nothing");
    const auto next = g_next_pide;
    g_next_pide = UINT32_MAX;  // committed cell with the game's no-entity value
    r = run(SWORD, KILN_SLOT_ID(A, 4), 55, 0);
    check(r.status == KILN_ITEMS_DONE && r.change_count == 1 && !r.changes[0].pide && !r.changes[0].reserved,
          "give: a committed slot with no entity reports neither an item entity nor a stamp");
    g_next_pide = next;

    // Review (gem wave G4): a re-creation destroys the old item entity, so it never touches gear that is worn or held
    // (the player may have equipped or picked it up after Gems.AddSocket read it) nor gear with a gem slot (a gem in it
    // would be destroyed with its carrier). Checked on the job's step, before the transaction.
    reset_world();
    auto run_on = [&](uint32_t entity, uint64_t slot, uint32_t pide) {
        g_ops.clear();
        new (&tx) FakeTx();
        g_oplist = reinterpret_cast<OpList*>(reinterpret_cast<uint8_t*>(&tx) + 0x100);
        *g_oplist = {};
        Job job;
        job.r.size = sizeof(KilnItemsRequest);
        job.r.flags = KILN_ITEMS_REPLACE | KILN_ITEMS_GEM_SLOT | KILN_ITEMS_GEM_SLOT_ANY;
        job.r.entity = entity;
        job.r.item = SWORD;
        job.r.count = 1;
        job.r.slot = slot;
        job.r.pide = pide;
        KilnItemsResult res{};
        unsigned long code = 0;
        check(run_job(a, job, reinterpret_cast<uint8_t*>(&tx), &res, &code), "replace guard: the job runs without a fault");
        return res;
    };
    put(P, 7, SWORD, 1, 61);  // P's SlotSelection names P:7 as equipment[0] (reset_world)
    item_state(61, 1u << 4);  // the guard must not depend on IsEquipped alone
    r = run_on(P, KILN_SLOT_ID(P, 7), 61);
    check(r.status == KILN_ITEMS_REFUSED && item_at(P, 7) == SWORD && pide_at(P, 7) == 61 && g_ops.empty(),
          "replace guard: gear in a player's equipped slot is refused before the transaction (unequip first)");
    put(PBAR, 3, SWORD, 1, 62);
    item_state(62, 1u << 4);
    {
        auto& sel = comp(T_SEL, P, 216);
        const uint32_t bar = PBAR;
        std::memcpy(sel.data() + 0xa8, &bar, 4);  // the item in hand: PBAR:3
        sel[0xac] = 3;
    }
    r = run_on(P, KILN_SLOT_ID(PBAR, 3), 62);
    check(r.status == KILN_ITEMS_REFUSED && item_at(PBAR, 3) == SWORD && pide_at(PBAR, 3) == 62 && g_ops.empty(),
          "replace guard: the item a player holds in hand is refused");
    put(A, 1, SWORD, 1, 63);
    item_state(63, 1u << 3);  // ItemState IsEquipped
    r = run_on(A, KILN_SLOT_ID(A, 1), 63);
    check(r.status == KILN_ITEMS_REFUSED && item_at(A, 1) == SWORD && pide_at(A, 1) == 63 && g_ops.empty(),
          "replace guard: an item whose ItemState says IsEquipped is refused");
    put(A, 3, SWORD, 1, 64);
    item_state(64, 1u << 8);  // ItemState HasWeaponGemSlot
    r = run_on(A, KILN_SLOT_ID(A, 3), 64);
    check(r.status == KILN_ITEMS_REFUSED && item_at(A, 3) == SWORD && pide_at(A, 3) == 64 && g_ops.empty(),
          "replace guard: an item that has a gem slot is refused (its gem would be destroyed with it)");
    put(A, 6, SWORD, 1, 67);  // no ItemState: nothing to check against, so nothing is destroyed
    r = run_on(A, KILN_SLOT_ID(A, 6), 67);
    check(r.status == KILN_ITEMS_REFUSED && item_at(A, 6) == SWORD && pide_at(A, 6) == 67 && g_ops.empty(),
          "replace guard: an item entity whose ItemState cannot be read is refused (fail closed)");
    put(A, 5, SWORD, 1, 65);
    item_state(65, (1u << 4) | (1u << 6));  // HasLevel, IsNew: an ordinary item
    put(PBAR, 4, SWORD, 1, 66);             // on the action bar, not in hand
    item_state(66, 1u << 4);
    r = run_on(A, KILN_SLOT_ID(A, 5), 65);
    const auto bar = run_on(P, KILN_SLOT_ID(PBAR, 4), 66);
    check(r.status == KILN_ITEMS_DONE && pide_at(A, 5) != 65 && bar.status == KILN_ITEMS_DONE && pide_at(PBAR, 4) != 66,
          "replace guard: ordinary gear in a chest or on a player's action bar (not in hand) is still re-created");

    // items-replaces (0.2.0-dev.32.11): KILN_ITEMS_REPLACE_LINKED, a replacement a mod declares (Items.Replace). The old
    // item is named by its slot, item entity, item and Kiln's own stamp; the new item may be another item. Checked before
    // the transaction, one transaction, both or neither, as REPLACE.
    constexpr uint32_t SWORD2 = 12;  // the next tier: gear too (this mode's process only)
    *reinterpret_cast<uint32_t*>(g_item_bytes[SWORD2 % 8] + 0x5d8) = 2;
    *reinterpret_cast<uint16_t*>(g_item_bytes[SWORD2 % 8] + 0x14) = 1;
    E.instances_ok = true;
    stamps().reset();
    reset_world();
    auto linked = [&](uint32_t entity, uint64_t slot, uint32_t pide, uint32_t old_item, uint32_t stamp, uint32_t item,
                      uint32_t count, uint32_t flags) {
        g_ops.clear();
        new (&tx) FakeTx();
        g_oplist = reinterpret_cast<OpList*>(reinterpret_cast<uint8_t*>(&tx) + 0x100);
        *g_oplist = {};
        Job job;
        job.r.size = sizeof(KilnItemsRequest);
        job.r.flags = KILN_ITEMS_REPLACE_LINKED | flags;
        job.r.entity = entity;
        job.r.item = item;
        job.r.count = count;
        job.r.level = (flags & KILN_ITEMS_LEVEL) ? 30 : 0;
        job.r.slot = slot;
        job.r.pide = pide;
        job.old_item = old_item;
        job.old_stamp = stamp;
        KilnItemsResult res{};
        unsigned long code = 0;
        check(run_job(a, job, reinterpret_cast<uint8_t*>(&tx), &res, &code), "replace linked: the job runs without a fault");
        check(!replaced_tag_open(), "replace linked: no replacement tag is left open on the thread");
        return res;
    };
    put(A, 2, SWORD, 1, 3100);
    item_state(3100, 1u << 4);
    const uint32_t s3100 = stamp_for(3100, SWORD);
    g_next_pide = 4000;
    r = linked(A, KILN_SLOT_ID(A, 2), 3100, SWORD, s3100, SWORD2, 1, 0);
    check(s3100 != 0 && r.status == KILN_ITEMS_DONE && r.done == 1 && item_at(A, 2) == SWORD2 && pide_at(A, 2) == 4000 &&
              r.change_count == 1 && r.changes[0].slot == KILN_SLOT_ID(A, 2) && r.changes[0].pide == 4000 &&
              g_ops.size() == 2 * kOpStride && g_ops[0x26] == 1 && g_ops[kOpStride + 0x26] == 0,
          "replace linked: another item in place of the sword, in its slot, one transaction (a take of 3100, a put)");
    check(stamps().gone(3100) && stamp_for(3100, SWORD) == 0, "replace linked: the old item entity's stamp is a tombstone now");
    put(A, 3, SWORD, 1, 3101);
    item_state(3101, 1u << 4);
    r = linked(A, KILN_SLOT_ID(A, 3), 3101, SWORD, stamp_for(3101, SWORD), SWORD, 1, KILN_ITEMS_LEVEL);
    check(r.status == KILN_ITEMS_DONE && item_at(A, 3) == SWORD && pide_at(A, 3) == 4001 && stamps().gone(3101),
          "replace linked: a levelled copy of the same item in its place");
    // the stamp: Kiln's own of that item entity now, never the mod's word
    put(A, 4, SWORD, 1, 3102);
    item_state(3102, 1u << 4);
    const uint32_t s3102 = stamp_for(3102, SWORD);
    r = linked(A, KILN_SLOT_ID(A, 4), 3102, SWORD, s3102 + 1, SWORD2, 1, 0);
    check(r.status == KILN_ITEMS_SLOT_CHANGED && item_at(A, 4) == SWORD && pide_at(A, 4) == 3102 && g_ops.empty() &&
              !stamps().gone(3102),
          "replace linked: a forged stamp is refused before the transaction (SlotChanged), nothing changes");
    r = linked(A, KILN_SLOT_ID(A, 4), 3102, SWORD, 0, SWORD2, 1, 0);
    check(r.status == KILN_ITEMS_SLOT_CHANGED && pide_at(A, 4) == 3102 && g_ops.empty(), "replace linked: stamp 0 is refused");
    put(A, 5, SWORD, 1, 3100);  // the id of an item entity Kiln saw destroyed (a stale ref): its old stamp is a tombstone's
    item_state(3100, 1u << 4);
    r = linked(A, KILN_SLOT_ID(A, 5), 3100, SWORD, s3100, SWORD2, 1, 0);
    check(r.status == KILN_ITEMS_SLOT_CHANGED && item_at(A, 5) == SWORD && g_ops.empty(),
          "replace linked: the stamp of an item entity Kiln saw destroyed is refused");
    r = linked(A, KILN_SLOT_ID(A, 4), 3102, SWORD2, s3102, SWORD, 1, 0);
    check(r.status == KILN_ITEMS_SLOT_CHANGED && pide_at(A, 4) == 3102 && g_ops.empty(),
          "replace linked: the slot holds another item than the one named: refused");
    // another holder's item: a slot of another entity (another player's, a chest's) is never this entity's
    put(B, 1, SWORD, 1, 3103);
    item_state(3103, 1u << 4);
    r = linked(A, KILN_SLOT_ID(B, 1), 3103, SWORD, stamp_for(3103, SWORD), SWORD2, 1, 0);
    check(r.status == KILN_ITEMS_SLOT_CHANGED && item_at(B, 1) == SWORD && pide_at(B, 1) == 3103 && g_ops.empty() &&
              !stamps().gone(3103),
          "replace linked: an item in another holder's slot is refused, nothing changes there");
    r = linked(A, KILN_SLOT_ID(A, 4), 3102, SWORD, s3102, SWORD2, 2, 0);
    check(r.status == KILN_ITEMS_REFUSED && pide_at(A, 4) == 3102 && g_ops.empty(), "replace linked: two pieces of gear for one: refused");
    r = linked(A, KILN_SLOT_ID(A, 4), 3102, SWORD, s3102, SWORD2, 1, KILN_ITEMS_DRY_RUN);
    check(r.status == KILN_ITEMS_DONE && item_at(A, 4) == SWORD && pide_at(A, 4) == 3102 && !stamps().gone(3102),
          "replace linked: a dry run says it would work and changes nothing (the old stamp lives)");
    g_add_fails = true;
    r = linked(A, KILN_SLOT_ID(A, 4), 3102, SWORD, s3102, SWORD2, 1, 0);
    g_add_fails = false;
    check(r.status == KILN_ITEMS_REFUSED && item_at(A, 4) == SWORD && pide_at(A, 4) == 3102 && !stamps().gone(3102),
          "replace linked: the game refuses the new item: the take is rolled back with it");
    item_state(3102, (1u << 4) | (1u << 8));
    r = linked(A, KILN_SLOT_ID(A, 4), 3102, SWORD, s3102, SWORD2, 1, 0);
    check(r.status == KILN_ITEMS_REFUSED && pide_at(A, 4) == 3102 && g_ops.empty(),
          "replace linked: gear with a gem slot is refused, as REPLACE");
    item_state(3102, 1u << 4);
    put(A, 0, WOOD, 1);
    r = linked(A, KILN_SLOT_ID(A, 0), 0, WOOD, 1, SWORD2, 1, 0);
    check(r.status == KILN_ITEMS_SLOT_CHANGED && item_at(A, 0) == WOOD && g_ops.empty(),
          "replace linked: a plain stack (no item entity) is never replaced");
    r = linked(A, KILN_SLOT_ID(A, 4), 3102, SWORD, s3102, WOOD, 3, 0);  // this fake addItems puts one item per slot
    check(r.status == KILN_ITEMS_DONE && r.done == 3 && item_at(A, 4) == WOOD && stamps().gone(3102),
          "replace linked: a plain item in place of gear (3 wood, the first in its slot)");
    // gem-slot-replace: gear with a gem slot. kiln.items reads the old item's WeaponGemSlot through its program's own
    // accessor at execution, in the transaction, right before the take: empty and named by the request -> replaced (the
    // socket goes with the old item entity, the new item has one only by the game's roll); a gem in it, or unreadable ->
    // Refused; a gem slot the request did not name, or none where it named one (it changed since the caller looked) ->
    // SlotChanged. Nothing changes unless it is replaced.
    {
        const uint64_t gem_acc = reinterpret_cast<uint64_t>(&g_type[T_GEM]);
        check(socket_accessor(a, gem_acc) == gem_acc && socket_accessor(a, reinterpret_cast<uint64_t>(&g_type[T_INV])) == 0 &&
                  socket_accessor(a, 0) == 0,
              "gem slot replace: the program's WeaponGemSlot accessor is kept only when its type index is WeaponGemSlot's");
        a.socket = gem_acc;
        set_tx_init(+[](void*, const void*) { g_trace += 'i'; });
        auto socket = [](uint32_t pide, uint32_t gem, uint32_t count, uint32_t gem_pide) {
            auto& c = comp(T_GEM, pide, 12);
            std::memcpy(c.data(), &gem, 4);
            std::memcpy(c.data() + 4, &count, 4);
            std::memcpy(c.data() + 8, &gem_pide, 4);
        };
        auto socketed = [&](uint32_t k, uint32_t pide) {
            put(A, k, SWORD, 1, pide);
            item_state(pide, (1u << 4) | (1u << 8));  // HasLevel, HasWeaponGemSlot
            return stamp_for(pide, SWORD);
        };
        auto with_socket = [&](uint32_t entity, uint64_t slot, uint32_t pide, uint32_t stamp, uint32_t seen) {
            g_ops.clear();
            g_trace.clear();
            new (&tx) FakeTx();
            g_oplist = reinterpret_cast<OpList*>(reinterpret_cast<uint8_t*>(&tx) + 0x100);
            *g_oplist = {};
            Job job;
            job.r.size = sizeof(KilnItemsRequest);
            job.r.flags = KILN_ITEMS_REPLACE_LINKED;
            job.r.entity = entity;
            job.r.item = SWORD2;
            job.r.count = 1;
            job.r.slot = slot;
            job.r.pide = pide;
            job.old_item = SWORD;
            job.old_stamp = stamp;
            job.old_socket = seen;
            KilnItemsResult res{};
            unsigned long code = 0;
            check(run_job(a, job, reinterpret_cast<uint8_t*>(&tx), &res, &code), "gem slot replace: the job runs without a fault");
            check(!replaced_tag_open(), "gem slot replace: no replacement tag is left open on the thread");
            return res;
        };
        constexpr uint32_t EMPTY = KILN_ITEMS_REPLACE_SOCKET_EMPTY, NONE = KILN_ITEMS_REPLACE_SOCKET_NONE;
        // empty, as the request saw it: replaced
        uint32_t st = socketed(6, 3200);
        socket(3200, 0, 0, 0);
        r = with_socket(A, KILN_SLOT_ID(A, 6), 3200, st, EMPTY);
        check(r.status == KILN_ITEMS_DONE && item_at(A, 6) == SWORD2 && pide_at(A, 6) != 3200 && stamps().gone(3200) &&
                  g_ops.size() == 2 * kOpStride && g_ops[0x26] == 1,
              "gem slot replace: gear with an EMPTY gem slot the request named is replaced (a take, a put)");
        check(g_trace == "isr", "gem slot replace: the gem slot is read inside the transaction, right before the take");
        st = socketed(7, 3201);
        socket(3201, 0, 0, 0xFFFFFFFFu);  // an empty ItemStack whose item entity word is the game's "none"
        r = with_socket(A, KILN_SLOT_ID(A, 7), 3201, st, EMPTY);
        check(r.status == KILN_ITEMS_DONE && item_at(A, 7) == SWORD2, "gem slot replace: an empty slot with the 'no entity' word is empty");
        // occupied: refused, nothing changes
        reset_world();
        st = socketed(1, 3202);
        socket(3202, 0x77, 1, 3299);
        r = with_socket(A, KILN_SLOT_ID(A, 1), 3202, st, EMPTY);
        check(r.status == KILN_ITEMS_REFUSED && item_at(A, 1) == SWORD && pide_at(A, 1) == 3202 && !stamps().gone(3202) &&
                  g_ops.empty(),
              "gem slot replace: a gem in the gem slot is refused (it would be destroyed), nothing changes");
        r = with_socket(A, KILN_SLOT_ID(A, 1), 3202, st, NONE);
        check(r.status == KILN_ITEMS_REFUSED && pide_at(A, 1) == 3202 && g_ops.empty(),
              "gem slot replace: a gem in the gem slot is refused whatever the request saw");
        // unreadable: refused, nothing changes
        st = socketed(2, 3203);  // HasWeaponGemSlot, but no WeaponGemSlot to read
        r = with_socket(A, KILN_SLOT_ID(A, 2), 3203, st, EMPTY);
        check(r.status == KILN_ITEMS_REFUSED && pide_at(A, 2) == 3203 && !stamps().gone(3203) && g_ops.empty(),
              "gem slot replace: a gem slot by ItemState without a WeaponGemSlot to read is refused (unreadable)");
        comp(T_GEM, 3203, 8);  // too short for an ItemStack
        r = with_socket(A, KILN_SLOT_ID(A, 2), 3203, st, EMPTY);
        check(r.status == KILN_ITEMS_REFUSED && pide_at(A, 2) == 3203 && g_ops.empty(),
              "gem slot replace: a WeaponGemSlot too short to be one is refused (unreadable)");
        st = socketed(3, 3204);
        socket(3204, 0, 5, 0);  // no gem item, a count: not a state the game makes
        r = with_socket(A, KILN_SLOT_ID(A, 3), 3204, st, EMPTY);
        check(r.status == KILN_ITEMS_REFUSED && pide_at(A, 3) == 3204 && g_ops.empty(),
              "gem slot replace: a gem slot holding no item but a count is refused (unreadable)");
        socket(3204, 0, 0, 0);
        g_has_gem_type = false;  // this world's component map has no WeaponGemSlot
        a.socket = socket_accessor(a, reinterpret_cast<uint64_t>(&g_type[T_GEM]));
        check(a.socket == 0, "gem slot replace: a world without WeaponGemSlot has no verified gem accessor");
        r = with_socket(A, KILN_SLOT_ID(A, 3), 3204, st, EMPTY);
        check(r.status == KILN_ITEMS_REFUSED && pide_at(A, 3) == 3204 && g_ops.empty(),
              "gem slot replace: without the program's WeaponGemSlot accessor a gem slot is refused (unreadable)");
        r = with_socket(A, KILN_SLOT_ID(A, 3), 3204, st, NONE);
        check(r.status == KILN_ITEMS_REFUSED && pide_at(A, 3) == 3204 && g_ops.empty(),
              "gem slot replace: without the accessor, HasWeaponGemSlot alone is refused");
        check(std::strstr(r.message, "cannot be read") && g_trace == "i" && !stamps().gone(3204),
              "gem slot replace: missing type refuses as unreadable after tx start, without taking the old item");
        put(A, 5, SWORD, 1, 3210);
        item_state(3210, 1u << 4);
        r = with_socket(A, KILN_SLOT_ID(A, 5), 3210, stamp_for(3210, SWORD), NONE);
        check(r.status == KILN_ITEMS_DONE && item_at(A, 5) == SWORD2 && stamps().gone(3210) && g_trace == "ir",
              "gem slot replace: without WeaponGemSlot, replacement of gear without a gem slot is unchanged");
        g_has_gem_type = true;
        a.socket = reinterpret_cast<uint64_t>(&g_type[T_GEM]);
        // Faults in both the engine read and copying its component are local refusals; the following job still works.
        for (bool* fault : {&g_fault_gem_once, &g_unreadable_gem_once}) {
            *fault = true;
            r = with_socket(A, KILN_SLOT_ID(A, 3), 3204, st, EMPTY);
            check(r.status == KILN_ITEMS_REFUSED && std::strstr(r.message, "faulted") && pide_at(A, 3) == 3204 &&
                      !stamps().gone(3204) && g_ops.empty() && g_trace == "is",
                  "gem slot replace: a fault is guarded and refuses without a take, commit, or broken program");
        }
        // changed between request and execution: SlotChanged, nothing changes
        r = with_socket(A, KILN_SLOT_ID(A, 3), 3204, st, NONE);
        check(r.status == KILN_ITEMS_SLOT_CHANGED && pide_at(A, 3) == 3204 && !stamps().gone(3204) && g_ops.empty(),
              "gem slot replace: an empty gem slot the request did not name (it saw none) is SlotChanged");
        put(A, 4, SWORD, 1, 3205);
        item_state(3205, 1u << 4);  // no gem slot now
        r = with_socket(A, KILN_SLOT_ID(A, 4), 3205, stamp_for(3205, SWORD), EMPTY);
        check(r.status == KILN_ITEMS_SLOT_CHANGED && pide_at(A, 4) == 3205 && g_ops.empty(),
              "gem slot replace: no gem slot where the request saw an empty one is SlotChanged");
        socket(3204, 0x77, 1, 3298);  // a gem went in after the caller saw it empty
        r = with_socket(A, KILN_SLOT_ID(A, 3), 3204, st, EMPTY);
        check(r.status == KILN_ITEMS_REFUSED && pide_at(A, 3) == 3204 && g_ops.empty(),
              "gem slot replace: a gem put in after the request saw the slot empty is refused");
        // no gem slot, none seen: as before
        r = with_socket(A, KILN_SLOT_ID(A, 4), 3205, stamp_for(3205, SWORD), NONE);
        check(r.status == KILN_ITEMS_DONE && item_at(A, 4) == SWORD2 && stamps().gone(3205),
              "gem slot replace: gear without a gem slot (none seen) is replaced as before");
        // Kiln's own re-creation (KILN_ITEMS_REPLACE, Gems.AddSocket) still refuses any gem slot, empty or not
        const uint32_t st6 = socketed(6, 3206);
        socket(3206, 0, 0, 0);
        (void)st6;
        g_ops.clear();
        r = run(SWORD, KILN_SLOT_ID(A, 6), 3206, 0);
        check(r.status == KILN_ITEMS_REFUSED && pide_at(A, 6) == 3206, "gem slot replace: KILN_ITEMS_REPLACE still refuses an empty gem slot");
        set_tx_init(&fake_tx_init);
        a.socket = 0;
    }
    // submit's check of the request (items.cpp refuses anything else with KILN_ERR_INVALID_ARGUMENT before it is queued)
    {
        KilnItemsReplaceRequest q{};
        q.ex.base.size = sizeof q;
        q.ex.base.flags = KILN_ITEMS_REPLACE_LINKED;
        q.ex.base.entity = A;
        q.ex.base.item = SWORD2;
        q.ex.base.count = 1;
        q.ex.base.slot = KILN_SLOT_ID(A, 4);
        q.ex.base.pide = 3102;
        q.old_item = SWORD;
        q.old_stamp = 99;
        check(replace_linked_request_valid(&q.ex.base), "replace linked request: a whole request is valid");
        auto refused = [&](auto change, const char* text) {
            KilnItemsReplaceRequest b = q;
            change(b);
            check(!replace_linked_request_valid(&b.ex.base), text);
        };
        refused([](KilnItemsReplaceRequest& b) { b.ex.base.size = sizeof(KilnItemsRequestEx); },
                "replace linked request: a request without the old item (an Ex size) is refused");
        refused([](KilnItemsReplaceRequest& b) { b.old_stamp = 0; }, "replace linked request: no stamp is refused");
        refused([](KilnItemsReplaceRequest& b) { b.old_item = 0; }, "replace linked request: no old item is refused");
        refused([](KilnItemsReplaceRequest& b) { b.ex.base.slot = 0; }, "replace linked request: no slot is refused");
        refused([](KilnItemsReplaceRequest& b) { b.ex.base.pide = 0; }, "replace linked request: no item entity is refused");
        refused([](KilnItemsReplaceRequest& b) { b.reserved = 1; }, "replace linked request: a reserved word is refused");
        refused([](KilnItemsReplaceRequest& b) { b.old_socket = 2; }, "replace linked request: an unknown old_socket is refused");
        KilnItemsReplaceRequest seen = q;
        seen.old_socket = KILN_ITEMS_REPLACE_SOCKET_EMPTY;
        check(replace_linked_request_valid(&seen.ex.base), "replace linked request: one that saw an empty gem slot is valid");
        refused([](KilnItemsReplaceRequest& b) { b.ex.reserved[0] = 1; }, "replace linked request: an Ex reserved word is refused");
        refused([](KilnItemsReplaceRequest& b) { b.ex.base.flags |= KILN_ITEMS_REPLACE; }, "replace linked request: with REPLACE: refused");
        refused([](KilnItemsReplaceRequest& b) { b.ex.base.flags |= KILN_ITEMS_RECIPE; }, "replace linked request: with RECIPE: refused");
        refused([](KilnItemsReplaceRequest& b) { b.ex.base.flags |= KILN_ITEMS_REPLACE_STACK; },
                "replace linked request: with REPLACE_STACK (GitHub #416): refused");
    }
    E.instances_ok = false;
    put(A, 6, SWORD, 1, 3104);
    item_state(3104, 1u << 4);
    r = linked(A, KILN_SLOT_ID(A, 6), 3104, SWORD, 7, SWORD2, 1, 0);
    check(r.status == KILN_ITEMS_UNAVAILABLE && pide_at(A, 6) == 3104 && g_ops.empty(),
          "replace linked: item instances off (no stamps to check): Unavailable, nothing changes");
}

// GitHub #416: KILN_ITEMS_REPLACE_STACK, a give in place of a whole plain stack (Items.ReplaceStack). This addItems fills a
// slot up to the item's stack size, the slot named first, and tops up other stacks of the item first unless the
// transaction's setup says no merging (flag 0x80, as the game's): the engine must set it, so the new item never lands on
// another stack.
uint8_t g_setup_flags = 0;
Result12* __fastcall stack_add(Result12* out, void*, uint32_t owner, uint64_t slot, uint32_t item, uint32_t count, OptU32*,
                               OptU8*, OptF32*) {
    *out = {};
    if (g_add_fails) {
        out->error = 0x27;
        return out;
    }
    const uint8_t* info = g_item_bytes[item % 8];
    const bool gear = (*reinterpret_cast<const uint32_t*>(info + 0x5d8) & 2u) != 0;
    const uint32_t max = gear ? 1u : *reinterpret_cast<const uint16_t*>(info + 0x14);
    uint32_t links[16];
    const uint32_t n = links_of(owner, links);
    auto top_up = [&](uint32_t inv, uint32_t k) {
        if (!count || gear || item_at(inv, k) != item || count_at(inv, k) >= max) return;
        const uint32_t t = std::min(count, max - count_at(inv, k));
        push_op(0, KILN_SLOT_ID(inv, k), item, static_cast<uint16_t>(t), 0);
        put(inv, k, item, count_at(inv, k) + t);
        count -= t;
    };
    auto put_into = [&](uint32_t inv, uint32_t k) {
        if (!count || item_at(inv, k) != 0) return;
        const uint32_t t = std::min(count, max);
        push_op(0, KILN_SLOT_ID(inv, k), item, static_cast<uint16_t>(t), 0);
        put(inv, k, item, t, gear ? g_next_pide++ : 0);
        count -= t;
    };
    if (!(g_setup_flags & 0x80))
        for (uint32_t i = 0; i < n; ++i)
            for (uint32_t k = 0; k < 8; ++k) top_up(links[i], k);
    if (slot) put_into(KILN_SLOT_INVENTORY(slot), KILN_SLOT_INDEX(slot));
    for (uint32_t i = 0; i < n; ++i)
        for (uint32_t k = 0; k < 8; ++k) put_into(links[i], k);
    out->value = count;
    return out;
}

// The stack must hold exactly that item and count when the job runs (a player may be eating from it); one transaction
// takes the whole stack and creates the new item, in that slot first, then in empty slots, never on other stacks; both or
// neither. No item instances needed (a plain stack has no stamp), no link to the old stack.
void replace_stack_test() {
    set_tx_ctor(&fake_tx_ctor);
    set_tx_init(+[](void*, const void* s) { g_setup_flags = *static_cast<const uint8_t*>(s); });
    set_commit(&fake_tx_noop);
    set_rollback(&fake_tx_rollback);
    set_free_arrays(&fake_tx_noop);
    set_remove_items(&fake_remove);
    set_add_items(&stack_add);
    E.tx_ops = 0x100;  // FakeTx.words[0x20..0x21]
    const int64_t operator_before = E.setup_operator;
    E.setup_operator = 0xc8;  // the game's (sigdb items/setup.operator): the receiver must not land on the flags byte
    E.instances_ok = false;
    constexpr uint32_t ROT = 13;  // spoiled food: a smaller stack size (5) than wood's (250) or iron's (100)
    *reinterpret_cast<uint16_t*>(g_item_bytes[ROT % 8] + 0x14) = 5;
    FakeTx tx;
    Access a;
    check(access_from_tx(&tx, &a), "replace stack: transaction accessors check out");
    auto stacked = [&](uint32_t entity, uint64_t slot, uint32_t old_item, uint32_t old_count, uint32_t item, uint32_t count,
                       uint32_t flags) {
        g_ops.clear();
        g_setup_flags = 0;
        new (&tx) FakeTx();
        g_oplist = reinterpret_cast<OpList*>(reinterpret_cast<uint8_t*>(&tx) + 0x100);
        *g_oplist = {};
        Job job;
        job.r.size = sizeof(KilnItemsRequest);
        job.r.flags = KILN_ITEMS_REPLACE_STACK | flags;
        job.r.entity = entity;
        job.r.item = item;
        job.r.count = count;
        job.r.slot = slot;
        job.old_item = old_item;
        job.old_count = old_count;
        KilnItemsResult res{};
        unsigned long code = 0;
        check(run_job(a, job, reinterpret_cast<uint8_t*>(&tx), &res, &code), "replace stack: the job runs without a fault");
        return res;
    };
    auto takes = [] {
        uint32_t n = 0;
        for (size_t at = 0; at + kOpStride <= g_ops.size(); at += kOpStride) n += g_ops[at + 0x26] == 1;
        return n;
    };
    reset_world();
    // a player's stack: another item in its place, in its slot, one transaction (one take of the whole stack, then a put)
    put(P, 2, WOOD, 40);
    auto r = stacked(P, KILN_SLOT_ID(P, 2), WOOD, 40, IRON, 40, 0);
    check(r.status == KILN_ITEMS_DONE && r.done == 40 && item_at(P, 2) == IRON && count_at(P, 2) == 40 &&
              total(WOOD, {P, PBAR}) == 0 && r.change_count == 1 && r.changes[0].slot == KILN_SLOT_ID(P, 2) &&
              r.changes[0].amount == 40 && r.changes[0].pide == 0 && takes() == 1 && g_ops.size() == 2 * kOpStride &&
              g_ops[0x26] == 1 && g_ops[kOpStride + 0x26] == 0,
          "replace stack: 40 iron in place of a player's 40 wood, in its slot (one take of the whole stack, one put)");
    check((g_setup_flags & 0x80) != 0, "replace stack: the transaction never merges (the game's no-merge flag is set)");
    // a chest as the owner, and another count
    put(A, 3, IRON, 7);
    r = stacked(A, KILN_SLOT_ID(A, 3), IRON, 7, WOOD, 12, 0);
    check(r.status == KILN_ITEMS_DONE && r.done == 12 && item_at(A, 3) == WOOD && count_at(A, 3) == 12 &&
              total(IRON, {A, A2}) == 0 && total(WOOD, {A, A2}) == 12,
          "replace stack: a chest as the owner, 12 wood in place of its 7 iron");
    // a plain stack whose item entity word is the game's "no entity" (0xFFFFFFFF) is a plain stack
    put(A, 2, WOOD, 8, 0xFFFFFFFFu);
    r = stacked(A, KILN_SLOT_ID(A, 2), WOOD, 8, IRON, 8, 0);
    check(r.status == KILN_ITEMS_DONE && item_at(A, 2) == IRON && count_at(A, 2) == 8 && takes() == 1,
          "replace stack: a stack whose item entity word is 'no entity' (0xFFFFFFFF) is a plain stack");
    // checked when the job runs: the slot holds another item, another count, nothing, or is another holder's: SlotChanged,
    // nothing changes and no transaction runs
    put(A, 1, WOOD, 5);
    r = stacked(A, KILN_SLOT_ID(A, 1), IRON, 5, ROT, 5, 0);
    check(r.status == KILN_ITEMS_SLOT_CHANGED && item_at(A, 1) == WOOD && count_at(A, 1) == 5 && g_ops.empty() && r.done == 0,
          "replace stack: the slot holds another item: SlotChanged, nothing changes");
    r = stacked(A, KILN_SLOT_ID(A, 1), WOOD, 6, ROT, 5, 0);
    check(r.status == KILN_ITEMS_SLOT_CHANGED && item_at(A, 1) == WOOD && count_at(A, 1) == 5 && g_ops.empty(),
          "replace stack: the slot holds another count (one was eaten since): SlotChanged, nothing changes");
    r = stacked(A, KILN_SLOT_ID(A, 6), WOOD, 5, ROT, 5, 0);
    check(r.status == KILN_ITEMS_SLOT_CHANGED && item_at(A, 6) == 0 && g_ops.empty(), "replace stack: an empty slot: SlotChanged");
    put(B, 1, WOOD, 5);
    r = stacked(A, KILN_SLOT_ID(B, 1), WOOD, 5, ROT, 5, 0);
    check(r.status == KILN_ITEMS_SLOT_CHANGED && item_at(B, 1) == WOOD && count_at(B, 1) == 5 && g_ops.empty(),
          "replace stack: a slot of another holder: SlotChanged, nothing changes there");
    // gear in the slot (an item entity): refused, KILN_ITEMS_REPLACE_LINKED (Items.Replace) is for one piece of gear
    put(A, 4, SWORD, 1, 3100);
    r = stacked(A, KILN_SLOT_ID(A, 4), SWORD, 1, ROT, 1, 0);
    check(r.status == KILN_ITEMS_REFUSED && item_at(A, 4) == SWORD && pide_at(A, 4) == 3100 && g_ops.empty() &&
              std::strstr(r.message, "KILN_ITEMS_REPLACE_LINKED") != nullptr,
          "replace stack: gear in the slot is refused, naming KILN_ITEMS_REPLACE_LINKED; nothing changes");
    // a smaller stack size: a full stack in the slot, the rest in empty slots, never on the other stack of it
    reset_world();
    put(P, 0, WOOD, 12);
    put(P, 1, ROT, 3);
    r = stacked(P, KILN_SLOT_ID(P, 0), WOOD, 12, ROT, 12, 0);
    check(r.status == KILN_ITEMS_DONE && r.done == 12 && item_at(P, 0) == ROT && count_at(P, 0) == 5 && count_at(P, 1) == 3 &&
              item_at(P, 2) == ROT && count_at(P, 2) == 5 && item_at(P, 3) == ROT && count_at(P, 3) == 2 &&
              total(ROT, {P, PBAR}) == 15 && total(WOOD, {P, PBAR}) == 0 && r.change_count == 3 &&
              r.changes[0].slot == KILN_SLOT_ID(P, 0),
          "replace stack: 12 of stack size 5 for 12 wood: 5 in its slot, 5 and 2 in empty slots, the stack of 3 left alone");
    // no room for the new count: NoRoom, the old stack stays in its slot and nothing is given
    reset_world();
    put(P, 0, WOOD, 12);
    for (uint32_t k = 1; k < 8; ++k) put(P, k, IRON, 1);
    for (uint32_t k = 0; k < 7; ++k) put(PBAR, k, IRON, 1);  // one empty slot left: PBAR:7
    r = stacked(P, KILN_SLOT_ID(P, 0), WOOD, 12, ROT, 12, 0);
    check(r.status == KILN_ITEMS_NO_ROOM && r.done == 0 && r.change_count == 0 && item_at(P, 0) == WOOD &&
              count_at(P, 0) == 12 && item_at(PBAR, 7) == 0 && total(ROT, {P, PBAR}) == 0,
          "replace stack: 12 of stack size 5 with room for 10: NoRoom, the old stack still in its slot, nothing given");
    r = stacked(P, KILN_SLOT_ID(P, 0), WOOD, 12, ROT, 10, 0);
    check(r.status == KILN_ITEMS_DONE && r.done == 10 && item_at(P, 0) == ROT && count_at(P, 0) == 5 &&
              item_at(PBAR, 7) == ROT && count_at(PBAR, 7) == 5,
          "replace stack: 10 of them fit (the freed slot and the last empty one)");
    // a dry run says it would work and changes nothing
    put(A, 5, WOOD, 9);
    r = stacked(A, KILN_SLOT_ID(A, 5), WOOD, 9, IRON, 9, KILN_ITEMS_DRY_RUN);
    check(r.status == KILN_ITEMS_DONE && r.done == 9 && item_at(A, 5) == WOOD && count_at(A, 5) == 9 && total(IRON, {A, A2}) == 0,
          "replace stack: a dry run says it would work and changes nothing");
    // the game refuses the new item, or its commit: the take is rolled back with it, the old stack stays
    g_add_fails = true;
    r = stacked(A, KILN_SLOT_ID(A, 5), WOOD, 9, IRON, 9, 0);
    g_add_fails = false;
    check(r.status == KILN_ITEMS_REFUSED && r.done == 0 && item_at(A, 5) == WOOD && count_at(A, 5) == 9 &&
              total(IRON, {A, A2}) == 0,
          "replace stack: the game refuses the new item: the take is rolled back with it");
    set_commit(nullptr);  // the game's commit answers unavailable: nothing is committed
    r = stacked(A, KILN_SLOT_ID(A, 5), WOOD, 9, IRON, 9, 0);
    set_commit(&fake_tx_noop);
    check(r.status == KILN_ITEMS_UNAVAILABLE && r.done == 0 && r.change_count == 0 && item_at(A, 5) == WOOD &&
              count_at(A, 5) == 9 && total(IRON, {A, A2}) == 0,
          "replace stack: a commit the game refuses: the old stack stays, nothing is given");
    // submit's check of the request (items.cpp refuses anything else with KILN_ERR_INVALID_ARGUMENT before it is queued)
    {
        KilnItemsStackReplaceRequest q{};
        q.ex.base.size = sizeof q;
        q.ex.base.flags = KILN_ITEMS_REPLACE_STACK;
        q.ex.base.entity = A;
        q.ex.base.item = ROT;
        q.ex.base.count = 12;
        q.ex.base.slot = KILN_SLOT_ID(A, 4);
        q.old_item = WOOD;
        q.old_count = 12;
        check(replace_stack_request_valid(&q.ex.base), "replace stack request: a whole request is valid");
        auto refused = [&](auto change, const char* text) {
            KilnItemsStackReplaceRequest b = q;
            change(b);
            check(!replace_stack_request_valid(&b.ex.base), text);
        };
        refused([](KilnItemsStackReplaceRequest& b) { b.ex.base.flags = 0; }, "replace stack request: without the flag: no");
        refused([](KilnItemsStackReplaceRequest& b) { b.ex.base.size = sizeof(KilnItemsRequestEx); },
                "replace stack request: a request without the old stack (an Ex size) is refused");
        refused([](KilnItemsStackReplaceRequest& b) { b.old_item = 0; }, "replace stack request: no old item is refused");
        refused([](KilnItemsStackReplaceRequest& b) { b.old_count = 0; }, "replace stack request: no old count is refused");
        refused([](KilnItemsStackReplaceRequest& b) { b.old_count = 100001; },
                "replace stack request: an old count above 100000 is refused");
        refused([](KilnItemsStackReplaceRequest& b) { b.ex.base.slot = 0; }, "replace stack request: no slot is refused");
        refused([](KilnItemsStackReplaceRequest& b) { b.ex.base.pide = 3100; },
                "replace stack request: an item entity is refused (a plain stack has none)");
        refused([](KilnItemsStackReplaceRequest& b) { b.reserved[0] = 1; }, "replace stack request: reserved[0] is refused");
        refused([](KilnItemsStackReplaceRequest& b) { b.reserved[1] = 1; }, "replace stack request: reserved[1] is refused");
        refused([](KilnItemsStackReplaceRequest& b) { b.ex.reserved[1] = 1; }, "replace stack request: an Ex reserved word is refused");
        refused([](KilnItemsStackReplaceRequest& b) { b.ex.base.flags |= KILN_ITEMS_REPLACE; },
                "replace stack request: with REPLACE: refused");
        refused([](KilnItemsStackReplaceRequest& b) { b.ex.base.flags |= KILN_ITEMS_REPLACE_LINKED; },
                "replace stack request: with REPLACE_LINKED: refused");
        refused([](KilnItemsStackReplaceRequest& b) { b.ex.base.flags |= KILN_ITEMS_RECIPE; },
                "replace stack request: with RECIPE: refused");
        KilnItemsStackReplaceRequest kept = q;
        kept.ex.base.flags |= KILN_ITEMS_ALL_OR_NOTHING | KILN_ITEMS_NO_MERGE | KILN_ITEMS_NOTIFY | KILN_ITEMS_DRY_RUN;
        check(replace_stack_request_valid(&kept.ex.base),
              "replace stack request: all or nothing and no merge (which always hold), notify and dry run are valid");
    }
    set_add_items(&fake_add);
    E.setup_operator = operator_before;
}

// checked-take (0.2.0-dev.32.11): KILN_ITEMS_TAKE_CHECKED, a take that never destroys a socketed gem (Items.TakeChecked).
// A plain take checks slot, item and item entity when it runs, not the gem slot: a gem socketed between the request and
// the step it runs in was destroyed with its carrier. The checked take reads the slot's item entity again in the take's own
// transaction, right before removeItems, through the same WeaponGemSlot accessor as gem-slot-replace (Access::socket).
void checked_take_test() {
    set_tx_ctor(&fake_tx_ctor);
    set_tx_init(+[](void*, const void*) { g_trace += 'i'; });
    set_commit(&fake_tx_noop);
    set_rollback(&fake_tx_rollback);
    set_free_arrays(&fake_tx_noop);
    set_remove_items(&fake_remove);
    set_add_items(&fake_add);
    E.tx_ops = 0x100;
    E.instances_ok = true;
    stamps().reset();
    reset_world();
    FakeTx tx;
    Access a;
    check(access_from_tx(&tx, &a), "checked take: transaction accessors check out");
    a.socket = socket_accessor(a, reinterpret_cast<uint64_t>(&g_type[T_GEM]));
    check(a.socket != 0, "checked take: the program's WeaponGemSlot accessor is verified");
    auto item_state = [](uint32_t pide, uint16_t bits) {
        auto& is = comp(T_ITEMSTATE, pide, kItemStateSize);
        std::memcpy(is.data() + 0x0E, &bits, 2);
    };
    auto socket = [](uint32_t pide, uint32_t gem, uint32_t count, uint32_t gem_pide) {
        auto& c = comp(T_GEM, pide, 12);
        std::memcpy(c.data(), &gem, 4);
        std::memcpy(c.data() + 4, &count, 4);
        std::memcpy(c.data() + 8, &gem_pide, 4);
    };
    auto gear = [&](uint32_t k, uint32_t pide, bool gem_slot) {
        put(A, k, SWORD, 1, pide);
        item_state(pide, static_cast<uint16_t>((1u << 4) | (gem_slot ? 1u << 8 : 0u)));  // HasLevel (+ HasWeaponGemSlot)
        return stamp_for(pide, SWORD);
    };
    auto take = [&](uint32_t k, uint32_t item, uint32_t count, uint32_t pide, uint32_t flags, uint32_t stamp = 0) {
        g_ops.clear();
        g_trace.clear();
        new (&tx) FakeTx();
        g_oplist = reinterpret_cast<OpList*>(reinterpret_cast<uint8_t*>(&tx) + 0x100);
        *g_oplist = {};
        Job job;
        job.take = true;
        job.r.size = sizeof(KilnItemsRequest);
        job.r.flags = flags;
        job.r.entity = A;
        job.r.item = item;
        job.r.count = count;
        job.r.slot = KILN_SLOT_ID(A, k);
        job.r.pide = pide;
        job.old_stamp = stamp;
        KilnItemsResult res{};
        unsigned long code = 0;
        check(run_job(a, job, reinterpret_cast<uint8_t*>(&tx), &res, &code), "checked take: the job runs without a fault");
        return res;
    };
    constexpr uint32_t CHECKED = KILN_ITEMS_EXACT_SLOT | KILN_ITEMS_TAKE_CHECKED;

    // 0.2.0-dev.32.15: without the op record's layout the job refuses before its transaction (nothing read or taken)
    {
        put(A, 1, SWORD, 1, 0);
        E.op_layout_ok = false;
        const auto held = take(1, SWORD, 1, 0, KILN_ITEMS_EXACT_SLOT);
        E.op_layout_ok = true;
        check(held.status == KILN_ITEMS_UNAVAILABLE && g_trace.empty() && g_ops.empty() && item_at(A, 1) == SWORD &&
                  std::strstr(held.message, "op record"),
              "op layout held: the take is refused Unavailable with the reason before any game call");
    }
    // the bug: the request saw an empty gem slot, a gem went in before the step it ran in
    uint32_t st = gear(1, 5100, true);
    socket(5100, 0x77, 1, 5199);
    auto r = take(1, SWORD, 1, 5100, CHECKED, st);
    check(r.status == KILN_ITEMS_GEM_SOCKETED && item_at(A, 1) == SWORD && pide_at(A, 1) == 5100 && !stamps().gone(5100) &&
              g_ops.empty() && r.change_count == 0 && r.done == 0,
          "checked take: a gem socketed after the request is GemSocketed, nothing removed (the gem lives)");
    check(g_trace == "is" && std::strstr(r.message, "gem"), "checked take: the gem slot is read inside the take's transaction, "
                                                            "and the removal never runs");
    r = take(1, SWORD, 1, 5100, CHECKED);  // no stamp named: the gem slot alone
    check(r.status == KILN_ITEMS_GEM_SOCKETED && pide_at(A, 1) == 5100, "checked take: without a stamp the gem is still checked");
    // an empty gem slot (the game's empty stack, or its "no entity" word): taken
    st = gear(2, 5101, true);
    socket(5101, 0, 0, 0);
    r = take(2, SWORD, 1, 5101, CHECKED, st);
    check(r.status == KILN_ITEMS_DONE && r.done == 1 && item_at(A, 2) == 0 && stamps().gone(5101) && r.change_count == 1 &&
              r.changes[0].pide == 5101 && g_trace == "isr",
          "checked take: gear with an EMPTY gem slot is taken; the slot is read right before the removal");
    st = gear(3, 5102, true);
    socket(5102, 0, 0, 0xFFFFFFFFu);
    r = take(3, SWORD, 1, 5102, CHECKED, st);
    check(r.status == KILN_ITEMS_DONE && item_at(A, 3) == 0, "checked take: an empty slot with the 'no entity' word is empty");
    // no gem slot at all: taken
    st = gear(4, 5103, false);
    r = take(4, SWORD, 1, 5103, CHECKED, st);
    check(r.status == KILN_ITEMS_DONE && item_at(A, 4) == 0 && stamps().gone(5103), "checked take: gear without a gem slot is taken");
    // the stamp: the item entity must still be the one the read saw
    st = gear(5, 5104, false);
    r = take(5, SWORD, 1, 5104, CHECKED, st + 1);
    check(r.status == KILN_ITEMS_SLOT_CHANGED && pide_at(A, 5) == 5104 && !stamps().gone(5104) && g_ops.empty(),
          "checked take: a stamp that is not the item entity's now is SlotChanged, nothing removed");
    // Item instances may switch off after submission but before this queued take runs.
    E.instances_ok = false;
    r = take(5, SWORD, 1, 5104, CHECKED, st);
    check(r.status == KILN_ITEMS_UNAVAILABLE && pide_at(A, 5) == 5104 && g_ops.empty() && g_trace.empty(),
          "checked take: instances switched off after submission is Unavailable, not SlotChanged; nothing removed");
    E.instances_ok = true;
    // a plain stack has no gem slot: taken as any exact-slot take; it has no stamp either
    put(A, 0, WOOD, 9);
    r = take(0, WOOD, 4, 0, CHECKED);
    check(r.status == KILN_ITEMS_DONE && count_at(A, 0) == 5, "checked take: a plain stack is taken as any exact-slot take");
    r = take(0, WOOD, 1, 0, CHECKED, 33);
    check(r.status == KILN_ITEMS_SLOT_CHANGED && count_at(A, 0) == 5 && g_ops.empty(),
          "checked take: a stamp on a plain stack (no item entity) is SlotChanged");
    // The game's other no-item-entity representation is a plain stack too, not gear.
    put(A, 0, WOOD, 5, 0xFFFFFFFFu);
    r = take(0, WOOD, 2, 0, CHECKED);
    check(r.status == KILN_ITEMS_DONE && count_at(A, 0) == 3 && g_trace == "ir",
          "checked take: a plain stack with the no-entity sentinel supports a multi-item take");
    r = take(0, WOOD, 1, 0, CHECKED);
    check(r.status == KILN_ITEMS_DONE && count_at(A, 0) == 2 && g_trace == "ir",
          "checked take: the no-entity sentinel never reads a gear gem slot");
    // a plain exact-slot take (item costs, Items.TakeSlot) reads the sentinel the same way: the whole stack can be taken
    put(A, 0, WOOD, 5, 0xFFFFFFFFu);
    r = take(0, WOOD, 5, 0, KILN_ITEMS_EXACT_SLOT);
    check(r.status == KILN_ITEMS_DONE && count_at(A, 0) == 0 && r.change_count == 1 && r.changes[0].pide == 0,
          "plain exact-slot take: a stack with the no-entity sentinel is a plain stack, all five can be taken (its change row names no item entity)");
    put(A, 0, WOOD, 5, 0xFFFFFFFFu);
    r = take(0, WOOD, 3, 0, KILN_ITEMS_EXACT_SLOT);
    check(r.status == KILN_ITEMS_DONE && count_at(A, 0) == 2,
          "plain exact-slot take: a part of such a stack can be taken");
    // a request that names the sentinel as its item entity means a plain stack: gear in the slot is still SlotChanged
    r = take(0, WOOD, 1, 0xFFFFFFFFu, KILN_ITEMS_EXACT_SLOT);
    check(r.status == KILN_ITEMS_DONE && count_at(A, 0) == 1, "plain exact-slot take: the sentinel as the request's item entity takes a plain stack");
    gear(4, 5300, false);
    r = take(4, SWORD, 1, 0xFFFFFFFFu, KILN_ITEMS_EXACT_SLOT);
    check(r.status == KILN_ITEMS_SLOT_CHANGED && item_at(A, 4) == SWORD && g_ops.empty(),
          "plain exact-slot take: the sentinel as the request's item entity never takes gear");
    put(A, 4, 0, 0);
    put(A, 0, WOOD, 5);
    // the exact-slot checks are unchanged
    r = take(5, SWORD, 1, 5999, CHECKED);
    check(r.status == KILN_ITEMS_SLOT_CHANGED && pide_at(A, 5) == 5104, "checked take: another item entity in the slot is SlotChanged");
    // a dry run says it would take and changes nothing
    st = gear(6, 5105, true);
    socket(5105, 0, 0, 0);
    r = take(6, SWORD, 1, 5105, CHECKED | KILN_ITEMS_DRY_RUN, st);
    check(r.status == KILN_ITEMS_DONE && pide_at(A, 6) == 5105 && !stamps().gone(5105), "checked take: a dry run changes nothing");
    // unreadable: refused, nothing removed
    st = gear(7, 5106, true);  // HasWeaponGemSlot, no WeaponGemSlot to read
    r = take(7, SWORD, 1, 5106, CHECKED, st);
    check(r.status == KILN_ITEMS_REFUSED && pide_at(A, 7) == 5106 && g_ops.empty(),
          "checked take: a gem slot by ItemState without a WeaponGemSlot to read is Refused (unreadable)");
    comp(T_ITEMSTATE, 5106, 0).clear();  // no ItemState either: fail closed, a WeaponGemSlot must be read
    r = take(7, SWORD, 1, 5106, CHECKED, st);
    check(r.status == KILN_ITEMS_REFUSED && pide_at(A, 7) == 5106 && g_ops.empty(),
          "checked take: an item entity with no readable ItemState and no WeaponGemSlot is Refused");
    item_state(5106, 1u << 8);
    socket(5106, 0, 0, 0);
    for (bool* fault : {&g_fault_gem_once, &g_unreadable_gem_once}) {
        *fault = true;
        r = take(7, SWORD, 1, 5106, CHECKED, st);
        check(r.status == KILN_ITEMS_REFUSED && std::strstr(r.message, "faulted") && pide_at(A, 7) == 5106 && g_ops.empty() &&
                  g_trace == "is",
              "checked take: a fault reading the gem slot is guarded and refuses without a removal");
    }
    // without a verified gem accessor gear is never taken blindly; plain stacks are
    a.socket = 0;
    r = take(6, SWORD, 1, 5105, CHECKED, st = stamp_for(5105, SWORD));
    check(r.status == KILN_ITEMS_REFUSED && std::strstr(r.message, "cannot be read") && pide_at(A, 6) == 5105 && g_ops.empty(),
          "checked take: without the WeaponGemSlot accessor gear is Refused (unreadable), even an empty gem slot");
    put(A, 4, SWORD, 1, 5107);
    item_state(5107, 1u << 4);  // no gem slot by ItemState: still not known without the accessor
    r = take(4, SWORD, 1, 5107, CHECKED);
    check(r.status == KILN_ITEMS_REFUSED && pide_at(A, 4) == 5107, "checked take: without the accessor gear without a gem flag is Refused too");
    r = take(0, WOOD, 1, 0, CHECKED);
    check(r.status == KILN_ITEMS_DONE && count_at(A, 0) == 4, "checked take: without the accessor a plain stack is taken");
    // the default take is unchanged: no gem slot read, the gem goes with its carrier (what TAKE_CHECKED exists for)
    a.socket = reinterpret_cast<uint64_t>(&g_type[T_GEM]);
    r = take(1, SWORD, 1, 5100, KILN_ITEMS_EXACT_SLOT);
    check(r.status == KILN_ITEMS_DONE && item_at(A, 1) == 0 && stamps().gone(5100) && g_trace == "ir",
          "plain take: unchanged (no gem slot read; the socketed sword is taken)");
    // submit's check of the request
    {
        KilnItemsCheckedTakeRequest q{};
        q.base.size = sizeof(KilnItemsRequest);
        q.base.flags = CHECKED;
        q.base.entity = A;
        q.base.item = SWORD;
        q.base.count = 1;
        q.base.slot = KILN_SLOT_ID(A, 4);
        q.base.pide = 5107;
        check(checked_take_request_valid(&q.base), "checked take request: a plain request (no stamp) is valid");
        q.base.size = sizeof q;
        q.stamp = 9;
        check(checked_take_request_valid(&q.base), "checked take request: a whole request with a stamp is valid");
        auto refused = [&](auto change, const char* text) {
            KilnItemsCheckedTakeRequest b = q;
            change(b);
            check(!checked_take_request_valid(&b.base), text);
        };
        refused([](KilnItemsCheckedTakeRequest& b) { b.base.flags = KILN_ITEMS_TAKE_CHECKED; }, "checked take request: without EXACT_SLOT: refused");
        refused([](KilnItemsCheckedTakeRequest& b) { b.base.slot = 0; }, "checked take request: no slot: refused");
        refused([](KilnItemsCheckedTakeRequest& b) { b.base.pide = 0; }, "checked take request: a stamp without an item entity: refused");
        refused([](KilnItemsCheckedTakeRequest& b) { b.reserved = 1; }, "checked take request: a reserved word: refused");
        refused([](KilnItemsCheckedTakeRequest& b) { b.base.size = sizeof(KilnItemsRequest) + 4; }, "checked take request: a torn size: refused");
        KilnItemsCheckedTakeRequest plain = q;
        plain.stamp = 0;
        plain.base.pide = 0;
        check(checked_take_request_valid(&plain.base), "checked take request: no stamp and no item entity (a plain stack) is valid");
    }
    set_tx_init(&fake_tx_init);
}

// ---------------------------------------------------------------------------------------------- issue #109 ----
// Items.Move into a player with no toSlot took the first empty slot of every page but the action bars, and a player's
// InventorySetup links its Equipment pages first: 4 Active Mycelium went into an equipment slot and the move said Done.
// The layout is the owner's client's (2026-11-16, gems_test.cpp backpack_room): Equipment pages first, the root's Generic
// pages (two of them the action bars), a Virtual link to the worn backpack's own setup with its Generic pages, Currency.
constexpr uint32_t RING = 12, MYC = 13, COIN = 14, ARROW = 8, BAG = 9;
constexpr uint32_t Q = 50, QEQ1 = 51, QEQ2 = 52, QEQ3 = 57, QBAR1 = 53, QBAR2 = 54, QG1 = 55, QG2 = 56, QCUR = 58, QBAG = 60,
                   QBP1 = 61, QBP2 = 62, QCUS = 59;
constexpr uint32_t NPC = 70, NEQ = 71, NG = 72;

// SlotSelection.equipment index i: 0-7 on the first Equipment page, 8-15 on the second, 16-19 on the third (Ring0 is
// index 10 = QEQ2:2, Arrow index 14 = QEQ2:6, Backpack index 19 = QEQ3:3); QEQ3:4-7 are slots no equipment slot shows.
uint64_t q_equip(uint32_t i) { return i < 8 ? KILN_SLOT_ID(QEQ1, i) : i < 16 ? KILN_SLOT_ID(QEQ2, i - 8) : KILN_SLOT_ID(QEQ3, i - 16); }

void make_setup_cats(uint32_t entity, std::initializer_list<std::pair<uint32_t, uint8_t>> links, uint8_t flags) {
    auto& s = comp(T_SETUP, entity, kSetupSize);
    std::memset(s.data(), 0, s.size());
    uint32_t i = 0;
    for (auto [l, cat] : links) {
        std::memcpy(s.data() + 4 * i, &l, 4);
        s[0x40 + i] = cat;
        if (cat != 5) comp(T_INV, l, 96);
        ++i;
    }
    s[0x50] = flags;
    s[0x53] = 1;
}

void make_player_q(bool backpack_worn) {
    if (backpack_worn)
        make_setup_cats(Q, {{QEQ1, 2}, {QEQ2, 2}, {QEQ3, 2}, {QBAR1, 4}, {QBAR2, 4}, {QG1, 4}, {QG2, 4}, {QBAG, 5}, {QCUR, 3}, {QCUS, 1}}, 0x01);
    else
        make_setup_cats(Q, {{QEQ1, 2}, {QEQ2, 2}, {QEQ3, 2}, {QBAR1, 4}, {QBAR2, 4}, {QG1, 4}, {QG2, 4}, {QCUR, 3}, {QCUS, 1}}, 0x01);
    make_setup_cats(QBAG, {{QBP1, 4}, {QBP2, 4}}, 0);
    auto& sel = comp(T_SEL, Q, 216);
    std::memset(sel.data(), 0, sel.size());
    for (uint32_t i = 0; i < 20; ++i) {
        const uint64_t s = q_equip(i);
        const uint32_t inv = KILN_SLOT_INVENTORY(s);
        std::memcpy(sel.data() + i * 8, &inv, 4);
        sel[i * 8 + 4] = static_cast<uint8_t>(KILN_SLOT_INDEX(s));
    }
    std::memcpy(sel.data() + 0xa0, &QBAR1, 4);
    std::memcpy(sel.data() + 0xa4, &QBAR2, 4);
}
void fill_page(uint32_t inv, uint32_t item, uint32_t count) {
    for (uint32_t k = 0; k < 8; ++k) put(inv, k, item, count);
}
bool page_empty(uint32_t inv) {
    for (uint32_t k = 0; k < 8; ++k) if (count_at(inv, k) != 0) return false;
    return true;
}

// The pure rules, on the reported layout.
void issue109_logic() {
    // pages in walk order: Equipment x3, the two action bars, two root Generic, the worn backpack's two, Currency, Customization
    Page pg[11] = {page(QEQ1, {{RING, 1, 900}}), page(QEQ2, {}), page(QEQ3, {}), page(QBAR1, {}), page(QBAR2, {}),
                   page(QG1, {{WOOD, 250, 0}}), page(QG2, {}), page(QBP1, {}), page(QBP2, {{MYC, 3, 0}}), page(QCUR, {}), page(QCUS, {})};
    const uint8_t cats[11] = {2, 2, 2, 4, 4, 4, 4, 4, 4, 3, 1};
    DestRules r;
    r.person = true;
    r.actionbar_pages[0] = QBAR1;
    r.actionbar_pages[1] = QBAR2;
    for (uint32_t i = 0; i < 20; ++i) r.equipment[i] = q_equip(i);
    const uint32_t bars[2] = {QBAR1, QBAR2};
    uint64_t d = 0;
    const char* why = "";
    // the reported bug: the old search over every page but the action bars takes an equipment slot
    check(find_destination(pg, 11, WOOD + 100, 250, false, bars, 2, 0, &d) && d == KILN_SLOT_ID(QEQ1, 1),
          "#109 before the fix: the search over every page puts a material into the first Equipment page (QEQ1:1)");
    // no toSlot: the first empty Generic slot that is not an action bar
    check(choose_destination(pg, cats, 11, WOOD + 100, 250, false, r, 0, &d, &why) == DestKind::Found && d == KILN_SLOT_ID(QG1, 1),
          "#109 no toSlot: a new item goes to the first empty backpack slot (QG1:1), never an equipment slot");
    // stacking: a partial stack in the worn backpack's page wins over an empty root slot
    check(choose_destination(pg, cats, 11, MYC, 99, false, r, 0, &d, &why) == DestKind::Found && d == KILN_SLOT_ID(QBP2, 0),
          "#109 stacking: a partial stack of the item on the worn backpack's page is topped up first");
    // a partial stack on an equipment page (arrows worn) is not part of the search
    Page arrows[11];
    std::memcpy(arrows, pg, sizeof pg);
    arrows[1].s[6] = Stack{KILN_SLOT_ID(QEQ2, 6), ARROW, 20, 0};
    check(choose_destination(arrows, cats, 11, ARROW, 99, false, r, 0, &d, &why) == DestKind::Found && d == KILN_SLOT_ID(QG1, 1),
          "#109 stacking: worn arrows are not topped up by a search; the arrows go to the backpack");
    // full root Generic pages: the worn backpack's pages
    Page full[11];
    std::memcpy(full, pg, sizeof pg);
    for (uint32_t k = 0; k < 8; ++k) {
        full[5].s[k] = Stack{KILN_SLOT_ID(QG1, k), WOOD, 250, 0};
        full[6].s[k] = Stack{KILN_SLOT_ID(QG2, k), WOOD, 250, 0};
    }
    check(choose_destination(full, cats, 11, IRON, 100, false, r, 0, &d, &why) == DestKind::Found && d == KILN_SLOT_ID(QBP1, 0),
          "#109 full root pages: the worn backpack's first empty slot (QBP1:0)");
    // the backpack not worn (no Virtual link, so its pages are not in the walk) and the root full: no room, although
    // the equipment pages, the action bars and the currency page have empty slots
    check(choose_destination(full, cats, 7, IRON, 100, false, r, 0, &d, &why) == DestKind::NoRoom,
          "#109 full backpack, none worn: NoRoom; empty equipment, action-bar and currency slots are not room");
    Page fullbp[11];
    std::memcpy(fullbp, full, sizeof full);
    for (uint32_t k = 0; k < 8; ++k) {
        fullbp[7].s[k] = Stack{KILN_SLOT_ID(QBP1, k), WOOD, 250, 0};
        fullbp[8].s[k] = Stack{KILN_SLOT_ID(QBP2, k), WOOD, 250, 0};
    }
    check(choose_destination(fullbp, cats, 11, IRON, 100, false, r, 0, &d, &why) == DestKind::NoRoom,
          "#109 full backpack, worn backpack full too: NoRoom");
    // gear: an empty slot only, never an equipment slot
    check(choose_destination(pg, cats, 11, SWORD, 1, true, r, 0, &d, &why) == DestKind::Found && d == KILN_SLOT_ID(QG1, 1),
          "#109 gear without toSlot: an empty backpack slot");
    // the action bar: searched only with ActionBar
    DestRules bar = r;
    bar.actionbar = true;
    check(choose_destination(pg, cats, 11, IRON, 100, false, bar, 0, &d, &why) == DestKind::Found && d == KILN_SLOT_ID(QBAR1, 0),
          "#109 ActionBar: the action bar is searched (in link order)");
    check(choose_destination(pg, cats, 11, IRON, 100, false, r, KILN_SLOT_ID(QBAR2, 3), &d, &why) == DestKind::Refused &&
              std::strstr(why, "action bar"),
          "#109 toSlot on the action bar without ActionBar: refused, with the reason");
    check(choose_destination(pg, cats, 11, IRON, 100, false, bar, KILN_SLOT_ID(QBAR2, 3), &d, &why) == DestKind::Found && d == KILN_SLOT_ID(QBAR2, 3),
          "#109 toSlot on the action bar with ActionBar: taken");
    // named equipment slots: the equipment type rules
    DestRules ring = r;
    ring.item_equip_type = 37;  // Armour_Ring
    check(choose_destination(pg, cats, 11, RING, 1, true, ring, q_equip(10), &d, &why) == DestKind::Refused && std::strstr(why, "Items.Equip"),
          "#109 toSlot an empty Ring0 for a ring: refused (a move is no equip: use Items.Equip)");
    check(choose_destination(pg, cats, 11, RING, 1, true, ring, q_equip(5), &d, &why) == DestKind::Refused && std::strstr(why, "does not fit"),
          "#109 toSlot Armour_Head for a ring: refused (does not fit)");
    check(choose_destination(pg, cats, 11, MYC, 99, false, r, q_equip(10), &d, &why) == DestKind::Refused && std::strstr(why, "does not fit"),
          "#109 toSlot Ring0 for a material: refused, nothing moves");
    check(choose_destination(pg, cats, 11, RING, 1, true, ring, q_equip(0), &d, &why) == DestKind::Refused,
          "#109 toSlot Vanity_Head (QEQ1:0) for a ring: refused");
    Page worn[11];
    std::memcpy(worn, pg, sizeof pg);
    worn[1].s[2] = Stack{KILN_SLOT_ID(QEQ2, 2), RING, 1, 901};
    check(choose_destination(worn, cats, 11, RING, 1, true, ring, q_equip(10), &d, &why) == DestKind::Found && d == KILN_SLOT_ID(QG1, 1),
          "#109 toSlot Ring0 already worn: the ring goes to the backpack (a full named slot gives way to the search)");
    check(choose_destination(pg, cats, 11, RING, 1, true, ring, KILN_SLOT_ID(QEQ3, 5), &d, &why) == DestKind::Refused && std::strstr(why, "Items.Equip"),
          "#109 toSlot on an empty equipment page slot no equipment slot shows (a real empty slot's entry is 0): refused, Items.Equip");
    Page odd[11];
    std::memcpy(odd, pg, sizeof pg);
    odd[2].s[5] = Stack{KILN_SLOT_ID(QEQ3, 5), MYC, 3, 0};
    check(choose_destination(odd, cats, 11, MYC, 99, false, r, KILN_SLOT_ID(QEQ3, 5), &d, &why) == DestKind::Refused && std::strstr(why, "cannot see"),
          "#109 toSlot on an occupied equipment page slot no equipment slot shows: refused, never topped up");
    DestRules bag = r;
    bag.item_equip_type = 38;
    check(choose_destination(pg, cats, 11, BAG, 1, true, bag, q_equip(19), &d, &why) == DestKind::Refused && std::strstr(why, "Items.Equip"),
          "#109 toSlot the backpack slot: refused (Items.Equip)");
    DestRules arrow = r;
    arrow.item_equip_type = 6;
    check(choose_destination(arrows, cats, 11, ARROW, 99, false, arrow, q_equip(14), &d, &why) == DestKind::Found && d == q_equip(14),
          "#109 toSlot the Arrow slot for arrows: the worn arrows are topped up");
    // currency and customization pages
    DestRules coin = r;
    coin.item_category = kItemCategoryCurrency;
    check(choose_destination(pg, cats, 11, COIN, 999, false, coin, KILN_SLOT_ID(QCUR, 0), &d, &why) == DestKind::Found && d == KILN_SLOT_ID(QCUR, 0),
          "#109 toSlot on the currency page for a currency item: taken");
    check(choose_destination(pg, cats, 11, COIN, 999, false, coin, 0, &d, &why) == DestKind::Found && d == KILN_SLOT_ID(QG1, 1),
          "#109 a currency item without toSlot: the backpack (the search never fills the currency page)");
    check(choose_destination(pg, cats, 11, MYC, 99, false, r, KILN_SLOT_ID(QCUR, 0), &d, &why) == DestKind::Refused && std::strstr(why, "currency"),
          "#109 toSlot on the currency page for a material: refused");
    check(choose_destination(pg, cats, 11, MYC, 99, false, r, KILN_SLOT_ID(QCUS, 0), &d, &why) == DestKind::Refused,
          "#109 toSlot on a customization page: refused");
    // a toSlot that does not fit (full, or another item) falls back to the backpack search; one that is no slot of the player is refused
    check(choose_destination(pg, cats, 11, IRON, 100, false, r, KILN_SLOT_ID(QG1, 0), &d, &why) == DestKind::Found && d == KILN_SLOT_ID(QG1, 1),
          "#109 toSlot holding another item: the backpack search, never an equipment slot");
    check(choose_destination(full, cats, 11, IRON, 100, false, r, KILN_SLOT_ID(QG2, 4), &d, &why) == DestKind::Found && d == KILN_SLOT_ID(QBP1, 0),
          "#109 toSlot full: the worn backpack");
    check(choose_destination(pg, cats, 11, IRON, 100, false, r, KILN_SLOT_ID(999, 0), &d, &why) == DestKind::Refused && std::strstr(why, "not one of"),
          "#109 toSlot that is no slot of the player: refused");
    check(choose_destination(pg, cats, 11, IRON, 100, false, r, KILN_SLOT_ID(QBP2, 5), &d, &why) == DestKind::Found && d == KILN_SLOT_ID(QBP2, 5),
          "#109 toSlot on the worn backpack's page: taken");
    // an NPC's inventory (flags bit 1, no SlotSelection): Generic pages only, equipment never even when named
    DestRules npc;
    npc.person = true;
    Page np[2] = {page(NEQ, {}), page(NG, {})};
    const uint8_t ncats[2] = {2, 4};
    check(choose_destination(np, ncats, 2, IRON, 100, false, npc, 0, &d, &why) == DestKind::Found && d == KILN_SLOT_ID(NG, 0),
          "#109 an NPC: the Generic page, not its equipment page");
    check(choose_destination(np, ncats, 2, IRON, 100, false, npc, KILN_SLOT_ID(NEQ, 0), &d, &why) == DestKind::Refused,
          "#109 an NPC, toSlot on its equipment page: refused (no SlotSelection names it)");
    // not a person (a chest): unchanged, every page, and a toSlot that is not its own falls back as before
    DestRules chest;
    Page cp[2] = {page(A, {{WOOD, 250, 0}}), page(A2, {})};
    const uint8_t ccats[2] = {4, 4};
    check(choose_destination(cp, ccats, 2, IRON, 100, false, chest, 0, &d, &why) == DestKind::Found && d == KILN_SLOT_ID(A, 1) &&
              find_destination(cp, 2, IRON, 100, false, nullptr, 0, 0, &d) && d == KILN_SLOT_ID(A, 1),
          "#109 a chest: the same slot as before the fix");
    check(choose_destination(cp, ccats, 2, IRON, 100, false, chest, KILN_SLOT_ID(999, 1), &d, &why) == DestKind::Found && d == KILN_SLOT_ID(A, 1),
          "#109 a chest, a toSlot that is not its own: falls back to the search as before");
    // may_land: where a stack may be after the move
    check(may_land(r, pg, cats, 11, KILN_SLOT_ID(QBP1, 3), 0) && may_land(r, pg, cats, 11, KILN_SLOT_ID(QG2, 0), 0),
          "#109 may_land: the root's Generic pages and the worn backpack's");
    check(!may_land(r, pg, cats, 11, KILN_SLOT_ID(QEQ1, 1), 0) && !may_land(r, pg, cats, 11, KILN_SLOT_ID(QBAR1, 0), 0) &&
              !may_land(r, pg, cats, 11, KILN_SLOT_ID(QCUR, 0), 0) && !may_land(r, pg, cats, 11, KILN_SLOT_ID(999, 0), 0),
          "#109 may_land: never an equipment slot, the action bar (without ActionBar), the currency page or a foreign slot");
    check(may_land(r, pg, cats, 11, q_equip(10), q_equip(10)) && may_land(bar, pg, cats, 11, KILN_SLOT_ID(QBAR1, 0), 0),
          "#109 may_land: the accepted toSlot, and the action bar with ActionBar");
    check(may_land(chest, cp, ccats, 2, KILN_SLOT_ID(A2, 7), 0), "#109 may_land: any page of a chest");
}

// Through the engine on the fake world: the move, its result and the rollback.
Result12* __fastcall fake_transfer_astray(Result12* out, void* tx, uint64_t, uint64_t src, int32_t mode) {
    return fake_transfer(out, tx, KILN_SLOT_ID(QEQ1, 7), src, mode);  // a game that puts the stack somewhere else
}
Result12* __fastcall fake_transfer_eats(Result12* out, void*, uint64_t, uint64_t src, int32_t) {
    std::memset(out, 0, 12);  // a game that takes the stack and puts it nowhere
    uint8_t* s = stack(static_cast<uint32_t>(src), static_cast<uint32_t>(src >> 32));
    std::memcpy(&out->value, s + 4, 4);
    std::memset(s, 0, 12);
    return out;
}

void issue109_engine() {
    set_tx_ctor(&fake_tx_ctor);
    set_tx_init(&fake_tx_init);
    set_commit(&fake_tx_noop);
    set_rollback(&fake_tx_rollback);
    set_free_arrays(&fake_tx_noop);
    set_item(MYC, 99, false, 0, 9);
    set_item(RING, 1, true, 37, 1);
    set_item(COIN, 999, false, 0, 11);
    FakeTx tx;
    Access a;
    check(access_from_tx(&tx, &a), "#109 engine: transaction accessors check out");
    auto move = [&](uint32_t from, uint64_t slot, uint32_t to, uint32_t count, uint64_t to_slot, uint32_t flags) {
        MoveJob job;
        job.r.size = sizeof(KilnItemsMoveRequest);
        job.r.kind = KILN_MOVE_STACK;
        job.r.from = from;
        job.r.to = to;
        job.r.slot = slot;
        job.r.count = count;
        job.r.to_slot = to_slot;
        job.r.flags = flags;
        KilnItemsMoveResult res{};
        unsigned long code = 0;
        run_move(a, job, reinterpret_cast<uint8_t*>(&tx), &res, &code);
        return res;
    };
    auto eq_untouched = [] { return page_empty(QEQ1) && page_empty(QEQ2) && page_empty(QEQ3) && page_empty(QCUR) && page_empty(QCUS); };

    // the report: 4 Active Mycelium from a chest into a player, no toSlot
    reset_world();
    make_player_q(true);
    PageSet ps;
    bool init = false;
    check(read_pages(a, Q, &ps, &init) && ps.n == 11 && ps.cat[0] == 2 && ps.cat[3] == 4 && ps.cat[7] == 4 && ps.p[7].entity == QBP1 &&
              ps.cat[9] == 3 && ps.flags == 0x01,
          "#109 engine: a player's pages carry their categories, the worn backpack's pages in the walk (Virtual expanded)");
    put(A, 0, MYC, 4);
    KilnItemsMoveResult r = move(A, KILN_SLOT_ID(A, 0), Q, 0, 0, 0);
    check(r.status == KILN_ITEMS_DONE && r.done == 4 && r.change_count == 1 && r.changes[0].to_slot == KILN_SLOT_ID(QG1, 0) &&
              item_at(QG1, 0) == MYC && count_at(QG1, 0) == 4 && eq_untouched(),
          "#109 engine: 4 Active Mycelium land in the first backpack slot (QG1:0), the equipment pages stay empty");
    // stacking into an existing stack in the worn backpack
    put(A, 1, MYC, 5);
    put(QG1, 0, 0, 0);
    put(QBP2, 4, MYC, 90);
    r = move(A, KILN_SLOT_ID(A, 1), Q, 0, 0, 0);
    check(r.status == KILN_ITEMS_DONE && r.done == 5 && count_at(QBP2, 4) == 95 && eq_untouched(),
          "#109 engine: a partial stack in the worn backpack is topped up");
    // part of a stack that only partly fits on the partial stack: the rest goes to the first empty backpack slot
    put(A, 2, MYC, 10);
    r = move(A, KILN_SLOT_ID(A, 2), Q, 10, 0, 0);
    check(r.status == KILN_ITEMS_DONE && r.done == 10 && count_at(QBP2, 4) == 99 && item_at(QG1, 0) == MYC && count_at(QG1, 0) == 6 &&
              eq_untouched(),
          "#109 engine: 10 more: 4 top the stack up to 99, 6 go to an empty backpack slot");
    // full root pages: the worn backpack
    reset_world();
    make_player_q(true);
    fill_page(QG1, WOOD, 250);
    fill_page(QG2, WOOD, 250);
    put(A, 0, MYC, 4);
    r = move(A, KILN_SLOT_ID(A, 0), Q, 0, 0, 0);
    check(r.status == KILN_ITEMS_DONE && item_at(QBP1, 0) == MYC && eq_untouched() && page_empty(QBAR1),
          "#109 engine: root pages full: the worn backpack's page");
    // the backpack not worn, the root full: NoRoom, the chest keeps the stack
    reset_world();
    make_player_q(false);
    fill_page(QG1, WOOD, 250);
    fill_page(QG2, WOOD, 250);
    put(A, 0, MYC, 4);
    r = move(A, KILN_SLOT_ID(A, 0), Q, 0, 0, 0);
    check(r.status == KILN_ITEMS_NO_ROOM && r.done == 0 && count_at(A, 0) == 4 && eq_untouched() && page_empty(QBAR1) && page_empty(QBAR2) &&
              std::strstr(r.message, "backpack"),
          "#109 engine: full backpack, none worn: NoRoom ('no room in ... backpack'), the chest keeps all 4");
    // a named equipment slot: a ring into Ring0 is fine, a material is refused
    reset_world();
    make_player_q(true);
    put(A, 3, RING, 1, 4001);
    r = move(A, KILN_SLOT_ID(A, 3), Q, 0, q_equip(10), 0);
    check(r.status == KILN_ITEMS_REFUSED && r.done == 0 && r.change_count == 0 && pide_at(A, 3) == 4001 && page_empty(QEQ2) &&
              std::strstr(r.message, "Items.Equip"),
          "#109 engine: toSlot an empty Ring0 for a ring: Refused (use Items.Equip), the ring stays in the chest");
    set_item(ARROW, 99, false, 6, 8);
    put(QEQ2, 6, ARROW, 20);
    put(A, 4, ARROW, 30);
    r = move(A, KILN_SLOT_ID(A, 4), Q, 0, q_equip(14), 0);
    check(r.status == KILN_ITEMS_DONE && r.done == 30 && count_at(QEQ2, 6) == 50 && r.change_count == 1 && r.changes[0].to_slot == q_equip(14) &&
              count_at(A, 4) == 0,
          "#109 engine: toSlot the Arrow slot holding arrows: the worn stack is topped up (the after-move check accepts it)");
    put(QEQ2, 6, 0, 0);
    put(A, 0, MYC, 4);
    r = move(A, KILN_SLOT_ID(A, 0), Q, 0, q_equip(11), 0);
    check(r.status == KILN_ITEMS_REFUSED && r.done == 0 && count_at(A, 0) == 4 && item_at(QEQ2, 3) == 0 && std::strstr(r.message, "does not fit"),
          "#109 engine: toSlot Ring1 for a material: Refused with the reason, nothing moves");
    r = move(A, KILN_SLOT_ID(A, 0), Q, 0, KILN_SLOT_ID(QBAR1, 2), 0);
    check(r.status == KILN_ITEMS_REFUSED && count_at(A, 0) == 4 && page_empty(QBAR1),
          "#109 engine: toSlot on the action bar without ActionBar: Refused");
    r = move(A, KILN_SLOT_ID(A, 0), Q, 0, KILN_SLOT_ID(QBAR1, 2), KILN_ITEMS_MOVE_ACTIONBAR);
    check(r.status == KILN_ITEMS_DONE && item_at(QBAR1, 2) == MYC, "#109 engine: ... with ActionBar: Done there");
    // a toSlot that holds something else: the backpack, never the equipment
    put(A, 0, MYC, 4);
    put(QG1, 0, WOOD, 250);
    r = move(A, KILN_SLOT_ID(A, 0), Q, 0, KILN_SLOT_ID(QG1, 0), 0);
    check(r.status == KILN_ITEMS_DONE && item_at(QG1, 1) == MYC && page_empty(QEQ1) && page_empty(QEQ3),
          "#109 engine: toSlot that does not fit: the first free backpack slot");
    // a dry run says where it would go and leaves everything as it was
    put(A, 0, MYC, 4);
    r = move(A, KILN_SLOT_ID(A, 0), Q, 0, 0, KILN_ITEMS_MOVE_DRY_RUN);
    check(r.status == KILN_ITEMS_DONE && r.changes[0].to_slot == KILN_SLOT_ID(QG1, 1) && count_at(A, 0) == 4 && count_at(QG1, 1) == 4,
          "#109 engine: a dry run names the backpack slot (the partial stack QG1:1) and moves nothing");
    // the hook side (a transfer handler's move into a player) goes through the same rules
    reset_world();
    make_player_q(true);
    put(A, 0, MYC, 4);
    MoveOutcome mo;
    const uint32_t moved = move_stack_in(a, &tx, A, KILN_SLOT_ID(A, 0), Q, 0, 0, false, false, &mo);
    check(moved == 4 && mo.status == KILN_ITEMS_DONE && item_at(QG1, 0) == MYC && eq_untouched(),
          "#109 engine: move_stack_in (a transfer handler's move) lands in the backpack too");
    // an NPC's inventory (flags bit 1, no SlotSelection)
    make_setup_cats(NPC, {{NEQ, 2}, {NG, 4}}, 0x02);
    put(A, 1, IRON, 3);
    r = move(A, KILN_SLOT_ID(A, 1), NPC, 0, 0, 0);
    check(r.status == KILN_ITEMS_DONE && item_at(NG, 0) == IRON && page_empty(NEQ), "#109 engine: an NPC: its Generic page, not its equipment");
    // a chest is unchanged: its first empty slot
    put(A, 2, IRON, 2);
    r = move(A, KILN_SLOT_ID(A, 2), B, 0, 0, 0);
    check(r.status == KILN_ITEMS_DONE && item_at(B, 0) == IRON, "#109 engine: a chest: its first empty slot, as before");

    // never Done for a stack that did not land where the player can reach it: the result is checked and rolled back
    reset_world();
    make_player_q(true);
    put(A, 0, MYC, 4);
    set_slot_transfer(&fake_transfer_astray);
    r = move(A, KILN_SLOT_ID(A, 0), Q, 0, 0, 0);
    set_slot_transfer(&fake_transfer);
    check(r.status == KILN_ITEMS_REFUSED && r.done == 0 && r.change_count == 0 && count_at(A, 0) == 4 && page_empty(QEQ1) &&
              std::strstr(r.message, "rolled back"),
          "#109 engine: a slot transfer that puts the stack into an equipment slot: Refused and rolled back, the chest keeps it");
    set_slot_transfer(&fake_transfer_eats);
    r = move(A, KILN_SLOT_ID(A, 0), Q, 0, 0, 0);
    set_slot_transfer(&fake_transfer);
    check(r.status == KILN_ITEMS_REFUSED && r.done == 0 && count_at(A, 0) == 4 && std::strstr(r.message, "without arriving"),
          "#109 engine: items that leave the slot and arrive nowhere: Refused and rolled back");
    set_slot_transfer(&fake_transfer_eats);
    r = move(A, KILN_SLOT_ID(A, 0), B, 0, 0, 0);
    set_slot_transfer(&fake_transfer);
    check(r.status == KILN_ITEMS_REFUSED && count_at(A, 0) == 4, "#109 engine: ... into a chest too");
    reset_world();
}

// GiveEquip exercises the production engine path with delayed creation, as InventoryCommit does.
bool ge_equip_fail = false, ge_guard = false;
int ge_ctors = 0, ge_commits = 0, ge_rollbacks = 0, ge_frees = 0;
bool ge_free_fault = false, ge_preflight_fault = false, ge_steal_replaced = false;
bool ge_spill = false, ge_move_new = false, ge_empty_guard = false, ge_invalid_pide = false;
int ge_fault = 0;
void ge_maybe_fault(int stage) {
    if (ge_fault==stage) { ge_fault=0; RaiseException(EXCEPTION_ACCESS_VIOLATION,0,0,nullptr); }
}
void* __fastcall ge_find(uint32_t item, void* items) {
    if (ge_preflight_fault) { ge_preflight_fault=false; RaiseException(EXCEPTION_ACCESS_VIOLATION,0,0,nullptr); }
    return fake_item_find(item,items);
}
Result12* __fastcall ge_remove(Result12* out, void* tx, uint32_t owner, uint32_t item, uint64_t slot, uint32_t count) {
    fake_remove(out,tx,owner,item,slot,count); ge_maybe_fault(3); return out;
}
uint64_t ge_target = 0;
bool ge_transfer_keeps_pide = false;  // a vacated cell that still names the moved instance in its pide field
Result12* __fastcall ge_transfer(Result12* out, void* tx, uint64_t dst, uint64_t src, int32_t mode) {
    const auto pide = pide_at(KILN_SLOT_INVENTORY(src), KILN_SLOT_INDEX(src));
    const auto item = item_at(KILN_SLOT_INVENTORY(src), KILN_SLOT_INDEX(src));
    fake_transfer(out, tx, dst, src, mode);
    if (ge_transfer_keeps_pide && !out->error && !count_at(KILN_SLOT_INVENTORY(src), KILN_SLOT_INDEX(src)))
        std::memcpy(stack(KILN_SLOT_INVENTORY(src), KILN_SLOT_INDEX(src)) + 8, &pide, 4);
    if (!out->error && out->value && pide) push_op(5, dst, item, static_cast<uint16_t>(out->value), pide);
    ge_maybe_fault(2);
    return out;
}
void* __fastcall ge_ctor(void* tx) {
    ++ge_ctors;
    fake_tx_ctor(tx);
    g_ops.clear();
    g_oplist = reinterpret_cast<OpList*>(static_cast<uint8_t*>(tx) + E.tx_ops);
    *g_oplist = {};
    return tx;
}
void __fastcall ge_init(void* tx, const void*) {
    auto* b = static_cast<uint8_t*>(tx);
    b[E.tx_guard_flags] = ge_guard ? 0x40 : 0;
    if (ge_empty_guard) {
        const uint64_t zero=0, one=1;
        std::memcpy(b+E.tx_empty_state,&zero,8); std::memcpy(b+E.tx_touched_count,&one,8);
    }
    ge_maybe_fault(1);
}
Result12* __fastcall ge_add(Result12* out, void*, uint32_t, uint64_t slot, uint32_t item, uint32_t count,
                           OptU32*, OptU8*, OptF32*) {
    *out = {};
    if (g_add_fails) return out->error = 0x27, out;
    push_op(0, ge_spill ? KILN_SLOT_ID(101,7) : slot, item, static_cast<uint16_t>(count), 0);
    put(KILN_SLOT_INVENTORY(slot), KILN_SLOT_INDEX(slot), item, count, 0); // no pide until commit
    ge_maybe_fault(4);
    return out;
}
Result12* __fastcall ge_select(Result12* out, void*, uint8_t remove, uint32_t, const void*, uint8_t slot,
                               uint64_t cell, const void* info, uint32_t pide) {
    *out={};
    if(ge_equip_fail) return out->error=0x11,out;
    uint32_t item; std::memcpy(&item,info,4);
    push_op(7,remove ? 0 : cell,item,0,pide);
    g_ops[g_ops.size()-kOpStride+0x27]=slot;
    ge_target=cell;
    ge_maybe_fault(5);
    return out;
}
// EquipItem's first decision, as the jump table of both approved builds has it (docs/re/items.md section 22):
// types 1-12 and 36 are selected in place in Generic (4); 13-18, 34, 35, 37, 38 move to Equipment (2); others 0.
int ge_kind_override = -1;  // -1: the table below
uint8_t __fastcall ge_kind(const void* info) {
    if (ge_kind_override >= 0) return static_cast<uint8_t>(ge_kind_override);
    const uint8_t t = static_cast<const uint8_t*>(info)[0x104];
    if ((t >= 1 && t <= 12) || t == 36) return 4;
    if ((t >= 13 && t <= 18) || t == 34 || t == 35 || t == 37 || t == 38) return 2;
    return 0;
}
int ge_equip_calls = 0;
Result12* __fastcall ge_equip(Result12* out, void* tx, uint64_t source, uint8_t slot) {
    *out = {};
    ++ge_equip_calls;
    if (ge_equip_fail) return out->error = 0x11, out;
    uint64_t target=0;
    std::memcpy(&target,comp(T_SEL,P,216).data()+selection_index(slot)*8,8);
    // Ammo is selected where it lies, not moved into a spare Equipment cell. This models only that routing;
    // the real selection helper remains runtime-qualified by items.cpp, not by this fake.
    if (slot>=14 && slot<=16) target=source;
    if(!target) { // gear's chooser sees the pending source as occupied: it chooses another free cell
        for(int i=0;i<8;++i) if(!count_at(100,i)) { target=KILN_SLOT_ID(100,i); break; }
    }
    if(!target) return out->error=0x1f,out;
    if(source!=target) ge_transfer(out,tx,target,source,0);
    const auto item=item_at(KILN_SLOT_INVENTORY(target),KILN_SLOT_INDEX(target));
    ge_select(out,tx,0,P,comp(T_SEL,P,216).data(),slot,target,g_item_bytes[item%8],
              pide_at(KILN_SLOT_INVENTORY(target),KILN_SLOT_INDEX(target)));
    if (ge_steal_replaced) put(101,3,0,0);
    if (ge_move_new) {
        put(100,7,item_at(KILN_SLOT_INVENTORY(target),KILN_SLOT_INDEX(target)),count_at(KILN_SLOT_INVENTORY(target),KILN_SLOT_INDEX(target)));
        put(KILN_SLOT_INVENTORY(target),KILN_SLOT_INDEX(target),0,0);
    }
    return out;
}
void __fastcall ge_commit(void*) {
    ++ge_commits;
    ge_maybe_fault(6);
    for (size_t i = 0; i < g_ops.size(); i += kOpStride) {
        const auto* op = g_ops.data() + i;
        uint64_t slot; uint32_t item;
        std::memcpy(&slot, op, 8); std::memcpy(&item, op + 8, 4);
        if(op[0x26]==7) {
            std::memcpy(comp(T_SEL,P,216).data()+selection_index(op[0x27])*8,&slot,8);
            uint32_t existing; std::memcpy(&existing,op+0x20,4);
            if(existing) {
                auto& state=comp(T_ITEMSTATE,existing,20);
                if (slot) state[0x0e] |= 8; else state[0x0e] &= ~8;
            }
            continue;
        }
        if (op[0x26] == 1 && op[0x30]) {
            uint32_t existing; std::memcpy(&existing, op + 0x20, 4);
            for (auto it=g_comps.begin(); it!=g_comps.end();) {
                if (it->first.second==existing) it=g_comps.erase(it); else ++it;
            }
            continue;
        }
        if (op[0x26] == 5) {
            uint32_t existing; std::memcpy(&existing, op + 0x20, 4);
            auto& state=comp(T_ITEMSTATE,existing,20); std::memcpy(state.data(),&slot,8);
            auto& owner=comp(T_OWNER,existing,4); const auto entity=KILN_SLOT_INVENTORY(slot);
            std::memcpy(owner.data(),&entity,4);
            continue;
        }
        if(op[0x26]!=0 || !(*reinterpret_cast<uint32_t*>(g_item_bytes[item % 8] + E.item_flags) & 2)) continue;
        if (ge_invalid_pide) {
            put(KILN_SLOT_INVENTORY(slot), KILN_SLOT_INDEX(slot), item, 1, UINT32_MAX);
            continue;
        }
        const auto pide = g_next_pide++;
        put(KILN_SLOT_INVENTORY(slot), KILN_SLOT_INDEX(slot), item, 1, pide);
        auto& state = comp(T_ITEMSTATE, pide, kItemStateSize);
        std::memcpy(state.data(), &slot, 8);
        std::memcpy(state.data() + 8, &item, 4);
        state[0x0e] = g_initial_equipped ? 0x48 : 0x40;
        state[0x10] = 2; state[0x11] = 3; // instance data only exists after commit
        const auto entity=KILN_SLOT_INVENTORY(slot);
        std::memcpy(comp(T_OWNER,pide,4).data(),&entity,4);
        ge_maybe_fault(7);
    }
}
void __fastcall ge_rollback(void* tx) { ++ge_rollbacks; fake_tx_rollback(tx); ge_maybe_fault(8); }
void __fastcall ge_free(void*) {
    ++ge_frees;
    if (ge_free_fault) { ge_free_fault=false; RaiseException(EXCEPTION_ACCESS_VIOLATION,0,0,nullptr); }
}
// #139: instance-backed Arrow/Spell/FishingBait (eternal spells). The game equips these in place exactly like plain
// ammo (EquipLocationKind 4) and passes the stack's own pide to op7, whose commit ORs ItemState.IsEquipped (0x08).
// GiveEquip creates the instance once at its final Generic cell and gives it that bit through the scoped creation
// hook, as for gear; replacement deselects (op7 remove + pide) and moves or destroys the old instance.
template <class Run, class Reset, class Refusal>
void eternal_ammo_tests(Run& run, Reset& reset, Refusal& unchanged_refusal) {
    constexpr uint32_t ETERNAL = 13, ETERNAL2 = 14, PLAIN = 12;
    const uint32_t flag_sets[] = {0,KILN_ITEMS_GIVE_EQUIP_TAKE,KILN_ITEMS_GIVE_EQUIP_DRY_RUN,
                                  KILN_ITEMS_GIVE_EQUIP_TAKE|KILN_ITEMS_GIVE_EQUIP_DRY_RUN};
    auto set_ids = [] {
        for (uint32_t id : {ETERNAL, ETERNAL2, PLAIN, ARROW}) std::memcpy(g_item_bytes[id%8],&id,4);
    };
    auto eternal_reset = [&](uint8_t slot) {
        reset();
        set_item(ETERNAL,1,true,slot_type_of(slot),8);
        set_item(ETERNAL2,1,true,slot_type_of(slot),8);
        set_item(PLAIN,99,false,slot_type_of(slot),8);
        set_item(ARROW,99,false,slot_type_of(slot),8);
        set_ids();
    };
    // An existing equipped instance in a Generic cell, as the game leaves one after its own in-place Equip.
    auto existing = [&](uint32_t pide, uint32_t item, uint64_t cell, uint8_t flags) {
        put(KILN_SLOT_INVENTORY(cell),KILN_SLOT_INDEX(cell),item,1,pide);
        auto& state=comp(T_ITEMSTATE,pide,20);
        std::memcpy(state.data(),&cell,8); std::memcpy(state.data()+8,&item,4);
        state[0x0e]=flags; state[0x10]=2; state[0x11]=3;
        const uint32_t page=KILN_SLOT_INVENTORY(cell);
        std::memcpy(comp(T_OWNER,pide,4).data(),&page,4);
    };
    auto select = [&](uint8_t slot, uint64_t cell) { std::memcpy(comp(T_SEL,P,216).data()+slot*8,&cell,8); };
    auto sel = [&](uint8_t slot) { return rd<uint64_t>(comp(T_SEL,P,216).data(),slot*8); };
    const uint64_t cell=KILN_SLOT_ID(101,0), spare=KILN_SLOT_ID(101,3);
    KilnItemsEquipResult r{};

    // Zero selection: one instance, created once in the final verified Generic cell, selected and IsEquipped.
    for (uint8_t slot=14; slot<=16; ++slot) for (uint32_t flags : flag_sets) {
        eternal_reset(slot); put(101,0,0,0);
        const auto before=g_comps; const auto next=g_next_pide;
        r=run(flags,slot,ETERNAL,1);
        const bool dry=(flags&KILN_ITEMS_GIVE_EQUIP_DRY_RUN)!=0;
        char text[200];
        std::snprintf(text,sizeof text,"#139 eternal ammo, zero selection (slot=%u flags=0x%x): one instance created in "
                      "its final Generic cell, IsEquipped, selected in place, never Equipment",slot,flags);
        check(r.status==KILN_ITEMS_DONE && r.to==cell && !r.replaced && ge_ctors==1 && ge_frees==1 &&
              ge_commits==!dry && ge_rollbacks==dry && ge_equip_calls==0 &&
              (dry ? g_comps==before && g_next_pide==next && !r.pide
                   : r.pide==next && g_next_pide==next+1 && item_at(101,0)==ETERNAL && count_at(101,0)==1 &&
                     pide_at(101,0)==r.pide && comp(T_ITEMSTATE,r.pide,20)[0x0e]==0x48 &&
                     rd<uint64_t>(comp(T_ITEMSTATE,r.pide,20).data(),0)==cell &&
                     rd<uint32_t>(comp(T_OWNER,r.pide,4).data(),0)==101 && sel(slot)==cell && page_empty(100)),
              text);
    }
    // The same final bytes as the game's own path: the instance given into that backpack cell, then equipped in place
    // (EquipItem kind 4: SelectEquipment with the stack's pide; commit sets IsEquipped).
    eternal_reset(15); put(101,0,0,0); r=run(0,15,ETERNAL,1);
    const auto route_state=comp(T_ITEMSTATE,r.pide,20), route_owner=comp(T_OWNER,r.pide,4), route_sel=comp(T_SEL,P,216);
    eternal_reset(15); existing(777,ETERNAL,cell,0x40);
    alignas(16) uint8_t vanilla_tx[512]{}; ge_ctor(vanilla_tx); Result12 vanilla_out{};
    ge_equip(&vanilla_out,vanilla_tx,cell,15); ge_commit(vanilla_tx);
    check(vanilla_out.error==0 && comp(T_ITEMSTATE,777,20)==route_state && comp(T_OWNER,777,4)==route_owner &&
          comp(T_SEL,P,216)==route_sel && item_at(101,0)==ETERNAL && count_at(101,0)==1,
          "#139 eternal route matches the fixture's vanilla Give + in-place Equip bytes (state, owner, selection)");

    // A selected cell is reused in place. The instance path never calls EquipItem on the pending stack: the new
    // instance is selected with pide 0 (the creation hook sets its bit), so no stale pide field can be marked.
    for (uint8_t slot=14; slot<=16; ++slot) for (uint32_t flags : flag_sets) {
        const bool dry=(flags&KILN_ITEMS_GIVE_EQUIP_DRY_RUN)!=0, take=(flags&KILN_ITEMS_GIVE_EQUIP_TAKE)!=0;
        // empty selected cell whose stale pide field names a live instance elsewhere
        eternal_reset(slot); existing(555,ETERNAL2,KILN_SLOT_ID(101,5),0x40); put(101,0,0,0,555); select(slot,cell);
        auto before=g_comps; auto next=g_next_pide;
        r=run(flags,slot,ETERNAL,1);
        check(r.status==KILN_ITEMS_DONE && r.to==cell && !r.replaced && !r.replaced_to && ge_equip_calls==0 &&
              (dry ? g_comps==before && g_next_pide==next
                   : pide_at(101,0)==r.pide && r.pide==next && comp(T_ITEMSTATE,r.pide,20)[0x0e]==0x48 &&
                     comp(T_ITEMSTATE,555,20)[0x0e]==0x40 && sel(slot)==cell),
              "#139 eternal ammo, empty selected cell: reused in place; a stale pide field is never marked equipped");
        // occupied by an equipped eternal: Backpack keeps its identity (same pide) and clears its IsEquipped
        eternal_reset(slot); existing(555,ETERNAL2,cell,0x48); put(101,3,0,0); select(slot,cell);
        before=g_comps; next=g_next_pide;
        r=run(flags,slot,ETERNAL,1);
        char text[220];
        std::snprintf(text,sizeof text,"#139 eternal replaces an equipped eternal (slot=%u flags=0x%x): old instance %s, "
                      "new one created once in the same cell",slot,flags,take ? "destroyed" : "moved with its identity, unequipped");
        check(r.status==KILN_ITEMS_DONE && r.to==cell && r.replaced==ETERNAL2 && r.replaced_pide==555 && r.reserved[0]==1 &&
              r.replaced_to==(take ? 0 : spare) && ge_equip_calls==0 && ge_commits==!dry && ge_rollbacks==dry &&
              (dry ? g_comps==before && g_next_pide==next
                   : item_at(101,0)==ETERNAL && pide_at(101,0)==r.pide && r.pide==next &&
                     comp(T_ITEMSTATE,r.pide,20)[0x0e]==0x48 && sel(slot)==cell &&
                     (take ? count_at(101,3)==0 && !g_comps.count({T_ITEMSTATE,555}) && !g_comps.count({T_OWNER,555})
                           : item_at(101,3)==ETERNAL2 && count_at(101,3)==1 && pide_at(101,3)==555 &&
                             comp(T_ITEMSTATE,555,20)[0x0e]==0x40 &&
                             rd<uint64_t>(comp(T_ITEMSTATE,555,20).data(),0)==spare)),
              text);
        // plain ammo replaced by an eternal, and an eternal replaced by plain ammo
        eternal_reset(slot); put(101,0,PLAIN,20); put(101,3,0,0); select(slot,cell);
        before=g_comps;
        r=run(flags,slot,ETERNAL,1);
        check(r.status==KILN_ITEMS_DONE && r.replaced==PLAIN && r.reserved[0]==20 && !r.replaced_pide &&
              (dry ? g_comps==before : pide_at(101,0)==r.pide && r.pide &&
                     (take ? count_at(101,3)==0 : item_at(101,3)==PLAIN && count_at(101,3)==20)),
              "#139 an eternal replaces plain ammo: Backpack/Take/DryRun as for plain");
        eternal_reset(slot); existing(555,ETERNAL2,cell,0x48); put(101,3,0,0); select(slot,cell);
        before=g_comps; next=g_next_pide;
        r=run(flags,slot,ARROW,50);
        check(r.status==KILN_ITEMS_DONE && r.replaced==ETERNAL2 && r.replaced_pide==555 && !r.pide && g_next_pide==next &&
              (dry ? g_comps==before
                   : item_at(101,0)==ARROW && count_at(101,0)==50 &&
                     (take ? !g_comps.count({T_ITEMSTATE,555})
                           : pide_at(101,3)==555 && comp(T_ITEMSTATE,555,20)[0x0e]==0x40)),
              "#139 plain ammo replaces an eternal: the old instance is unequipped and kept (Backpack) or destroyed (Take)");
    }
    // Even if the game's transfer left the moved instance's id in the vacated cell, Backpack never marks it equipped
    // again: neither the new eternal nor plain ammo replacing an instance goes through EquipItem's stack read.
    for (uint32_t item : {ETERNAL, ARROW}) {
        eternal_reset(15); existing(555,ETERNAL2,cell,0x48); put(101,3,0,0); select(15,cell); ge_transfer_keeps_pide=true;
        r=run(0,15,item,item==ARROW ? 50 : 1);
        check(r.status==KILN_ITEMS_DONE && ge_equip_calls==0 && pide_at(101,3)==555 && comp(T_ITEMSTATE,555,20)[0x0e]==0x40,
              item==ARROW ? "#139 plain ammo over an eternal: a stale pide field never re-marks the moved instance"
                          : "#139 eternal over an eternal: a stale pide field never re-marks the moved instance");
    }
    // Plain over plain keeps the existing EquipItem route exactly.
    eternal_reset(15); put(101,0,PLAIN,20); put(101,3,0,0); select(15,cell);
    r=run(0,15,ARROW,50);
    check(r.status==KILN_ITEMS_DONE && ge_equip_calls==1 && item_at(101,3)==PLAIN,
          "#139 plain over plain ammo still runs the game's EquipItem in place (unchanged route)");
    // Refusals before any transaction.
    for (uint32_t flags : flag_sets) {
        eternal_reset(15); put(101,0,0,0);
        auto before=g_comps; r=run(flags,15,ETERNAL,2);
        unchanged_refusal(before,r,KILN_ITEMS_REFUSED,"#139 an eternal is one item: count 2 refused");
        eternal_reset(15); put(101,0,0,0); E.give_equip_instance_ammo_ok=false;
        before=g_comps; r=run(flags,15,ETERNAL,1);
        unchanged_refusal(before,r,KILN_ITEMS_REFUSED,"#139 without items.give_equip.instance_ammo an eternal is refused");
        check(std::strstr(r.message,"instance-backed")!=nullptr,"#139 that refusal names instance-backed ammo");
        eternal_reset(15); put(101,0,0,0); E.give_equip_instance_ammo_ok=false; r=run(flags,15,ARROW,50);
        check(r.status==KILN_ITEMS_DONE && r.to==cell,"#139 plain ammo does not need items.give_equip.instance_ammo");
        eternal_reset(15); existing(555,ETERNAL2,cell,0x48); select(15,cell); E.give_equip_instance_ammo_ok=false;
        before=g_comps; r=run(flags,15,ARROW,50);
        unchanged_refusal(before,r,KILN_ITEMS_SLOT_CHANGED,
                          "#139 without the feature an eternal in the selected cell is neither moved nor destroyed");
        for (int kind : {2, 0}) {
            eternal_reset(15); put(101,0,0,0); ge_kind_override=kind;
            before=g_comps; r=run(flags,15,ETERNAL,1);
            unchanged_refusal(before,r,KILN_ITEMS_REFUSED,"#139 the game's own EquipLocationKind must say in place (Generic)");
            eternal_reset(15); put(101,0,0,0); ge_kind_override=kind; r=run(flags,15,ARROW,50);
            check(r.status==KILN_ITEMS_DONE,"#139 plain ammo does not consult EquipLocationKind (unchanged)");
        }
        for (uint32_t stale : {0u, UINT32_MAX}) {
            eternal_reset(15); put(101,0,ETERNAL2,1,stale); put(101,3,0,0); select(15,cell);
            before=g_comps; r=run(flags,15,ETERNAL,1);
            unchanged_refusal(before,r,KILN_ITEMS_SLOT_CHANGED,
                              "#139 a selected instance-backed stack without its item entity is stale: SlotChanged");
        }
        // Review: a nonzero pide field is not yet an item entity. It must have an ItemState that says it lies in this
        // very cell and is this item; otherwise Backpack would move (and op7 unequip) or Take destroy the wrong entity.
        for (int bad=0; bad<4; ++bad) for (uint32_t item : {ETERNAL, ARROW}) {
            eternal_reset(15); put(101,3,0,0); select(15,cell);
            if (bad==0) put(101,0,ETERNAL2,1,999);                                  // no ItemState at all
            if (bad==1) { existing(555,ETERNAL2,KILN_SLOT_ID(101,5),0x48); put(101,0,ETERNAL2,1,555); }  // lies elsewhere
            if (bad==2) { existing(555,ETERNAL,cell,0x48); put(101,0,ETERNAL2,1,555); }  // another item's entity
            if (bad==3) { existing(555,ETERNAL2,cell,0x48); g_comps[{T_ITEMSTATE,555}].resize(12); }  // short component
            const auto before=g_comps; const auto next=g_next_pide;
            r=run(flags,15,item,item==ARROW ? 50 : 1);
            unchanged_refusal(before,r,KILN_ITEMS_SLOT_CHANGED,
                              "#139 review: a selected instance-backed stack whose ItemState is missing, short, elsewhere or "
                              "another item's is refused (SlotChanged) before any change");
            check(g_next_pide==next && ge_ctors==0,"#139 review: that refusal builds no transaction and creates no instance");
        }
    }
    // Failures roll back once with no instance; a post-commit invariant fault never rolls back.
    for (bool occupied : {false,true}) for (bool take : {false,true}) for (int fault=0; fault<6; ++fault) {
        eternal_reset(15); put(101,3,0,0);
        if (occupied) { existing(555,ETERNAL2,cell,0x48); select(15,cell); } else put(101,0,0,0);
        const auto before=g_comps; const auto next=g_next_pide;
        g_add_fails=fault==0; ge_equip_fail=fault==1; ge_spill=fault==2; ge_guard=fault==3; ge_empty_guard=fault==4;
        ge_invalid_pide=fault==5;
        r=run(take ? KILN_ITEMS_GIVE_EQUIP_TAKE : 0,15,ETERNAL,1);
        if (fault==5) check(r.status==KILN_ITEMS_UNAVAILABLE && ge_commits==1 && !ge_rollbacks && ge_frees==1,
                            "#139 eternal: a committed stack without a valid instance turns equipment off, never rolls back");
        else check(r.status==KILN_ITEMS_REFUSED && g_comps==before && g_next_pide==next && !ge_commits &&
                   ge_rollbacks==1 && ge_frees==1,
                   "#139 eternal add/select/spill/guard failure restores every byte once, no instance, old one untouched");
    }
    reset();
}

void give_equip_test() {
    set_tx_ctor(&ge_ctor); set_tx_init(&ge_init); set_add_items(&ge_add); set_remove_items(&ge_remove); set_item_find(&ge_find);
    kiln::gate::functions::bind(hooks_shim::gf_api());
    auto ge_equip_fake = kiln::gate::functions::items::equipItem::set_fake(
        [](void* out, void* tx, uint64_t source, uint8_t slot) -> void* {
            return ge_equip(static_cast<Result12*>(out), tx, source, slot);
        });
    set_select_equipment(&ge_select); set_commit(&ge_commit); set_rollback(&ge_rollback); set_free_arrays(&ge_free);
    set_slot_transfer(&ge_transfer);
    set_equip_location_kind(&ge_kind); E.give_equip_instance_ammo_ok = true;
    E.tx_ops = 0x100; E.tx_guard_flags = 0x170; E.tx_empty_state = 0xa0; E.tx_touched_count = 0x178;
    g_item_bytes[SWORD % 8][0x104] = 37;
    std::memcpy(g_item_bytes[SWORD%8],&SWORD,4);
    auto reset = [&] {
        reset_world();
        make_setup(P, {100,101});
        comp(T_SETUP, P,84)[0x40] = 2;
        comp(T_SEL,P,216);
        for (int k=0;k<8;++k) put(101,k,WOOD,250);
        ge_ctors=ge_commits=ge_rollbacks=ge_frees=0; ge_equip_fail=ge_guard=g_add_fails=false;
        ge_target=0; ge_free_fault=ge_preflight_fault=ge_steal_replaced=false; ge_fault=0;
        ge_spill=ge_move_new=ge_empty_guard=ge_invalid_pide=false;
        ge_equip_calls=0; ge_kind_override=-1; E.give_equip_instance_ammo_ok=true; ge_transfer_keeps_pide=false;
    };
    auto run = [&](uint32_t flags=0, uint8_t slot=10, uint32_t item=SWORD, uint32_t count=1) {
        alignas(16) uint8_t tx[512]{};
        FakeTx access; Access a; access_from_tx(&access,&a);
        KilnItemsGiveEquipRequest r{sizeof r,P,item,count,flags,slot,{}};
        KilnItemsEquipResult out{};
        unsigned long code = 0;
        if (!run_give_equip(a,r,tx,&out,&code)) out.status=KILN_ITEMS_UNAVAILABLE;
        return out;
    };
    reset(); auto r=run();
    check(r.status==KILN_ITEMS_DONE && r.to && r.to==ge_target && r.pide && pide_at(KILN_SLOT_INVENTORY(r.to),KILN_SLOT_INDEX(r.to))==r.pide,
          "give-equip: full backpack, empty target: created pide lands in final equipped slot");
    const auto route_state=comp(T_ITEMSTATE,r.pide,20), route_owner=comp(T_OWNER,r.pide,4), route_selection=comp(T_SEL,P,216);
    check(comp(T_ITEMSTATE,r.pide,20)[0x0e]==0x48 && comp(T_ITEMSTATE,r.pide,20)[0x10]==2 && comp(T_ITEMSTATE,r.pide,20)[0x11]==3 && ge_commits==1 && ge_frees==1,
          "give-equip: one commit creates proper instance data, arrays freed once");
    // A pre-existing identical item in the backpack, equipped through the fixture's vanilla move + op7 path.
    reset(); put(101,0,SWORD,1,777);
    const uint64_t source=KILN_SLOT_ID(101,0);
    auto& vanilla_state=comp(T_ITEMSTATE,777,20);
    std::memcpy(vanilla_state.data(),&source,8); std::memcpy(vanilla_state.data()+8,&SWORD,4);
    vanilla_state[0x0e]=0x40; vanilla_state[0x10]=2; vanilla_state[0x11]=3;
    alignas(16) uint8_t vanilla_tx[512]{}; ge_ctor(vanilla_tx); Result12 vanilla_out{};
    ge_equip(&vanilla_out,vanilla_tx,source,10); ge_commit(vanilla_tx);
    check(vanilla_out.error==0 && comp(T_ITEMSTATE,777,20)==route_state && comp(T_OWNER,777,4)==route_owner &&
          comp(T_SEL,P,216)==route_selection,
          "give-equip: empty route matches vanilla fixture selection, ItemState bytes (equipped, rarity, level, contained slot) and owner");
    reset(); const uint64_t eq=KILN_SLOT_ID(100,0); put(100,0,SWORD,1,77); std::memcpy(comp(T_SEL,P,216).data()+80,&eq,8);
    const auto before=g_comps;
    r=run(); check(r.status==KILN_ITEMS_NO_ROOM && g_comps==before && ge_frees==0,
          "give-equip: occupied target and full Backpack refuses before mutation");
    r=run(KILN_ITEMS_GIVE_EQUIP_TAKE);
    check(r.status==KILN_ITEMS_DONE && r.replaced==SWORD && r.reserved[0]==1 && !r.replaced_to && pide_at(100,0)!=77,
          "give-equip: Take works with full backpack and reports removed item and count");
    reset(); put(100,0,SWORD,1,77); std::memcpy(comp(T_SEL,P,216).data()+80,&eq,8); put(101,3,0,0);
    auto& old_state = comp(T_ITEMSTATE,77,20);
    std::memcpy(old_state.data(), &eq, 8); std::memcpy(old_state.data()+8, &SWORD, 4);
    old_state[0x0e]=0x49; old_state[0x10]=4; old_state[0x11]=5;
    auto expected_old = old_state;
    const uint64_t old_destination = KILN_SLOT_ID(101,3);
    std::memcpy(expected_old.data(), &old_destination, 8); expected_old[0x0e] &= ~8;
    r=run(); check(r.status==KILN_ITEMS_DONE && r.replaced_to==old_destination && pide_at(101,3)==77,
          "give-equip: Backpack preserves old instance in a free Generic slot");
    check(comp(T_ITEMSTATE,77,20)==expected_old && *reinterpret_cast<uint32_t*>(comp(T_OWNER,77,4).data())==101,
          "give-equip: the replaced Backpack instance is unequipped, preserving every other ItemState byte and owner");
    reset(); put(100,0,SWORD,1,77); std::memcpy(comp(T_SEL,P,216).data()+80,&eq,8); put(101,3,0,0);
    const auto before_lost = g_comps;
    set_slot_transfer(&fake_transfer_eats);
    r=run(); set_slot_transfer(&ge_transfer);
    check(r.status==KILN_ITEMS_REFUSED && g_comps==before_lost && ge_commits==0 && ge_rollbacks==1,
          "give-equip: a transfer that loses the replaced item rolls back before adding the new stack");
    reset(); put(100,0,SWORD,1,77); std::memcpy(comp(T_SEL,P,216).data()+80,&eq,8); put(101,3,0,0);
    const auto before_late_loss=g_comps; ge_steal_replaced=true;
    r=run();
    check(r.status==KILN_ITEMS_REFUSED && g_comps==before_late_loss && ge_commits==0 && ge_rollbacks==1,
          "give-equip: the replaced item is guarded again after the final equip operation");
    for (int fault=0;fault<4;++fault) {
        reset(); put(100,0,SWORD,1,77); std::memcpy(comp(T_SEL,P,216).data()+80,&eq,8);
        const auto baseline=g_comps; const auto ids=g_next_pide;
        g_add_fails=fault==0; ge_equip_fail=fault==1; ge_guard=fault==2;
        r=run(KILN_ITEMS_GIVE_EQUIP_TAKE | (fault==3 ? KILN_ITEMS_GIVE_EQUIP_DRY_RUN : 0));
        check(g_comps==baseline && g_next_pide==ids && ge_commits==0 && ge_rollbacks==1 && ge_frees==1 &&
              ((fault==3)==(r.status==KILN_ITEMS_DONE)),
              "give-equip: add/equip/guard refusal or DryRun restores old bytes and creates no orphan");
    }
    reset();
    ge_preflight_fault=true;
    const auto before_preflight_fault=g_comps;
    r=run();
    check(r.status==KILN_ITEMS_UNAVAILABLE && g_comps==before_preflight_fault && ge_rollbacks==0 && ge_frees==0,
          "give-equip: a preflight read fault never rolls back a prior transaction in the reused buffer");
    reset(); ge_invalid_pide=true;
    r=run();
    check(r.status==KILN_ITEMS_UNAVAILABLE && ge_commits==1 && ge_rollbacks==0,
          "give-equip: the invalid item-entity sentinel cannot pass the committed-gear invariant as Done");
    reset(); ge_free_fault=true;
    r=run();
    check(r.status==KILN_ITEMS_UNAVAILABLE && ge_commits==1 && ge_rollbacks==0 && ge_frees==1 && pide_at(100,0)!=0,
          "give-equip: a cleanup fault after commit cannot roll back the item or free arrays twice");
    for (int stage=1; stage<=8; ++stage) {
        reset(); put(100,0,SWORD,1,77); std::memcpy(comp(T_SEL,P,216).data()+80,&eq,8);
        auto& state=comp(T_ITEMSTATE,77,20); std::fill(state.begin(),state.end(),0x59);
        comp(T_OWNER,77,4); comp(T_FUEL,77,24);
        if (stage==2) put(101,3,0,0);
        const auto fault_baseline=g_comps;
        ge_fault=stage;
        r=run(stage==2 ? 0 : stage==8 ? KILN_ITEMS_GIVE_EQUIP_TAKE|KILN_ITEMS_GIVE_EQUIP_DRY_RUN : KILN_ITEMS_GIVE_EQUIP_TAKE);
        if (stage==6 || stage==7) {
            check(r.status==KILN_ITEMS_UNAVAILABLE && ge_commits==1 && ge_rollbacks==0 && ge_frees==1,
                  "give-equip: a commit fault is explicit, never rolled back or committed twice, arrays freed once");
        } else {
            check(r.status==KILN_ITEMS_UNAVAILABLE && g_comps==fault_baseline && ge_commits==0 && ge_rollbacks==1 && ge_frees==1,
                  "give-equip: init/evacuate/take/add/select/rollback faults restore every old byte and free once");
        }
    }
    for (int fault=0; fault<3; ++fault) {
        reset(); put(100,0,SWORD,1,77); std::memcpy(comp(T_SEL,P,216).data()+80,&eq,8);
        const auto before_guard=g_comps; const auto next_id=g_next_pide;
        ge_spill=fault==0; ge_move_new=fault==1; ge_empty_guard=fault==2;
        r=run(KILN_ITEMS_GIVE_EQUIP_TAKE);
        check(r.status==KILN_ITEMS_REFUSED && g_comps==before_guard && g_next_pide==next_id && ge_commits==0 && ge_rollbacks==1 && ge_frees==1,
              "give-equip: spilled creation, a moved final stack and the missing-empty-accessor commit guard all roll back");
    }
    reset(); std::memcpy(comp(T_SEL,P,216).data()+80,&eq,8);
    r=run();
    check(r.status==KILN_ITEMS_DONE && r.to==eq && !r.replaced && ge_commits==1,
          "give-equip: an already selected but empty equipment cell is the final creation cell");
    reset(); std::memcpy(comp(T_SEL,P,216).data()+88,&eq,8);
    r=run();
    check(r.status==KILN_ITEMS_DONE && r.to==KILN_SLOT_ID(100,1),
          "give-equip: a cell reserved by another equipment selection is never reused");
    reset(); const auto before_bad_count=g_comps;
    r=run(0,10,SWORD,2);
    check(r.status==KILN_ITEMS_REFUSED && g_comps==before_bad_count && ge_frees==0,
          "give-equip: more than one gear item is refused before mutation");
    r=run(0,10,0xdeadbeef,1);
    check(r.status==KILN_ITEMS_UNKNOWN_ITEM && g_comps==before_bad_count && ge_frees==0,
          "give-equip: an unknown item is refused before mutation");
    reset(); const auto base=g_comps;
    r=run(0,5); check(r.status==KILN_ITEMS_REFUSED && g_comps==base && ge_frees==0,
          "give-equip: slot type mismatch refused before transaction");
    r=run(0,23); check(r.status==KILN_ITEMS_REFUSED && std::strstr(r.message,"backpack items") && ge_frees==0,
          "give-equip: bag slot refuses clearly before transaction");
    for(int k=0;k<8;++k) put(100,k,WOOD,250);
    const auto full=g_comps; r=run(); check(r.status==KILN_ITEMS_NO_ROOM && g_comps==full && ge_frees==0,
          "give-equip: no empty unselected equipment slot refuses without mutation");
    // #139: production GiveEquip, not a separate destination-policy model. Equipment has free cells first.
    const uint32_t ammo_flags[] = {0,KILN_ITEMS_GIVE_EQUIP_TAKE,KILN_ITEMS_GIVE_EQUIP_DRY_RUN,
                                  KILN_ITEMS_GIVE_EQUIP_TAKE|KILN_ITEMS_GIVE_EQUIP_DRY_RUN};
    auto ammo_reset = [&](uint8_t slot) {
        reset(); set_item(ARROW,99,false,slot_type_of(slot),8);
        std::memcpy(g_item_bytes[ARROW%8],&ARROW,4);
    };
    auto unchanged_refusal = [&](const auto& before, const KilnItemsEquipResult& out, int status, const char* why) {
        check(out.status==status && g_comps==before && !ge_ctors && !ge_commits && !ge_rollbacks && !ge_frees,why);
    };
    for (uint8_t slot=14; slot<=16; ++slot) for (uint32_t flags : ammo_flags) {
        ammo_reset(slot); put(101,0,0,0);
        const auto before_ammo=g_comps; const auto next=g_next_pide;
        const uint64_t cell=KILN_SLOT_ID(101,0);
        r=run(flags,slot,ARROW,50);
        const bool dry=(flags&KILN_ITEMS_GIVE_EQUIP_DRY_RUN)!=0;
        check(r.status==KILN_ITEMS_DONE && r.to==cell && ge_target==cell && !r.pide && !r.replaced &&
              g_next_pide==next && ge_ctors==1 && ge_commits==!dry && ge_rollbacks==dry && ge_frees==1 &&
              (dry ? g_comps==before_ammo : item_at(101,0)==ARROW && count_at(101,0)==50 && page_empty(100) &&
                  rd<uint64_t>(comp(T_SEL,P,216).data(),slot*8)==cell),
              "#139 zero ammo selection: exact Generic stack selected in place, never Equipment, Take/Backpack/DryRun");
        ammo_reset(slot); put(101,0,0,0);
        std::memcpy(comp(T_SEL,P,216).data()+slot*8,&cell,8);
        const auto before_selected=g_comps;
        r=run(flags,slot,ARROW,50);
        check(r.status==KILN_ITEMS_DONE && r.to==cell && !r.replaced && !r.replaced_to &&
              (dry ? g_comps==before_selected : count_at(101,0)==50 && page_empty(100)),
              "#139 selected empty Generic cell: reuse exactly that cell without an evacuation slot");
    }
    // The synthetic vanilla route for an existing ammo stack and the new zero-selection route select the same cell.
    ammo_reset(15); put(101,0,0,0); r=run(0,15,ARROW,50);
    const auto ammo_route=g_comps;
    ammo_reset(15); put(101,0,ARROW,50);
    ge_ctor(vanilla_tx); ge_equip(&vanilla_out,vanilla_tx,KILN_SLOT_ID(101,0),15); ge_commit(vanilla_tx);
    check(vanilla_out.error==0 && g_comps==ammo_route,
          "#139 ammo route matches fixture vanilla in-place selection (not live persistence proof)");
    for (uint8_t slot=14; slot<=16; ++slot) for (uint32_t flags : ammo_flags) {
        for (int bad=0; bad<8; ++bad) {
            ammo_reset(slot);
            if (bad==1) g_comps.erase({T_INV,101});
            if (bad==2) g_comps[{T_INV,101}].resize(95);
            if (bad==3) comp(T_SETUP,P,84)[0x41]=kLinkEquipment;
            if (bad==4) { put(101,0,0,0); std::memcpy(comp(T_SEL,P,216).data()+0xa0,&A2,4); }
            if (bad==5) { put(101,0,0,0); const uint64_t reserved=KILN_SLOT_ID(101,0);
                std::memcpy(comp(T_SEL,P,216).data()+88,&reserved,8); }
            if (bad==6) { const uint32_t zero=0; std::memcpy(comp(T_SETUP,P,84).data()+4,&zero,4); }
            if (bad==7) comp(T_SETUP,P,84)[0x41]=kLinkCurrency;
            const auto before_invalid=g_comps;
            r=run(flags,slot,ARROW,50);
            unchanged_refusal(before_invalid,r,KILN_ITEMS_NO_ROOM,
                "#139 full/missing/short/non-Generic/action-bar/reserved/absent Generic destination refuses before transaction");
        }
        for (int bad=0; bad<8; ++bad) {
            ammo_reset(slot); put(101,0,0,0);
            const uint64_t cell=(bad==0 || bad==6) ? KILN_SLOT_ID(100,0) : bad==1 ? KILN_SLOT_ID(B,0) :
                                bad==2 ? KILN_SLOT_ID(101,8) : KILN_SLOT_ID(101,0);
            if (bad==1) make_setup(B,{B}); // valid Generic elsewhere is not owned by this player
            if (bad==3) g_comps.erase({T_INV,101});
            if (bad==4) std::memcpy(comp(T_SEL,P,216).data()+0xa0,&A2,4);
            if (bad==5) std::memcpy(comp(T_SEL,P,216).data()+88,&cell,8);
            if (bad==6) put(100,0,ARROW,20);
            if (bad==7) g_comps[{T_INV,101}].resize(95);
            std::memcpy(comp(T_SEL,P,216).data()+slot*8,&cell,8);
            const auto before_invalid=g_comps;
            r=run(flags,slot,ARROW,50);
            unchanged_refusal(before_invalid,r,KILN_ITEMS_SLOT_CHANGED,
                "#139 invalid/non-Generic/foreign/action-bar/shared selected ammo cell refuses, never relocates or mints");
        }
    }
    // A reachable Generic cell is not proof that its occupied contents are still the selected ammo.
    // Reject stale references before Backpack can move, or Take can destroy, an unrelated stack.
    constexpr uint32_t OTHER_AMMO=12;
    for (uint8_t slot=14; slot<=16; ++slot) for (uint32_t flags : ammo_flags) {
        for (int bad=0; bad<5; ++bad) {
            ammo_reset(slot);
            set_item(WOOD,250,false,0,9);
            set_item(OTHER_AMMO,99,bad==4,
                     slot_type_of(bad==2 ? (slot==16 ? 14 : slot+1) : slot),bad==3 ? 9 : 8);
            const uint32_t previous=bad==0 ? WOOD : bad==1 ? 0xfedcba98u : OTHER_AMMO;
            const uint64_t cell=KILN_SLOT_ID(101,0);
            put(101,0,previous,bad==4 ? 1 : 20); put(101,3,0,0);
            std::memcpy(comp(T_SEL,P,216).data()+slot*8,&cell,8);
            const auto before_stale=g_comps;
            r=run(flags,slot,ARROW,50);
            char text[160];
            std::snprintf(text,sizeof text,
                "#139 stale selected Generic ammo (slot=%u flags=0x%x case=%d) refuses before transaction",slot,flags,bad);
            unchanged_refusal(before_stale,r,KILN_ITEMS_SLOT_CHANGED,text);
        }
        ammo_reset(slot); set_item(OTHER_AMMO,99,false,slot_type_of(slot),8);
        const uint64_t cell=KILN_SLOT_ID(101,0), spare=KILN_SLOT_ID(101,3);
        put(101,0,OTHER_AMMO,20); put(101,3,0,0);
        std::memcpy(comp(T_SEL,P,216).data()+slot*8,&cell,8);
        const auto before_other=g_comps;
        r=run(flags,slot,ARROW,50);
        const bool dry=(flags&KILN_ITEMS_GIVE_EQUIP_DRY_RUN)!=0, take=(flags&KILN_ITEMS_GIVE_EQUIP_TAKE)!=0;
        check(r.status==KILN_ITEMS_DONE && r.to==cell && r.replaced==OTHER_AMMO && r.reserved[0]==20 &&
              r.replaced_to==(take ? 0 : spare) && !r.pide && ge_commits==!dry && ge_rollbacks==dry &&
              (dry ? g_comps==before_other : item_at(101,0)==ARROW && count_at(101,0)==50 &&
                  (take ? count_at(101,3)==0 : item_at(101,3)==OTHER_AMMO && count_at(101,3)==20)),
              "#139 a different valid spell/arrow/bait of the matching type still supports Backpack/Take/DryRun");
    }
    // A Virtual link is another setup, not an Inventory page. Require a sized, initialized setup and real Inventory.
    for (int bad=0; bad<5; ++bad) {
        ammo_reset(15);
        make_setup_cats(P,{{100,2},{QBAG,5}},1);
        make_setup_cats(QBAG,{{QBP1,4}},0);
        if (bad==1) g_comps.erase({T_SETUP,QBAG});
        if (bad==2) g_comps[{T_SETUP,QBAG}].resize(80);
        if (bad==3) comp(T_SETUP,QBAG,84)[0x53]=0;
        if (bad==4) g_comps.erase({T_INV,QBP1});
        const auto before_nested=g_comps;
        r=run(0,15,ARROW,50);
        if (!bad) check(r.status==KILN_ITEMS_DONE && r.to==KILN_SLOT_ID(QBP1,0) && count_at(QBP1,0)==50 && page_empty(100),
                       "#139 verified Generic pages behind a Virtual backpack link are eligible");
        else unchanged_refusal(before_nested,r,KILN_ITEMS_NO_ROOM,
                       "#139 unverified Virtual setup or Inventory cannot supply an ammo destination");
    }
    for (int bad=0; bad<3; ++bad) {
        ammo_reset(15); put(101,0,0,0);
        if (bad==0) g_item_bytes[ARROW%8][0xCC]=9;
        if (bad==1) g_item_bytes[ARROW%8][E.item_flags]=4;
        if (bad==2) g_item_bytes[ARROW%8][0x104]=6;
        const auto before_type=g_comps; r=run(0,15,ARROW,50);
        unchanged_refusal(before_type,r,KILN_ITEMS_REFUSED,
                          "#139 ammo requires matching physical type and Ammunition category, no own inventory or material");
    }
    eternal_ammo_tests(run, reset, unchanged_refusal);
    // Free evacuation cells must also be real Generic, not action bars or another equipment reference.
    for (bool take : {false,true}) {
        ammo_reset(15); const uint64_t cell=KILN_SLOT_ID(101,0), reserved=KILN_SLOT_ID(101,3);
        put(101,0,ARROW,20); put(101,3,0,0);
        std::memcpy(comp(T_SEL,P,216).data()+15*8,&cell,8);
        std::memcpy(comp(T_SEL,P,216).data()+88,&reserved,8);
        const auto before_reserved=g_comps;
        r=run(take ? KILN_ITEMS_GIVE_EQUIP_TAKE : 0,15,ARROW,50);
        if (take) check(r.status==KILN_ITEMS_DONE && r.to==cell && !r.replaced_to && r.reserved[0]==20 && count_at(101,0)==50,
                        "#139 selected occupied Generic ammo: Take needs no spare backpack cell");
        else unchanged_refusal(before_reserved,r,KILN_ITEMS_NO_ROOM,
                        "#139 Backpack cannot evacuate old ammo into a cell another equipment selection reserves");
    }
    for (bool occupied : {false,true}) for (bool take : {false,true}) for (int fault=0; fault<7; ++fault) {
        ammo_reset(15); put(101,0,occupied ? ARROW : 0,occupied ? 20 : 0); put(101,3,0,0);
        const uint64_t cell=KILN_SLOT_ID(101,0);
        if (occupied) std::memcpy(comp(T_SEL,P,216).data()+15*8,&cell,8);
        const auto before_fault=g_comps; const auto next=g_next_pide;
        g_add_fails=fault==0; ge_equip_fail=fault==1; ge_spill=fault==2;
        ge_guard=fault==3; ge_empty_guard=fault==4; ge_move_new=fault==5 && occupied;
        ge_free_fault=fault==6;
        if (fault==5 && !occupied) ge_fault=5;
        r=run(take ? KILN_ITEMS_GIVE_EQUIP_TAKE : 0,15,ARROW,50);
        if (fault==6) check(r.status==KILN_ITEMS_UNAVAILABLE && ge_commits==1 && !ge_rollbacks && ge_frees==1 &&
                            count_at(101,0)==50 && g_next_pide==next,
                            "#139 ammo cleanup fault after commit never rolls back or creates an instance");
        else check(r.status==(fault==5 && !occupied ? KILN_ITEMS_UNAVAILABLE : KILN_ITEMS_REFUSED) &&
                   g_comps==before_fault && g_next_pide==next && !ge_commits && ge_rollbacks==1 && ge_frees==1,
                   "#139 zero/occupied ammo add/select/spill/guard/movement failure restores bytes, once, with no partial stack");
    }
    // Regular equipment and vanity still use their own categories, even with free Generic cells.
    reset(); put(101,0,0,0); set_item(SWORD,1,true,13,0); const uint32_t sword=SWORD;
    std::memcpy(g_item_bytes[SWORD%8],&sword,4); comp(T_SETUP,P,84)[0x40]=kLinkCustomization;
    std::memset(comp(T_SEL,P,216).data(),0,8);
    r=run(0,0,SWORD,1);
    check(r.status==KILN_ITEMS_DONE && r.to==KILN_SLOT_ID(100,0) && r.pide && !count_at(101,0),
          "#139 vanity still creates its instance in Customization, not Generic");
    for (uint8_t slot=14; slot<=16; ++slot) for (uint32_t flags : ammo_flags) {
        reset(); set_item(ARROW,99,false,slot_type_of(slot),8);
        const uint64_t selected=KILN_SLOT_ID(101,0);
        put(101,0,ARROW,20); put(101,3,0,0);
        std::memcpy(comp(T_SEL,P,216).data()+slot*8,&selected,8);
        const auto before_stack=g_comps;
        r=run(flags,slot,ARROW,50);
        check(r.status==KILN_ITEMS_DONE && r.to==selected && r.reserved[0]==20 && !r.pide &&
              ((flags&KILN_ITEMS_GIVE_EQUIP_DRY_RUN) ? g_comps==before_stack : count_at(101,0)==50) &&
              ((flags&KILN_ITEMS_GIVE_EQUIP_TAKE) ? !r.replaced_to : r.replaced_to==KILN_SLOT_ID(101,3)) &&
              ((flags&KILN_ITEMS_GIVE_EQUIP_DRY_RUN) || (flags&KILN_ITEMS_GIVE_EQUIP_TAKE) ||
                  (item_at(101,3)==ARROW && count_at(101,3)==20)) && page_empty(100),
              "give-equip: worn Generic-cell arrows/spells/bait support Backpack, Take and nonmutating DryRun with exact old count");
    }
}

Result12* __fastcall padded_storage_add(Result12* out,void*,uint32_t,uint64_t,uint32_t item,uint32_t count,OptU32*,OptU8*,OptF32*) {
    *out={};push_op(0,KILN_SLOT_ID(B2,1),item,static_cast<uint16_t>(count),0);
    put(B2,1,item,count_at(B2,1)+count);return out;
}
void storage_guard_test() {
    set_tx_ctor(&fake_tx_ctor);set_tx_init(&fake_tx_init);set_commit(&fake_tx_noop);set_rollback(&fake_tx_rollback);set_free_arrays(&fake_tx_noop);
    static const StorageGuards guards{
        +[](uint32_t e){return e==B||e==B2;}, +[](uint32_t e){return e==B;},
        +[](uint32_t e,uint32_t item,bool,uint64_t slot){if(e!=B&&e!=B2)return true;if(item!=IRON)return false;if(!slot)return true;uint32_t page=KILN_SLOT_INVENTORY(slot);return(page==B||page==B2)&&((page==B2?8u:0u)+KILN_SLOT_INDEX(slot)<9);},
        +[](uint32_t e,uint32_t actor){return e!=B||actor==1;}};
    storage_guards.store(&guards);
    for(uint32_t kind:{uint32_t(KILN_MOVE_STACK),uint32_t(KILN_MOVE_QUICK_STACK),uint32_t(KILN_MOVE_ALL)}) {
        reset_world();put(A,0,WOOD,9);FakeTx tx;Access access;access_from_tx(&tx,&access);
        MoveJob job;job.r.size=sizeof job.r;job.r.kind=kind;job.r.from=A;job.r.to=B;job.r.slot=kind==KILN_MOVE_STACK?KILN_SLOT_ID(A,0):0;
        KilnItemsMoveResult result{};unsigned long code=0;const auto before=g_comps;
        check(run_move(access,job,reinterpret_cast<uint8_t*>(&tx),&result,&code)&&result.status==KILN_ITEMS_FILTERED&&g_comps==before,
              "storage: filtered stack, quick stack and move all refuse without mutation");
    }
    for (bool merging : {false,true}) {
        reset_world();put(A,0,IRON,9);if(merging)put(B2,1,IRON,3);FakeTx tx;Access access;access_from_tx(&tx,&access);
        MoveJob job;job.r.size=sizeof job.r;job.r.kind=KILN_MOVE_STACK;job.r.from=A;job.r.to=B;job.r.slot=KILN_SLOT_ID(A,0);job.r.to_slot=KILN_SLOT_ID(B2,1);
        KilnItemsMoveResult result{};unsigned long code=0;const auto before=g_comps;
        check(run_move(access,job,reinterpret_cast<uint8_t*>(&tx),&result,&code)&&result.status==KILN_ITEMS_FILTERED&&g_comps==before,
              merging?"storage: merge refuses padded logical cell 9":"storage: Move refuses padded logical cell 9");
    }
    for(bool automatic:{false,true}) {
        reset_world();put(B2,1,IRON,3);FakeTx tx;Access access;access_from_tx(&tx,&access);E.tx_ops=0x100;set_add_items(&padded_storage_add);g_ops.clear();g_oplist=reinterpret_cast<OpList*>(reinterpret_cast<uint8_t*>(&tx)+E.tx_ops);*g_oplist={};
        Job job;job.r.size=sizeof job.r;job.r.entity=B;job.r.item=IRON;job.r.count=5;job.r.slot=automatic?0:KILN_SLOT_ID(B2,1);KilnItemsResult result{};unsigned long code=0;const auto before=g_comps;
        check(run_job(access,job,reinterpret_cast<uint8_t*>(&tx),&result,&code)&&result.status==KILN_ITEMS_FILTERED&&g_comps==before,
              automatic?"storage: automatic Give top-up rolls back padded cell 9":"storage: Give refuses padded logical cell 9");
    }
    reset_world();put(A,0,IRON,5);for(unsigned i=0;i<8;++i)put(B,i,IRON,100);put(B2,0,IRON,100);put(B2,1,IRON,3);
    {FakeTx tx;Access access;access_from_tx(&tx,&access);MoveJob job;job.r.size=sizeof job.r;job.r.kind=KILN_MOVE_QUICK_STACK;job.r.from=A;job.r.to=B;KilnItemsMoveResult result{};unsigned long code=0;const auto before=g_comps;
    check(run_move(access,job,reinterpret_cast<uint8_t*>(&tx),&result,&code)&&result.status==KILN_ITEMS_FILTERED&&g_comps==before,"storage: bulk merge rolls back padded cell 9");}
    set_get_component(+[](PtrSize*out,uintptr_t,uint32_t hash,uint32_t entity)->PtrSize*{auto it=g_comps.find({hash==kHashInventorySetup?T_SETUP:T_INV,entity});*out=it==g_comps.end()?PtrSize{}:PtrSize{it->second.data(),it->second.size()};return out;});
    bool matched=true;unsigned long code=0;
    check(inventory_matches(0,B,0,&matched,&code)&&!matched,"storage: default inventory scan excludes holders");
    check(inventory_matches(0,B,KILN_ITEMS_FIND_CONTAINERS,&matched,&code)&&!matched,"storage: Containers excludes holders");
    check(inventory_matches(0,B,KILN_ITEMS_FIND_PLAYER_STORAGE,&matched,&code)&&matched,"storage: explicit player-storage scan includes holders");
    storage_guards.store(nullptr);
}

void chest_move_test() {
    const auto saved = E;
    E.sets_ok = false; // receiving an item must still detect a commit that rolls itself back
    E.commit_guards_ok = true;
    E.tx_guard_flags = 0x170; E.tx_empty_state = 0xa0; E.tx_touched_count = 0x178;
    set_tx_ctor(&fake_tx_ctor);
    set_tx_init(+[](void*, const void*) { chest_open = true; });
    set_commit(+[](void*) { ++chest_commits; });
    set_rollback(&fake_tx_rollback);
    set_free_arrays(+[](void*) { chest_open = false; });
    set_slot_transfer_amount(nullptr);
    E.instances_ok = true;
    stamps().reset();
    FakeTx tx;
    Access a;
    check(access_from_tx(&tx, &a), "chest: usable transaction");
    constexpr uint32_t chest = 2100, page = 2101;
    constexpr uint64_t life = 0x4000000700000003ull;
    MoveJob job{};
    auto prepare = [&] {
        reset_world();
        make_setup(chest, {page});
        comp(T_SETUP, P, kSetupSize)[kSetupFlags] = 1;
        put(page, 0, WOOD, 7);
        chest_life = life;
        chest_right = chest_online = true;
        chest_commits = chest_reads = 0;
        job = {};
        job.r.kind = KILN_MOVE_STACK;
        job.r.flags = KILN_ITEMS_MOVE_CHECKED | KILN_ITEMS_MOVE_CHEST;
        job.r.from = chest;
        job.r.to = P;
        job.r.slot = KILN_SLOT_ID(page, 0);
        job.r.to_slot = KILN_SLOT_ID(P, 5);
        job.r.count = 1;
        job.source = {WOOD, 7, 0, 0};
        job.chest = {P, 64, 20, life};
    };
    auto run = [&] {
        unsigned long code = 0;
        KilnItemsMoveResult r{};
        check(run_move(a, job, reinterpret_cast<uint8_t*>(&tx), &r, &code) && !chest_open, "chest: transaction closed");
        return r;
    };
    auto refused = [&](int status, const char* reason) {
        const auto before = g_comps;
        const auto commits = chest_commits;
        const auto r = run();
        check(r.status == status && r.message[0] && !r.done && !r.change_count && before == g_comps &&
              commits == chest_commits, reason);
    };
    prepare(); E.commit_guards_ok = false;
    refused(KILN_ITEMS_UNAVAILABLE, "chest: without the game's commit checks nothing starts");
    E.commit_guards_ok = true;
    prepare(); chest_right = false;
    refused(KILN_ITEMS_REFUSED, "chest: right revoked with both slots unchanged");
    prepare(); ++chest_life;
    refused(KILN_ITEMS_SLOT_CHANGED, "chest: same id and contents, different life");
    prepare(); chest_online = false;
    refused(KILN_ITEMS_REFUSED, "chest: player gone");
    prepare(); ++job.chest.joined_step;
    refused(KILN_ITEMS_REFUSED, "chest: player id reused");
    prepare(); chest_life = 0;
    refused(KILN_ITEMS_UNAVAILABLE, "chest: world stopped or ledger busy");
    prepare(); put(P, 5, WOOD, 250); job.destination = {WOOD, 250, 0, 0};
    refused(KILN_ITEMS_NO_ROOM, "chest: full target never spills into another slot");
    prepare(); put(P, 5, IRON, 1);
    refused(KILN_ITEMS_SLOT_CHANGED, "chest: empty target filled since the read");
    prepare(); put(page, 0, WOOD, 6);
    refused(KILN_ITEMS_SLOT_CHANGED, "chest: another request took one");
    prepare(); comp(T_SETUP, chest, kSetupSize)[kSetupFlags] = 2;
    refused(KILN_ITEMS_REFUSED, "chest: an NPC is no container");
    prepare(); make_setup(chest, {page, P});
    refused(KILN_ITEMS_REFUSED, "chest: a page shared by both owners is ambiguous");
    prepare(); g_comps.erase({T_INV, P});
    refused(KILN_ITEMS_UNAVAILABLE, "chest: an unreadable target page is not an empty one");
    prepare(); g_comps.erase({T_SEL, P});
    refused(KILN_ITEMS_UNAVAILABLE, "chest: unreadable player selection");
    prepare();
    set_slot_transfer(+[](Result12* r, void* t, uint64_t dst, uint64_t src, int mode) {
        fake_transfer(r, t, dst, src, mode);
        put(P, 6, WOOD, 1);
        return r;
    });
    refused(KILN_ITEMS_REFUSED, "chest: an extra copy elsewhere rolls the entire move back");
    prepare();
    set_slot_transfer(+[](Result12* r, void* t, uint64_t dst, uint64_t src, int mode) {
        fake_transfer(r, t, dst, src, mode);
        static_cast<uint8_t*>(t)[E.tx_guard_flags] |= 0x40;
        return r;
    });
    refused(KILN_ITEMS_REFUSED, "chest: a rollback flagged after transfer cannot report success");
    prepare();
    set_slot_transfer(+[](Result12* r, void* t, uint64_t dst, uint64_t src, int mode) {
        fake_transfer(r, t, dst, src, mode);
        static_cast<FakeTx*>(t)->words[E.tx_empty_state / 8] = nullptr;
        static_cast<uint8_t*>(t)[E.tx_touched_count] = 1;
        return r;
    });
    refused(KILN_ITEMS_REFUSED, "chest: a touched inventory without empty state cannot commit");
    prepare();
    set_slot_transfer(+[](Result12* r, void* t, uint64_t dst, uint64_t src, int mode) {
        fake_transfer(r, t, dst, src, mode);
        put(P, 5, 0, 0);
        return r;
    });
    refused(KILN_ITEMS_REFUSED, "chest: a missing gain rolls back the loss");
    prepare();
    set_slot_transfer(+[](Result12* r, void* t, uint64_t, uint64_t src, int mode) {
        return fake_transfer(r, t, KILN_SLOT_ID(P, 6), src, mode);
    });
    refused(KILN_ITEMS_REFUSED, "chest: a correct amount in the wrong slot rolls back");
    prepare();
    set_slot_transfer(+[](Result12* r, void* t, uint64_t dst, uint64_t src, int mode) {
        fake_transfer(r, t, dst, src, mode);
        g_fault_inventory_once = P; // the post-transfer read faults after both slots have changed
        return r;
    });
    {
        const auto before = g_comps;
        KilnItemsMoveResult result{};
        unsigned long code = 0;
        check(!run_move(a, job, reinterpret_cast<uint8_t*>(&tx), &result, &code) && code &&
              !chest_open && !chest_commits && !g_fault_inventory_once && g_comps == before,
              "chest: an exception before commit rolls back both sides and closes the transaction");
    }
    set_slot_transfer(&fake_transfer);
    prepare(); set_commit(nullptr);
    refused(KILN_ITEMS_UNAVAILABLE, "chest: the game could not start commit, both sides roll back");
    set_commit(+[](void*) { ++chest_commits; });
    prepare();
    set_slot_transfer_amount(&fake_amount);
    g_amount_eats = 1;
    refused(KILN_ITEMS_REFUSED, "chest: game took one and refused the put, no item lost");
    g_amount_eats = 0;
    prepare(); put(P, 5, WOOD, 2); job.destination = {WOOD, 2, 0, 0};
    const auto calls = g_amount_calls;
    auto merged = run();
    check(merged.status == KILN_ITEMS_DONE && merged.done == 1 && chest_commits == 1 && g_amount_calls == calls + 1 &&
          count_at(page, 0) == 6 && count_at(P, 5) == 3, "chest: merge takes and adds exactly one");
    set_slot_transfer_amount(nullptr);
    prepare();
    auto r = run();
    check(r.status == KILN_ITEMS_DONE && r.done == 1 && r.change_count == 1 && chest_commits == 1 && chest_reads > 0 &&
          count_at(page, 0) == 6 && count_at(P, 5) == 1, "chest: one from a stack, checked inside the transaction");
    refused(KILN_ITEMS_SLOT_CHANGED, "chest: duplicate request cannot commit twice");
    prepare(); put(page, 0, 0, 0); put(P, 5, SWORD, 1, 3077);
    std::swap(job.r.from, job.r.to); std::swap(job.r.slot, job.r.to_slot);
    job.source = {SWORD, 1, 3077, stamp_for(3077, SWORD)};
    chest_right = false;
    refused(KILN_ITEMS_REFUSED, "chest: deposit also needs the right");
    chest_right = true;
    ++job.source.stamp;
    refused(KILN_ITEMS_SLOT_CHANGED, "chest: another piece of gear with the same id");
    --job.source.stamp;
    r = run();
    check(r.status == KILN_ITEMS_DONE && r.done == 1 && chest_commits == 1 && !item_at(P, 5) &&
          pide_at(page, 0) == 3077 && r.changes[0].reserved == job.source.stamp, "chest: deposit keeps the exact gear");
    job.r.flags = KILN_ITEMS_MOVE_CHECKED;
    chest_reads = 0;
    (void)run();
    check(!chest_reads, "chest: released moves never consult the new checks");
    E = saved;
}

void checked_move_test() {
    set_tx_ctor(&fake_tx_ctor);
    set_tx_init(&fake_tx_init);
    set_commit(&fake_tx_noop);
    set_rollback(&fake_tx_rollback);
    set_free_arrays(&fake_tx_noop);
    E.instances_ok = true;
    stamps().reset();
    reset_world();
    FakeTx tx;
    Access a;
    check(access_from_tx(&tx, &a), "checked moves: usable transaction");
    MoveJob job{};
    job.r.kind = KILN_MOVE_STACK;
    job.r.flags = KILN_ITEMS_MOVE_CHECKED;
    job.r.from = A;
    job.r.to = B;
    job.r.slot = KILN_SLOT_ID(A, 0);
    job.r.to_slot = KILN_SLOT_ID(B, 5);
    job.r.count = 2;
    job.source = {WOOD, 7, 0, 0};
    auto run = [&] {
        unsigned long code = 0;
        KilnItemsMoveResult result{};
        check(run_move(a, job, reinterpret_cast<uint8_t*>(&tx), &result, &code),
              "checked moves: simulation returned");
        return result;
    };
    auto refused = [&](int status, const char* reason) {
        const auto before = g_comps;
        const auto r = run();
        check(r.status == status && r.done == 0 && before == g_comps, reason);
    };

    put(A, 0, IRON, 7);
    refused(KILN_ITEMS_SLOT_CHANGED, "checked moves: replacing selected type leaves both owners untouched");
    put(A, 0, WOOD, 6);
    refused(KILN_ITEMS_SLOT_CHANGED, "checked moves: changed source count");
    put(A, 0, WOOD, 7);
    put(B, 5, IRON, 7);
    refused(KILN_ITEMS_SLOT_CHANGED, "checked moves: changed destination leaves both owners untouched");
    job.destination = {IRON, 7, 0, 0};
    refused(KILN_ITEMS_NO_ROOM, "checked moves: occupied destination cannot fall back to another free slot");
    put(B, 5, WOOD, 249);
    job.destination = {WOOD, 249, 0, 0};
    // review: a named slot with room for only part of the count is NoRoom, as an occupied or a full one, not Refused
    refused(KILN_ITEMS_NO_ROOM, "checked moves: partial destination cannot spill into another slot (NoRoom, rolled back)");
    put(B, 5, WOOD, 250);
    job.destination = {WOOD, 250, 0, 0};
    refused(KILN_ITEMS_NO_ROOM, "checked moves: a full destination is NoRoom and nothing spills");
    put(B, 5, IRON, 248);
    job.destination = {WOOD, 248, 0, 0};
    refused(KILN_ITEMS_SLOT_CHANGED, "checked moves: a destination witness of another item (same count) is SlotChanged");
    put(B, 5, WOOD, 248);
    job.destination = {WOOD, 248, 0, 0};
    job.r.flags = KILN_ITEMS_MOVE_CHECKED | KILN_ITEMS_MOVE_DRY_RUN;
    {
        const auto before = g_comps;
        const auto r = run();
        check(r.status == KILN_ITEMS_DONE && r.done == 2 && before == g_comps,
              "checked moves: a dry run says what would move and changes nothing");
    }
    job.r.flags = KILN_ITEMS_MOVE_CHECKED;
    auto result = run();
    check(result.status == KILN_ITEMS_DONE && result.done == 2 && count_at(B, 5) == 250 && count_at(A, 0) == 5,
          "checked moves: requested amount merges at exactly the chosen slot");
    // the same request again (a duplicate queued behind the first): the source no longer holds what it witnessed
    refused(KILN_ITEMS_SLOT_CHANGED, "checked moves: a duplicate request commits once, the second is SlotChanged");

    // no destination named: the source is checked, Kiln chooses where it goes, and a part may move
    reset_world();
    put(A, 0, WOOD, 7);
    put(B, 0, IRON, 1);
    job.source = {WOOD, 7, 0, 0};
    job.destination = {};
    job.r.to_slot = 0;
    job.r.count = 3;
    result = run();
    check(result.status == KILN_ITEMS_DONE && result.done == 3 && count_at(A, 0) == 4 && total(WOOD, {B, B2}) == 3 &&
          item_at(B, 0) == IRON && result.changes[0].from_slot == KILN_SLOT_ID(A, 0),
          "checked moves: without a destination Kiln chooses the slot; only the checked source gives");
    job.r.to_slot = KILN_SLOT_ID(B, 5);

    reset_world();
    put(A, 0, SWORD, 1, 3077);
    job.source = {SWORD, 1, 3078, stamp_for(3078, SWORD)};
    job.destination = {};
    job.r.count = 1;
    refused(KILN_ITEMS_SLOT_CHANGED, "checked moves: same type, different gear entity");
    const uint32_t stamp = stamp_for(3077, SWORD);
    job.source = {SWORD, 1, 3077, stamp + 1};
    refused(KILN_ITEMS_SLOT_CHANGED, "checked moves: same gear entity id with a different generation");
    job.source.stamp = stamp;
    result = run();
    check(result.status == KILN_ITEMS_DONE && result.done == 1 && pide_at(B, 5) == 3077 &&
          result.changes[0].reserved == stamp,
          "checked moves: exact gear entity and stamp arrive at the specified slot");
    refused(KILN_ITEMS_SLOT_CHANGED, "checked moves: the same gear request again finds the slot empty (once only)");

    // gear onto a named slot that holds something: it never merges or swaps
    reset_world();
    put(A, 0, SWORD, 1, 3077);
    put(B, 5, IRON, 1);
    job.destination = {IRON, 1, 0, 0};
    refused(KILN_ITEMS_NO_ROOM, "checked moves: gear onto an occupied named slot is NoRoom and stays where it was");
    check(pide_at(A, 0) == 3077 && item_at(B, 5) == IRON, "checked moves: the sword and the iron are where they were");
}

// ---------------------------------------------------------------------------------- moves within one owner ----
// KILN_ITEMS_MOVE_WITHIN (since 0.2.0-dev.32.11, slotmove_logic.h): the engine against the fake world, with a slot transfer
// that does what the game's does (docs/re/items.md section 26, server 26430253 0x1b4550): the same item and item entity
// merge up to the max stack (an item with HasPIDE has no room); otherwise part of a stack onto an occupied cell is error
// 0x15, and the whole stack (mode 0) or anything into an empty cell moves, swapping with what the destination held.
uint32_t g_game_calls = 0;
Result12* __fastcall fake_game_transfer(Result12* out, void* tx, uint64_t dst, uint64_t src, int32_t mode) {
    std::memset(out, 0, 12);
    ++g_game_calls;
    if (dst == src) return out;
    if (!push_pair(tx)) return out->error = 0x27, out;
    uint8_t* d = stack(KILN_SLOT_INVENTORY(dst), KILN_SLOT_INDEX(dst));
    uint8_t* s = stack(KILN_SLOT_INVENTORY(src), KILN_SLOT_INDEX(src));
    uint32_t si, sc, sp, di, dc, dp;
    std::memcpy(&si, s, 4), std::memcpy(&sc, s + 4, 4), std::memcpy(&sp, s + 8, 4);
    std::memcpy(&di, d, 4), std::memcpy(&dc, d + 4, 4), std::memcpy(&dp, d + 8, 4);
    const bool s_empty = si == 0 || sc == 0, d_empty = di == 0 || dc == 0;
    auto max_of = [](uint32_t item) { return static_cast<uint32_t>(*reinterpret_cast<uint16_t*>(g_item_bytes[item % 8] + 0x14)); };
    auto has_pide = [](uint32_t item) { return (*reinterpret_cast<uint32_t*>(g_item_bytes[item % 8] + 0x5d8) & 2u) != 0; };
    auto write = [](uint8_t* c, uint32_t item, uint32_t count, uint32_t pide) {
        if (count == 0) item = pide = 0;
        std::memcpy(c, &item, 4), std::memcpy(c + 4, &count, 4), std::memcpy(c + 8, &pide, 4);
    };
    if (si == di && sp == dp) {  // the merge path
        if (s_empty) return out->error = 0x15, out;
        const uint32_t room = has_pide(di) ? 0 : (max_of(di) > dc ? max_of(di) - dc : 0);
        uint32_t n = std::min(sp ? 1u : sc, room);
        if (mode == 1) n = std::min(n, sc / 2);
        if (mode == 2) n = std::min(n, 1u);
        if (n == 0) return pop_pair(tx), out;
        write(d, di, dc + n, dp);
        write(s, si, sc - n, sp);
        out->value = n;
        return out;
    }
    if (mode != 0 && !s_empty && !d_empty) return out->error = 0x15, out;
    uint32_t take = s_empty ? 0 : sp ? 1 : sc;
    if (mode == 1) take = sc / 2;
    if (mode == 2) take = std::min(take, 1u);
    if (take == 0) return d_empty ? out : (out->error = 0x15, out);
    const bool emptied = take == sc;
    write(s, si, sc - take, sp);  // queued before the destination is looked at: an error after this leaves it taken
    if (d_empty) {
        write(d, si, take, sp);
        out->value = take;
        return out;
    }
    if (!emptied) return out->error = 0x15, out;
    write(s, di, dc, dp);
    write(d, si, take, sp);
    out->value = take + dc;
    return out;
}
// games that do something else (the after-check must roll each back)
uint32_t g_fail_on_call = 0;
Result12* __fastcall fake_game_transfer_fails(Result12* out, void* tx, uint64_t dst, uint64_t src, int32_t mode) {
    if (g_game_calls + 1 == g_fail_on_call) {  // the call that fails has already moved its item
        fake_game_transfer(out, tx, dst, src, mode);
        out->error = 0x27;
        return out;
    }
    return fake_game_transfer(out, tx, dst, src, mode);
}
Result12* __fastcall fake_game_transfer_astray(Result12* out, void* tx, uint64_t, uint64_t src, int32_t mode) {
    return fake_game_transfer(out, tx, KILN_SLOT_ID(A2, 7), src, mode);  // lands in another slot of the owner
}
Result12* __fastcall fake_game_transfer_copies(Result12* out, void*, uint64_t dst, uint64_t src, int32_t) {
    std::memset(out, 0, 12);  // puts the stack into the destination and leaves the source as it was
    std::memcpy(stack(KILN_SLOT_INVENTORY(dst), KILN_SLOT_INDEX(dst)), stack(KILN_SLOT_INVENTORY(src), KILN_SLOT_INDEX(src)), 12);
    out->value = 1;
    return out;
}
Result12* __fastcall fake_game_transfer_remakes(Result12* out, void* tx, uint64_t dst, uint64_t src, int32_t mode) {
    fake_game_transfer(out, tx, dst, src, mode);  // the gear arrives as a new item entity (destroyed and made again)
    uint8_t* d = stack(KILN_SLOT_INVENTORY(dst), KILN_SLOT_INDEX(dst));
    const uint32_t fresh = 9999;
    std::memcpy(d + 8, &fresh, 4);
    return out;
}

void within_move_test() {
    set_tx_ctor(&fake_tx_ctor);
    set_tx_init(&fake_tx_init);
    set_commit(&fake_tx_noop);
    set_rollback(&fake_tx_rollback);
    set_free_arrays(&fake_tx_noop);
    set_slot_transfer(&fake_game_transfer);
    E.instances_ok = true;
    stamps().reset();
    set_item(COIN, 999, false, 0, 11);
    set_item(RING, 1, true, 37, 1);
    FakeTx tx;
    Access a;
    check(access_from_tx(&tx, &a), "within: usable transaction");
    struct Req {
        uint32_t owner;
        uint64_t from, to;
        uint32_t count;
        KilnItemsSlotWitness src, dst;
        uint32_t flags = 0;
    };
    auto witness = [](uint64_t slot) {
        const uint32_t inv = KILN_SLOT_INVENTORY(slot), k = KILN_SLOT_INDEX(slot);
        KilnItemsSlotWitness w{};
        if (count_at(inv, k) == 0) return w;
        w = {item_at(inv, k), count_at(inv, k), pide_at(inv, k), pide_at(inv, k) ? stamp_for(pide_at(inv, k), item_at(inv, k)) : 0u};
        return w;
    };
    MoveJob last{};  // the request the last run() made
    auto run = [&](uint32_t owner, uint64_t from, uint64_t to, uint32_t count, uint32_t flags = 0) {
        MoveJob job{};
        job.r.size = sizeof(KilnItemsMoveRequest);
        job.r.kind = KILN_MOVE_STACK;
        job.r.flags = KILN_ITEMS_MOVE_CHECKED | KILN_ITEMS_MOVE_WITHIN | flags;
        job.r.from = job.r.to = owner;
        job.r.slot = from;
        job.r.to_slot = to;
        job.r.count = count;
        job.source = witness(from);
        job.destination = witness(to);
        KilnItemsMoveResult r{};
        unsigned long code = 0;
        g_game_calls = 0;
        check(run_move(a, job, reinterpret_cast<uint8_t*>(&tx), &r, &code), "within: the move returned");
        last = job;
        return r;
    };
    auto rerun = [&](const MoveJob& job) {
        KilnItemsMoveResult r{};
        unsigned long code = 0;
        g_game_calls = 0;
        run_move(a, job, reinterpret_cast<uint8_t*>(&tx), &r, &code);
        return r;
    };
    auto untouched = [&](uint32_t owner, uint64_t from, uint64_t to, uint32_t count, int status, const char* what, uint32_t flags = 0) {
        const auto before = g_comps;
        const KilnItemsMoveResult r = run(owner, from, to, count, flags);
        check(r.status == status && r.done == 0 && r.change_count == 0 && g_comps == before, what);
        if (r.status != status) std::printf("  (status %d: %s)\n", r.status, r.message);
        return r;
    };
    const uint64_t a0 = KILN_SLOT_ID(A, 0), a1 = KILN_SLOT_ID(A, 1), a2 = KILN_SLOT_ID(A, 2), a3 = KILN_SLOT_ID(A, 3),
                   a4 = KILN_SLOT_ID(A, 4), b20 = KILN_SLOT_ID(A2, 0), b24 = KILN_SLOT_ID(A2, 4);

    // ---- a chest: empty, merge (full room, part of the room, none), swap, part of a stack onto another item ----
    reset_world();
    put(A, 0, WOOD, 10);
    KilnItemsMoveResult r = run(A, a0, a1, 10);
    check(r.status == KILN_ITEMS_DONE && r.done == 10 && r.requested == 10 && r.stacks == 1 && r.change_count == 1 &&
              r.changes[0].from_slot == a0 && r.changes[0].to_slot == a1 && r.changes[0].amount == 10 && r.changes[0].pide == 0 &&
              count_at(A, 0) == 0 && item_at(A, 1) == WOOD && count_at(A, 1) == 10 && g_game_calls == 1,
          "within: a whole stack into an empty slot of the same chest, one call of the game's transfer");
    r = run(A, a1, a0, 3);
    check(r.status == KILN_ITEMS_DONE && r.done == 3 && count_at(A, 1) == 7 && count_at(A, 0) == 3 && g_game_calls == 3,
          "within: 3 of 10 into an empty slot, one item per call");
    reset_world();
    put(A, 0, WOOD, 10);
    put(A, 2, WOOD, 245);
    r = run(A, a0, a2, 10);
    check(r.status == KILN_ITEMS_PARTIAL && r.done == 5 && r.requested == 10 && count_at(A, 2) == 250 && count_at(A, 0) == 5 &&
              r.change_count == 1 && r.changes[0].amount == 5,
          "within: a merge with room for 5 of 10 moves 5, the rest stays (Partial, as the game's drag)");
    untouched(A, a0, a2, 5, KILN_ITEMS_NO_ROOM, "within: onto a full stack of the item: NoRoom, nothing moves");
    put(A, 2, WOOD, 200);
    r = run(A, a0, a2, 4);
    check(r.status == KILN_ITEMS_DONE && r.done == 4 && count_at(A, 2) == 204 && count_at(A, 0) == 1, "within: 4 merged where there is room");
    reset_world();
    put(A, 0, WOOD, 10);
    put(A, 3, IRON, 5);
    r = run(A, a0, a3, 10);
    check(r.status == KILN_ITEMS_DONE && r.done == 10 && r.stacks == 2 && r.change_count == 2 && item_at(A, 0) == IRON &&
              count_at(A, 0) == 5 && item_at(A, 3) == WOOD && count_at(A, 3) == 10 && r.changes[1].from_slot == a3 &&
              r.changes[1].to_slot == a0 && r.changes[1].item == IRON && r.changes[1].amount == 5 && g_game_calls == 1,
          "within: a whole stack onto another item swaps the two (the game's own drag)");
    untouched(A, a0, a3, 2, KILN_ITEMS_NO_ROOM, "within: part of a stack onto another item: NoRoom, nothing moves");
    r = run(A, a3, b24, 10);
    check(r.status == KILN_ITEMS_DONE && item_at(A2, 4) == WOOD && count_at(A2, 4) == 10 && count_at(A, 3) == 0,
          "within: between two pages of one owner");

    // ---- gear: never destroyed, swapped with its item entity, witnessed by its stamp ----
    reset_world();
    put(A, 4, SWORD, 1, 3077);
    put(A2, 0, SWORD, 1, 3078);
    const uint32_t s77 = stamp_for(3077, SWORD), s78 = stamp_for(3078, SWORD);
    r = run(A, a4, b20, 1);
    check(r.status == KILN_ITEMS_DONE && pide_at(A2, 0) == 3077 && pide_at(A, 4) == 3078 && r.change_count == 2 &&
              r.changes[0].pide == 3077 && r.changes[0].reserved == s77 && r.changes[1].pide == 3078 && r.changes[1].reserved == s78 &&
              stamp_for(3077, SWORD) == s77,
          "within: two swords swap, each keeps its item entity and stamp");
    r = run(A, b20, a1, 1);
    check(r.status == KILN_ITEMS_DONE && pide_at(A, 1) == 3077 && count_at(A2, 0) == 0 && r.changes[0].reserved == s77,
          "within: a sword into an empty slot is the same item entity there");
    put(A, 0, IRON, 5);
    r = run(A, a0, a1, 5);
    check(r.status == KILN_ITEMS_DONE && pide_at(A, 0) == 3077 && item_at(A, 1) == IRON, "within: a stack onto gear swaps with it");

    // ---- witnesses: either slot changed since the read; a request sent twice ----
    reset_world();
    put(A, 0, WOOD, 10);
    put(A, 1, IRON, 5);
    run(A, a0, a1, 10);  // ran: the swap
    const MoveJob stale = last;
    const auto before_twice = g_comps;
    check(rerun(stale).status == KILN_ITEMS_SLOT_CHANGED && g_comps == before_twice, "within: the same request again: SlotChanged, it ran once");
    reset_world();
    put(A, 0, WOOD, 10);
    MoveJob j{};
    j.r.size = sizeof(KilnItemsMoveRequest);
    j.r.kind = KILN_MOVE_STACK;
    j.r.flags = KILN_ITEMS_MOVE_CHECKED | KILN_ITEMS_MOVE_WITHIN;
    j.r.from = j.r.to = A;
    j.r.slot = a0;
    j.r.to_slot = a1;
    j.r.count = 10;
    j.source = {WOOD, 10, 0, 0};
    j.destination = {};
    put(A, 1, IRON, 1);  // filled after the read
    auto before = g_comps;
    check(rerun(j).status == KILN_ITEMS_SLOT_CHANGED && g_comps == before, "within: a destination read empty and filled since: SlotChanged");
    put(A, 1, 0, 0);
    put(A, 0, WOOD, 9);
    before = g_comps;
    check(rerun(j).status == KILN_ITEMS_SLOT_CHANGED && g_comps == before, "within: a source whose count changed: SlotChanged");
    reset_world();
    put(A, 0, SWORD, 1, 3077);
    put(A, 1, SWORD, 1, 3078);
    j.source = {SWORD, 1, 3077, s77 + 1};
    j.destination = {SWORD, 1, 3078, s78};
    j.r.count = 1;
    before = g_comps;
    check(rerun(j).status == KILN_ITEMS_SLOT_CHANGED && g_comps == before, "within: the source gear's stamp differs: SlotChanged");
    j.source.stamp = s77;
    j.destination = {SWORD, 1, 3079, stamp_for(3079, SWORD)};
    check(rerun(j).status == KILN_ITEMS_SLOT_CHANGED && g_comps == before, "within: the destination holds other gear now: SlotChanged");
    j.destination = {SWORD, 1, 3078, s78};
    check(rerun(j).status == KILN_ITEMS_DONE && pide_at(A, 1) == 3077, "within: both witnesses hold: the swap runs");

    // A request may carry stamps from before items.instances went off (including stamp exhaustion).
    reset_world();
    put(A, 0, SWORD, 1, 3077);
    j.source = {SWORD, 1, 3077, s77};
    j.destination = {};
    E.instances_ok = false;
    before = g_comps;
    check(rerun(j).status == KILN_ITEMS_UNAVAILABLE && g_comps == before && g_game_calls == 0,
          "within: stamped source gear while item instances are off: Unavailable, no transfer");
    put(A, 0, WOOD, 10);
    put(A, 1, SWORD, 1, 3078);
    j.source = {WOOD, 10, 0, 0};
    j.destination = {SWORD, 1, 3078, s78};
    j.r.count = 10;
    before = g_comps;
    check(rerun(j).status == KILN_ITEMS_UNAVAILABLE && g_comps == before && g_game_calls == 0,
          "within: stamped destination gear while item instances are off: Unavailable, no transfer");
    E.instances_ok = true;

    // ---- dry run, Silent ----
    reset_world();
    put(A, 0, WOOD, 10);
    put(A, 2, WOOD, 245);
    before = g_comps;
    r = run(A, a0, a2, 10, KILN_ITEMS_MOVE_DRY_RUN);
    check(r.status == KILN_ITEMS_PARTIAL && r.done == 5 && g_comps == before, "within: a dry run says what would move and changes nothing");
    const int vanilla = g_vanilla_calls;
    r = run(A, a0, a2, 10, KILN_ITEMS_MOVE_SILENT);
    check(r.status == KILN_ITEMS_PARTIAL && r.done == 5 && count_at(A, 2) == 250 && g_vanilla_calls == vanilla,
          "within: Silent is taken; no quick stack or move all runs");

    // ---- a player (the #109 layout): backpack, worn backpack, action bar, equipment, selected and held cells, currency ----
    reset_world();
    make_player_q(true);
    auto& sel = comp(T_SEL, Q, 216);
    const uint32_t bow_page = QG2, hand_page = QBAR1;
    std::memcpy(sel.data() + 12 * 8, &bow_page, 4);  // equipment entry 12 (the ranged weapon) names QG2:7: selected where it lies
    sel[12 * 8 + 4] = 7;
    std::memcpy(sel.data() + 0xa8, &hand_page, 4);    // the item in hand: QBAR1:0 (empty: bare hands on that cell)
    sel[0xac] = 0;
    put(QG1, 0, WOOD, 10);
    put(QG1, 1, IRON, 5);
    put(QBAR2, 3, IRON, 7);
    put(QG2, 7, SWORD, 1, 3077);
    put(QEQ2, 2, RING, 1, 3100);  // worn (an item entity id kiln.items stamps: 1024 and up)
    put(QCUR, 0, COIN, 100);
    put(QCUS, 0, IRON, 1);
    r = run(Q, KILN_SLOT_ID(QG1, 0), KILN_SLOT_ID(QBP1, 3), 10);
    check(r.status == KILN_ITEMS_DONE && item_at(QBP1, 3) == WOOD && count_at(QG1, 0) == 0, "within: a player: into the worn backpack's page");
    r = run(Q, KILN_SLOT_ID(QBP1, 3), KILN_SLOT_ID(QG1, 1), 10);
    check(r.status == KILN_ITEMS_DONE && item_at(QG1, 1) == WOOD && item_at(QBP1, 3) == IRON, "within: a player: a swap in the backpack");
    untouched(Q, KILN_SLOT_ID(QBAR2, 3), KILN_SLOT_ID(QG1, 2), 7, KILN_ITEMS_REFUSED, "within: the action bar without ActionBar: Refused (source)");
    untouched(Q, KILN_SLOT_ID(QG1, 1), KILN_SLOT_ID(QBAR2, 4), 10, KILN_ITEMS_REFUSED, "within: the action bar without ActionBar: Refused (destination)");
    r = run(Q, KILN_SLOT_ID(QG1, 1), KILN_SLOT_ID(QBAR2, 3), 10, KILN_ITEMS_MOVE_ACTIONBAR);
    check(r.status == KILN_ITEMS_DONE && item_at(QBAR2, 3) == WOOD && item_at(QG1, 1) == IRON && count_at(QG1, 1) == 7,
          "within: with ActionBar the bar and the backpack swap, as in the game's inventory");
    untouched(Q, KILN_SLOT_ID(QEQ2, 2), KILN_SLOT_ID(QG1, 3), 1, KILN_ITEMS_REFUSED, "within: a worn ring is no move (equipment page): Refused",
              KILN_ITEMS_MOVE_ACTIONBAR);
    untouched(Q, KILN_SLOT_ID(QG1, 1), KILN_SLOT_ID(QEQ3, 5), 7, KILN_ITEMS_REFUSED, "within: into an equipment page: Refused");
    untouched(Q, KILN_SLOT_ID(QG2, 7), KILN_SLOT_ID(QG1, 4), 1, KILN_ITEMS_REFUSED, "within: a bow selected where it lies: Refused",
              KILN_ITEMS_MOVE_ACTIONBAR);
    untouched(Q, KILN_SLOT_ID(QG1, 1), KILN_SLOT_ID(QG2, 7), 7, KILN_ITEMS_REFUSED, "within: a swap onto the selected bow: Refused");
    untouched(Q, KILN_SLOT_ID(QG1, 1), KILN_SLOT_ID(QBAR1, 0), 7, KILN_ITEMS_REFUSED, "within: into the cell in hand (empty): Refused",
              KILN_ITEMS_MOVE_ACTIONBAR);
    r = run(Q, KILN_SLOT_ID(QCUR, 0), KILN_SLOT_ID(QCUR, 3), 40);
    check(r.status == KILN_ITEMS_DONE && count_at(QCUR, 3) == 40 && count_at(QCUR, 0) == 60, "within: currency within the currency page");
    untouched(Q, KILN_SLOT_ID(QG1, 1), KILN_SLOT_ID(QCUR, 5), 7, KILN_ITEMS_REFUSED, "within: iron onto a currency page: Refused");
    untouched(Q, KILN_SLOT_ID(QCUS, 0), KILN_SLOT_ID(QG1, 5), 1, KILN_ITEMS_REFUSED, "within: a customization page: Refused");

    // ---- a game that does something else: the after-check (or the error) rolls the whole transaction back ----
    reset_world();
    put(A, 0, WOOD, 10);
    set_slot_transfer(&fake_game_transfer_fails);
    g_fail_on_call = 3;
    r = untouched(A, a0, a1, 5, KILN_ITEMS_REFUSED, "within: a game error on the third item: everything rolled back");
    check(r.game_error == 0x27, "within: the game's error is in the result");
    g_fail_on_call = 0;
    set_slot_transfer(&fake_game_transfer_astray);
    untouched(A, a0, a1, 10, KILN_ITEMS_REFUSED, "within: a stack that landed in another slot: rolled back");
    set_slot_transfer(&fake_game_transfer_copies);
    untouched(A, a0, a1, 10, KILN_ITEMS_REFUSED, "within: a copied stack (the source kept it): rolled back");
    set_slot_transfer(&fake_transfer_eats);
    untouched(A, a0, a1, 10, KILN_ITEMS_REFUSED, "within: a stack that left without arriving: rolled back");
    put(A, 0, SWORD, 1, 3077);
    set_slot_transfer(&fake_game_transfer_remakes);
    untouched(A, a0, a1, 1, KILN_ITEMS_REFUSED, "within: gear that arrived as another item entity: rolled back");
    set_slot_transfer(nullptr);
    untouched(A, a0, a1, 1, KILN_ITEMS_UNAVAILABLE, "within: no slot transfer on this build: Unavailable");
    set_slot_transfer(&fake_game_transfer);

    // ---- the owner is a player storage: its filter and slot limits for each landing ----
    static const StorageGuards guards{
        +[](uint32_t e) { return e == B || e == B2; }, +[](uint32_t e) { return e == B; },
        +[](uint32_t e, uint32_t item, bool, uint64_t slot) { return e != B || item == IRON || KILN_SLOT_INDEX(slot) < 2; },
        +[](uint32_t, uint32_t) { return true; }};
    storage_guards.store(&guards);
    reset_world();
    put(B, 0, WOOD, 10);
    put(B, 5, IRON, 5);
    untouched(B, KILN_SLOT_ID(B, 5), KILN_SLOT_ID(B, 0), 5, KILN_ITEMS_FILTERED, "within: a storage swap whose wood would land outside its limit: Filtered");
    r = run(B, KILN_SLOT_ID(B, 0), KILN_SLOT_ID(B, 1), 10);
    check(r.status == KILN_ITEMS_DONE && item_at(B, 1) == WOOD, "within: a storage move its filter allows");
    storage_guards.store(nullptr);
}

// ------------------------------------------------------------------------------------- part of a large stack ----
// kiln#415: part of a stack was one transfer per item, so it ended at the transaction's 128 pairs. With the game's custom
// amount call (items/SlotTransferAmount, docs/re/items.md section 31) it is one call per destination slot; a build
// without that call keeps the old loop and says what stopped it.

bool same_result(const KilnItemsMoveResult& a, const KilnItemsMoveResult& b) {
    if (a.status != b.status || a.done != b.done || a.requested != b.requested || a.stacks != b.stacks ||
        a.change_count != b.change_count || a.game_error != b.game_error || std::strcmp(a.message, b.message) != 0)
        return false;
    for (uint32_t i = 0; i < a.change_count; ++i) {
        const KilnItemsMoveChange &x = a.changes[i], &y = b.changes[i];
        if (x.from_slot != y.from_slot || x.to_slot != y.to_slot || x.item != y.item || x.amount != y.amount || x.pide != y.pide)
            return false;
    }
    return true;
}

// The honest end on a build without the call: the limit of one call, never that a slot is full or has too little room.
bool says_limit(const KilnItemsMoveResult& r) {
    const std::string m = r.message;
    return m.find("one call can move at most 128 items of part of a stack") != std::string::npos &&
           m.find("room") == std::string::npos && m.find("full") == std::string::npos && m.find("fit") == std::string::npos;
}

void part_move_test() {
    set_tx_ctor(&fake_tx_ctor);
    set_tx_init(&fake_tx_init);
    set_commit(&fake_tx_noop);
    set_rollback(&fake_tx_rollback);
    set_free_arrays(&fake_tx_noop);
    set_slot_transfer(&fake_game_transfer);
    E.instances_ok = true;
    stamps().reset();
    set_item(WOOD, 1000, false, 0, 0);
    FakeTx tx;
    Access a;
    check(access_from_tx(&tx, &a), "part: usable transaction");
    const uint64_t a0 = KILN_SLOT_ID(A, 0), a1 = KILN_SLOT_ID(A, 1), b0 = KILN_SLOT_ID(B, 0), b5 = KILN_SLOT_ID(B, 5);
    auto witness = [](uint64_t slot) {
        const uint32_t inv = KILN_SLOT_INVENTORY(slot), k = KILN_SLOT_INDEX(slot);
        return count_at(inv, k) ? KilnItemsSlotWitness{item_at(inv, k), count_at(inv, k), 0, 0} : KilnItemsSlotWitness{};
    };
    enum How { MOVE, CHECKED, WITHIN };
    auto run = [&](How how, uint32_t count, uint64_t to_slot, uint32_t flags = 0) {
        MoveJob job{};
        job.r.size = sizeof(KilnItemsMoveRequest);
        job.r.kind = KILN_MOVE_STACK;
        job.r.from = A;
        job.r.to = how == WITHIN ? A : B;
        job.r.slot = a0;
        job.r.to_slot = to_slot;
        job.r.count = count;
        job.r.flags = flags;
        if (how != MOVE) {
            job.r.flags |= KILN_ITEMS_MOVE_CHECKED | (how == WITHIN ? KILN_ITEMS_MOVE_WITHIN : 0u);
            job.source = witness(a0);
            if (to_slot) job.destination = witness(to_slot);
        }
        KilnItemsMoveResult r{};
        unsigned long code = 0;
        g_game_calls = g_amount_calls = 0;
        check(run_move(a, job, reinterpret_cast<uint8_t*>(&tx), &r, &code), "part: the move returned");
        return r;
    };
    auto with_call = [](bool present) { set_slot_transfer_amount(present ? &fake_amount : nullptr); };
    // the source: 1,000 wood in A:0; `held` wood already in `slot` (0: the slot is empty)
    auto world = [](uint64_t slot, uint32_t held) {
        reset_world();
        put(A, 0, WOOD, 1000);
        if (held) put(KILN_SLOT_INVENTORY(slot), KILN_SLOT_INDEX(slot), WOOD, held);
    };
    auto show = [](const KilnItemsMoveResult& r) {
        std::printf("  (status %d, done %u of %u, error 0x%02x, %u transfer(s), %u amount call(s): %s)\n", r.status, r.done,
                    r.requested, r.game_error, g_game_calls, g_amount_calls, r.message);
    };
    KilnItemsMoveResult r;

    // ---- the game has the call ----
    with_call(true);
    for (const uint32_t n : {610u, 129u, 128u}) {
        world(b5, 390);
        r = run(CHECKED, n, b5);
        const bool ok = r.status == KILN_ITEMS_DONE && r.done == n && r.requested == n && r.stacks == 1 && r.change_count == 1 &&
                        r.changes[0].from_slot == a0 && r.changes[0].to_slot == b5 && r.changes[0].amount == n &&
                        count_at(A, 0) == 1000 - n && count_at(B, 5) == 390 + n && g_amount_calls == 1 && g_game_calls == 0;
        check(ok, "part: MoveChecked into a stack of 390 with room 610: all of it, one call");
        if (!ok) show(r);
        world(b5, 390);
        r = run(MOVE, n, b5);
        check(r.status == KILN_ITEMS_DONE && r.done == n && count_at(B, 5) == 390 + n && g_amount_calls == 1,
              "part: Move into the same slot: Done, one call");
        world(a1, 390);
        r = run(WITHIN, n, a1);
        const bool within_ok = r.status == KILN_ITEMS_DONE && r.done == n && r.change_count == 1 && r.changes[0].amount == n &&
                               count_at(A, 0) == 1000 - n && count_at(A, 1) == 390 + n && g_amount_calls == 1 && g_game_calls == 0;
        check(within_ok, "part: MoveWithin into a stack of 390: all of it, one call");
        if (!within_ok) show(r);
    }
    world(b5, 0);
    r = run(CHECKED, 610, b5);
    check(r.status == KILN_ITEMS_DONE && r.done == 610 && item_at(B, 5) == WOOD && count_at(B, 5) == 610 && g_amount_calls == 1,
          "part: MoveChecked into an empty slot: 610, one call");
    world(a1, 0);
    r = run(WITHIN, 610, a1);
    check(r.status == KILN_ITEMS_DONE && r.done == 610 && count_at(A, 1) == 610 && g_amount_calls == 1,
          "part: MoveWithin into an empty slot: 610, one call");

    // spread: Move fills the named slot, then goes on by the same rules as ever (the first stack of the item, then empty)
    world(b5, 900);
    r = run(MOVE, 610, b5);
    check(r.status == KILN_ITEMS_DONE && r.done == 610 && count_at(B, 5) == 1000 && count_at(B, 0) == 510 && r.change_count == 2 &&
              g_amount_calls == 2,
          "part: Move spreads from the named slot into an empty one, one call each");
    reset_world();
    put(A, 0, WOOD, 1000);
    put(B, 0, WOOD, 700);
    put(B, 3, WOOD, 800);
    r = run(MOVE, 610, 0);
    check(r.status == KILN_ITEMS_DONE && r.done == 610 && count_at(B, 0) == 1000 && count_at(B, 3) == 1000 &&
              count_at(B, 1) == 110 && g_amount_calls == 3,
          "part: Move with no slot named fills both stacks, the rest into the first empty slot");

    // full and nearly full named slots: MoveChecked never goes past them; no call is made for a slot with no room
    world(b5, 1000);
    auto before = g_comps;
    r = run(CHECKED, 610, b5);
    check(r.status == KILN_ITEMS_NO_ROOM && r.done == 0 && g_comps == before && g_amount_calls == 0,
          "part: MoveChecked into a full slot: NoRoom, no call, nothing moves");
    world(b5, 900);
    before = g_comps;
    r = run(CHECKED, 610, b5);
    check(r.status == KILN_ITEMS_NO_ROOM && std::strcmp(r.message, "the named slot has room for 100 of the 610") == 0 &&
              g_comps == before,
          "part: MoveChecked into a slot with room for 100: NoRoom with that room, rolled back");
    world(b5, 1000);
    r = run(MOVE, 610, b5);
    check(r.status == KILN_ITEMS_DONE && count_at(B, 0) == 610 && g_amount_calls == 1,
          "part: Move naming a full slot goes where it always went");
    world(a1, 900);
    r = run(WITHIN, 610, a1);
    check(r.status == KILN_ITEMS_PARTIAL && r.done == 100 && count_at(A, 1) == 1000 && count_at(A, 0) == 900,
          "part: MoveWithin with room for 100 of 610: Partial");
    world(a1, 1000);
    before = g_comps;
    r = run(WITHIN, 610, a1);
    check(r.status == KILN_ITEMS_NO_ROOM && g_comps == before && g_amount_calls == 0, "part: MoveWithin onto a full stack: NoRoom");
    world(b5, 390);
    before = g_comps;
    r = run(CHECKED, 610, b5, KILN_ITEMS_MOVE_DRY_RUN);
    check(r.status == KILN_ITEMS_DONE && r.done == 610 && g_comps == before, "part: a dry run says 610 would move");

    // a put the game refuses after the take: everything is rolled back
    g_amount_eats = 1;
    for (const How how : {CHECKED, MOVE, WITHIN}) {
        const uint64_t dst = how == WITHIN ? a1 : b5;
        world(dst, 390);
        before = g_comps;
        r = run(how, 610, dst);
        check((r.status == KILN_ITEMS_REFUSED || r.status == KILN_ITEMS_NO_ROOM) && r.done == 0 && g_comps == before,
              "part: the game's refusal after its take: nothing moves");
    }
    g_amount_eats = 0;

    // items whose put is not a plain count: with and without the call the same, one item per slot, nothing lost
    for (const bool gear : {true, false}) {  // HasPIDE but no item entity in the slot (broken data); a max stack of 0
        set_item(IRON, gear ? 10 : 0, gear, 0, 0);
        std::map<std::pair<uint32_t, uint32_t>, std::vector<uint8_t>> after;
        KilnItemsMoveResult old{};
        for (const bool present : {false, true}) {
            with_call(present);
            reset_world();
            put(A, 0, IRON, 5);
            r = run(MOVE, 3, 0);
            const bool each = r.status == KILN_ITEMS_DONE && r.done == 3 && count_at(A, 0) == 2 && count_at(B, 0) == 1 &&
                              count_at(B, 1) == 1 && count_at(B, 2) == 1 && total(IRON, {A, A2, B, B2}) == 5 && g_amount_calls == 0;
            check(each, gear ? "part: gear without an item entity goes one per slot, never by amount: nothing is lost"
                             : "part: an item with a max stack of 0 goes one per slot, never by amount");
            if (!each) show(r);
            if (!present) old = r, after = g_comps;
        }
        check(same_result(old, r) && g_comps == after, "part: such an item moves as on a build without the call");
    }
    set_item(IRON, 100, false, 0, 0);
    with_call(true);

    // more destination slots than the transaction has pairs (the fake's limit lowered to 2): what moved, honestly
    g_pair_limit = 2;
    reset_world();
    put(A, 0, WOOD, 1000);
    put(B, 0, WOOD, 990);
    put(B, 3, WOOD, 980);
    r = run(MOVE, 610, 0);
    const bool full_ok = r.status == KILN_ITEMS_PARTIAL && r.done == 30 && r.game_error == 0x27 &&
                         std::strcmp(r.message, "one call moved 30 of 610: the game's transaction takes no more") == 0;
    check(full_ok, "part: past the transaction's last pair: Partial with what moved, never that nothing more fits");
    if (!full_ok) show(r);
    g_pair_limit = kGamePairs;

    // ---- a build without the call: the old loop, with an honest end at its limit ----
    with_call(false);
    for (const uint32_t n : {610u, 129u}) {
        world(b5, 390);
        r = run(MOVE, n, b5);
        bool ok = r.status == KILN_ITEMS_PARTIAL && r.done == 128 && r.requested == n && count_at(B, 5) == 518 &&
                  r.game_error == 0x27 && says_limit(r);
        check(ok, "part, no call: Move moves 128 and says one call moves at most that many");
        if (!ok) show(r);
        world(b5, 390);
        before = g_comps;
        r = run(CHECKED, n, b5);
        ok = r.status == KILN_ITEMS_REFUSED && r.done == 0 && r.game_error == 0x27 && g_comps == before && says_limit(r);
        check(ok, "part, no call: MoveChecked is Refused with the limit, not NoRoom; nothing moves");
        if (!ok) show(r);
        world(b5, 390);
        r = run(CHECKED, n, 0);
        ok = r.status == KILN_ITEMS_PARTIAL && r.done == 128 && r.game_error == 0x27 && count_at(A, 0) == 872 &&
             count_at(B, 5) == 518 && says_limit(r);
        check(ok, "part, no call: MoveChecked that names no slot is Partial, as Move: 128 moved, with the limit");
        if (!ok) show(r);
        world(a1, 390);
        before = g_comps;
        r = run(WITHIN, n, a1);
        ok = r.status == KILN_ITEMS_REFUSED && r.done == 0 && r.game_error == 0x27 && g_comps == before && says_limit(r);
        check(ok, "part, no call: MoveWithin is Refused with the limit; nothing moves");
        if (!ok) show(r);
    }
    world(b5, 1000);
    before = g_comps;
    r = run(CHECKED, 610, b5);
    check(r.status == KILN_ITEMS_NO_ROOM && g_comps == before, "part, no call: a full slot is still NoRoom");

    // ---- up to 128: the same results, ledger, change list and inventories with and without the call ----
    struct Case {
        How how;
        uint32_t count, held;
        const char* what;
    };
    const Case cases[] = {
        {MOVE, 128, 390, "Move 128"},       {MOVE, 128, 0, "Move 128 into an empty slot"}, {MOVE, 100, 950, "Move 100 spread"},
        {MOVE, 7, 1000, "Move past a full slot"},  {CHECKED, 128, 390, "MoveChecked 128"}, {CHECKED, 1, 0, "MoveChecked 1"},
        {CHECKED, 128, 900, "MoveChecked, room 100"}, {WITHIN, 128, 390, "MoveWithin 128"}, {WITHIN, 127, 0, "MoveWithin 127"},
        {WITHIN, 128, 900, "MoveWithin, room 100"},
    };
    for (const Case& c : cases) {
        const uint64_t dst = c.how == WITHIN ? a1 : b5;
        with_call(false);
        world(dst, c.held);
        const KilnItemsMoveResult old = run(c.how, c.count, dst);
        const auto after = g_comps;
        with_call(true);
        world(dst, c.held);
        const KilnItemsMoveResult now = run(c.how, c.count, dst);
        const bool same = same_result(old, now) && g_comps == after;
        check(same, (std::string("part: as before up to 128: ") + c.what).c_str());
        if (!same) show(old), show(now);
    }
    check(g_amount_zero == 0, "part: the amount call is never asked for 0");
    with_call(false);
    set_slot_transfer(&fake_transfer);
    set_item(WOOD, 250, false, 0, 0);
}

// ---------------------------------------------------------------------------------------------- items received ----
// kiln.items.received (0.2.0-dev.32.11) and KILN_ITEMS_MOVE_AS_PICKUP against the fake world: the real hook (hooks_shim:
// a safetyhook detour on a fake commit) around transactions whose op list the fake transfer writes as the game's does
// (a kind-4 take, a kind-5 put). Its own process: the hook is never removed.
struct BigTx {
    alignas(16) uint8_t b[0x7200];  // InventoryTx: the guards read up to tx.touched_count (0x7148)
};
std::vector<uint8_t> g_rx_ops;  // the transaction's op records (stride 0x34)
uint8_t* g_rx_tx_now = nullptr;  // the transaction the ops belong to
struct RxCommitSeen {
    int calls = 0;
    uint8_t flags = 0;
    uint32_t op = 0, source = 0;
    void* knowledge = nullptr;
};
RxCommitSeen g_rx_seen;
std::vector<std::pair<uint64_t, uint32_t>> g_rx_create;  // the fake commit writes these item entities into these slots
int g_rx_nest = 0;  // the fake commit commits another transaction inside itself this many times
std::vector<KilnItemsReceived> g_rx_got, g_rx_got2;
int g_rx_calls1 = 0, g_rx_calls2 = 0;
uint64_t g_rx_listener1 = 0;
bool g_rx_end_self = false;

void ops_publish() {
    if (!g_rx_tx_now) return;
    uint8_t* p = g_rx_ops.data();
    const uint64_t n = g_rx_ops.size() / 0x34;
    std::memcpy(g_rx_tx_now + 0xF0, &p, 8);
    std::memcpy(g_rx_tx_now + 0xF8, &n, 8);
}
void op_add(uint8_t kind, uint64_t slot, uint32_t item, uint32_t amount, uint32_t pide) {
    uint8_t r[0x34] = {};
    std::memcpy(r, &slot, 8);
    std::memcpy(r + 8, &item, 4);
    std::memcpy(r + 0x20, &pide, 4);
    const uint16_t a = static_cast<uint16_t>(amount);
    std::memcpy(r + 0x24, &a, 2);
    r[0x26] = kind;
    g_rx_ops.insert(g_rx_ops.end(), r, r + sizeof r);
    ops_publish();
}
void* __fastcall rx_tx_ctor(void* p) {
    std::memset(p, 0, sizeof(BigTx));
    fake_tx_ctor(p);
    g_rx_tx_now = static_cast<uint8_t*>(p);
    g_rx_ops.clear();
    ops_publish();
    return p;
}
// the game's slot transfer, and the two ops it queues
Result12* __fastcall rx_transfer(Result12* out, void* tx, uint64_t dst, uint64_t src, int32_t mode) {
    const uint32_t item = item_at(static_cast<uint32_t>(src), static_cast<uint32_t>(src >> 32));
    const uint32_t pide = pide_at(static_cast<uint32_t>(src), static_cast<uint32_t>(src >> 32));
    fake_transfer(out, tx, dst, src, mode);
    if (out->error == 0 && out->value) {
        op_add(4, src, item, out->value, pide);
        op_add(5, dst, item, out->value, pide);
    }
    return out;
}
// the custom amount call: the same two ops, with the whole amount in each
Result12* __fastcall rx_amount(Result12* out, void* tx, uint64_t dst, uint64_t src, uint16_t amount) {
    const uint32_t inv = KILN_SLOT_INVENTORY(src), k = KILN_SLOT_INDEX(src);
    const uint32_t item = item_at(inv, k), pide = pide_at(inv, k), before = count_at(inv, k);
    fake_amount(out, tx, dst, src, amount);
    if (out->error == 0) {
        op_add(4, src, item, before - count_at(inv, k), pide);
        op_add(5, dst, item, before - count_at(inv, k), pide);
    }
    return out;
}
uint32_t g_rx_remove_inventory = 0;
__declspec(noinline) void __fastcall fake_commit_target(void* tx) {
    auto* t = static_cast<uint8_t*>(tx);
    ++g_rx_seen.calls;
    if (g_rx_remove_inventory) g_comps.erase({T_INV, g_rx_remove_inventory});
    g_rx_seen.flags = t[0xB0];
    std::memcpy(&g_rx_seen.op, t + 0xE0, 4);
    std::memcpy(&g_rx_seen.source, t + 0xE4, 4);
    std::memcpy(&g_rx_seen.knowledge, t + 0xD8, 8);
    for (const auto& c : g_rx_create) std::memcpy(stack(static_cast<uint32_t>(c.first), static_cast<uint32_t>(c.first >> 32)) + 8, &c.second, 4);
    if (g_rx_nest > 0) {
        --g_rx_nest;
        auto* inner = new BigTx;
        uint8_t* keep = g_rx_tx_now;
        std::vector<uint8_t> ops = g_rx_ops;
        rx_tx_ctor(inner);
        op_add(0, KILN_SLOT_ID(P, 6), IRON, 1, 0);
        call_commit(inner->b);  // through the hook again
        delete inner;
        g_rx_tx_now = keep;
        g_rx_ops = ops;
        ops_publish();
    }
}
uint32_t g_rx_fault_owner_once = 0;  // the next OwnerRelationship read of this entity faults
PtrSize* __fastcall rx_read_other(PtrSize* out, void* storage, uint64_t accessor, uint32_t entity) {
    if (*reinterpret_cast<const uint16_t*>(accessor) == T_OWNER && entity == g_rx_fault_owner_once && entity) {
        g_rx_fault_owner_once = 0;
        RaiseException(EXCEPTION_ACCESS_VIOLATION, 0, 0, nullptr);
    }
    return fake_read_other(out, storage, accessor, entity);
}
// row i of what a listener got, or an empty one (a failed check, never a crash)
const KilnItemsReceived& rx_at(const std::vector<KilnItemsReceived>& v, size_t i) {
    static const KilnItemsReceived none{};
    return i < v.size() ? v[i] : none;
}
void KILN_CALL rx_listener(const KilnItemsReceived* rows, uint32_t n, void*) {
    ++g_rx_calls1;
    g_rx_got.insert(g_rx_got.end(), rows, rows + n);
    if (g_rx_end_self) kReceivedTable.end(g_rx_listener1);
}
void KILN_CALL rx_listener2(const KilnItemsReceived* rows, uint32_t n, void*) {
    ++g_rx_calls2;
    g_rx_got2.insert(g_rx_got2.end(), rows, rows + n);
}

// items-replaces: v2 rows, and the game's removeItems / addItems writing the op list where the hook reads it (a kind-1
// take with its item entity, a kind-0 put of a created item whose item entity the slot holds from then on)
std::vector<KilnItemsReceivedV2> g_rx_v2;
void KILN_CALL rx_listener_v2(const KilnItemsReceivedV2* rows, uint32_t n, void*) { g_rx_v2.insert(g_rx_v2.end(), rows, rows + n); }
const KilnItemsReceivedV2& rx2_at(size_t i) {
    static const KilnItemsReceivedV2 none{};
    return i < g_rx_v2.size() ? g_rx_v2[i] : none;
}
Result12* __fastcall rx_remove(Result12* out, void*, uint32_t owner, uint32_t item, uint64_t slot, uint32_t count) {
    *out = {};
    uint32_t links[16];
    const uint32_t n = links_of(owner, links);
    auto take_from = [&](uint32_t inv, uint32_t k) {
        if (!count || item_at(inv, k) != item) return;
        const uint32_t have = count_at(inv, k), pide = pide_at(inv, k), t = have < count ? have : count;
        op_add(1, KILN_SLOT_ID(inv, k), item, t, pide);
        g_rx_ops[g_rx_ops.size() - 0x34 + 0x30] = pide ? 1 : 0;
        ops_publish();
        put(inv, k, have - t ? item : 0, have - t, have - t ? pide : 0);
        count -= t;
    };
    if (slot) take_from(KILN_SLOT_INVENTORY(slot), KILN_SLOT_INDEX(slot));
    for (uint32_t i = 0; i < n; ++i)
        for (uint32_t k = 0; k < 8; ++k) take_from(links[i], k);
    out->value = count;
    return out;
}
Result12* __fastcall rx_add(Result12* out, void*, uint32_t owner, uint64_t slot, uint32_t item, uint32_t count, OptU32*, OptU8*,
                            OptF32*) {
    *out = {};
    uint32_t links[16];
    const uint32_t n = links_of(owner, links);
    const bool gear = (*reinterpret_cast<uint32_t*>(g_item_bytes[item % 8] + 0x5d8) & 2u) != 0;
    auto put_into = [&](uint32_t inv, uint32_t k) {
        if (!count || item_at(inv, k) != 0) return;
        const uint32_t n1 = gear ? 1 : count;
        op_add(0, KILN_SLOT_ID(inv, k), item, n1, 0);
        put(inv, k, item, n1, gear ? g_next_pide++ : 0);
        count -= n1;
    };
    if (slot) put_into(KILN_SLOT_INVENTORY(slot), KILN_SLOT_INDEX(slot));
    for (uint32_t i = 0; i < n; ++i)
        for (uint32_t k = 0; k < 8; ++k) put_into(links[i], k);
    out->value = count;
    return out;
}

// v3 (0.2.0-dev.32.12): a fake kiln.spawn (hooks_shim::spawn_table) whose origin() answers from g_rx_made, and a v3 listener
std::map<uint32_t, KilnSpawnOrigin> g_rx_made;
int g_rx_asked = 0;
bool g_rx_origin_fault_once = false;
KilnResult KILN_CALL rx_origin(KilnEntity e, KilnSpawnOrigin* out) {
    ++g_rx_asked;
    if (g_rx_origin_fault_once) {
        g_rx_origin_fault_once = false;
        RaiseException(EXCEPTION_ACCESS_VIOLATION, 0, 0, nullptr);
    }
    const uint32_t size = out->size;
    const auto it = g_rx_made.find(e);
    *out = it == g_rx_made.end() ? KilnSpawnOrigin{} : it->second;
    out->size = size;
    return out->state == KILN_SPAWN_ORIGIN_SPAWNED ? KILN_OK : out->state == KILN_SPAWN_ORIGIN_UNCHECKED ? KILN_ERR_UNAVAILABLE : KILN_ERR_NOT_FOUND;
}
uint32_t KILN_CALL rx_spawn_caps() { return KILN_SPAWN_CAP_COMPONENTS | KILN_SPAWN_CAP_ORIGIN; }
KilnSpawnApi rx_spawn_table() {
    KilnSpawnApi t{};
    t.header = {sizeof t, KILN_SPAWN_VERSION};
    t.capabilities = &rx_spawn_caps;
    t.origin = &rx_origin;
    return t;
}
const KilnSpawnApi g_rx_spawn = rx_spawn_table();
std::vector<KilnItemsReceivedV3> g_rx_v3;
void KILN_CALL rx_listener_v3(const KilnItemsReceivedV3* rows, uint32_t n, void*) { g_rx_v3.insert(g_rx_v3.end(), rows, rows + n); }
const KilnItemsReceivedV3& rx3_at(size_t i) {
    static const KilnItemsReceivedV3 none{};
    return i < g_rx_v3.size() ? g_rx_v3[i] : none;
}

// v4 (1.0.0): listen_contents, and the game's destroyItemStack: the cell is emptied at once, the op says amount 0
std::vector<KilnItemsContents> g_rx_contents;
int g_rx_contents_calls = 0;
void KILN_CALL rx_listener_contents(const KilnItemsContents* rows, uint32_t n, void*) {
    ++g_rx_contents_calls;
    g_rx_contents.insert(g_rx_contents.end(), rows, rows + n);
}
const KilnItemsContents& rxc_at(size_t i) {
    static const KilnItemsContents none{};
    return i < g_rx_contents.size() ? g_rx_contents[i] : none;
}
void* rx_destroy(void* out, void*, uint64_t slot) {
    const uint32_t inv = KILN_SLOT_INVENTORY(slot), k = KILN_SLOT_INDEX(slot);
    const uint32_t item = item_at(inv, k), pide = pide_at(inv, k);
    put(inv, k, 0, 0, 0);
    op_add(6, slot, item, 0, pide);
    return out;
}

void received_setup() {
    setup_engine();
    E.tx_ok = true;
    E.received_ok = true;
    E.pickup_move_ok = true;
    E.tx_ops = 0xF0;
    E.tx_operator = 0xE0;
    E.tx_source = 0xE4;
    E.tx_flags = 0xB0;
    E.tx_knowledge = 0xD8;
    E.tx_pickup = 1;
    E.tx_guard_flags = 0xB0;
    E.tx_empty_state = 0xA0;
    E.tx_touched_count = 0x7148;
    E.op_type = 0x26;
    E.op_item = 8;
    E.op_amount = 0x24;
    E.op_pide = 0x20;
    E.op_stride = 0x34;
    E.op_put_moved = 5;
    E.op_take_moved = 4;
    E.op_take = 1;
    set_tx_ctor(&rx_tx_ctor);
    set_tx_init(&fake_tx_init);
    set_rollback(&fake_tx_rollback);
    set_free_arrays(&fake_tx_noop);
    set_slot_transfer(&rx_transfer);
    set_commit(&fake_commit_target);
}
void received_world() {
    reset_world();
    comp(T_SETUP, P, kSetupSize)[kSetupFlags] = 1;  // IsPlayer
    for (auto [page, holder] : {std::pair{A2, A}, {B2, B}, {PBAR, P}}) std::memcpy(comp(T_OWNER, page, 4).data(), &holder, 4);
}
void put_inventory_empty_state(BigTx& t) {  // what every game transaction has: an InventoryEmptyState accessor
    void* acc = &g_type[T_EMPTY];
    std::memcpy(t.b + 0xA0, &acc, 8);
}

void received_test() {
    received_setup();
    received_world();
    auto* big = new BigTx;
    FakeTx ftx;
    Access access;
    check(access_from_tx(&ftx, &access), "received: the fake transaction's accessors check out");
    access.knowledge = reinterpret_cast<void*>(0x5150);
    auto move = [&](uint32_t from, uint64_t slot, uint32_t to, uint32_t count, uint32_t flags) {
        MoveJob job;
        job.r.size = sizeof(KilnItemsMoveRequest);
        job.r.kind = KILN_MOVE_STACK;
        job.r.from = from;
        job.r.to = to;
        job.r.slot = slot;
        job.r.count = count;
        job.r.flags = flags;
        KilnItemsMoveResult res{};
        unsigned long code = 0;
        g_rx_seen = RxCommitSeen{};
        run_move(access, job, big->b, &res, &code);
        return res;
    };

    // 1. nobody listens: the commit is not hooked, nothing is read or queued
    put(A, 0, WOOD, 9);
    KilnItemsMoveResult r0 = move(A, KILN_SLOT_ID(A, 0), P, 0, 0);
    received_deliver();
    check(r0.status == KILN_ITEMS_DONE && g_rx_seen.calls == 1 && g_rx_got.empty(), "received: no listener, a move commits once and no row");
    KilnItemsReceivedStatus st{};
    st.size = sizeof st;
    check(kReceivedTable.status(&st) == KILN_OK && st.available == 1 && st.hooked == 0 && st.listeners == 0,
          "received: status says available, not hooked, no listener");

    // 2. a listener installs the hook; a Kiln move from a chest into the player, tagged as a request's
    check(kReceivedTable.listen(42, &rx_listener, nullptr, &g_rx_listener1) == KILN_OK && g_rx_listener1 != 0, "received: listen");
    received_world();
    put(A2, 3, WOOD, 12);
    received_set_step(77);
    {
        ReceivedTag request(42, 9);
        KilnItemsMoveResult r = move(A, KILN_SLOT_ID(A2, 3), P, 0, 0);
        check(r.status == KILN_ITEMS_DONE && r.done == 12 && g_rx_seen.calls == 1, "received: the move commits once through the hook");
    }
    check(g_rx_got.empty(), "received: nothing is delivered inside the step (only in the next Pre)");
    received_deliver();
    check(g_rx_calls1 == 1 && g_rx_got.size() == 1 && rx_at(g_rx_got, 0).player == P && rx_at(g_rx_got, 0).item == WOOD && rx_at(g_rx_got, 0).count == 12 &&
              rx_at(g_rx_got, 0).kind == KILN_RECEIVED_INVENTORY && rx_at(g_rx_got, 0).source == A && rx_at(g_rx_got, 0).step == 77,
          "received: one row: the player, 12 wood, from the chest (its holder, by the page's OwnerRelationship), the step");
    check(rx_at(g_rx_got, 0).flags == KILN_RECEIVED_BY_KILN && rx_at(g_rx_got, 0).owner == 42 && rx_at(g_rx_got, 0).ticket == 9,
          "received: BY_KILN with the request's owner and ticket; a plain move sends no pickup notice");
    check(g_rx_seen.flags == 0 && g_rx_seen.op == 0 && g_rx_seen.source == 0 && g_rx_seen.knowledge == nullptr,
          "received: a plain move's commit is not armed (flags 0, operator 0, source 0, no knowledge queue)");

    // 3. the same move like a pickup: armed right before the commit; the row carries PICKUP
    g_rx_got.clear();
    received_world();
    put(A2, 3, WOOD, 12);
    KilnItemsMoveResult rp = move(A, KILN_SLOT_ID(A2, 3), P, 5, KILN_ITEMS_MOVE_AS_PICKUP);
    received_deliver();
    check(rp.status == KILN_ITEMS_DONE && rp.done == 5 && count_at(A2, 3) == 7 && total(WOOD, {P}) == 5,
          "as pickup: the move itself is a plain move (5 of 12 moved, 7 stay)");
    check(g_rx_seen.calls == 1 && (g_rx_seen.flags & 1) && g_rx_seen.op == P && g_rx_seen.source == A && g_rx_seen.knowledge == reinterpret_cast<void*>(0x5150),
          "as pickup: the commit sees the pickup bit, operator = the player, source = the chest, the knowledge queue");
    check(g_rx_got.size() == 1 && rx_at(g_rx_got, 0).count == 5 && (rx_at(g_rx_got, 0).flags & KILN_RECEIVED_PICKUP) && rx_at(g_rx_got, 0).source == A,
          "as pickup: one row of 5 with PICKUP, from the chest");

    // 3b. part of a large stack like a pickup (kiln#415): one take and one put of 610, so one pickup notice and one row of 610
    g_rx_got.clear();
    received_world();
    set_item(WOOD, 1000, false, 0, 0);
    set_slot_transfer_amount(&rx_amount);
    put(A2, 3, WOOD, 1000);
    KilnItemsMoveResult rl = move(A, KILN_SLOT_ID(A2, 3), P, 610, KILN_ITEMS_MOVE_AS_PICKUP);
    received_deliver();
    check(rl.status == KILN_ITEMS_DONE && rl.done == 610 && count_at(A2, 3) == 390 && total(WOOD, {P}) == 610 &&
              g_rx_ops.size() == 2 * 0x34 && (g_rx_seen.flags & 1),
          "as pickup, part of a large stack: 610 of 1,000 in one take and one put");
    check(g_rx_got.size() == 1 && rx_at(g_rx_got, 0).count == 610 && rx_at(g_rx_got, 0).item == WOOD && rx_at(g_rx_got, 0).player == P &&
              (rx_at(g_rx_got, 0).flags & KILN_RECEIVED_PICKUP),
          "as pickup, part of a large stack: one row of 610 with PICKUP");
    set_slot_transfer_amount(nullptr);
    set_item(WOOD, 250, false, 0, 0);

    // 4. like a pickup, but a dry run, and into no room: never armed, nothing committed, no row
    g_rx_got.clear();
    received_world();
    put(A2, 3, WOOD, 12);
    KilnItemsMoveResult rd = move(A, KILN_SLOT_ID(A2, 3), P, 0, KILN_ITEMS_MOVE_AS_PICKUP | KILN_ITEMS_MOVE_DRY_RUN);
    check(rd.status == KILN_ITEMS_DONE && rd.done == 12 && g_rx_seen.calls == 0 && count_at(A2, 3) == 12,
          "as pickup, dry run: says what would move, no commit, nothing moved");
    for (uint32_t k = 0; k < 8; ++k) {
        put(P, k, IRON, 100);
        put(PBAR, k, IRON, 100);
    }
    KilnItemsMoveResult rn = move(A, KILN_SLOT_ID(A2, 3), P, 0, KILN_ITEMS_MOVE_AS_PICKUP);
    received_deliver();
    check(rn.status == KILN_ITEMS_NO_ROOM && g_rx_seen.calls == 0 && count_at(A2, 3) == 12 && g_rx_got.empty(),
          "as pickup into a full backpack: NoRoom, no commit, nothing armed, no row");
    check(total(IRON, {P}) == 800, "as pickup into a full backpack: the player's stacks are untouched");

    // 4b. (review-items-received) like a pickup out of the player into a chest: the move commits as a plain move; the
    // notice is only armed for a player (as GiveOptions.Notify): the game itself never names a chest as a PickupEvent's
    // receiver
    g_rx_got.clear();
    received_world();
    put(P, 0, WOOD, 5);
    KilnItemsMoveResult rc = move(P, KILN_SLOT_ID(P, 0), A, 0, KILN_ITEMS_MOVE_AS_PICKUP);
    received_deliver();
    check(rc.status == KILN_ITEMS_DONE && rc.done == 5 && g_rx_seen.calls == 1 && total(WOOD, {A, A2}) == 5,
          "as pickup into a chest: the move itself commits (5 wood into the chest)");
    check(g_rx_seen.flags == 0 && g_rx_seen.op == 0 && g_rx_seen.source == 0 && g_rx_seen.knowledge == nullptr,
          "as pickup into a chest: not armed (flags 0, operator 0, source 0, no knowledge queue)");

    // 5. a transaction the commit rolls back by itself (its rollback bit): no row, the commit still runs once
    g_rx_got.clear();
    received_world();
    rx_tx_ctor(big);
    put_inventory_empty_state(*big);
    op_add(0, KILN_SLOT_ID(P, 0), WOOD, 3, 0);
    big->b[0xB0] |= 0x40;
    g_rx_seen = RxCommitSeen{};
    call_commit(big->b);
    received_deliver();
    check(g_rx_seen.calls == 1 && g_rx_got.empty(), "received: a commit that rolls itself back: called once, no row");

    // 6. another world's transaction (a hosting player's prediction): untouched, no row
    rx_tx_ctor(big);
    put_inventory_empty_state(*big);
    op_add(0, KILN_SLOT_ID(P, 0), WOOD, 3, 0);
    g_storage_bytes[8] = 1;
    g_rx_seen = RxCommitSeen{};
    call_commit(big->b);
    g_storage_bytes[8] = 0;
    received_deliver();
    check(g_rx_seen.calls == 1 && g_rx_got.empty(), "received: another world's commit: called once, no row");

    // 7. the game's pickup of a loose item: created gear (its item entity written by the commit), with the drop as source
    rx_tx_ctor(big);
    put_inventory_empty_state(*big);
    op_add(0, KILN_SLOT_ID(P, 4), SWORD, 1, 0);
    put(P, 4, SWORD, 1, 0);
    big->b[0xB0] = 1;
    const uint32_t drop = 3456;
    std::memcpy(big->b + 0xE0, &P, 4);
    std::memcpy(big->b + 0xE4, &drop, 4);
    g_rx_create = {{KILN_SLOT_ID(P, 4), 9001}};
    g_rx_seen = RxCommitSeen{};
    call_commit(big->b);
    g_rx_create.clear();
    received_deliver();
    check(g_rx_seen.calls == 1 && g_rx_got.size() == 1 && rx_at(g_rx_got, 0).pide == 9001 && rx_at(g_rx_got, 0).kind == KILN_RECEIVED_WORLD &&
              rx_at(g_rx_got, 0).source == drop && rx_at(g_rx_got, 0).flags == (KILN_RECEIVED_PICKUP | KILN_RECEIVED_GEAR | KILN_RECEIVED_LEVEL),
          "received: the game's pickup of gear: its new item entity, World from the drop, PICKUP, GEAR, LEVEL; not Kiln's");
    check(g_rx_got.size() == 1 && rx_at(g_rx_got, 0).level == 20 && rx_at(g_rx_got, 0).rarity == 3, "received: the gear's level and rarity, read at delivery");

    // 7b. a transaction without an ItemState accessor (the walk then ends at the first InventorySetup): still read, the
    // player's own page is the player
    g_rx_got.clear();
    rx_tx_ctor(big);
    put_inventory_empty_state(*big);
    op_add(0, KILN_SLOT_ID(P, 3), IRON, 6, 0);
    std::memset(big->b + 5 * sizeof(void*), 0, sizeof(void*));  // tx[5]: no ItemState accessor
    call_commit(big->b);
    received_deliver();
    check(g_rx_got.size() == 1 && rx_at(g_rx_got, 0).player == P && rx_at(g_rx_got, 0).count == 6,
          "received: a transaction without an ItemState accessor is still read (the player's page is the player)");

    // 7c. (review-items-received) the same without ItemState, into a worn backpack: the backpack is an item entity with an
    // InventorySetup of its own, lying in a slot of the player's (its owner's) inventory; its page's arrivals are the
    // player's, and a move between the backpack and the player's own page is inside the player (no row)
    {
        constexpr uint32_t BAGE = 310, BAGP = 311, BAGITEM = 9;
        received_world();
        make_setup(BAGE, {BAGP});  // flags 0: not a player
        comp(T_ITEMSTATE, BAGE, kItemStateSize);
        std::memcpy(comp(T_OWNER, BAGP, 4).data(), &BAGE, 4);  // the backpack's page: owned by the backpack
        std::memcpy(comp(T_OWNER, BAGE, 4).data(), &P, 4);     // the backpack: owned by the page it lies in
        put(P, 2, BAGITEM, 1, BAGE);                           // ... slot 2 of the player's own page
        put(BAGP, 0, IRON, 4);
        g_rx_got.clear();
        rx_tx_ctor(big);
        put_inventory_empty_state(*big);
        op_add(0, KILN_SLOT_ID(BAGP, 1), WOOD, 3, 0);
        std::memset(big->b + 5 * sizeof(void*), 0, sizeof(void*));  // tx[5]: no ItemState accessor
        call_commit(big->b);
        received_deliver();
        check(g_rx_got.size() == 1 && rx_at(g_rx_got, 0).player == P && rx_at(g_rx_got, 0).item == WOOD && rx_at(g_rx_got, 0).count == 3,
              "received without ItemState: 3 wood created in the worn backpack's page are the player's");
        g_rx_got.clear();
        rx_tx_ctor(big);
        put_inventory_empty_state(*big);
        op_add(4, KILN_SLOT_ID(BAGP, 0), IRON, 4, 0);
        op_add(5, KILN_SLOT_ID(P, 3), IRON, 4, 0);
        std::memset(big->b + 5 * sizeof(void*), 0, sizeof(void*));
        call_commit(big->b);
        received_deliver();
        check(g_rx_got.empty(), "received without ItemState: iron moved from the worn backpack to the player's own page: no row");
        received_world();
    }

    // 7d. (items-replaces, 0.2.0-dev.32.11) a replacement a mod declared (KILN_ITEMS_REPLACE_LINKED) through the hooked
    // commit: the v2 row of the new item names the old one with the stamp Kiln checked; the v1 row has only the flag
    {
        received_world();
        constexpr uint32_t SWORD2 = 12;
        *reinterpret_cast<uint32_t*>(g_item_bytes[SWORD2 % 8] + 0x5d8) = 2;
        *reinterpret_cast<uint16_t*>(g_item_bytes[SWORD2 % 8] + 0x14) = 1;
        set_remove_items(&rx_remove);
        set_add_items(&rx_add);
        const bool instances_were = E.instances_ok;
        E.instances_ok = true;
        stamps().reset();
        uint64_t v2 = 0;
        check(kReceivedTable.header.size >= sizeof(KilnItemsReceivedApi) && kReceivedTable.listen_v2 != nullptr,
              "received v2: the table has listen_v2");
        if (kReceivedTable.listen_v2) {
            check(kReceivedTable.listen_v2(46, sizeof(KilnItemsReceived), &rx_listener_v2, nullptr, &v2) == KILN_ERR_INVALID_ARGUMENT &&
                      kReceivedTable.listen_v2(46, sizeof(KilnItemsReceivedV2) + 8, &rx_listener_v2, nullptr, &v2) == KILN_ERR_INVALID_ARGUMENT &&
                      kReceivedTable.listen_v2(46, sizeof(KilnItemsReceivedV2), nullptr, nullptr, &v2) == KILN_ERR_INVALID_ARGUMENT,
                  "received v2: listen_v2 refuses another record size and a null fn");
            check(kReceivedTable.listen_v2(46, sizeof(KilnItemsReceivedV2), &rx_listener_v2, nullptr, &v2) == KILN_OK && v2 != 0,
                  "received v2: listen_v2 with 96-byte rows");
        }
        auto give = [&](uint32_t flags, uint32_t item, uint64_t slot, uint32_t pide, uint32_t old_item, uint32_t stamp) {
            Job job;
            job.r.size = sizeof(KilnItemsRequest);
            job.r.flags = flags;
            job.r.entity = P;
            job.r.item = item;
            job.r.count = 1;
            job.r.slot = slot;
            job.r.pide = pide;
            job.old_item = old_item;
            job.old_stamp = stamp;
            KilnItemsResult res{};
            unsigned long code = 0;
            g_rx_seen = RxCommitSeen{};
            ReceivedTag request(66, 50);  // as the program opens it per request
            check(run_job(access, job, big->b, &res, &code), "received v2: the give runs without a fault");
            check(!replaced_tag_open(), "received v2: no replacement tag is left open after the commit");
            return res;
        };
        put(P, 3, SWORD, 1, 3200);
        comp(T_ITEMSTATE, 3200, kItemStateSize)[0x0E] = 1u << 4;
        const uint32_t s3200 = stamp_for(3200, SWORD);
        g_next_pide = 4100;
        g_rx_got.clear();
        g_rx_v2.clear();
        KilnItemsResult res = give(KILN_ITEMS_REPLACE_LINKED, SWORD2, KILN_SLOT_ID(P, 3), 3200, SWORD, s3200);
        received_deliver();
        check(res.status == KILN_ITEMS_DONE && g_rx_seen.calls == 1 && item_at(P, 3) == SWORD2 && pide_at(P, 3) == 4100,
              "received v2: the replacement commits once through the hook (the next tier in the sword's slot)");
        check(g_rx_v2.size() == 1 && rx2_at(0).row.player == P && rx2_at(0).row.item == SWORD2 && rx2_at(0).row.pide == 4100 &&
                  rx2_at(0).row.kind == KILN_RECEIVED_CREATED && rx2_at(0).row.owner == 66 && rx2_at(0).row.ticket == 50 &&
                  (rx2_at(0).row.flags & (KILN_RECEIVED_REPLACES | KILN_RECEIVED_BY_KILN | KILN_RECEIVED_GEAR)) ==
                      (KILN_RECEIVED_REPLACES | KILN_RECEIVED_BY_KILN | KILN_RECEIVED_GEAR),
              "received v2: one row of the new piece, Created, the request's owner and ticket, REPLACES");
        check(g_rx_v2.size() == 1 && rx2_at(0).replaces == 3200 && s3200 != 0 && rx2_at(0).replaces_stamp == s3200 &&
                  rx2_at(0).replaces_item == SWORD && rx2_at(0).replaces_slot == KILN_SLOT_ID(P, 3) && rx2_at(0).reserved == 0,
              "received v2: the row names the old item entity, the stamp Kiln checked, its item and slot");
        check(g_rx_got.size() == 1 && rx_at(g_rx_got, 0).item == SWORD2 && (rx_at(g_rx_got, 0).flags & KILN_RECEIVED_REPLACES) &&
                  rx_at(g_rx_got, 0).reserved0 == 0 && rx_at(g_rx_got, 0).reserved1 == 0,
              "received v1: the same row, 72 bytes, the REPLACES flag only");
        // a levelled copy of the same item: a row now, with the link
        put(P, 4, SWORD, 1, 3201);
        comp(T_ITEMSTATE, 3201, kItemStateSize)[0x0E] = 1u << 4;
        g_rx_v2.clear();
        res = give(KILN_ITEMS_REPLACE_LINKED, SWORD, KILN_SLOT_ID(P, 4), 3201, SWORD, stamp_for(3201, SWORD));
        received_deliver();
        check(res.status == KILN_ITEMS_DONE && g_rx_v2.size() == 1 && rx2_at(0).row.item == SWORD && rx2_at(0).row.pide == 4101 &&
                  rx2_at(0).replaces == 3201 && (rx2_at(0).row.flags & KILN_RECEIVED_REPLACES),
              "received v2: a copy of the same item in place of the old one: a row, with the link");
        // Kiln's own re-creation (REPLACE): no row, as in 32.11
        put(P, 5, SWORD, 1, 3202);
        comp(T_ITEMSTATE, 3202, kItemStateSize)[0x0E] = 1u << 4;
        g_rx_v2.clear();
        g_rx_got.clear();
        res = give(KILN_ITEMS_REPLACE, SWORD, KILN_SLOT_ID(P, 5), 3202, 0, 0);
        received_deliver();
        check(res.status == KILN_ITEMS_DONE && g_rx_seen.calls == 1 && g_rx_v2.empty() && g_rx_got.empty(),
              "received v2: Kiln's own REPLACE re-creation: still no row");
        // a plain give: a row, no link
        g_rx_v2.clear();
        res = give(0, SWORD2, 0, 0, 0, 0);
        received_deliver();
        check(res.status == KILN_ITEMS_DONE && g_rx_v2.size() == 1 && rx2_at(0).replaces == 0 && rx2_at(0).replaces_stamp == 0 &&
                  rx2_at(0).replaces_slot == 0 && !(rx2_at(0).row.flags & KILN_RECEIVED_REPLACES),
              "received v2: a plain give: a row without a link");
        // a stack in place of a stack (KILN_ITEMS_REPLACE_STACK, GitHub #416): the new item's row is a plain give's (Created,
        // by Kiln, the request's owner and ticket, no link); the old stack's take is no row
        put(P, 1, WOOD, 7);
        g_rx_v2.clear();
        g_rx_got.clear();
        {
            Job job;
            job.r.size = sizeof(KilnItemsRequest);
            job.r.flags = KILN_ITEMS_REPLACE_STACK;
            job.r.entity = P;
            job.r.item = IRON;
            job.r.count = 7;
            job.r.slot = KILN_SLOT_ID(P, 1);
            job.old_item = WOOD;
            job.old_count = 7;
            res = KilnItemsResult{};
            unsigned long code = 0;
            g_rx_seen = RxCommitSeen{};
            ReceivedTag request(66, 51);
            check(run_job(access, job, big->b, &res, &code), "received v2: the stack replace runs without a fault");
        }
        received_deliver();
        check(res.status == KILN_ITEMS_DONE && g_rx_seen.calls == 1 && item_at(P, 1) == IRON && count_at(P, 1) == 7 &&
                  g_rx_v2.size() == 1 && rx2_at(0).row.player == P && rx2_at(0).row.item == IRON && rx2_at(0).row.count == 7 &&
                  rx2_at(0).row.kind == KILN_RECEIVED_CREATED && rx2_at(0).row.owner == 66 && rx2_at(0).row.ticket == 51 &&
                  (rx2_at(0).row.flags & KILN_RECEIVED_BY_KILN) && !(rx2_at(0).row.flags & KILN_RECEIVED_REPLACES) &&
                  rx2_at(0).replaces == 0 && rx2_at(0).replaces_item == 0 && g_rx_got.size() == 1,
              "received v2: a stack in place of a stack: one Created row of the new item, by Kiln, no link");
        // refused before the transaction (a forged stamp), and a dry run: no commit, no row
        put(P, 6, SWORD, 1, 3203);
        comp(T_ITEMSTATE, 3203, kItemStateSize)[0x0E] = 1u << 4;
        g_rx_v2.clear();
        res = give(KILN_ITEMS_REPLACE_LINKED, SWORD2, KILN_SLOT_ID(P, 6), 3203, SWORD, stamp_for(3203, SWORD) + 5);
        KilnItemsResult dry = give(KILN_ITEMS_REPLACE_LINKED | KILN_ITEMS_DRY_RUN, SWORD2, KILN_SLOT_ID(P, 6), 3203, SWORD,
                                   stamp_for(3203, SWORD));
        received_deliver();
        check(res.status == KILN_ITEMS_SLOT_CHANGED && dry.status == KILN_ITEMS_DONE && g_rx_v2.empty() && pide_at(P, 6) == 3203,
              "received v2: a forged stamp and a dry run: nothing committed, no row");
        // a tag around a commit whose op list does not show the removal (another transaction of the same thread): no link
        rx_tx_ctor(big);
        put_inventory_empty_state(*big);
        op_add(0, KILN_SLOT_ID(P, 7), SWORD2, 1, 0);
        put(P, 7, SWORD2, 1, 0);
        g_rx_create = {{KILN_SLOT_ID(P, 7), 4200}};
        g_rx_v2.clear();
        {
            ReplacedTag forged(P, 3203, stamp_for(3203, SWORD), SWORD, KILN_SLOT_ID(P, 6), SWORD2);
            call_commit(big->b);
        }
        g_rx_create.clear();
        received_deliver();
        check(g_rx_v2.size() == 1 && rx2_at(0).row.pide == 4200 && rx2_at(0).replaces == 0 && !(rx2_at(0).row.flags & KILN_RECEIVED_REPLACES) &&
                  pide_at(P, 6) == 3203,
              "received v2: a declaration whose take is not in the committed op list: no link");
        if (v2) check(kReceivedTable.end(v2) == KILN_OK, "received v2: end ends a v2 listener");
        E.instances_ok = instances_were;
        set_remove_items(nullptr);
        set_add_items(nullptr);
        g_rx_got.clear();
        received_world();
    }

    // 7d. v3 (0.2.0-dev.32.12): who made a WORLD row's source, asked of kiln.spawn's origin() inside the commit (before the
    // original runs: the loose entity is there), once per transaction with a WORLD row; listen_v3 gets it, listen the same
    // rows' first 72 bytes
    {
        received_world();
        g_rx_got.clear();
        KilnSpawnOrigin made{};
        made.size = sizeof made;
        made.state = KILN_SPAWN_ORIGIN_SPAWNED;
        made.stamp = (3ull << 60) | 1000000000042ull;
        made.flags = KILN_SPAWN_NO_TRACK;
        std::snprintf(made.mod, sizeof made.mod, "emf:loot_rain");
        KilnSpawnOrigin gone = made;
        gone.state = KILN_SPAWN_ORIGIN_GONE;
        g_rx_made = {{3460, made}, {3461, gone}};
        hooks_shim::spawn_table = &g_rx_spawn;
        uint64_t v3 = 0;
        check(kReceivedTable.header.size >= sizeof(KilnItemsReceivedApi) && kReceivedTable.listen_v3 != nullptr,
              "received v3: the table has listen_v3");
        check(kReceivedTable.listen_v3(47, sizeof(KilnItemsReceivedV2), &rx_listener_v3, nullptr, &v3) == KILN_ERR_INVALID_ARGUMENT &&
                  kReceivedTable.listen_v3(47, sizeof(KilnItemsReceivedV3) + 8, &rx_listener_v3, nullptr, &v3) == KILN_ERR_INVALID_ARGUMENT &&
                  kReceivedTable.listen_v3(47, sizeof(KilnItemsReceivedV3), nullptr, nullptr, &v3) == KILN_ERR_INVALID_ARGUMENT,
              "received v3: listen_v3 refuses another record size and a null fn");
        check(kReceivedTable.listen_v3(47, sizeof(KilnItemsReceivedV3), &rx_listener_v3, nullptr, &v3) == KILN_OK && v3 != 0,
              "received v3: listen_v3 with 184-byte rows");
        KilnItemsReceivedStatus s3{};
        s3.size = sizeof s3;
        check(kReceivedTable.status(&s3) == KILN_OK && (s3.reserved2 & KILN_RECEIVED_HAS_SOURCE_ORIGIN) != 0,
              "received v3: status says the rows can name the source's maker (kiln.spawn with origin, CAP_ORIGIN)");
        auto pickup = [&](uint32_t source) {
            rx_tx_ctor(big);
            put_inventory_empty_state(*big);
            op_add(0, KILN_SLOT_ID(P, 1), WOOD, 2, 0);
            big->b[0xB0] = 1;
            std::memcpy(big->b + 0xE0, &P, 4);
            std::memcpy(big->b + 0xE4, &source, 4);
            g_rx_seen = RxCommitSeen{};
            call_commit(big->b);
            received_deliver();
        };
        g_rx_v3.clear();
        g_rx_asked = 0;
        pickup(3460);
        check(g_rx_seen.calls == 1 && g_rx_asked == 1 && g_rx_v3.size() == 1 && rx3_at(0).v2.row.kind == KILN_RECEIVED_WORLD &&
                  rx3_at(0).v2.row.source == 3460 && rx3_at(0).v2.row.count == 2 && rx3_at(0).source_origin == KILN_RECEIVED_ORIGIN_MOD &&
                  std::string(rx3_at(0).source_mod) == "emf:loot_rain" && rx3_at(0).source_stamp == made.stamp && rx3_at(0).source_owner == 0,
              "received v3: a pickup of a Kiln-spawned loose item: World, MOD with the spawn's mod and stamp (kiln.spawn asked once)");
        check(g_rx_got.size() == 1 && rx_at(g_rx_got, 0).source == 3460 && rx_at(g_rx_got, 0).kind == KILN_RECEIVED_WORLD,
              "received v3: the v1 listener gets the same row (its first 72 bytes)");
        uint64_t v2 = 0;
        check(kReceivedTable.listen_v2(48, sizeof(KilnItemsReceivedV2), &rx_listener_v2, nullptr, &v2) == KILN_OK,
              "received v3: a shipped v2 listener coexists with v1 and v3");
        g_rx_got.clear();
        g_rx_v2.clear();
        g_rx_v3.clear();
        g_rx_asked = 0;
        rx_tx_ctor(big);
        put_inventory_empty_state(*big);
        op_add(0, KILN_SLOT_ID(P, 1), WOOD, 2, 0);
        op_add(0, KILN_SLOT_ID(P, 2), IRON, 3, 0);
        const uint32_t source = 3460;
        std::memcpy(big->b + 0xE4, &source, 4);
        g_rx_seen = RxCommitSeen{};
        const int lookups = hooks_shim::service_calls;
        call_commit(big->b);
        check(hooks_shim::service_calls == lookups && g_rx_asked == 1 && g_rx_seen.calls == 1,
              "received v3: two World rows cost one origin call and no service lookup inside the commit");
        received_deliver();
        check(g_rx_v3.size() == 2 && g_rx_v2.size() == 2 && g_rx_got.size() == 2 &&
                  std::memcmp(&rx2_at(0), &rx3_at(0).v2, sizeof(KilnItemsReceivedV2)) == 0 &&
                  std::memcmp(&rx2_at(1), &rx3_at(1).v2, sizeof(KilnItemsReceivedV2)) == 0 &&
                  std::memcmp(&rx_at(g_rx_got, 1), &rx3_at(1).v2.row, sizeof(KilnItemsReceived)) == 0 &&
                  rx3_at(0).source_origin == KILN_RECEIVED_ORIGIN_MOD && rx3_at(1).source_origin == KILN_RECEIVED_ORIGIN_MOD,
              "received v3: multirow batches keep v1/v2 row strides and byte-identical prefixes");
        check(kReceivedTable.end(v2) == KILN_OK, "received v3: end ends the coexisting v2 listener");
        for (uint32_t source : {3461u, 3462u}) {
            g_rx_v3.clear();
            pickup(source);
            check(g_rx_v3.size() == 1 && rx3_at(0).source_origin == KILN_RECEIVED_ORIGIN_UNKNOWN && rx3_at(0).source_mod[0] == 0 &&
                      rx3_at(0).source_owner == 0 && rx3_at(0).source_stamp == 0,
                  source == 3461 ? "received v3: a source kiln.spawn made but that is gone (GONE): UNKNOWN"
                                 : "received v3: a source kiln.spawn never made (the game's, another loader's): UNKNOWN");
        }
        g_rx_v3.clear();
        g_rx_asked = 0;
        rx_tx_ctor(big);
        put_inventory_empty_state(*big);
        op_add(0, KILN_SLOT_ID(P, 2), IRON, 1, 0);
        call_commit(big->b);
        received_deliver();
        check(g_rx_asked == 0 && g_rx_v3.size() == 1 && rx3_at(0).v2.row.kind == KILN_RECEIVED_CREATED &&
                  rx3_at(0).source_origin == KILN_RECEIVED_ORIGIN_UNKNOWN,
              "received v3: a Created row: kiln.spawn is not asked, UNKNOWN");
        KilnItemsReceivedStatus before{};
        before.size = sizeof before;
        kReceivedTable.status(&before);
        g_rx_v3.clear();
        g_rx_origin_fault_once = true;
        pickup(3460);
        KilnItemsReceivedStatus after{};
        after.size = sizeof after;
        check(g_rx_seen.calls == 1 && g_rx_v3.size() == 1 && rx3_at(0).source_origin == KILN_RECEIVED_ORIGIN_UNKNOWN &&
                  kReceivedTable.status(&after) == KILN_OK && after.faults == before.faults && after.available == 1,
              "received v3: a fault inside kiln.spawn's origin: the commit ran once, the row says UNKNOWN, the hook's faults untouched");
        KilnSpawnApi old_spawn = g_rx_spawn;
        old_spawn.header.size = offsetof(KilnSpawnApi, origin);  // shipped table ends before origin, even if memory follows
        kitems::rcv::g_spawn.store(nullptr);
        hooks_shim::spawn_table = &old_spawn;
        s3.size = sizeof s3;
        check(kReceivedTable.status(&s3) == KILN_OK && (s3.reserved2 & KILN_RECEIVED_HAS_SOURCE_ORIGIN) == 0,
              "received v3: an older kiln.spawn is size-gated before reading origin");
        g_rx_v3.clear();
        g_rx_asked = 0;
        pickup(3460);
        check(g_rx_asked == 0 && g_rx_v3.size() == 1 && rx3_at(0).source_origin == KILN_RECEIVED_ORIGIN_UNKNOWN,
              "received v3: an older kiln.spawn keeps World rows UNKNOWN without calling its tail");
        kitems::rcv::g_spawn.store(nullptr);  // no kiln.spawn
        hooks_shim::spawn_table = nullptr;
        g_rx_v3.clear();
        pickup(3460);
        s3 = KilnItemsReceivedStatus{};
        s3.size = sizeof s3;
        check(g_rx_v3.size() == 1 && rx3_at(0).source_origin == KILN_RECEIVED_ORIGIN_UNKNOWN && kReceivedTable.status(&s3) == KILN_OK &&
                  (s3.reserved2 & KILN_RECEIVED_HAS_SOURCE_ORIGIN) == 0,
              "received v3: no kiln.spawn: UNKNOWN, and status says the rows cannot name it");
        check(kReceivedTable.end(v3) == KILN_OK, "received v3: end ends a v3 listener");
        g_rx_got.clear();
        received_world();
    }

    // v5 (1.0.0): the fresh reward, from the notes of kiln.gather's places (gather_mark.h)
    {
        static std::vector<KilnItemsReceivedV5> v5rows;
        static int wanted = 0;
        v5rows.clear();
        gather::g_want.store(+[] { ++wanted; });
        uint64_t v5 = 0, beside = 0;
        const KilnItemsReceivedV5Fn fn = [](const KilnItemsReceivedV5* rows, uint32_t n, void*) { v5rows.insert(v5rows.end(), rows, rows + n); };
        check(kReceivedTable.listen_v5(49, sizeof(KilnItemsReceivedV3), fn, nullptr, &v5) == KILN_ERR_INVALID_ARGUMENT && wanted == 0 && !gather::g_marking,
              "received v5: another record size is refused; nobody reads marks yet");
        check(kReceivedTable.listen_v5(49, sizeof(KilnItemsReceivedV5), fn, nullptr, &v5) == KILN_OK && wanted == 1 && gather::g_marking,
              "received v5: the first listener asks for the marks");
        check(kReceivedTable.listen_v3(48, sizeof(KilnItemsReceivedV3), &rx_listener_v3, nullptr, &beside) == KILN_OK, "received v5: beside a v3 listener");
        const uint32_t plant = 700;
        const auto arrive = [&](uint32_t source, bool noted, bool failed = false) {
            received_world();
            rx_tx_ctor(big);
            put_inventory_empty_state(*big);
            op_add(0, KILN_SLOT_ID(P, 1), WOOD, 2, 0);
            std::memcpy(big->b + 0xE0, &P, 4);
            std::memcpy(big->b + 0xE4, &source, 4);
            if (noted) gather::note_tx(big->b, source, 501, 31, KILN_GATHER_PLANT);
            if (failed) big->b[0xB0] |= 0x40;
            v5rows.clear();
            g_rx_v3.clear();
            call_commit(big->b);
            received_deliver();
        };
        received_set_step(501);
        arrive(plant, true);
        check(v5rows.size() == 1 && v5rows[0].reward == 31 && v5rows[0].reward_source == KILN_GATHER_PLANT && v5rows[0].reward_flags == 0 &&
                  v5rows[0].v3.v2.row.count == 2 && v5rows[0].v3.v2.row.source == plant,
              "received v5: a plant's items: the reward's number and what made it");
        check(g_rx_v3.size() == 1 && std::memcmp(&rx3_at(0), &v5rows[0].v3, sizeof(KilnItemsReceivedV3)) == 0, "received v5: the v3 listener gets the same row as ever");
        arrive(plant, false);
        check(v5rows.size() == 1 && v5rows[0].reward == 0, "received v5: the next transaction at the same address has no reward");
        gather::note_tx(big->b, gather::kAnySource, 501, 30, KILN_GATHER_TERRAIN);
        kiln::gate::functions::items::inventoryRollback::call(items_owner(), big->b);
        arrive(0, false);
        check(v5rows.size() == 1 && !v5rows[0].reward, "received v5: a rolled back dig cannot mark a craft at the same address and step");
        gather::ground().add(800, 32, KILN_GATHER_NODE);
        arrive(800, false, true);
        check(v5rows.empty() && gather::ground().find(800).reward == 32, "received v5: a failed pickup leaves the reward on the ground");
        arrive(800, false);
        check(v5rows.size() == 1 && v5rows[0].reward == 32 && v5rows[0].reward_flags == KILN_RECEIVED_REWARD_GROUND, "received v5: a loose item a blow left: picked up from the ground");
        arrive(800, false);
        check(v5rows.size() == 1 && !v5rows[0].reward && !gather::ground().find(800).reward,
              "received v5: a committed pickup consumes its mark before an entity number can be reused");
        arrive(801, false);
        check(v5rows.size() == 1 && v5rows[0].reward == 0, "received v5: a loose item somebody dropped: no reward");
        gather::ground().add(802, 33, KILN_GATHER_NODE);
        check(kReceivedTable.end(v5) == KILN_OK && !gather::g_marking, "received v5: with the last listener the marks end");
        check(!gather::ground().size(), "received v5: an unobserved pickup cannot leave stale marks for a later listener");
        arrive(plant, true);
        check(v5rows.empty() && g_rx_v3.size() == 1, "received v5: the v3 listener goes on");
        kReceivedTable.end(beside);
        gather::g_want.store(nullptr);
        g_rx_got.clear();
        received_world();
    }

    // 8. a commit inside a commit (not seen in the game): the inner one passes through unread, the outer one is read
    g_rx_got.clear();
    rx_tx_ctor(big);
    put_inventory_empty_state(*big);
    op_add(0, KILN_SLOT_ID(P, 5), WOOD, 2, 0);
    g_rx_nest = 1;
    g_rx_seen = RxCommitSeen{};
    call_commit(big->b);
    received_deliver();
    check(g_rx_seen.calls == 2 && g_rx_got.size() == 1 && rx_at(g_rx_got, 0).item == WOOD, "received: nested commit: both ran, the outer one's row only");

    // 9. two listeners; one ends itself inside its call: the other still gets the batch, the ended one no later batch
    g_rx_got.clear();
    g_rx_got2.clear();
    uint64_t second = 0;
    check(kReceivedTable.listen(43, &rx_listener2, nullptr, &second) == KILN_OK, "received: a second listener");
    rx_tx_ctor(big);
    put_inventory_empty_state(*big);
    op_add(0, KILN_SLOT_ID(P, 6), IRON, 4, 0);
    call_commit(big->b);
    g_rx_end_self = true;
    const int before1 = g_rx_calls1;
    received_deliver();
    g_rx_end_self = false;
    check(g_rx_calls1 == before1 + 1 && g_rx_got2.size() == 1, "received: both listeners get the batch; the first ends itself in its call");
    rx_tx_ctor(big);
    put_inventory_empty_state(*big);
    op_add(0, KILN_SLOT_ID(P, 6), IRON, 4, 0);
    call_commit(big->b);
    received_deliver();
    check(g_rx_calls1 == before1 + 1 && g_rx_got2.size() == 2, "received: the ended listener is not called again; the other is");
    check(kReceivedTable.end(g_rx_listener1) == KILN_ERR_NOT_FOUND, "received: ending it again: not found");

    // 10. a read that faults inside the hook (the chest page's OwnerRelationship): the commit still ran once, no row, the fault
    // is counted
    g_rx_got2.clear();
    rx_tx_ctor(big);
    put_inventory_empty_state(*big);
    op_add(4, KILN_SLOT_ID(A2, 0), WOOD, 3, 0);
    op_add(5, KILN_SLOT_ID(P, 7), WOOD, 3, 0);
    g_rx_fault_owner_once = A2;
    set_read_other(&rx_read_other);
    g_rx_seen = RxCommitSeen{};
    call_commit(big->b);
    set_read_other(&fake_read_other);
    received_deliver();
    check(g_rx_fault_owner_once == 0 && g_rx_got2.empty(), "received: the faulting read happened; the transaction made no row");
    st = KilnItemsReceivedStatus{};
    st.size = sizeof st;
    check(g_rx_seen.calls == 1 && kReceivedTable.status(&st) == KILN_OK && st.faults >= 1 && st.hooked == 1 && st.listeners == 1,
          "received: a faulting read: the commit still ran once, the fault counted, still on");
    received_deliver();

    // 10b. v4 (1.0.0): what changed in the holders that are no players. Its listener is one of its own: the received
    // listener gets no row of it and the other way round
    {
        namespace destroy = kiln::gate::functions::items::inventoryDestroyStack;
        auto fake_destroy = destroy::set_fake([](void* out, void* tx, uint64_t slot) -> void* { return rx_destroy(out, tx, slot); });
        auto tx_begin = [&] {
            rx_tx_ctor(big);
            put_inventory_empty_state(*big);
        };
        auto tx_commit = [&] {
            g_rx_seen = RxCommitSeen{};
            call_commit(big->b);
            return g_rx_seen.calls == 1;
        };
        auto fresh = [&] {
            g_rx_contents.clear();
            g_rx_contents_calls = 0;
            g_rx_got2.clear();
        };
        uint64_t watcher = 0;
        E.contents_ok = false;
        KilnItemsReceivedStatus cs{};
        cs.size = sizeof cs;
        check(kReceivedTable.listen_contents(50, sizeof(KilnItemsContents), &rx_listener_contents, nullptr, &watcher) == KILN_ERR_UNAVAILABLE &&
                  kReceivedTable.status(&cs) == KILN_OK && !(cs.reserved2 & KILN_RECEIVED_HAS_CONTENTS) && cs.available == 1,
              "contents: a build without the feature refuses, says so, and the received rows stay on");
        E.contents_ok = true;
        E.op_destroy = 6;
        cs.size = sizeof cs;
        check(kReceivedTable.status(&cs) == KILN_OK && (cs.reserved2 & KILN_RECEIVED_HAS_CONTENTS), "contents: status says it works");
        check(kReceivedTable.listen_contents(50, sizeof(KilnItemsContents) - 8, &rx_listener_contents, nullptr, &watcher) == KILN_ERR_INVALID_ARGUMENT,
              "contents: another row size is refused");

        // nobody asked yet: the hook on destroyItemStack is not there, a take from a chest makes nothing
        check(gf_test_shim::entry_sub_count(destroy::kStableId) == 0, "contents: no hook on destroyItemStack before the first listener");
        fresh();
        tx_begin();
        op_add(1, KILN_SLOT_ID(A, 0), WOOD, 3, 0);
        const bool quiet = tx_commit();
        received_deliver();
        check(quiet && g_rx_contents.empty() && g_rx_got2.empty(), "contents: nobody listens: a take is read by nobody");

        check(kReceivedTable.listen_contents(50, sizeof(KilnItemsContents), &rx_listener_contents, nullptr, &watcher) == KILN_OK && watcher &&
                  gf_test_shim::entry_sub_count(destroy::kStableId) == 1,
              "contents: the first listener registers and hooks destroyItemStack once");

        // a player's drag from a page of chest A into the action bar: one row for the chest itself, by the player
        fresh();
        tx_begin();
        op_add(4, KILN_SLOT_ID(A2, 1), WOOD, 7, 0);
        op_add(5, KILN_SLOT_ID(PBAR, 1), WOOD, 7, 0);
        tx_commit();
        received_deliver();
        check(g_rx_contents.size() == 1 && rxc_at(0).container == A && rxc_at(0).item == WOOD && rxc_at(0).went == 7 && rxc_at(0).came == 0 &&
                  rxc_at(0).player == P && rxc_at(0).flags == 0,
              "contents: a drag out of a chest's page: the chest, 7 went, by the player");
        check(g_rx_got2.size() == 1 && rx_at(g_rx_got2, 0).count == 7, "contents: the same commit's received row still comes");

        // three transactions of one step on two chests, one call; a sort inside A is nothing
        fresh();
        for (int i = 0; i < 2; ++i) {
            tx_begin();
            op_add(4, KILN_SLOT_ID(P, 3), IRON, 5, 0);
            op_add(5, KILN_SLOT_ID(A, 3), IRON, 5, 0);
            tx_commit();
        }
        tx_begin();
        op_add(4, KILN_SLOT_ID(A, 4), WOOD, 9, 0);
        op_add(5, KILN_SLOT_ID(A2, 5), WOOD, 9, 0);
        op_add(1, KILN_SLOT_ID(B2, 0), WOOD, 2, 0);
        tx_commit();
        received_deliver();
        check(g_rx_contents_calls == 1 && g_rx_contents.size() == 2 && rxc_at(0).container == A && rxc_at(0).item == IRON &&
                  rxc_at(0).came == 10 && rxc_at(1).container == B && rxc_at(1).went == 2 && rxc_at(1).player == 0,
              "contents: one call per step: A came 10 in two transactions, its sort is nothing, B went 2 by nobody named");
        received_deliver();
        check(g_rx_contents_calls == 1, "contents: the next step has nothing to say");

        // a stack thrown away: its count, though the op says 0
        fresh();
        put(A, 2, WOOD, 13);
        tx_begin();
        uint8_t result[16] = {};
        destroy::invoke_for_test(result, big->b, KILN_SLOT_ID(A, 2));
        const bool emptied = count_at(A, 2) == 0;
        tx_commit();
        received_deliver();
        check(emptied && g_rx_contents.size() == 1 && rxc_at(0).container == A && rxc_at(0).item == WOOD && rxc_at(0).went == 13 &&
                  !(rxc_at(0).flags & KILN_CONTENTS_INCOMPLETE),
              "contents: a stack thrown away: its 13 are named");
        // the same op with no call seen before it (another transaction threw it away earlier): reported, its number open
        fresh();
        rx_tx_ctor(big);
        put_inventory_empty_state(*big);
        op_add(6, KILN_SLOT_ID(A, 2), WOOD, 0, 0);
        tx_commit();
        received_deliver();
        check(g_rx_contents.size() == 1 && rxc_at(0).went == 1 && (rxc_at(0).flags & KILN_CONTENTS_INCOMPLETE),
              "contents: reusing the transaction, slot and item never reuses a previous count");

        fresh();
        tx_begin();
        put(A, 2, WOOD, 12);
        destroy::invoke_for_test(result, big->b, KILN_SLOT_ID(A, 2));
        op_add(0, KILN_SLOT_ID(A, 2), WOOD, 4, 0);
        put(A, 2, WOOD, 4);
        destroy::invoke_for_test(result, big->b, KILN_SLOT_ID(A, 2));
        tx_commit();
        received_deliver();
        check(g_rx_contents.size() == 1 && rxc_at(0).went == 12 && !(rxc_at(0).flags & KILN_CONTENTS_INCOMPLETE),
              "contents: two destroys of the same slot in one transaction keep their own counts");

        fresh();
        tx_begin();
        op_add(0, KILN_SLOT_ID(B2, 1), SWORD, 1, 0);
        g_rx_remove_inventory = B2;
        const bool removed = tx_commit();
        g_rx_remove_inventory = 0;
        comp(T_INV, B2, 96);
        received_deliver();
        check(removed && g_rx_contents.size() == 1 && rxc_at(0).container == B && rxc_at(0).came == 1 &&
                  (rxc_at(0).flags & KILN_CONTENTS_INCOMPLETE),
              "contents: a page removed during commit leaves the counts uncertain and the holder intact");

        // gear the commit creates in a chest: known by its item entity, so taking it out in the same step is nothing
        fresh();
        put(A, 6, SWORD, 1, 0);
        g_rx_create = {{KILN_SLOT_ID(A, 6), 0x777}};
        tx_begin();
        op_add(0, KILN_SLOT_ID(A, 6), SWORD, 1, 0);
        tx_commit();
        g_rx_create.clear();
        tx_begin();
        op_add(1, KILN_SLOT_ID(A, 6), SWORD, 1, 0x777);
        tx_commit();
        received_deliver();
        check(g_rx_contents.empty(), "contents: gear created and taken out in one step: nothing changed");

        // a read that faults inside the hook
        fresh();
        tx_begin();
        op_add(1, KILN_SLOT_ID(A2, 0), WOOD, 3, 0);
        g_rx_fault_owner_once = A2;
        set_read_other(&rx_read_other);
        const bool ran_once = tx_commit();
        set_read_other(&fake_read_other);
        received_deliver();
        check(ran_once && g_rx_contents.empty(), "contents: a faulting read: the commit still ran once, no row");

        // the last contents listener gone: takes are read by nobody again
        fresh();
        tx_begin();
        op_add(1, KILN_SLOT_ID(A, 0), WOOD, 1, 0);
        tx_commit();
        check(kReceivedTable.end(watcher) == KILN_OK, "contents: ended");
        tx_begin();
        op_add(1, KILN_SLOT_ID(A, 0), WOOD, 1, 0);
        tx_commit();
        received_deliver();
        check(g_rx_contents.empty() && g_rx_contents_calls == 0, "contents: after end nothing comes, not even what was waiting");
        E.contents_ok = false;
    }

    // 11. owners going away end their listeners; with none left nothing is queued
    kiln::retire::mark(43);
    HANDLE closed = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    std::thread retire;
    {
        std::lock_guard held(rcv::g_deliver_mu);
        retire = std::thread([&] { received_cancel_owner(43, false); SetEvent(closed); });
        check(WaitForSingleObject(closed, 2000) == WAIT_OBJECT_0, "received: retirement does not wait for delivery");
    }
    retire.join();
    CloseHandle(closed);
    received_cancel_owner(43);
    check(kReceivedTable.listen(43, &rx_listener2, nullptr, &second) == KILN_ERR_REVOKED,
          "received: a retired owner cannot register again");
    st = KilnItemsReceivedStatus{};
    st.size = sizeof st;
    check(kReceivedTable.status(&st) == KILN_OK && st.listeners == 0, "received: cancel_owner ends the owner's listeners");
    const int calls2 = g_rx_calls2;
    rx_tx_ctor(big);
    put_inventory_empty_state(*big);
    op_add(0, KILN_SLOT_ID(P, 0), IRON, 1, 0);
    g_rx_seen = RxCommitSeen{};
    call_commit(big->b);
    received_deliver();
    check(g_rx_seen.calls == 1 && g_rx_calls2 == calls2, "received: no listener left: the hook passes the commit through");

    // 12. (review-items-received) the off switch: faulted reads up to eight turn the event off until a restart; every
    // commit still runs once, status says why, new listeners are refused, and the hook reads nothing more
    uint64_t third = 0;
    check(kReceivedTable.listen(44, &rx_listener2, nullptr, &third) == KILN_OK, "received: a listener before the faults");
    int ran = 0;
    for (int i = 0; i < 8; ++i) {
        rx_tx_ctor(big);
        put_inventory_empty_state(*big);
        op_add(4, KILN_SLOT_ID(A2, 0), WOOD, 3, 0);
        op_add(5, KILN_SLOT_ID(P, 7), WOOD, 3, 0);
        g_rx_fault_owner_once = A2;
        set_read_other(&rx_read_other);
        g_rx_seen = RxCommitSeen{};
        call_commit(big->b);
        set_read_other(&fake_read_other);
        ran += g_rx_seen.calls;
    }
    st = KilnItemsReceivedStatus{};
    st.size = sizeof st;
    check(ran == 8 && kReceivedTable.status(&st) == KILN_OK && st.available == 0 && st.faults >= 8 &&
              std::strstr(st.detail, "turned off") != nullptr,
          "received: eight faulted reads: every commit ran once; status says off and why");
    uint64_t refused = 0;
    check(kReceivedTable.listen(45, &rx_listener2, nullptr, &refused) == KILN_ERR_UNAVAILABLE, "received: off: listen refused");
    g_rx_got2.clear();
    const uint64_t commits_before = st.commits;
    rx_tx_ctor(big);
    put_inventory_empty_state(*big);
    op_add(0, KILN_SLOT_ID(P, 0), IRON, 1, 0);
    g_rx_seen = RxCommitSeen{};
    call_commit(big->b);
    received_deliver();
    st = KilnItemsReceivedStatus{};
    st.size = sizeof st;
    check(g_rx_seen.calls == 1 && g_rx_got2.empty() && kReceivedTable.status(&st) == KILN_OK && st.commits == commits_before,
          "received: off: the hook passes the commit through unread, no row");
    delete big;
}

// ---------------------------------------------------------------------------------------------- take-unchanged ----
// The move history (0.2.0-dev.32.12, lane take-unchanged; history.h, kiln_items.h "move marks"): an item moved A -> B -> A
// keeps its item entity, its stamp and its slot, so a checked take submitted before the round trip took it (Sol
// reproduced it with two native run_move calls). The real commit hook (hooks_shim) records every committed move, Kiln's
// and the game's own; a read hands out move marks (read_marked's two halves around read_slots here) and a take with
// KILN_ITEMS_TAKE_UNMOVED refuses an item whose mark is not the read's any more. Its own process: hooks are never removed.
void move_history_unit_test() {
    MoveHistory h;
    const uint32_t five = 5, six = 6;
    check(h.now() == 0 && h.mark(5) == 0 && h.mark_seen(5, 9) == 0, "history: before the start every mark is 0 (unknown)");
    h.moved(&five, 1);
    check(h.size() == 0 && h.mark(5) == 0, "history: before the start nothing is recorded");
    check(h.start() && h.on(), "history: starts");
    const uint64_t floor = h.mark(5);
    check(floor != 0 && h.mark(6) == floor && h.now() == floor, "history: after the start every item entity has the floor");
    check(h.start() && h.mark(6) == floor, "history: a second start changes nothing");
    h.moved(&five, 1);
    const uint64_t m5 = h.mark(5);
    check(m5 > floor && h.mark(6) == floor && h.now() == m5, "history: a move gives the moved item entity a new mark, no other");
    check(h.mark_seen(5, floor) == floor && h.mark(5) != floor,
          "history: a mark newer than the read's snapshot is handed out as the snapshot, which it can never be again");
    check(h.mark_seen(6, m5) == floor && h.mark_seen(5, m5) == m5, "history: a mark older than the snapshot is handed out as is");
    const uint32_t both[2] = {five, six};
    h.moved(both, 2);
    check(h.mark(5) == h.mark(6) && h.mark(5) > m5, "history: one commit, one new mark for every item entity it moved");
    const uint64_t before = h.mark(6);
    h.forget();
    check(h.size() == 0 && h.forgets() == 1 && h.mark(6) > before && h.mark(7) == h.mark(6),
          "history: a forget makes every mark handed out so far stale (a new floor for all)");
    const uint64_t floor2 = h.mark(1);
    for (uint32_t e = 1; e <= MoveHistory::kMaxEntries + 1; ++e) h.moved(&e, 1);
    check(h.forgets() == 2 && h.size() == 0 && h.mark(1) > floor2 && h.mark(2) == h.mark(1),
          "history: one item entity more than the table holds forgets everything (never a pruned, stale-fresh mark)");
    h.kill();
    check(!h.on() && h.dead() && !h.start() && h.mark(1) == 0 && h.now() == 0, "history: killed: off for good, every mark 0");
}

bool original_commit_fault_test(void* tx) {
    __try {
        received_on_commit(tx, +[](void*) { RaiseException(0xe1230001, 0, 0, nullptr); });
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return true;
    }
    return false;
}

void take_unchanged_test() {
    move_history_unit_test();
    received_setup();
    received_world();
    set_remove_items(&rx_remove);
    set_add_items(&rx_add);
    E.instances_ok = true;
    stamps().reset();
    auto* big = new BigTx;
    FakeTx ftx;
    Access access;
    check(access_from_tx(&ftx, &access), "unchanged: the fake transaction's accessors check out");
    access.socket = socket_accessor(access, reinterpret_cast<uint64_t>(&g_type[T_GEM]));
    check(access.socket != 0, "unchanged: the program's WeaponGemSlot accessor is verified");
    constexpr uint32_t X = 7001, Y = 7002, Z = 7003, G = 7004;
    auto gear = [](uint32_t inv, uint32_t k, uint32_t pide) {
        put(inv, k, SWORD, 1, pide);
        comp(T_ITEMSTATE, pide, kItemStateSize)[0x0E] = 1u << 4;  // HasLevel, no gem slot
    };
    gear(A, 1, X);
    gear(A, 2, Y);
    gear(A, 3, Z);
    put(A, 0, WOOD, 9);
    // a read of A: read_marked's halves (items.cpp t_read_marked) around the slots a read gives
    struct Seen {
        uint64_t slot;
        uint32_t pide, stamp;
        uint64_t mark;
    };
    auto read = [&](uint32_t holder) {
        KilnItemsSlot rows[64];
        uint64_t marks[64];
        const uint64_t snapshot = history_read_begin();
        const uint32_t n = read_slots(access, holder, rows, 64);
        history_read_marks(rows, n, snapshot, marks);
        std::vector<Seen> out;
        for (uint32_t i = 0; i < n; ++i) out.push_back(Seen{rows[i].slot, rows[i].pide, rows[i].reserved, marks[i]});
        return out;
    };
    auto at = [](const std::vector<Seen>& v, uint64_t slot) {
        for (const Seen& s : v)
            if (s.slot == slot) return s;
        return Seen{slot, 0, 0, 0};
    };
    auto take = [&](uint32_t holder, const Seen& s, uint32_t item, uint32_t flags) {
        Job job;
        job.take = true;
        job.r.size = sizeof(KilnItemsRequest);
        job.r.flags = flags;
        job.r.entity = holder;
        job.r.item = item;
        job.r.count = 1;
        job.r.slot = s.slot;
        job.r.pide = s.pide;
        job.old_stamp = s.stamp;
        job.mark = (flags & KILN_ITEMS_TAKE_UNMOVED) ? s.mark : 0;
        KilnItemsResult res{};
        unsigned long code = 0;
        check(run_job(access, job, big->b, &res, &code), "unchanged: the take runs without a fault");
        return res;
    };
    auto move = [&](uint32_t from, uint64_t slot, uint32_t to, uint64_t to_slot) {  // Kiln's own move (Items.Move)
        MoveJob job;
        job.r.size = sizeof(KilnItemsMoveRequest);
        job.r.kind = KILN_MOVE_STACK;
        job.r.from = from;
        job.r.to = to;
        job.r.slot = slot;
        job.r.to_slot = to_slot;
        KilnItemsMoveResult res{};
        unsigned long code = 0;
        run_move(access, job, big->b, &res, &code);
        return res;
    };
    auto game_move = [&](uint64_t src, uint64_t dst) {  // the game's own drag: its slot transfer on its transaction, its commit
        rx_tx_ctor(big);
        put_inventory_empty_state(*big);
        Result12 out{};
        rx_transfer(&out, big->b, dst, src, 0);  // moves the stack, queues op 4 (take) and op 5 (put) with its item entity
        call_commit(big->b);
        return out.value;
    };
    constexpr uint32_t CHECKED = KILN_ITEMS_EXACT_SLOT | KILN_ITEMS_TAKE_CHECKED;
    constexpr uint32_t UNMOVED = CHECKED | KILN_ITEMS_TAKE_UNMOVED;

    // before anything starts the history: no hook, no marks
    check(history_available(), "unchanged: the history can run here (items.received's layout, the commit)");
    KilnItemsReceivedStatus st{};
    st.size = sizeof st;
    check(kReceivedTable.status(&st) == KILN_OK && st.hooked == 0 && !move_history().on(), "unchanged: nothing hooked yet");
    // the first marked read starts it: the hook goes in, every item entity has the floor
    std::vector<Seen> r0 = read(A);
    st = KilnItemsReceivedStatus{};
    st.size = sizeof st;
    check(kReceivedTable.status(&st) == KILN_OK && st.hooked == 1 && move_history().on(),
          "unchanged: the first marked read places the hook on the game's commit and starts the history");
    const Seen x0 = at(r0, KILN_SLOT_ID(A, 1)), y0 = at(r0, KILN_SLOT_ID(A, 2)), z0 = at(r0, KILN_SLOT_ID(A, 3)),
               w0 = at(r0, KILN_SLOT_ID(A, 0)), e0 = at(r0, KILN_SLOT_ID(A, 5));
    check(x0.pide == X && x0.stamp != 0 && x0.mark != 0 && y0.mark == x0.mark && z0.mark == x0.mark,
          "unchanged: gear gets a move mark (and its stamp); unmoved items share the floor");
    check(w0.mark == 0 && e0.mark == 0, "unchanged: a plain stack and an empty slot get no mark");
    std::vector<Seen> r0b = read(A);
    check(at(r0b, KILN_SLOT_ID(A, 1)).mark == x0.mark && at(r0b, KILN_SLOT_ID(A, 3)).mark == z0.mark,
          "unchanged: a second read of unmoved items gives the same marks");

    // 1. the reproduction: Kiln's own moves A -> B -> A, back into the same slot: same item entity, stamp and slot
    KilnItemsMoveResult out = move(A, KILN_SLOT_ID(A, 1), B, 0);
    check(out.status == KILN_ITEMS_DONE && item_at(A, 1) == 0, "unchanged: Kiln moves the sword out of the chest");
    uint64_t in_b = 0;
    for (uint32_t k = 0; k < 8; ++k)
        if (pide_at(B, k) == X) in_b = KILN_SLOT_ID(B, k);
    KilnItemsMoveResult back = move(B, in_b, A, KILN_SLOT_ID(A, 1));
    check(back.status == KILN_ITEMS_DONE && pide_at(A, 1) == X && stamp_for(X, SWORD) == x0.stamp,
          "unchanged: and back into the same slot: the same item entity, the same stamp");
    KilnItemsResult r = take(A, x0, SWORD, CHECKED | KILN_ITEMS_DRY_RUN);
    check(r.status == KILN_ITEMS_DONE, "unchanged: a checked take without a mark cannot tell (the hole: Done, dry run)");
    r = take(A, x0, SWORD, UNMOVED);
    check(r.status == KILN_ITEMS_SLOT_CHANGED && pide_at(A, 1) == X && !stamps().gone(X) && r.done == 0 &&
              std::strstr(r.message, "moved since the read"),
          "unchanged: round trip A -> B -> A: the read's mark is SlotChanged, nothing taken");
    // 2. an untouched item, while another one moved: taken with its mark
    r = take(A, y0, SWORD, UNMOVED);
    check(r.status == KILN_ITEMS_DONE && item_at(A, 2) == 0 && stamps().gone(Y), "unchanged: an untouched item is taken with its mark");
    // a read after the round trip: a new mark, and that one takes it
    const Seen x1 = at(read(A), KILN_SLOT_ID(A, 1));
    check(x1.pide == X && x1.mark != 0 && x1.mark != x0.mark && x1.stamp == x0.stamp,
          "unchanged: a read after the round trip: the same stamp, a new mark");
    r = take(A, x1, SWORD, UNMOVED | KILN_ITEMS_DRY_RUN);
    check(r.status == KILN_ITEMS_DONE && pide_at(A, 1) == X, "unchanged: the new mark takes it (dry run: nothing changes)");

    // 3. the game's own moves (a player's drag; not Kiln's transaction): out of the chest and back into the same slot
    check(game_move(KILN_SLOT_ID(A, 3), KILN_SLOT_ID(B, 6)) == 1 && pide_at(B, 6) == Z && item_at(A, 3) == 0,
          "unchanged: the game's transfer moves the third sword into chest B");
    check(game_move(KILN_SLOT_ID(B, 6), KILN_SLOT_ID(A, 3)) == 1 && pide_at(A, 3) == Z, "unchanged: and the game moves it back");
    r = take(A, z0, SWORD, UNMOVED);
    check(r.status == KILN_ITEMS_SLOT_CHANGED && pide_at(A, 3) == Z, "unchanged: a game-path round trip is detected: SlotChanged");
    // inside one holder and back (a drag to another slot of the chest and back): moved all the same
    const Seen z1 = at(read(A), KILN_SLOT_ID(A, 3));
    check(game_move(KILN_SLOT_ID(A, 3), KILN_SLOT_ID(A2, 7)) == 1 && game_move(KILN_SLOT_ID(A2, 7), KILN_SLOT_ID(A, 3)) == 1,
          "unchanged: the game moves it inside the chest and back");
    r = take(A, z1, SWORD, UNMOVED);
    check(r.status == KILN_ITEMS_SLOT_CHANGED && pide_at(A, 3) == Z, "unchanged: a move inside one holder and back: SlotChanged");

    // the other checks still hold with a good mark: the stamp, the gem slot
    Seen z2 = at(read(A), KILN_SLOT_ID(A, 3));
    Seen forged = z2;
    forged.stamp += 1;
    r = take(A, forged, SWORD, UNMOVED);
    check(r.status == KILN_ITEMS_SLOT_CHANGED && std::strstr(r.message, "stamp"), "unchanged: a good mark with a wrong stamp: SlotChanged");
    gear(A, 4, G);
    comp(T_ITEMSTATE, G, kItemStateSize)[0x0F] = 1;  // HasWeaponGemSlot (1 << 8 of the u16 at 0x0E)
    {
        auto& c = comp(T_GEM, G, 12);
        const uint32_t gem = 0x77, one = 1, gem_pide = 7099;
        std::memcpy(c.data(), &gem, 4);
        std::memcpy(c.data() + 4, &one, 4);
        std::memcpy(c.data() + 8, &gem_pide, 4);
    }
    r = take(A, at(read(A), KILN_SLOT_ID(A, 4)), SWORD, UNMOVED);
    check(r.status == KILN_ITEMS_GEM_SOCKETED && pide_at(A, 4) == G, "unchanged: an unmoved item with a gem: still GemSocketed");

    // The per-thread history scratch must be freed when a transient commit thread exits, not leaked for the process.
    rx_tx_ctor(big);
    bool scratch_allocated = false;
    std::thread scratch_thread([&] {
        count_history_arrays = true;
        received_on_commit(big->b, +[](void*) {});
        scratch_allocated = live_history_arrays.load() == 1;
        count_history_arrays = false;
    });
    scratch_thread.join();
    check(scratch_allocated && live_history_arrays.load() == 0, "unchanged: a terminated commit thread releases its history scratch");

    // A read after the hook recorded the ops but BEFORE the original commit finishes must not get a usable mark.
    // That commit can move the piece out and back, or forget an unreadable list, after this read. Run the reader on
    // another thread while the original is held here, then take after it returns (no timing-dependent sleeps).
    static Seen during{};
    static KilnItemsSlot during_slot{};
    during_slot = {};
    during_slot.slot = KILN_SLOT_ID(A, 3);
    during_slot.item = SWORD;
    during_slot.count = 1;
    during_slot.pide = Z;
    during_slot.reserved = z2.stamp;
    auto read_in_original = +[](void*) {
        std::thread reader([] {
            const uint64_t snapshot = history_read_begin();
            uint64_t mark = 0;
            history_read_marks(&during_slot, 1, snapshot, &mark);
            during = {during_slot.slot, during_slot.pide, during_slot.reserved, mark};
        });
        reader.join();
    };
    rx_tx_ctor(big);
    op_add(4, KILN_SLOT_ID(A, 3), SWORD, 1, Z);
    op_add(5, KILN_SLOT_ID(A, 3), SWORD, 1, Z);
    received_on_commit(big->b, read_in_original);
    check(during.mark != 0, "unchanged: a read overlapping a commit keeps a nonzero mark (never the unchecked fallback)");
    r = take(A, during, SWORD, UNMOVED | KILN_ITEMS_DRY_RUN);
    check(r.status == KILN_ITEMS_SLOT_CHANGED, "unchanged: a read inside the original commit is stale after it returns");
    const Seen after_commit = at(read(A), KILN_SLOT_ID(A, 3));
    r = take(A, after_commit, SWORD, UNMOVED | KILN_ITEMS_DRY_RUN);
    check(r.status == KILN_ITEMS_DONE, "unchanged: a read after the original commit completes is usable");
    rx_tx_ctor(big);
    const uint8_t* absent_ops = nullptr;
    const uint64_t absent_count = 1;
    std::memcpy(big->b + 0xF0, &absent_ops, 8);
    std::memcpy(big->b + 0xF8, &absent_count, 8);
    received_on_commit(big->b, read_in_original);
    r = take(A, during, SWORD, UNMOVED | KILN_ITEMS_DRY_RUN);
    check(during.mark != 0 && r.status == KILN_ITEMS_SLOT_CHANGED,
          "unchanged: a read inside a commit with an unreadable op list is stale, not a fresh floor");

    rx_tx_ctor(big);
    check(original_commit_fault_test(big->b), "unchanged: an SEH fault in the original commit is propagated");
    check(move_history().now() != MoveHistory::kStaleMark,
          "unchanged: an original-commit fault releases the in-flight read guard");

    // 4. fail closed: a commit whose op list cannot be read forgets every mark (a take naming an old one is refused)
    z2 = at(read(A), KILN_SLOT_ID(A, 3));
    rx_tx_ctor(big);
    {
        const uint8_t* bad = reinterpret_cast<const uint8_t*>(0x10);
        const uint64_t one = 1;
        std::memcpy(big->b + 0xF0, &bad, 8);
        std::memcpy(big->b + 0xF8, &one, 8);
    }
    g_rx_seen = RxCommitSeen{};
    call_commit(big->b);
    check(g_rx_seen.calls == 1, "unchanged: a commit whose op list faults still commits once");
    r = take(A, z2, SWORD, UNMOVED);
    check(r.status == KILN_ITEMS_SLOT_CHANGED && pide_at(A, 3) == Z, "unchanged: after a faulting commit every earlier mark is stale");
    z2 = at(read(A), KILN_SLOT_ID(A, 3));
    rx_tx_ctor(big);
    op_add(4, KILN_SLOT_ID(B, 0), IRON, 1, 0);
    {
        const uint64_t many = 20000;  // more ops than the history reads
        std::memcpy(big->b + 0xF8, &many, 8);
    }
    call_commit(big->b);
    r = take(A, z2, SWORD, UNMOVED | KILN_ITEMS_DRY_RUN);
    check(r.status == KILN_ITEMS_SLOT_CHANGED, "unchanged: an op list too long to read whole forgets every mark too");
    // a world that closed (or ids that start again) forgets them as well
    z2 = at(read(A), KILN_SLOT_ID(A, 3));
    history_forget("the test closed the world");
    r = take(A, z2, SWORD, UNMOVED | KILN_ITEMS_DRY_RUN);
    check(r.status == KILN_ITEMS_SLOT_CHANGED, "unchanged: a world reset makes every mark stale");
    // a plain stack's move records nothing; gear moving with plain stacks in one commit is recorded
    z2 = at(read(A), KILN_SLOT_ID(A, 3));
    check(game_move(KILN_SLOT_ID(A, 0), KILN_SLOT_ID(B, 7)) == 9, "unchanged: the game moves the wood");
    r = take(A, z2, SWORD, UNMOVED | KILN_ITEMS_DRY_RUN);
    check(r.status == KILN_ITEMS_DONE, "unchanged: another stack's move leaves the sword's mark alone");

    // 5. submit's check of the request (items.cpp submit calls it)
    {
        KilnItemsUnmovedTakeRequest u{};
        u.checked.base.size = sizeof u;
        u.checked.base.flags = UNMOVED;
        u.checked.base.entity = A;
        u.checked.base.item = SWORD;
        u.checked.base.count = 1;
        u.checked.base.slot = KILN_SLOT_ID(A, 3);
        u.checked.base.pide = Z;
        u.checked.stamp = z2.stamp;
        u.mark = z2.mark;
        check(checked_take_request_valid(&u.checked.base), "unchanged request: a whole request with a mark is valid");
        auto refused = [&](auto change, const char* text) {
            KilnItemsUnmovedTakeRequest b = u;
            change(b);
            check(!checked_take_request_valid(&b.checked.base), text);
        };
        refused([](KilnItemsUnmovedTakeRequest& b) { b.mark = 0; }, "unchanged request: the flag with mark 0: refused");
        refused([](KilnItemsUnmovedTakeRequest& b) { b.checked.base.pide = 0; b.checked.stamp = 0; }, "unchanged request: no item entity: refused");
        refused([](KilnItemsUnmovedTakeRequest& b) { b.checked.base.size = sizeof(KilnItemsCheckedTakeRequest); },
                "unchanged request: the flag in a 48-byte request: refused");
        refused([](KilnItemsUnmovedTakeRequest& b) { b.checked.base.size = sizeof(KilnItemsRequest); },
                "unchanged request: the flag in a 40-byte request: refused");
        refused([](KilnItemsUnmovedTakeRequest& b) { b.checked.base.flags = CHECKED; },
                "unchanged request: a mark without the flag (it would go unchecked): refused");
        refused([](KilnItemsUnmovedTakeRequest& b) { b.checked.reserved = 1; }, "unchanged request: a reserved word: refused");
        KilnItemsUnmovedTakeRequest plain = u;
        plain.checked.base.flags = CHECKED;
        plain.mark = 0;
        check(checked_take_request_valid(&plain.checked.base), "unchanged request: 56 bytes, no flag, no mark: a checked take as before");
        plain.checked.base.size = sizeof(KilnItemsCheckedTakeRequest);
        check(checked_take_request_valid(&plain.checked.base), "unchanged request: the 32.11 request is still valid");
    }

    // 6. the history turns itself off after 8 faults: marks 0, a take naming a mark is Unavailable, takes without one work
    z2 = at(read(A), KILN_SLOT_ID(A, 3));
    for (int i = 0; i < 8; ++i) {
        rx_tx_ctor(big);
        const uint8_t* bad = reinterpret_cast<const uint8_t*>(0x10);
        const uint64_t one = 1;
        std::memcpy(big->b + 0xF0, &bad, 8);
        std::memcpy(big->b + 0xF8, &one, 8);
        call_commit(big->b);
    }
    check(!history_available() && !move_history().on() && history_read_begin() == 0,
          "unchanged: 8 faults turn the history off until a restart (no marks, KILN_ITEMS_HAS_MOVE_MARKS clear)");
    r = take(A, z2, SWORD, UNMOVED);
    check(r.status == KILN_ITEMS_UNAVAILABLE && pide_at(A, 3) == Z, "unchanged: a take naming a mark with the history off: Unavailable");
    const Seen z3 = at(read(A), KILN_SLOT_ID(A, 3));
    check(z3.mark == 0, "unchanged: reads give no marks then");
    r = take(A, z3, SWORD, CHECKED);
    check(r.status == KILN_ITEMS_DONE && item_at(A, 3) == 0, "unchanged: a checked take without a mark still works (as in 32.11)");
    set_remove_items(nullptr);
    set_add_items(nullptr);
    delete big;
}

void keep_amount_test() {
    FakeTx tx;
    Result12 out[3]{};
    namespace qs = kiln::gate::functions::items::quickStack;
    check(!gf_test_shim::entry_sub_count(qs::kStableId), "amount: no rule, no hook");
    set_slot_transfer_amount(&fake_amount);
    uint64_t low = 0, high = 0, locked = 0;
    KilnItemsTransferRule r{sizeof r, KILN_TRANSFER_KEEP_AMOUNT, 0, A, WOOD, 0, 0};
    check(xfer_add_rule(7, &r, &low) == KILN_ERR_INVALID_ARGUMENT, "amount: zero is invalid");
    r.reserved = 6;
    check(xfer_add_rule(7, &r, &low) == KILN_OK, "amount: a source can keep part of an item");
    r.reserved = 11;
    check(xfer_add_rule(8, &r, &high) == KILN_OK, "amount: a second owner can keep more");
    check(xfer_kept_amount(A, WOOD, KILN_TRANSFER_ANY) == 11 && !xfer_kept_amount(B, WOOD, KILN_TRANSFER_ANY),
          "amount: the read is per source");
    fill_for_transfer();
    tx.words[7] = nullptr;
    call_qs(B, A, tx, out);
    check(total(WOOD, {A, A2}) == 11 && total(WOOD, {B, B2}) == 102 && out->value == 7,
          "amount: station quick stack without Fuel keeps the larger amount across both stacks (113 wood)");
    xfer_end_owner(8);
    fill_for_transfer();
    call_ma(A, B, tx, out);
    check(xfer_kept_amount(A, WOOD, KILN_TRANSFER_ANY) == 6 &&
          total(WOOD, {A, A2}) == 6 && total(WOOD, {B, B2}) == 107,
          "amount: unload leaves the other mod's rule for move all (113 wood)");
    KilnItemsTransferRule k{sizeof k, KILN_TRANSFER_KEEP_SLOT, 0, 0, 0, 0, KILN_SLOT_ID(A, 2)};
    check(xfer_add_rule(7, &k, &locked) == KILN_OK, "amount: also keep a slot");
    fill_for_transfer();
    call_qs(B, A, tx, out);
    check(count_at(A, 2) == 4 && count_at(A, 0) == 2 && total(WOOD, {B, B2}) == 107,
          "amount: locked wood counts toward the six, and stays in place");
    xfer_end(locked);
    fill_for_transfer();
    for (auto page : {B, B2}) for (uint32_t i = 0; i < 8; ++i) put(page, i, WOOD, 250);
    call_qs(B, A, tx, out);
    check(total(WOOD, {A, A2}) == 13 && total(WOOD, {B, B2}) == 4000, "amount: full chest, 4013 wood");
    put(B, 0, WOOD, 245);
    call_qs(B, A, tx, out);
    check(total(WOOD, {A, A2}) == 8 && total(WOOD, {B, B2}) == 4000, "amount: only five fit, 4008 wood");
    reset_world();
    put(A, 0, WOOD, 9);
    call_qs(B, A, tx, out);
    check(total(WOOD, {A, A2}) == 9 && !total(WOOD, {B, B2}), "amount: quick stack never starts a new item");
    tx.words[7] = &g_type[T_FUEL];
    set_tx_ctor(&fake_tx_ctor);
    set_tx_init(&fake_tx_init);
    set_commit(&fake_tx_noop);
    set_rollback(&fake_tx_rollback);
    set_free_arrays(&fake_tx_noop);
    Access a;
    check(access_from_tx(&tx, &a), "amount: usable transaction");
    MoveJob job{};
    job.r.size = sizeof job.r;
    job.r.kind = KILN_MOVE_STACK;
    job.r.from = A;
    job.r.to = B;
    job.r.slot = KILN_SLOT_ID(A, 0);
    KilnItemsMoveResult res{};
    unsigned long code = 0;
    check(run_move(a, job, reinterpret_cast<uint8_t*>(&tx), &res, &code) &&
          res.status == KILN_ITEMS_PARTIAL && res.done == 3 && res.requested == 9 &&
          total(WOOD, {A, A2}) == 6 && total(WOOD, {B, B2}) == 3,
          "amount: Kiln's own stack move reports the three it may move (9 wood)");
    put(A, 0, WOOD, 9);
    job.r.kind = KILN_MOVE_QUICK_STACK;
    job.r.slot = 0;
    const auto before = g_comps;
    g_amount_eats = 1;
    check(run_move(a, job, reinterpret_cast<uint8_t*>(&tx), &res, &code) &&
          res.status == KILN_ITEMS_REFUSED && !res.done && g_comps == before && total(WOOD, {A, B}) == 12,
          "amount: refusal after taking the surplus rolls back all 12 wood");
    g_amount_eats = 0;
    xfer_end_owner(7);
}

namespace deposit_fixture {
namespace fns = kiln::gate::functions;
KilnMidFn mid = nullptr;
void* user = nullptr;
KilnHooksApi hooks{};
KilnGateFunctionsApi gate{};
KilnApi api{};
uint32_t current = 0;
int actions = 0;
deposit::Collect collect_fn;
deposit::Prop prop_fn;
void game_collect(void*, void*, void*, bool, void*) {}
void* game_prop(void* program, uint32_t entity) { return entity == current ? program : nullptr; }
enum Interrupt { None, Leave, Unload, Vanish, Lose, Double, Save, EarlierChest, Deadline };
Interrupt interrupt = None;
uint32_t saved = 0;
Result12* __fastcall game_qs(Result12* out, void* tx, uint32_t to, uint32_t from, void* arg) {
    fake_quick_stack(out, tx, to, from, arg);
    ++actions;
    if (interrupt == Leave) player_present = false;
    if (interrupt == Unload) deposit::end_owner(23);
    if (interrupt == Vanish) chest_present = false;
    if (interrupt == Lose) put(B, 0, WOOD, count_at(B, 0) - 1);
    if (interrupt == Double) put(B, 0, WOOD, count_at(B, 0) + 1);
    if (interrupt == Save) saved = total(WOOD, {A, A2, B, B2});
    if (interrupt == EarlierChest && to == 300) put(B, 0, WOOD, count_at(B, 0) - 1);
    return out;
}
bool drive(FakeTx& tx, uint32_t player, bool real = false, bool mismatch = false) {
    current = player;
    void* data[16]{};
    deposit::List list{data, real ? 1u : 0u, 16};
    KilnRegisters regs{};
    regs.r15 = reinterpret_cast<uintptr_t>(tx.words[0]);
    regs.rcx = reinterpret_cast<uintptr_t>(&list) + (mismatch ? 8 : 0);
    mid(&regs, user);
    collect_fn(&list, nullptr, nullptr, false, nullptr);
    if (!data[0]) return false;
    check(list.count == 1 && prop_fn(tx.words[0], 0) == tx.words[0], "deposit: stand-in only in the marked pass");
    const auto before = g_comps;
    Result12 result{};
    auto mark = static_cast<deposit::Event*>(data[0])->mark;
    auto r = fns::items::areaDeposit::invoke_for_test(&result, &tx, player, 0, &mark);
    check(r.ok() && r.value == &result, "deposit: marked payload reached the typed game function");
    if (interrupt == Deadline) {
        deposit::jobs.at(mark.ticket)->deadline = 0;
        uint32_t state = 0, count = 0;
        check(deposit::take(mark.ticket, &state, nullptr, 0, &count) == KILN_OK &&
              state == KILN_DEPOSIT_PENDING && deposit::writer.load() == mark.ticket,
              "deposit: polling after expiry cannot release a live transaction or report NotRun");
    }
    if (result.error) {
        g_comps = before;
        fns::items::inventoryRollback::call(items_owner(), &tx);
    }
    else call_commit(&tx);
    return true;
}
}

void deposit_test() {
    using namespace kitems::deposit;
    using namespace deposit_fixture;
    check(gf_test_shim::state().entry_sub_attempts == 0 && !waiting() && !installed,
          "deposit: no mod, no hook, no player or chest read");
    KilnRegisters regs{};
    regs.r15 = 1;  // would fault if treated as a program
    capture(regs);
    check(!pass.program, "deposit: even a previously installed hook ignores the next idle pass");
    hooks.header = {sizeof hooks, KILN_HOOKS_VERSION};
    hooks.mid2_checked = [](KilnOwner, uintptr_t, const KilnHookOrder*, KilnMidFn fn, void* use, KilnHandle* out,
                            uint32_t* unchecked) -> KilnResult {
        mid = fn; user = use; *out = 1; *unchecked = 0; return KILN_OK;
    };
    gate = *gf_test_shim::api();
    gate.wrap_call = [](KilnOwner, KilnStr key, const KilnHookOrder*, void* fn, void** orig, KilnHandle* out) -> KilnResult {
        if (std::string(key.ptr, key.len) == "items.areaDepositTrigger#depositEvents") {
            collect_fn = reinterpret_cast<Collect>(fn); *orig = reinterpret_cast<void*>(&game_collect);
        } else {
            prop_fn = reinterpret_cast<Prop>(fn); *orig = reinterpret_cast<void*>(&game_prop);
        }
        *out = 1;
        return KILN_OK;
    };
    fns::bind(&gate);
    api = *hooks_shim::api();
    api.on_tick_thread = [] { return true; };
    api.feature = [](KilnStr) { return true; };
    api.server_world = [] { return reinterpret_cast<uintptr_t>(g_storage_bytes) - 8; };
    api.symbol = [](KilnStr, uintptr_t* out) -> KilnResult { *out = 123; return KILN_OK; };
    api.service = [](KilnStr, uint32_t) -> const void* { return &hooks; };
    deposit_api = &api;
    E.world_storage = 8;
    auto current_id = fns::world::currentEntityId::set_fake([](void*, void* out) {
        *static_cast<uint32_t*>(out) = current; return out;
    });
    int vanilla = 0;
    auto game = fns::items::areaDeposit::set_fake([&](void* out, void*, uint32_t, uint32_t, void*) {
        ++vanilla;
        return out;
    });
    set_commit(&fake_tx_noop);
    set_rollback(&fake_tx_noop);
    set_quick_stack(&game_qs);
    set_slot_transfer_amount(&fake_amount);
    FakeTx tx;
    tx.words[7] = nullptr;
    uint64_t ticket = 0;
    uint32_t n = 0, state = 0;
    KilnDepositRow rows[32]{};
    auto request = [&](uint32_t player) { return area(23, player, 0, 0, 0, &ticket) == KILN_OK; };
    auto take_result = [&] { return take(ticket, &state, rows, 32, &n) == KILN_OK; };
    check(targets(A, 0, 0, nullptr, 0, &n) == KILN_ERR_BUFFER_TOO_SMALL && n == 1 && !mid,
          "deposit: listing chests does not install any hooks");
    check(request(A) && mid && collect_fn && prop_fn, "deposit: lazy installation on request");
    if (!mid || !collect_fn || !prop_fn) return;
    pass = {tx.words[0], nullptr, A, ticket};
    Mark unrelated{ticket, 0};
    Result12 ordinary{};
    check(fns::items::areaDeposit::invoke_for_test(&ordinary, &tx, A, 0, &unrelated).ok() &&
          vanilla == 1 && !actions && pass.ticket == ticket,
          "deposit: even a matching ticket without its check word leaves the game event alone");
    pass = {};
    put(A, 0, WOOD, 10);
    put(B, 0, WOOD, 5);
    check(!drive(tx, P) && !drive(tx, A, true) && !drive(tx, A, false, true) && !actions,
          "deposit: another player, a real event and an unpaired vector are untouched");
    E.world_storage = 9;
    check(!drive(tx, A) && !actions, "deposit: a prediction world with the same player cannot claim the request");
    E.world_storage = 8;
    check(drive(tx, A) && take(ticket, &state, nullptr, 0, &n) == KILN_ERR_BUFFER_TOO_SMALL && n == 1 &&
          take_result() && state == KILN_DEPOSIT_DONE && rows[0].item == WOOD && rows[0].chest == B && rows[0].count == 10 &&
          !total(WOOD, {A, A2}) && total(WOOD, {B, B2}) == 15, "deposit: receipt only after commit, all 15 wood");
    for (Interrupt how : {Leave, Unload, Vanish, Lose, Double, Save, Deadline}) {
        interrupt = how;
        reset_world();
        put(A, 0, WOOD, 10);
        put(B, 0, WOOD, 5);
        const auto before = g_comps;
        const bool sent = request(A) && drive(tx, A);
        const bool got = take_result();
        check(sent && total(WOOD, {A, A2, B, B2}) == 15 &&
              (how == Deadline ? got && count_at(B, 0) == 15 && state == KILN_DEPOSIT_DONE :
               how == Save ? got && saved == 15 && state == KILN_DEPOSIT_DONE :
               g_comps == before && (how == Unload ? !got : got && state == KILN_DEPOSIT_REFUSED && !n)),
              how == Leave ? "deposit: player leaves, all 15 rolled back" :
              how == Unload ? "deposit: mod unloads, all 15 rolled back" :
              how == Vanish ? "deposit: chest disappears, all 15 rolled back" :
              how == Lose ? "deposit: one missing, all 15 rolled back" :
              how == Double ? "deposit: one duplicated, all 15 rolled back" :
              how == Deadline ? "deposit: late commit reports the actual 15 wood" :
              "deposit: save snapshot during the transaction and after commit both have 15");
        chest_present = player_present = true;
    }
    interrupt = None;
    second_chest = true;
    reset_world();
    make_setup(300, {300, 301});
    put(A, 0, WOOD, 10);
    put(A, 1, IRON, 8);
    put(B, 0, WOOD, 5);
    put(300, 0, IRON, 3);
    auto start = g_comps;
    interrupt = EarlierChest;
    check(request(A) && drive(tx, A) && take_result() && state == KILN_DEPOSIT_REFUSED && g_comps == start &&
          total(WOOD, {A, B}) == 15 && total(IRON, {A, 300}) == 11,
          "deposit: a later handler changes an earlier chest, both roll back");
    interrupt = None;
    check(request(A) && drive(tx, A) && take_result() && n == 2 && rows[0].chest == B && rows[1].chest == 300 &&
          count_at(B, 0) == 15 && count_at(300, 0) == 11 && !total(WOOD, {A}) && !total(IRON, {A}),
          "deposit: one transaction commits 15 wood and 11 iron in different chests");
    g_comps = start;
    check(area(23, A, 0, 0, 1, &ticket) == KILN_OK && drive(tx, A) && take_result() && n == 2 &&
          rows[1].reason == KILN_DEPOSIT_NO_MATCH && count_at(B, 0) == 15 && count_at(A, 1) == 8 && count_at(300, 0) == 3,
          "deposit: one chest limit leaves the unmatched iron in the bag");
    second_chest = false;
    reset_world();
    put(A, 0, WOOD, 10);
    put(P, 0, WOOD, 5);
    for (auto page : {B, B2}) for (unsigned i = 0; i < 8; ++i) put(page, i, WOOD, 250);
    put(B, 0, WOOD, 248);
    check(request(A), "deposit: first player queues before the chest fills");
    const auto first = ticket;
    check(request(P) && drive(tx, P) && take_result() && count_at(P, 0) == 3 && total(WOOD, {B, B2}) == 4000,
          "deposit: second player fills the last two spots, 4013 wood");
    ticket = first;
    check(drive(tx, A) && take_result() && n == 1 && rows[0].reason == KILN_DEPOSIT_NO_ROOM &&
          total(WOOD, {A, B, B2, P}) == 4013 && count_at(A, 0) == 10, "deposit: no longer fits, 4013 wood");
    reset_world();
    for (auto page : {A, A2}) for (unsigned i = 0; i < 8; ++i) put(page, i, WOOD, 1);
    put(B, 0, WOOD, 1);
    uint64_t handle = 0;
    KilnItemsTransferRule r{sizeof r, KILN_TRANSFER_KEEP_AMOUNT, 0, A, WOOD, 6, 0};
    check(xfer_add_rule(7, &r, &handle) == KILN_OK && request(A) && drive(tx, A) && take_result() &&
          total(WOOD, {A, A2}) == 6 && total(WOOD, {B, B2}) == 11 && n == 2 && rows[1].reason == KILN_DEPOSIT_KEPT,
          "deposit: full bags, keep six, 17 wood");
    xfer_end(handle);
    check(request(A) && deposit::cancel_ticket(ticket) && !drive(tx, A) && !take_result() &&
          total(WOOD, {A, A2, B, B2}) == 17, "deposit: retiring a managed caller releases its ticket without moving anything");
    {   // a chest that takes only iron (containers.cpp): the player's deposit passes by with the wood
        reset_world();
        put(A, 0, WOOD, 10);
        put(A, 1, IRON, 8);
        put(B, 0, WOOD, 5);
        put(B, 1, IRON, 1);
        kitems::containers::g_ready = true;
        const uint32_t iron[] = {IRON};
        check(kitems::containers::t_set_placed(B, iron, 1) == KILN_OK && request(A) && drive(tx, A) && take_result() &&
                  count_at(B, 1) == 9 && count_at(A, 0) == 10 && count_at(B, 0) == 5 && n == 2 && rows[0].item == IRON &&
                  rows[1].item == WOOD && rows[1].reason == KILN_DEPOSIT_PROTECTED,
              "deposit: a chest that takes only iron: 8 iron in, 10 wood stay, said as protected");
        kitems::containers::t_clear();
        check(request(A) && drive(tx, A) && take_result() && count_at(B, 0) == 15, "deposit: its filter gone, the wood goes in");
    }
    check(request(A), "deposit: queue before close");
    deposit::world_reset();
    check(!waiting() && !drive(tx, A) && !take_result(), "deposit: no old request in a new world");
}

#include "station_use_fixture.h"
#include "containers_fixture.h"

const uint8_t* g_test_storage() { return g_storage_bytes; }

int main(int argc, char** argv) {
    setup_engine();
    const std::string mode = argc > 1 ? argv[1] : "all";
    if (mode == "chest") { chest_move_test(); return failures ? EXIT_FAILURE : EXIT_SUCCESS; }
    if (mode == "station-use") {
        station_fixture::test();
        std::printf("station use test: %d failure(s)\n", failures);
        return failures ? EXIT_FAILURE : EXIT_SUCCESS;
    }
    if (mode == "containers") {
        containers_fixture::test();
        std::printf("items containers test: %d failure(s)\n", failures);
        return failures ? EXIT_FAILURE : EXIT_SUCCESS;
    }
    if (mode == "deposit") {
        deposit_test();
        std::printf("items deposit test: %d failure(s)\n", failures);
        return failures ? EXIT_FAILURE : EXIT_SUCCESS;
    }
    if (mode == "amount") {
        keep_amount_test();
        std::printf("items move test (%s): %d failure(s)\n", mode.c_str(), failures);
        return failures ? EXIT_FAILURE : EXIT_SUCCESS;
    }
    if (mode == "checked") { checked_move_test(); return failures ? EXIT_FAILURE : EXIT_SUCCESS; }
    if (mode == "within") {
        within_move_test();
        std::printf("items move test (%s): %d failure(s)\n", mode.c_str(), failures);
        return failures ? EXIT_FAILURE : EXIT_SUCCESS;
    }
    if (mode == "storage") { storage_guard_test(); return failures ? EXIT_FAILURE : EXIT_SUCCESS; }
    if (mode == "part") {
        part_move_test();
        std::printf("items move test (%s): %d failure(s)\n", mode.c_str(), failures);
        return failures ? EXIT_FAILURE : EXIT_SUCCESS;
    }
    if (mode == "give-equip") { give_equip_test(); return failures ? EXIT_FAILURE : EXIT_SUCCESS; }
    if (mode == "take-unchanged") {
        take_unchanged_test();
        std::printf("items move test (%s): %d failure(s)\n", mode.c_str(), failures);
        return failures ? EXIT_FAILURE : EXIT_SUCCESS;
    }
    if (mode == "received") {
        received_test();
        std::printf("items move test (%s): %d failure(s)\n", mode.c_str(), failures);
        return failures ? EXIT_FAILURE : EXIT_SUCCESS;
    }
    if (mode == "review") {
        review_tests();
        std::printf("items move test (%s): %d failure(s)\n", mode.c_str(), failures);
        return failures ? EXIT_FAILURE : EXIT_SUCCESS;
    }
    if (mode == "replace") {
        replace_test();
        std::printf("items move test (%s): %d failure(s)\n", mode.c_str(), failures);
        return failures ? EXIT_FAILURE : EXIT_SUCCESS;
    }
    if (mode == "replace-stack") {
        replace_stack_test();
        std::printf("items move test (%s): %d failure(s)\n", mode.c_str(), failures);
        return failures ? EXIT_FAILURE : EXIT_SUCCESS;
    }
    if (mode == "checked-take") {
        checked_take_test();
        std::printf("items move test (%s): %d failure(s)\n", mode.c_str(), failures);
        return failures ? EXIT_FAILURE : EXIT_SUCCESS;
    }
    if (mode == "stamps") {
        stamps_mode_test();
        std::printf("items move test (%s): %d failure(s)\n", mode.c_str(), failures);
        return failures ? EXIT_FAILURE : EXIT_SUCCESS;
    }
    if (mode == "move-off") {
        move_off_test();
        std::printf("items move test (%s): %d failure(s)\n", mode.c_str(), failures);
        return failures ? EXIT_FAILURE : EXIT_SUCCESS;
    }
    if (mode == "links") {
        link_test();
        std::printf("items move test (%s): %d failure(s)\n", mode.c_str(), failures);
        return failures ? EXIT_FAILURE : EXIT_SUCCESS;
    }
    if (mode == "partial-install") {
        partial_install_test();
        std::printf("items move test (%s): %d failure(s)\n", mode.c_str(), failures);
        return failures ? EXIT_FAILURE : EXIT_SUCCESS;
    }
    if (mode == "station-fuel") {
        station_fuel_test();
        std::printf("items move test (%s): %d failure(s)\n", mode.c_str(), failures);
        return failures ? EXIT_FAILURE : EXIT_SUCCESS;
    }
    if (mode == "chain-before" || mode == "chain-after") {
        chain_test(mode == "chain-before");
        std::printf("items move test (%s): %d failure(s)\n", mode.c_str(), failures);
        return failures ? EXIT_FAILURE : EXIT_SUCCESS;
    }
    chest_move_test();
    setup_engine();
    checked_move_test();
    setup_engine();
    within_move_test();
    setup_engine();
    part_move_test();
    setup_engine();
    logic_tests();
    issue109_logic();
    setup_engine();
    engine_tests();
    setup_engine();
    issue109_engine();
    setup_engine();
    hide_fault_test();
    setup_engine();
    hook_tests();
    std::printf("items move test: %d failure(s)\n", failures);
    return failures ? EXIT_FAILURE : EXIT_SUCCESS;
}

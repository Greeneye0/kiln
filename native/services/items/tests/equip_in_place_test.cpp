// SPDX-License-Identifier: MIT
// Host test of kiln.items' equip_impl, equip_request_valid and equip_submit with fake accessors, fake transaction engine,
// and fake player storage guards (#186: in-place equip from player storage and unequip of storage-selected items).
#include <cstddef>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <array>
#include <map>
#include <memory>
#include <vector>

#include "services/game_functions_core.h"

using SIZE_T = size_t;
constexpr unsigned long MEM_COMMIT = 0x1000u, MEM_RESERVE = 0x2000u, PAGE_READWRITE = 0x04u;
inline void* VirtualAlloc(void*, SIZE_T sz, unsigned long, unsigned long) { return std::calloc(1, sz); }
inline void VirtualFree(void* p, SIZE_T, unsigned long) { std::free(p); }
inline unsigned long GetExceptionCode() { return 0; }
void* _aligned_malloc(size_t, size_t);
#include "../equip.cpp"

namespace kitems {
Engine E{};
namespace {

int passed = 0, failed = 0;
#define CHECK(x) ((x) ? ++passed : (++failed, std::printf("FAIL line %d: %s\n", __LINE__, #x)))

constexpr uint32_t kItemArrow = 0x1001;
constexpr uint32_t kItemEternalArrow = 0x1002;
constexpr uint32_t kItemSpell = 0x1003;
constexpr uint32_t kItemEternalSpell = 0x1004;
constexpr uint32_t kItemBait = 0x1005;
constexpr uint32_t kItemBow = 0x1006;
constexpr uint32_t kItemRing = 0x1007;
constexpr uint32_t kItemSword = 0x1008;
constexpr uint32_t kItemUnknown = 0x1009;

constexpr uint32_t kPlayer1 = 1;
constexpr uint32_t kSetupP1 = 10;
constexpr uint32_t kBpPage = 100;
constexpr uint32_t kEqPage = 101;
constexpr uint32_t kCurPage = 103;
constexpr uint32_t kStoreARoot = 200;
constexpr uint32_t kStoreAPage = 201;
constexpr uint32_t kStoreBRoot = 202;
constexpr uint32_t kStoreBPage = 203;
constexpr uint32_t kOtherStoreRoot = 300;
constexpr uint32_t kOtherStorePage = 301;

struct ItemDef {
    uint8_t rarity = 1;
    uint8_t slot_type = 0;
};
struct FakeOp {
    bool remove = false;
    uint8_t slot = 0;
    uint64_t cell = 0;
    uint32_t pide = 0;
};
struct FakeWorld {
    uint8_t p1_setup[kSetupSize]{};
    uint8_t p1_sel[kSelectionSize]{};
    uint8_t p1_bp[kInventorySize]{};
    uint8_t p1_eq[kInventorySize]{};
    uint8_t p1_cur[kInventorySize]{};
    uint8_t s_a_setup[kSetupSize]{};
    uint8_t s_a_page[kInventorySize]{};
    uint8_t s_b_setup[kSetupSize]{};
    uint8_t s_b_page[kInventorySize]{};
    uint8_t s_other_setup[kSetupSize]{};
    uint8_t s_other_page[kInventorySize]{};
    std::map<uint32_t, std::array<uint8_t, 512>> items;
    std::map<uint32_t, uint16_t> item_flags;  // +0x0e (bit 0x08 = IsEquipped)
    std::vector<FakeOp> ops;
    int equip_calls = 0;
    int unequip_calls = 0;
    int select_calls = 0;
    int commit_calls = 0;
    int rollback_calls = 0;
    bool storage_available = true;
    uint32_t extra_player_pages = 0;
    uint32_t extra_store_pages = 0;
    KilnResult equip_call_override = KILN_OK;
} W;

std::unique_ptr<kiln::gate::GameFunctionsCore> g_gf_core;
kiln::gate::functions::ScopedFake g_equip_fake;

uint8_t fake_ctx = 1;
uint8_t fake_items_reg = 2;
uint8_t fake_bal = 3;
uint8_t fake_tx[1024]{};
KilnApi fake_api{};
KilnWorldApi fake_world_api{};
KilnPlayersApi fake_players_api{};
uint64_t next_ticket = 100;

void put32(uint8_t* p, size_t off, uint32_t v) { std::memcpy(p + off, &v, 4); }
uint32_t get32(const uint8_t* p, size_t off) {
    uint32_t v = 0;
    std::memcpy(&v, p + off, 4);
    return v;
}
void put64(uint8_t* p, size_t off, uint64_t v) { std::memcpy(p + off, &v, 8); }

void write_slot(uint8_t* page, uint32_t idx, uint32_t item, uint32_t count, uint32_t pide) {
    put32(page, idx * 12, item);
    put32(page, idx * 12 + 4, count);
    put32(page, idx * 12 + 8, pide);
}
void read_slot(const uint8_t* page, uint32_t idx, uint32_t* item, uint32_t* count, uint32_t* pide) {
    *item = get32(page, idx * 12);
    *count = get32(page, idx * 12 + 4);
    *pide = get32(page, idx * 12 + 8);
}

uint8_t* page_ptr(uint32_t inv) {
    switch (inv) {
        case kBpPage: return W.p1_bp;
        case kEqPage: return W.p1_eq;
        case kCurPage: return W.p1_cur;
        case kStoreAPage: return W.s_a_page;
        case kStoreBPage: return W.s_b_page;
        case kOtherStorePage: return W.s_other_page;
        default: return nullptr;
    }
}

void write_setup(uint8_t* s, const std::vector<std::pair<uint32_t, uint8_t>>& links) {
    std::memset(s, 0, kSetupSize);
    s[E.setup_initialized] = 1;
    // InventorySetup: count at +0 (uint32) or check engine.cpp? Look! We supply read_pages directly?
    // Wait: equip.cpp calls read_pages(a, e, &v[0], &init) AND reads A_SLOTSEL / A_SETUP via E.read_other!
    (void)links;
}

PtrSize* KILN_CALL fake_read_other(PtrSize* out, void*, uint64_t acc, KilnEntity e) {
    out->ptr = nullptr;
    out->size = 0;
    if (acc == 1) {  // A_SETUP
        if (e == kPlayer1) out->ptr = W.p1_setup, out->size = kSetupSize;
        else if (e == kStoreARoot) out->ptr = W.s_a_setup, out->size = kSetupSize;
        else if (e == kStoreBRoot) out->ptr = W.s_b_setup, out->size = kSetupSize;
        else if (e == kOtherStoreRoot) out->ptr = W.s_other_setup, out->size = kSetupSize;
    } else if (acc == 2) {  // A_INVENTORY
        if ((out->ptr = page_ptr(e)) != nullptr) out->size = kInventorySize;
    } else if (acc == 3) {  // A_SLOTSEL
        if (e == kPlayer1) out->ptr = W.p1_sel, out->size = kSelectionSize;
    }
    return out;
}

void* KILN_CALL fake_item_find(uint32_t id, void*) {
    auto it = W.items.find(id);
    return it == W.items.end() ? nullptr : it->second.data();
}

uint8_t KILN_CALL fake_equip_location_kind(const void* info_ptr) {
    const auto* info = static_cast<const uint8_t*>(info_ptr);
    if (!info) return 0;
    const uint8_t t = info[0x104];
    if ((t >= 1 && t <= 12) || t == 36) return 4;
    if ((t >= 13 && t <= 18) || t == 34 || t == 35 || t == 37 || t == 38) return 2;
    return 0;
}

void* KILN_CALL fake_tx_ctor(void* tx) { return tx; }
void KILN_CALL fake_tx_init(void*, const void*) { W.ops.clear(); }
void KILN_CALL fake_free_arrays(void*) {}

void KILN_CALL fake_rollback(void*) {
    ++W.rollback_calls;
    W.ops.clear();
}

void KILN_CALL fake_commit(void*) {
    ++W.commit_calls;
    for (const FakeOp& op : W.ops) {
        const int idx = selection_index(op.slot);
        if (idx >= 0) {
            if (op.remove) {
                put32(W.p1_sel, idx * 8, 0);
                put32(W.p1_sel, idx * 8 + 4, 0);
            } else {
                put32(W.p1_sel, idx * 8, KILN_SLOT_INVENTORY(op.cell));
                W.p1_sel[idx * 8 + 4] = static_cast<uint8_t>(KILN_SLOT_INDEX(op.cell));
                W.p1_sel[idx * 8 + 5] = 0;
                W.p1_sel[idx * 8 + 6] = 0;
                W.p1_sel[idx * 8 + 7] = 0;
            }
        }
        if (op.pide) {
            uint16_t& fl = W.item_flags[op.pide];
            if (op.remove) fl &= static_cast<uint16_t>(~0x08u);
            else fl |= 0x08u;
        }
    }
    W.ops.clear();
}

Result12* KILN_CALL fake_select_equipment(Result12* out, void*, uint8_t remove, uint32_t, const void*, uint8_t slot, uint64_t cell,
                                          const void*, uint32_t pide) {
    ++W.select_calls;
    std::memset(out, 0, sizeof(Result12));
    if (selection_index(slot) < 0) {
        out->error = 0x11;
        return out;
    }
    W.ops.push_back(FakeOp{remove != 0, slot, cell, pide});
    out->error = 0;
    return out;
}

uint8_t resolve_slot_for(const uint8_t* info, uint8_t game_slot) {
    if (!info) return 0xFF;
    const uint8_t t = info[0x104];
    if (game_slot != kEquipSlotChoose) return slot_type_of(game_slot) == t ? game_slot : 0xFF;
    for (int i = 0; i < 20; ++i) {
        const uint8_t gs = game_slot_of(i);
        if (slot_type_of(gs) == t) return gs;
    }
    return 0xFF;
}

Result12* KILN_CALL fake_equip_item(Result12* out, void*, uint64_t cell, uint8_t game_slot) {
    ++W.equip_calls;
    std::memset(out, 0, sizeof(Result12));
    const uint32_t inv = KILN_SLOT_INVENTORY(cell);
    const uint32_t idx = KILN_SLOT_INDEX(cell);
    uint8_t* pg = page_ptr(inv);
    if (!pg || idx >= 8) {
        out->error = 0x15;
        return out;
    }
    uint32_t item = 0, count = 0, pide = 0;
    read_slot(pg, idx, &item, &count, &pide);
    const void* info = fake_item_find(item, nullptr);
    const uint8_t target = resolve_slot_for(static_cast<const uint8_t*>(info), game_slot);
    if (!info || target == 0xFF) {
        out->error = 0x11;
        return out;
    }
    const bool player_owned = inv == kBpPage;
    if (fake_equip_location_kind(info) == 4 && player_owned) {
        return fake_select_equipment(out, nullptr, 0, kPlayer1, W.p1_sel, target, cell, info, pide);
    }
    // Non-in-place or storage pickup: move into first free BP cell, then select
    int free_idx = -1;
    for (int k = 0; k < 8; ++k) {
        uint32_t bi = 0, bc = 0, bp = 0;
        read_slot(W.p1_bp, k, &bi, &bc, &bp);
        if (bi == 0 || bc == 0) { free_idx = k; break; }
    }
    if (free_idx < 0) {
        out->error = 0x11;
        return out;
    }
    write_slot(W.p1_bp, free_idx, item, count, pide);
    write_slot(pg, idx, 0, 0, 0);
    return fake_select_equipment(out, nullptr, 0, kPlayer1, W.p1_sel, target, KILN_SLOT_ID(kBpPage, free_idx), info, pide);
}

Result12* KILN_CALL fake_unequip_item(Result12* out, void*, uint64_t cell, uint8_t game_slot) {
    ++W.unequip_calls;
    std::memset(out, 0, sizeof(Result12));
    const uint32_t inv = KILN_SLOT_INVENTORY(cell);
    const uint32_t idx = KILN_SLOT_INDEX(cell);
    uint8_t* pg = page_ptr(inv);
    if (!pg || idx >= 8) {
        out->error = 0x15;
        return out;
    }
    uint32_t item = 0, count = 0, pide = 0;
    read_slot(pg, idx, &item, &count, &pide);
    if (item == 0 || count == 0) {
        out->error = 0x15;
        return out;
    }
    const void* info = fake_item_find(item, nullptr);
    if (fake_equip_location_kind(info) == 4) {
        return fake_select_equipment(out, nullptr, 1, kPlayer1, W.p1_sel, game_slot, 0, info, pide);
    }
    out->error = 0;
    return out;
}

bool guard_contains(uint32_t e) {
    return e == kStoreAPage || e == kStoreBPage || e == kOtherStorePage;
}
bool guard_holder(uint32_t e) {
    return e == kStoreARoot || e == kStoreBRoot || e == kOtherStoreRoot;
}
bool guard_accepts(uint32_t, uint32_t, bool, uint64_t) { return true; }
bool guard_actor(uint32_t e, uint32_t actor) {
    if (!guard_contains(e) && !guard_holder(e)) return true;
    if (actor != kPlayer1) return false;
    return e == kStoreARoot || e == kStoreAPage || e == kStoreBRoot || e == kStoreBPage;
}
uint32_t guard_root(uint32_t e) {
    if (e == kStoreAPage || e == kStoreARoot) return kStoreARoot;
    if (e == kStoreBPage || e == kStoreBRoot) return kStoreBRoot;
    if (e == kOtherStorePage || e == kOtherStoreRoot) return kOtherStoreRoot;
    return 0;
}
bool guard_available(uint32_t e) {
    return !guard_contains(e) || W.storage_available;
}

const StorageGuards kGuards{&guard_contains, &guard_holder, &guard_accepts, &guard_actor, &guard_root, &guard_available};

void register_item(uint32_t id, uint8_t rarity, uint8_t slot_type) {
    auto& buf = W.items[id];
    buf.fill(0);
    buf[0x17] = rarity;
    buf[0x104] = slot_type;
}

KilnResult KILN_CALL fake_player_get(KilnEntity e, KilnPlayer* out) {
    if (!out || e != kPlayer1) return KILN_ERR_NOT_FOUND;
    out->entity = e;
    out->handle = 1u | (1u << 6);
    out->state = KILN_PLAYER_IN_GAME;
    out->joined_step = 1;
    return KILN_OK;
}

Access make_access() {
    Access a{};
    a.ctx = &fake_ctx;
    a.items = &fake_items_reg;
    a.balancing = &fake_bal;
    a.storage = &fake_ctx;
    a.acc[A_SETUP] = 1;
    a.acc[A_INVENTORY] = 2;
    a.acc[A_SLOTSEL] = 3;
    return a;
}

void reset_world() {
    W = FakeWorld{};
    register_item(kItemArrow, 1, 6);
    register_item(kItemEternalArrow, 3, 6);
    register_item(kItemSpell, 1, 7);
    register_item(kItemEternalSpell, 3, 7);
    register_item(kItemBait, 1, 8);
    register_item(kItemBow, 2, 5);
    register_item(kItemRing, 2, 37);
    register_item(kItemSword, 2, 1);

    E = Engine{};
    E.equip_ok = true;
    E.give_equip_ok = true;
    E.give_equip_instance_ammo_ok = true;
    E.equip_in_place_ok = true;
    E.setup_initialized = 0x50;
    static std::vector<kiln::gate::functions::ScopedFake> g_other_fakes;
    g_other_fakes.clear();
    g_equip_fake.reset();
    if (!g_gf_core) {
        kiln::gate::GameFunctionsEnv env{};
        env.side = KILN_SIDE_SERVER;
        env.feature_on = [](void*, std::string_view) { return true; };
        env.on_thread = [](void*, uint32_t) { return true; };
        env.owner_alive = [](void*, KilnOwner) { return true; };
        env.owner_is_advanced_mod = [](void*, KilnOwner) { return false; };
        g_gf_core = std::make_unique<kiln::gate::GameFunctionsCore>(env);
    }
    kiln::gate::functions::bind(g_gf_core->table());
    g_other_fakes.push_back(kiln::gate::functions::world::readOther::set_fake(
        [](void* out, void* st, uint64_t acc, uint32_t e) -> void* {
            return fake_read_other(static_cast<PtrSize*>(out), st, acc, e);
        }));
    g_other_fakes.push_back(kiln::gate::functions::content::itemRegistryFind::set_fake(
        [](uint32_t id, void* reg) -> void* { return const_cast<void*>(fake_item_find(id, reg)); }));
    g_other_fakes.push_back(kiln::gate::functions::items::inventoryTxCtor::set_fake(
        [](void* tx) -> void* { return fake_tx_ctor(tx); }));
    g_other_fakes.push_back(kiln::gate::functions::items::inventoryTxInit::set_fake(
        [](void* tx, const void* setup) { fake_tx_init(tx, setup); }));
    g_other_fakes.push_back(kiln::gate::functions::items::inventoryCommit::set_fake(
        [](void* tx) { fake_commit(tx); }));
    g_other_fakes.push_back(kiln::gate::functions::items::inventoryRollback::set_fake(
        [](void* tx) { fake_rollback(tx); }));
    g_other_fakes.push_back(kiln::gate::functions::items::inventoryFreeArrays::set_fake(
        [](void* tx) { fake_free_arrays(tx); }));
    g_other_fakes.push_back(kiln::gate::functions::items::unequipItem::set_fake(
        [](void* out, void* tx, uint64_t cell, uint8_t game_slot) -> void* {
            return fake_unequip_item(static_cast<Result12*>(out), tx, cell, game_slot);
        }));
    g_other_fakes.push_back(kiln::gate::functions::items::selectEquipment::set_fake(
        [](void* out, void* tx, uint8_t remove, uint32_t player, const void* sel, uint8_t slot, uint64_t cell,
           const void* info, uint32_t pide) -> void* {
            return fake_select_equipment(static_cast<Result12*>(out), tx, remove, player, sel, slot, cell, info, pide);
        }));
    g_other_fakes.push_back(kiln::gate::functions::items::equipLocationKind::set_fake(
        [](const void* info) -> uint8_t { return fake_equip_location_kind(info); }));
    g_equip_fake = kiln::gate::functions::items::equipItem::set_fake(
        [](void* out, void* tx, uint64_t cell, uint8_t game_slot) -> kiln::gate::functions::CallResult<void*> {
            if (W.equip_call_override != KILN_OK) return {W.equip_call_override, nullptr};
            return {KILN_OK, fake_equip_item(static_cast<Result12*>(out), tx, cell, game_slot)};
        });
    storage_guards.store(&kGuards);
    fake_players_api.get = &fake_player_get;
    g_w = &fake_world_api;
    g_players = &fake_players_api;
    g_tx = fake_tx;
    g_state.store(KILN_ITEMS_PROGRAM_ACTIVE);
}

KilnItemsEquipResult run_req(KilnItemsEquipRequest r) {
    KilnItemsEquipResult res{};
    res.size = sizeof res;
    res.player = r.player;
    res.flags = r.flags;
    res.equipment_slot = r.equipment_slot;
    equip_impl(make_access(), r.player, r, fake_tx, &res);
    return res;
}

void fill_backpack_with_stones() {
    for (uint32_t k = 0; k < 8; ++k) write_slot(W.p1_bp, k, 0x9000 + k, 1, 0);
}

void test_checked_unequip() {
    reset_world();
    write_slot(W.p1_eq, 0, kItemRing, 1, 5001);
    put32(W.p1_sel, 10 * 8, kEqPage);
    KilnItemsEquipRequest r{};
    r.size = sizeof r;
    r.player = kPlayer1;
    r.flags = KILN_ITEMS_EQUIP_UNEQUIP | KILN_ITEMS_EQUIP_CHECK_WORN;
    r.equipment_slot = 10;
    r.slot = KILN_SLOT_ID(kEqPage, 0);
    r.reserved2 = 777; // fake stamp
    r.pide = 5001;
    CHECK(equip_request_valid(r));
    // A queued request sees the player's own equipment action first. Reject even a second copy of the same ring.
    r.pide = 5002;
    CHECK(run_req(r).status == KILN_ITEMS_SLOT_CHANGED && !W.unequip_calls);
    r.pide = 5001;
    r.reserved2 = 778;
    CHECK(run_req(r).status == KILN_ITEMS_SLOT_CHANGED && !W.unequip_calls);
    r.reserved2 = 777;
    r.slot = KILN_SLOT_ID(kEqPage, 1);
    CHECK(run_req(r).status == KILN_ITEMS_SLOT_CHANGED && !W.unequip_calls);
    r.slot = KILN_SLOT_ID(kEqPage, 0);
    CHECK(run_req(r).status == KILN_ITEMS_DONE && W.unequip_calls == 1);
    r.reserved2 = 0;
    CHECK(!equip_request_valid(r));
    r.flags = KILN_ITEMS_EQUIP_CHECK_WORN;
    r.reserved2 = 777;
    CHECK(!equip_request_valid(r));
    r.flags |= KILN_ITEMS_EQUIP_UNEQUIP;
    r.pide = 0;
    write_slot(W.p1_eq, 0, kItemRing, 1, 0);
    r.reserved2 = kItemSword;
    CHECK(run_req(r).status == KILN_ITEMS_SLOT_CHANGED && W.unequip_calls == 1);
    r.reserved2 = kItemRing;
    CHECK(run_req(r).status == KILN_ITEMS_DONE && W.unequip_calls == 2);
}

void test_unequip_storage_selected_slot() {
    reset_world();
    fill_backpack_with_stones();
    const uint64_t cell = KILN_SLOT_ID(kStoreAPage, 2);
    write_slot(W.s_a_page, 2, kItemEternalArrow, 1, 5001);
    W.item_flags[5001] = 0x08;
    put32(W.p1_sel, 14 * 8, kStoreAPage);
    W.p1_sel[14 * 8 + 4] = 2;

    KilnItemsEquipRequest r{};
    r.size = sizeof r;
    r.player = kPlayer1;
    r.flags = KILN_ITEMS_EQUIP_UNEQUIP;
    r.equipment_slot = 14;
    const auto res = run_req(r);
    CHECK(res.status == KILN_ITEMS_DONE);
    CHECK(res.from == cell);
    CHECK(res.item == kItemEternalArrow);
    CHECK(res.pide == 5001);
    CHECK(get32(W.p1_sel, 14 * 8) == 0);
    CHECK((W.item_flags[5001] & 0x08u) == 0);
    uint32_t si = 0, sc = 0, sp = 0;
    read_slot(W.s_a_page, 2, &si, &sc, &sp);
    CHECK(si == kItemEternalArrow && sc == 1 && sp == 5001);
}

}  // namespace

KilnResult KILN_CALL fake_session(KilnSessionInfo* s) {
    s->state = KILN_SESSION_DEDICATED;
    return KILN_OK;
}
void items_log(int, const char*, ...) {}
const KilnApi* items_api() {
    fake_api.session = &fake_session;
    return &fake_api;
}
KilnOwner items_owner() { return 1; }
uintptr_t items_server_world() { return 1; }
uint64_t items_next_ticket() { return ++next_ticket; }
uint64_t current_step() { return 10; }
uint32_t stamp_for(uint32_t pide, uint32_t) { return pide ? 777 : 0; }
bool run_give_equip(const Access&, const KilnItemsGiveEquipRequest&, uint8_t*, KilnItemsEquipResult*, unsigned long*) {
    return false;
}

bool read_pages(const Access&, KilnEntity e, PageSet* out, bool* initialized) {
    *out = PageSet{};
    if (initialized) *initialized = true;
    auto fill_page = [](Page* dst, uint32_t inv, const uint8_t* raw) {
        dst->entity = inv;
        for (uint32_t k = 0; k < kSlotsPerPage; ++k) {
            dst->s[k].slot = KILN_SLOT_ID(inv, k);
            read_slot(raw, k, &dst->s[k].item, &dst->s[k].count, &dst->s[k].pide);
        }
    };
    if (e == kPlayer1) {
        out->n = 3;
        out->cat[0] = kLinkGeneric;
        fill_page(&out->p[0], kBpPage, W.p1_bp);
        out->cat[1] = kLinkEquipment;
        fill_page(&out->p[1], kEqPage, W.p1_eq);
        out->cat[2] = kLinkCurrency;
        fill_page(&out->p[2], kCurPage, W.p1_cur);
        for (uint32_t j = 0; j < W.extra_player_pages && out->n < KILN_ITEMS_MAX_INVENTORIES; ++j) {
            out->cat[out->n] = kLinkGeneric;
            out->p[out->n].entity = 400 + j;
            out->n++;
        }
        return true;
    }
    if (e == kStoreARoot) {
        out->n = 1;
        out->cat[0] = kLinkGeneric;
        fill_page(&out->p[0], kStoreAPage, W.s_a_page);
        for (uint32_t j = 0; j < W.extra_store_pages && out->n < KILN_ITEMS_MAX_INVENTORIES; ++j) {
            out->cat[out->n] = kLinkGeneric;
            out->p[out->n].entity = 250 + j;
            out->n++;
        }
        return true;
    }
    if (e == kStoreBRoot) {
        out->n = 1;
        out->cat[0] = kLinkGeneric;
        fill_page(&out->p[0], kStoreBPage, W.s_b_page);
        for (uint32_t j = 0; j < W.extra_store_pages && out->n < KILN_ITEMS_MAX_INVENTORIES; ++j) {
            out->cat[out->n] = kLinkGeneric;
            out->p[out->n].entity = 270 + j;
            out->n++;
        }
        return true;
    }
    if (e == kOtherStoreRoot) {
        out->n = 1;
        out->cat[0] = kLinkGeneric;
        fill_page(&out->p[0], kOtherStorePage, W.s_other_page);
        return true;
    }
    return false;
}

void test_in_place_storage_equips_with_full_backpack() {
    reset_world();
    fill_backpack_with_stones();  // zero free backpack slots!
    const uint64_t arrow_cell = KILN_SLOT_ID(kStoreAPage, 0);
    const uint64_t spell_cell = KILN_SLOT_ID(kStoreAPage, 1);
    const uint64_t bait_cell = KILN_SLOT_ID(kStoreAPage, 3);
    const uint64_t bow_cell = KILN_SLOT_ID(kStoreAPage, 4);
    write_slot(W.s_a_page, 0, kItemArrow, 40, 0);
    write_slot(W.s_a_page, 1, kItemEternalSpell, 1, 5002);
    write_slot(W.s_a_page, 3, kItemBait, 15, 0);
    write_slot(W.s_a_page, 4, kItemBow, 1, 5003);

    {
        KilnItemsEquipRequest r{};
        r.size = sizeof r;
        r.player = kPlayer1;
        r.flags = KILN_ITEMS_EQUIP_IN_PLACE;
        r.equipment_slot = KILN_ITEMS_EQUIP_ANY;
        r.slot = arrow_cell;
        const auto res = run_req(r);
        CHECK(res.status == KILN_ITEMS_DONE);
        CHECK(res.equipment_slot == 14);
        CHECK(res.from == arrow_cell && res.to == arrow_cell);
        CHECK(res.item == kItemArrow && res.pide == 0);
        CHECK(res.replaced == 0 && res.replaced_pide == 0 && res.replaced_to == 0);
        CHECK(get32(W.p1_sel, 14 * 8) == kStoreAPage && W.p1_sel[14 * 8 + 4] == 0);
        CHECK(W.equip_calls == 0);
        uint32_t si = 0, sc = 0, sp = 0;
        read_slot(W.s_a_page, 0, &si, &sc, &sp);
        CHECK(si == kItemArrow && sc == 40 && sp == 0);
    }
    {
        KilnItemsEquipRequest r{};
        r.size = sizeof r;
        r.player = kPlayer1;
        r.flags = KILN_ITEMS_EQUIP_IN_PLACE;
        r.equipment_slot = KILN_ITEMS_EQUIP_ANY;
        r.slot = spell_cell;
        const auto res = run_req(r);
        CHECK(res.status == KILN_ITEMS_DONE && res.equipment_slot == 15);
        CHECK(res.from == spell_cell && res.to == spell_cell);
        CHECK(res.item == kItemEternalSpell && res.pide == 5002 && res.stamp == 777);
        CHECK((W.item_flags[5002] & 0x08u) != 0);
        CHECK(get32(W.p1_sel, 15 * 8) == kStoreAPage && W.p1_sel[15 * 8 + 4] == 1);
    }
    {
        KilnItemsEquipRequest r{};
        r.size = sizeof r;
        r.player = kPlayer1;
        r.flags = KILN_ITEMS_EQUIP_IN_PLACE;
        r.equipment_slot = 16;
        r.slot = bait_cell;
        const auto res = run_req(r);
        CHECK(res.status == KILN_ITEMS_DONE && res.equipment_slot == 16 && res.to == bait_cell);
        CHECK(get32(W.p1_sel, 16 * 8) == kStoreAPage && W.p1_sel[16 * 8 + 4] == 3);
    }
    {
        KilnItemsEquipRequest r{};
        r.size = sizeof r;
        r.player = kPlayer1;
        r.flags = KILN_ITEMS_EQUIP_IN_PLACE;
        r.equipment_slot = 12;
        r.slot = bow_cell;
        r.pide = 5003;
        const auto res = run_req(r);
        CHECK(res.status == KILN_ITEMS_DONE && res.equipment_slot == 12 && res.to == bow_cell);
        CHECK((W.item_flags[5003] & 0x08u) != 0);
        CHECK(get32(W.p1_sel, 12 * 8) == kStoreAPage && W.p1_sel[12 * 8 + 4] == 4);
    }
    CHECK(W.equip_calls == 0);
}

void test_in_place_replace_across_storages_and_dry_run() {
    reset_world();
    fill_backpack_with_stones();
    const uint64_t cell_a = KILN_SLOT_ID(kStoreAPage, 1);
    const uint64_t cell_b = KILN_SLOT_ID(kStoreBPage, 0);
    write_slot(W.s_a_page, 1, kItemEternalSpell, 1, 5002);
    write_slot(W.s_b_page, 0, kItemEternalSpell, 1, 5004);
    W.item_flags[5002] = 0x08;
    put32(W.p1_sel, 15 * 8, kStoreAPage);
    W.p1_sel[15 * 8 + 4] = 1;

    KilnItemsEquipRequest dry{};
    dry.size = sizeof dry;
    dry.player = kPlayer1;
    dry.flags = KILN_ITEMS_EQUIP_IN_PLACE | KILN_ITEMS_EQUIP_DRY_RUN;
    dry.equipment_slot = 15;
    dry.slot = cell_b;
    const auto dr = run_req(dry);
    CHECK(dr.status == KILN_ITEMS_DONE && dr.equipment_slot == 15);
    CHECK(dr.from == cell_b && dr.to == cell_b);
    CHECK(dr.replaced == kItemEternalSpell && dr.replaced_pide == 5002 && dr.replaced_stamp == 777);
    CHECK(dr.replaced_to == cell_a);
    CHECK(get32(W.p1_sel, 15 * 8) == kStoreAPage && W.p1_sel[15 * 8 + 4] == 1);
    CHECK((W.item_flags[5002] & 0x08u) != 0 && (W.item_flags[5004] & 0x08u) == 0);

    KilnItemsEquipRequest live = dry;
    live.flags = KILN_ITEMS_EQUIP_IN_PLACE;
    const auto lr = run_req(live);
    CHECK(lr.status == KILN_ITEMS_DONE && lr.to == cell_b && lr.replaced_to == cell_a);
    CHECK(get32(W.p1_sel, 15 * 8) == kStoreBPage && W.p1_sel[15 * 8 + 4] == 0);
    CHECK((W.item_flags[5004] & 0x08u) != 0);
    CHECK((W.item_flags[5002] & 0x08u) == 0);

    // Re-selecting already selected slot leaves IsEquipped intact and reports no replaced item.
    const auto same = run_req(live);
    CHECK(same.status == KILN_ITEMS_DONE && same.to == cell_b);
    CHECK(same.replaced == 0 && same.replaced_pide == 0 && same.replaced_to == 0);
    CHECK((W.item_flags[5004] & 0x08u) != 0);
}

void test_in_place_player_generic_vs_non_generic_and_refusals() {
    reset_world();
    const uint64_t bp_arrow = KILN_SLOT_ID(kBpPage, 0);
    const uint64_t cur_arrow = KILN_SLOT_ID(kCurPage, 0);
    const uint64_t eq_bow = KILN_SLOT_ID(kEqPage, 0);
    write_slot(W.p1_bp, 0, kItemArrow, 12, 0);
    write_slot(W.p1_cur, 0, kItemArrow, 5, 0);
    write_slot(W.p1_eq, 0, kItemBow, 1, 5010);

    KilnItemsEquipRequest r{};
    r.size = sizeof r;
    r.player = kPlayer1;
    r.flags = KILN_ITEMS_EQUIP_IN_PLACE;
    r.equipment_slot = KILN_ITEMS_EQUIP_ANY;
    r.slot = bp_arrow;
    CHECK(run_req(r).status == KILN_ITEMS_DONE);
    CHECK(get32(W.p1_sel, 14 * 8) == kBpPage);

    r.slot = cur_arrow;
    CHECK(run_req(r).status == KILN_ITEMS_REFUSED);
    r.slot = eq_bow;
    CHECK(run_req(r).status == KILN_ITEMS_REFUSED);

    // Worn gear (kind 2), kind-4 item with no equip slot (Sword), slot mismatch, unknown item, pide mismatch
    write_slot(W.s_a_page, 0, kItemRing, 1, 5020);
    write_slot(W.s_a_page, 1, kItemSword, 1, 5021);
    write_slot(W.s_a_page, 2, kItemSpell, 5, 0);
    write_slot(W.s_a_page, 3, kItemUnknown, 1, 0);
    write_slot(W.s_a_page, 4, kItemEternalArrow, 1, 5022);
    write_slot(W.s_other_page, 0, kItemArrow, 9, 0);

    r.slot = KILN_SLOT_ID(kStoreAPage, 0);
    CHECK(run_req(r).status == KILN_ITEMS_REFUSED);
    r.slot = KILN_SLOT_ID(kStoreAPage, 1);
    CHECK(run_req(r).status == KILN_ITEMS_REFUSED);
    r.slot = KILN_SLOT_ID(kStoreAPage, 2);
    r.equipment_slot = 14;  // Spell into Arrow
    const auto mm = run_req(r);
    CHECK(mm.status == KILN_ITEMS_REFUSED && mm.game_error == 0x11 && std::strstr(mm.message, "does not fit") != nullptr);
    r.equipment_slot = KILN_ITEMS_EQUIP_ANY;
    r.slot = KILN_SLOT_ID(kStoreAPage, 3);
    CHECK(run_req(r).status == KILN_ITEMS_REFUSED);
    r.slot = KILN_SLOT_ID(kStoreAPage, 4);
    r.pide = 9999;
    CHECK(run_req(r).status == KILN_ITEMS_SLOT_CHANGED);
    r.pide = 0;
    r.slot = KILN_SLOT_ID(kOtherStorePage, 0);
    CHECK(run_req(r).status == KILN_ITEMS_REFUSED);

    // Persistence unavailable refuses both InPlace storage equip and storage-selected Unequip
    W.storage_available = false;
    r.slot = KILN_SLOT_ID(kStoreAPage, 2);
    CHECK(run_req(r).status == KILN_ITEMS_UNAVAILABLE);
    put32(W.p1_sel, 14 * 8, kStoreAPage);
    W.p1_sel[14 * 8 + 4] = 4;
    KilnItemsEquipRequest u{};
    u.size = sizeof u;
    u.player = kPlayer1;
    u.flags = KILN_ITEMS_EQUIP_UNEQUIP;
    u.equipment_slot = 14;
    CHECK(run_req(u).status == KILN_ITEMS_UNAVAILABLE);
}

void test_submit_and_non_in_place_compatibility() {
    reset_world();
    write_slot(W.s_a_page, 0, kItemArrow, 20, 0);

    // Without KILN_ITEMS_EQUIP_IN_PLACE, Equip routes through kiln.gate.functions items.equipItem (moves to BP cleanly)
    KilnItemsEquipRequest regular{};
    regular.size = sizeof regular;
    regular.player = kPlayer1;
    regular.equipment_slot = 14;
    regular.slot = KILN_SLOT_ID(kStoreAPage, 0);
    const auto rr = run_req(regular);
    CHECK(rr.status == KILN_ITEMS_DONE && W.equip_calls == 1 && rr.to == KILN_SLOT_ID(kBpPage, 0));

    // When equip_in_place_ok is false: submit and equip_impl report KILN_ITEMS_UNAVAILABLE / KILN_ERR_UNAVAILABLE
    reset_world();
    write_slot(W.s_a_page, 0, kItemArrow, 20, 0);
    E.equip_in_place_ok = false;
    KilnItemsEquipRequest req{};
    req.size = sizeof req;
    req.player = kPlayer1;
    req.flags = KILN_ITEMS_EQUIP_IN_PLACE;
    req.equipment_slot = 14;
    req.slot = KILN_SLOT_ID(kStoreAPage, 0);
    uint64_t ticket = 1;
    CHECK(equip_submit(0, &req, nullptr, nullptr, &ticket, nullptr) == KILN_ERR_UNAVAILABLE);
    CHECK(ticket == 0);
    CHECK(run_req(req).status == KILN_ITEMS_UNAVAILABLE);

    E.equip_in_place_ok = true;
    CHECK(equip_submit(0, &req, nullptr, nullptr, &ticket, nullptr) == KILN_OK);
    CHECK(ticket != 0);
    g_pending.clear();
    g_pending_n.store(0);
    g_callbacks.clear();
}

void test_edge_cases_and_overflow_and_storage_guards() {
    // 1) Over 32 combined pages (player + storage A + storage B) must still find from/prev_cell and clear IsEquipped
    reset_world();
    W.extra_player_pages = 23;  // player has 26 pages
    W.extra_store_pages = 7;    // each storage has 8 pages (26 + 8 = 34 > 32)
    const uint64_t cell_a = KILN_SLOT_ID(kStoreAPage, 0);
    const uint64_t cell_b = KILN_SLOT_ID(kStoreBPage, 0);
    write_slot(W.s_a_page, 0, kItemEternalSpell, 1, 6001);
    write_slot(W.s_b_page, 0, kItemEternalSpell, 1, 6002);

    KilnItemsEquipRequest eq_a{};
    eq_a.size = sizeof eq_a;
    eq_a.player = kPlayer1;
    eq_a.flags = KILN_ITEMS_EQUIP_IN_PLACE;
    eq_a.equipment_slot = 15;
    eq_a.slot = cell_a;
    const auto r_a = run_req(eq_a);
    CHECK(r_a.status == KILN_ITEMS_DONE);
    CHECK((W.item_flags[6001] & 0x08u) != 0);

    // Equipping from Store B while Store A is selected must clear IsEquipped on 6001
    KilnItemsEquipRequest eq_b = eq_a;
    eq_b.slot = cell_b;
    const auto r_b = run_req(eq_b);
    CHECK(r_b.status == KILN_ITEMS_DONE);
    CHECK(r_b.replaced == kItemEternalSpell && r_b.replaced_pide == 6001 && r_b.replaced_to == cell_a);
    CHECK((W.item_flags[6001] & 0x08u) == 0);
    CHECK((W.item_flags[6002] & 0x08u) != 0);

    // Unequipping a storage-selected slot when combined pages > 32 must still succeed
    KilnItemsEquipRequest u{};
    u.size = sizeof u;
    u.player = kPlayer1;
    u.flags = KILN_ITEMS_EQUIP_UNEQUIP;
    u.equipment_slot = 15;
    const auto r_u = run_req(u);
    CHECK(r_u.status == KILN_ITEMS_DONE);
    CHECK((W.item_flags[6002] & 0x08u) == 0);
    CHECK(get32(W.p1_sel, 15 * 8) == 0);

    // 2) Unequip must refuse if a storage-selected cell holds a non-kind-4 item (e.g. Ring), never calling unequip_item
    reset_world();
    write_slot(W.s_a_page, 0, kItemRing, 1, 6003);
    put32(W.p1_sel, 10 * 8, kStoreAPage);
    W.p1_sel[10 * 8 + 4] = 0;
    KilnItemsEquipRequest u_ring{};
    u_ring.size = sizeof u_ring;
    u_ring.player = kPlayer1;
    u_ring.flags = KILN_ITEMS_EQUIP_UNEQUIP;
    u_ring.equipment_slot = 10;
    const auto rr = run_req(u_ring);
    CHECK(rr.status == KILN_ITEMS_REFUSED && W.unequip_calls == 0);

    // 3) Replacing a previously selected cell in another player's storage or disabled storage must refuse safely
    reset_world();
    write_slot(W.p1_bp, 0, kItemArrow, 10, 0);
    write_slot(W.s_other_page, 0, kItemEternalArrow, 1, 6004);
    put32(W.p1_sel, 14 * 8, kOtherStorePage);
    W.p1_sel[14 * 8 + 4] = 0;
    KilnItemsEquipRequest bp_in{};
    bp_in.size = sizeof bp_in;
    bp_in.player = kPlayer1;
    bp_in.flags = KILN_ITEMS_EQUIP_IN_PLACE;
    bp_in.equipment_slot = 14;
    bp_in.slot = KILN_SLOT_ID(kBpPage, 0);
    CHECK(run_req(bp_in).status == KILN_ITEMS_REFUSED);

    // Disabled storage persistence when replacing a storage-selected item from backpack
    write_slot(W.s_a_page, 0, kItemEternalArrow, 1, 6005);
    put32(W.p1_sel, 14 * 8, kStoreAPage);
    W.p1_sel[14 * 8 + 4] = 0;
    W.storage_available = false;
    CHECK(run_req(bp_in).status == KILN_ITEMS_UNAVAILABLE);

    // 4) Passing holder root entity directly as slot is refused/SlotChanged, and DryRun on ANY + same cell is clean
    reset_world();
    write_slot(W.s_a_page, 0, kItemEternalSpell, 1, 6006);
    KilnItemsEquipRequest root_req{};
    root_req.size = sizeof root_req;
    root_req.player = kPlayer1;
    root_req.flags = KILN_ITEMS_EQUIP_IN_PLACE;
    root_req.equipment_slot = KILN_ITEMS_EQUIP_ANY;
    root_req.slot = KILN_SLOT_ID(kStoreARoot, 0);
    CHECK(run_req(root_req).status == KILN_ITEMS_SLOT_CHANGED);

    // DryRun with ANY resolves slot and leaves state untouched, including re-select DryRun
    KilnItemsEquipRequest any_dry = root_req;
    any_dry.slot = KILN_SLOT_ID(kStoreAPage, 0);
    any_dry.flags = KILN_ITEMS_EQUIP_IN_PLACE | KILN_ITEMS_EQUIP_DRY_RUN;
    const auto ad = run_req(any_dry);
    CHECK(ad.status == KILN_ITEMS_DONE && ad.equipment_slot == 15 && ad.to == any_dry.slot);
    CHECK(get32(W.p1_sel, 15 * 8) == 0 && (W.item_flags[6006] & 0x08u) == 0);
    any_dry.flags = KILN_ITEMS_EQUIP_IN_PLACE;
    CHECK(run_req(any_dry).status == KILN_ITEMS_DONE);
    any_dry.flags = KILN_ITEMS_EQUIP_IN_PLACE | KILN_ITEMS_EQUIP_DRY_RUN;
    const auto re_dry = run_req(any_dry);
    CHECK(re_dry.status == KILN_ITEMS_DONE && re_dry.replaced == 0 && (W.item_flags[6006] & 0x08u) != 0);

    // 5) items.equipItem KILN_GF_ERR_FAULTED and KILN_ERR_UNAVAILABLE handling via run_equip / equip_impl
    reset_world();
    write_slot(W.p1_bp, 0, kItemRing, 1, 6007);
    W.equip_call_override = KILN_GF_ERR_FAULTED;
    Request fault_q{};
    fault_q.r.size = sizeof fault_q.r;
    fault_q.r.player = kPlayer1;
    fault_q.r.equipment_slot = 10;
    fault_q.r.slot = KILN_SLOT_ID(kBpPage, 0);
    KilnItemsEquipResult fault_res{};
    fault_res.size = sizeof fault_res;
    unsigned long fault_code = 0;
    CHECK(!run_equip(make_access(), kPlayer1, fault_q, fake_tx, &fault_res, &fault_code));
    CHECK(fault_code == static_cast<unsigned long>(KILN_GF_ERR_FAULTED) && W.commit_calls == 0);

    reset_world();
    write_slot(W.p1_bp, 0, kItemRing, 1, 6008);
    W.equip_call_override = KILN_ERR_UNAVAILABLE;
    KilnItemsEquipResult unavail_res = run_req(fault_q.r);
    CHECK(unavail_res.status == KILN_ITEMS_UNAVAILABLE && W.commit_calls == 0 && W.rollback_calls == 1);

    reset_world();
    write_slot(W.p1_bp, 0, kItemRing, 1, 6009);
    W.equip_call_override = KILN_ERR_WRONG_THREAD;
    KilnItemsEquipResult thread_res{};
    thread_res.size = sizeof thread_res;
    unsigned long thread_code = 0;
    CHECK(run_equip(make_access(), kPlayer1, fault_q, fake_tx, &thread_res, &thread_code));
    CHECK(thread_res.status == KILN_ITEMS_UNAVAILABLE && W.commit_calls == 0 && W.rollback_calls == 1);

    g_equip_fake.reset();
    kiln::gate::functions::bind(nullptr);
    g_gf_core.reset();
}

int run_all() {
    test_checked_unequip();
    test_unequip_storage_selected_slot();
    test_in_place_storage_equips_with_full_backpack();
    test_in_place_replace_across_storages_and_dry_run();
    test_in_place_player_generic_vs_non_generic_and_refusals();
    test_submit_and_non_in_place_compatibility();
    test_edge_cases_and_overflow_and_storage_guards();
    std::printf("equip_in_place_test: %d passed, %d failed\n", passed, failed);
    return failed ? 1 : 0;
}

}  // namespace kitems

int main() { return kitems::run_all(); }

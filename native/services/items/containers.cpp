// SPDX-License-Identifier: MIT
// gate: binder inventoryState (the game's own slot transfer, quick stack and move all: what a player may put into a container)
// kiln.items: containers that take only some items (since 1.0; docs/re/items.md section 33).
//
// Every way a player's item gets into a container ends in the game's slot transfer, its quick stack or its move all, inside
// one inventory transaction. The quick stack and the move all ask here from xfer.cpp's hooks: the stacks the container does
// not take are kept back exactly like a transfer rule's (hidden from the game for the call), so the rest moves as always.
// The slot transfer has its override here: a refused one answers the error the game itself uses, and each of its callers
// then rolls the whole transaction back: nothing moved, nothing is in two places. A swap is refused for the item that would go
// in, whichever of the two slots it lies in.
//
// Only the server's world decides. A player's own game shows the move for a moment and takes the server's picture back.
//
// Threads: the hooks run on a game worker thread and read a snapshot; filters are set from the tick thread.
#include "containers.h"

#include <windows.h>

#include <atomic>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <string>

#include "basestock.h"
#include "container_upgrade.h"
#include "containers_internal.h"
#include "entity_template.h"
#include "game_functions/items.g.h"
#include "game_functions/world.g.h"
#include "received.h"
#include "sets.h"  // items_server_world
#include "stations.h"
#include "xfer.h"
#include "xfer_logic.h"

namespace kitems::containers {
namespace {

namespace gf = kiln::gate::functions;

// The error a refused slot transfer answers: the game's own "this move is not possible" (its equip and unequip answer it), and
// every caller of the slot transfer rolls its transaction back on an error (docs/re/items.md section 33).
constexpr uint8_t kRefused = 0x11;  // kiln-game-value: kept: the callers only test it for nonzero

std::mutex g_mu;  // writers, the install, the queue, the status text
std::atomic<std::shared_ptr<const Table>> g_table{std::make_shared<const Table>()};
std::atomic<bool> g_active{false};
std::atomic<uint64_t> g_step{0};
std::atomic<bool> g_warned{false};
std::vector<Refusal> g_refusals;  // g_mu
std::atomic<bool> g_waiting{false};
EntityMapLayout g_layout;
bool g_ready = false;      // resolve(): the layout checks out
bool g_installed = false;  // g_mu
bool g_failed = false;     // g_mu
std::string g_why = "not resolved";  // g_mu
thread_local uint32_t t_area = 0;  // notice suppression only, never used to decide a transfer
thread_local uint64_t t_area_step = 0;

uintptr_t template_guarded(uintptr_t storage, uint32_t entity, Guid16* out) {
    __try {
        const uintptr_t info = entity_template_info(g_layout, storage, entity);
        if (info) std::memcpy(out->b, reinterpret_cast<const void*>(info), 16);
        return info;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return 0;
    }
}

const Filter* find(const Table& t, uintptr_t storage, uint32_t entity) {
    if (const Filter* own = t.placed(entity); own && (!own->incarnation || own->incarnation == stations_incarnation(entity))) return own;
    if (t.templates.empty()) return nullptr;
    Guid16 guid;
    return template_guarded(storage, entity, &guid) ? t.kind(guid) : nullptr;
}

struct Slots {
    Access a;
    Stack src, dst;
    uint32_t from = 0, to = 0;  // the holders of the two slots
    TxWhy why;
};

bool read_stack(const Access& a, uint64_t slot, Stack* out) {
    if ((slot >> 40) != 0 || KILN_SLOT_INDEX(slot) >= kSlotsPerPage) return false;
    PtrSize ps{};
    const auto r = gf::world::readOther::call(items_owner(), &ps, a.storage, a.acc[A_INVENTORY], KILN_SLOT_INVENTORY(slot));
    if (!r.ok() || !ps.ptr || ps.size < kInventorySize) return false;
    const auto* s = static_cast<const uint8_t*>(ps.ptr) + 12 * KILN_SLOT_INDEX(slot);
    out->slot = slot;
    std::memcpy(&out->item, s, 4);
    std::memcpy(&out->count, s + 4, 4);
    std::memcpy(&out->pide, s + 8, 4);
    return true;
}

// The two slots of a transfer and whose they are. False: not the server's world, or not readable (why says which).
bool read_slots_guarded(void* tx, uint64_t dst, uint64_t src, Slots* s) {
    __try {
        if (!access_from_tx_reads(tx, &s->a, &s->why)) return false;
        bool player = false;
        if (!read_stack(s->a, src, &s->src) || !read_stack(s->a, dst, &s->dst) ||
            !inventory_holder(s->a, KILN_SLOT_INVENTORY(src), &s->from, &player) ||
            !inventory_holder(s->a, KILN_SLOT_INVENTORY(dst), &s->to, &player)) {
            s->why.check = TxCheck::Ok;  // the transaction is known, one of its slots is not a holder's: nothing to say
            return false;
        }
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        s->why.check = TxCheck::Fault;
        return false;
    }
}

// Whether a player's slot transfer is refused. Anything unreadable runs: a filter never costs an item.
bool refused(void* tx, uint64_t dst, uint64_t src, bool swap) {
    if (!g_active.load(std::memory_order_acquire) || t_own || !xfer_for_player()) return false;
    const TableRef table = snapshot();
    Slots s;
    if (!read_slots_guarded(tx, dst, src, &s)) {
        if (s.why.check != TxCheck::Ok && s.why.check != TxCheck::OtherWorld && !g_warned.exchange(true)) {
            char text[120];
            tx_why_text(s.why, kAccNames, A_COUNT, text, sizeof text);
            items_log(KILN_LOG_WARN, "containers: a slot transfer could not be read (%s): it ran unfiltered (said once)", text);
        }
        return false;
    }
    if (s.from == s.to) return false;
    const auto storage = reinterpret_cast<uintptr_t>(s.a.storage);
    bool back = false;
    const uint32_t item = refused_item(s.src, s.dst, swap, find(*table, storage, s.from), find(*table, storage, s.to), false, &back);
    if (!item) return false;
    if (!t_whole) note(back ? s.from : s.to, acting_player(tx), item, 1);
    return true;
}

void answer(void* out) {
    Result12 r{};
    if (!t_whole) r.error = kRefused;  // a quick stack or move all goes on with the next stack: "moved nothing"
    std::memcpy(out, &r, sizeof r);
}

void on_slot(gf::items::slotTransfer::OverrideEvent& ev) {
    if (!refused(ev.tx, ev.dstSlot, ev.srcSlot, ev.mode == 0)) {
        ev.call_original();
        return;
    }
    answer(ev.resultOut);
    ev.set_result(ev.resultOut);
}
void on_amount(gf::items::slotTransferAmount::OverrideEvent& ev) {
    if (!refused(ev.tx, ev.dstSlot, ev.srcSlot, false)) {
        ev.call_original();
        return;
    }
    answer(ev.resultOut);
    ev.set_result(ev.resultOut);
}
void area_before(gf::items::areaDeposit::BeforeEvent&) {
    const auto step = g_step.load(std::memory_order_relaxed);
    if (step != t_area_step) t_area = 0;
    t_area_step = step;
    ++t_area;
}
void area_after(gf::items::areaDeposit::AfterEvent&) {
    if (t_area) --t_area;  // also when Gate reports unwinding
}

// The first filter: all of the hooks, or no filter at all (g_mu held). They pass straight through while no filter is set and
// are never taken out, so a pair that only went in halfway does nothing.
bool install_locked() {
    if (g_installed) return true;
    if (g_failed || !g_ready) return false;
    if (!xfer_install()) {
        g_failed = true;
        g_why = "the game's quick stack and move all could not be hooked";
        return false;
    }
    auto slot = gf::items::slotTransfer::override_fn(items_owner(), &on_slot, 0, 0, "items/SlotTransfer");
    auto amount = gf::items::slotTransferAmount::override_fn(items_owner(), &on_amount, 0, 0, "items/SlotTransferAmount");
    const bool ok = static_cast<bool>(slot) && static_cast<bool>(amount);
    slot.detach();
    amount.detach();
    if (!ok) {
        g_failed = true;
        g_why = "the game's slot transfer could not be hooked";
        items_log(KILN_LOG_ERROR, "containers: hooking the game's slot transfer failed; containers take every item");
        return false;
    }
    // only what is told to the player hangs on these two
    auto before = gf::items::areaDeposit::before(items_owner(), &area_before, 0, 0, "items/AreaDeposit");
    auto after = gf::items::areaDeposit::after(items_owner(), &area_after, 0, 0, "items/AreaDeposit");
    if (before && after) {
        before.detach();
        after.detach();
    } else {
        after.reset();
        before.reset();
    }
    g_installed = true;
    items_log(KILN_LOG_INFO, "containers: item filters are on (slot transfer, chosen amount, quick stack, move all)");
    return true;
}

void put_table(std::shared_ptr<Table> next) {  // g_mu held
    g_active.store(!next->empty(), std::memory_order_release);
    g_table.store(std::shared_ptr<const Table>(std::move(next)));
}

template <class Put>
KilnResult change(Put&& put) {
    std::lock_guard lock(g_mu);
    if (!install_locked()) return KILN_ERR_UNAVAILABLE;
    auto next = std::make_shared<Table>(*g_table.load());
    if (const KilnResult r = put(*next); r != KILN_OK) return r;
    put_table(std::move(next));
    return KILN_OK;
}
bool list_ok(const uint32_t* items, uint32_t n) { return n <= kMaxItems && (n == 0 || items); }

KilnResult KILN_CALL t_set_kind(const uint8_t* guid, const uint32_t* items, uint32_t n) {
    Guid16 g;
    if (guid) std::memcpy(g.b, guid, 16);
    if (g.zero() || !list_ok(items, n)) return KILN_ERR_INVALID_ARGUMENT;
    return change([&](Table& t) {
        if (t.templates.size() >= kMaxFilters && !t.kind(g)) return KILN_ERR_BUFFER_TOO_SMALL;
        t.templates[g] = make_filter(items, n);
        return KILN_OK;
    });
}
KilnResult KILN_CALL t_set_placed(uint32_t entity, const uint32_t* items, uint32_t n) {
    if (!entity || !list_ok(items, n)) return KILN_ERR_INVALID_ARGUMENT;
    return change([&](Table& t) {
        if (t.entities.size() >= kMaxFilters && !t.placed(entity)) return KILN_ERR_BUFFER_TOO_SMALL;
        t.entities[entity] = make_filter(items, n, stations_incarnation(entity));
        return KILN_OK;
    });
}
template <class Drop>
KilnResult drop(Drop&& erase) {
    std::lock_guard lock(g_mu);
    auto next = std::make_shared<Table>(*g_table.load());
    if (!erase(*next)) return KILN_ERR_NOT_FOUND;
    put_table(std::move(next));
    return KILN_OK;
}
KilnResult KILN_CALL t_drop_kind(const uint8_t* guid) {
    Guid16 g;
    if (!guid) return KILN_ERR_INVALID_ARGUMENT;
    std::memcpy(g.b, guid, 16);
    return drop([&](Table& t) { return t.templates.erase(g) != 0; });
}
KilnResult KILN_CALL t_drop_placed(uint32_t entity) {
    return drop([&](Table& t) { return t.entities.erase(entity) != 0; });
}

KilnResult KILN_CALL t_accepts(uint32_t entity, uint32_t item, uint32_t* yes) {
    if (!entity || !item || !yes) return KILN_ERR_INVALID_ARGUMENT;
    *yes = 1;
    const uintptr_t world = items_server_world();
    if (!world || !g_ready) return KILN_ERR_UNAVAILABLE;
    const uintptr_t storage = world + static_cast<uintptr_t>(E.world_storage);
    Guid16 guid;
    if (!template_guarded(storage, entity, &guid)) return KILN_ERR_NOT_FOUND;
    const TableRef table = snapshot();
    const Filter* f = find(*table, storage, entity);
    *yes = !f || f->takes(item) ? 1 : 0;
    return KILN_OK;
}

uint32_t KILN_CALL t_take(KilnContainerRefusal* out, uint32_t cap) {
    static_assert(sizeof(KilnContainerRefusal) == sizeof(Refusal));
    if (!out || !cap || !g_waiting.load(std::memory_order_acquire)) return 0;
    std::lock_guard lock(g_mu);
    const uint32_t n = static_cast<uint32_t>(std::min<size_t>(cap, g_refusals.size()));
    for (uint32_t i = 0; i < n; ++i) {
        const Refusal& r = g_refusals[i];
        out[i] = {r.container, r.player, r.item, r.kinds, r.step};
    }
    g_refusals.erase(g_refusals.begin(), g_refusals.begin() + n);
    g_waiting.store(!g_refusals.empty(), std::memory_order_release);
    return n;
}

void KILN_CALL t_clear() {
    std::lock_guard lock(g_mu);
    g_refusals.clear();
    g_waiting.store(false, std::memory_order_release);
    put_table(std::make_shared<Table>());
}

uint32_t KILN_CALL t_status(char* why, uint32_t cap) {
    std::lock_guard lock(g_mu);
    if (why && cap) std::snprintf(why, cap, "%s", g_why.c_str());
    if (!g_ready || g_failed) return KILN_CONTAINERS_UNAVAILABLE;
    return g_installed && g_active.load() ? KILN_CONTAINERS_ACTIVE : KILN_CONTAINERS_READY;
}

KilnResult KILN_CALL t_set_stock(uint32_t entity, int32_t stock, int32_t deposit) { return basestock_set_placed(entity, stock, deposit); }
KilnResult KILN_CALL t_stock_lists(uint32_t* add, uint32_t add_cap, uint32_t* add_n, uint32_t* remove, uint32_t remove_cap, uint32_t* remove_n) {
    return basestock_placed_lists(add, add_cap, add_n, remove, remove_cap, remove_n);
}
KilnResult KILN_CALL t_set_remote_stock(const uint32_t* add, uint32_t add_n, const uint32_t* remove, uint32_t remove_n) {
    return basestock_set_remote_placed(add, add_n, remove, remove_n);
}
uint32_t KILN_CALL t_stock_status(char* why, uint32_t cap, uint32_t* deposits) { return basestock_placed_status(why, cap, deposits); }

KilnResult KILN_CALL t_set_upgrade(const uint8_t* guid, const KilnContainerOffer* bigger, const KilnContainerOffer* stock) {
    return upgrades::set(guid, bigger, stock);
}
KilnResult KILN_CALL t_drop_upgrade(const uint8_t* guid) { return upgrades::drop(guid); }
uint32_t KILN_CALL t_take_upgrades(KilnContainerUpgrade* out, uint32_t cap) { return upgrades::take(out, cap); }
uint32_t KILN_CALL t_upgrade_status(char* why, uint32_t cap) { return upgrades::status(why, cap); }

const KilnContainersInternalApi kContainersTable = {
    {sizeof(KilnContainersInternalApi), KILN_CONTAINERS_INTERNAL_VERSION},
    &t_set_kind, &t_drop_kind, &t_set_placed, &t_drop_placed, &t_accepts, &t_take, &t_clear, &t_status,
    &t_set_stock, &t_stock_lists, &t_set_remote_stock, &t_stock_status,
    &t_set_upgrade, &t_drop_upgrade, &t_take_upgrades, &t_upgrade_status};

}  // namespace

bool active() { return g_active.load(std::memory_order_acquire); }
TableRef snapshot() { return g_table.load(); }

const Filter* filter_of(const Table& t, const Access& a, uint32_t container) {
    return find(t, reinterpret_cast<uintptr_t>(a.storage), container);
}

bool refuses(const Access& a, uint32_t container, uint32_t item) {
    if (!active()) return false;
    const TableRef table = snapshot();
    const Filter* f = filter_of(*table, a, container);
    return f && !f->takes(item);
}

bool template_of(uintptr_t storage, uint32_t entity, Guid16* out) { return template_guarded(storage, entity, out) != 0; }
bool templates_known() { return g_layout.sane(); }

uint32_t acting_player(const void* tx) {
    __try {
        uint32_t player;
        std::memcpy(&player, static_cast<const uint8_t*>(tx) + E.tx_operator, 4);
        return player;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return 0;
    }
}

void note(uint32_t container, uint32_t player, uint32_t item, uint32_t kinds) {
    if (t_area && t_area_step == g_step.load(std::memory_order_relaxed)) return;
    std::lock_guard lock(g_mu);
    add_refusal(g_refusals, {container, player, item, kinds, g_step.load(std::memory_order_relaxed)});
    g_waiting.store(true, std::memory_order_release);
}

void set_step(uint64_t step) { g_step.store(step, std::memory_order_relaxed); }

void resolve() {
    const KilnApi* api = items_api();
    auto cst = [&](const char* name, int64_t* out) { return api->constant(KilnStr{name, std::strlen(name)}, out) == KILN_OK; };
    EntityMapLayout l;
    const bool got = cst("spawn/storage.entity_map", &l.entity_map) && cst("spawn/storage.entity_map_cap", &l.entity_cap) &&
                     cst("spawn/storage.entity_records", &l.entity_records) && cst("spawn/record.id", &l.rec_id) &&
                     cst("spawn/record.template", &l.rec_template) && cst("items/hmap.bits", &l.hmap_bits) &&
                     cst("items/hmap.keys", &l.hmap_keys) && cst("items/hmap.count", &l.hmap_count);
    std::lock_guard lock(g_mu);
    g_why.clear();
    if (!E.transfer_ok || !E.move_ok) g_why = "the game's inventory transfers are not available on this build";
    else if (!got || !l.sane()) g_why = "the entity storage's layout did not resolve on this build";
    else if (!gf::items::slotTransfer::is_resolved() || !gf::items::slotTransferAmount::is_resolved())
        g_why = "the game's slot transfer did not resolve on this build";
    g_layout = l;
    g_ready = g_why.empty();
    if (!g_ready) items_log(KILN_LOG_WARN, "containers: item filters are unavailable: %s", g_why.c_str());
}

KilnResult publish(const KilnApi* api, KilnOwner owner) {
    return api->register_service(owner, KilnStr{KILN_CONTAINERS_INTERNAL_SERVICE, sizeof(KILN_CONTAINERS_INTERNAL_SERVICE) - 1},
                                 &kContainersTable);
}

void world_closed() {
    std::lock_guard lock(g_mu);
    g_refusals.clear();
    g_waiting.store(false, std::memory_order_release);
    if (g_table.load()->entities.empty()) return;
    auto next = std::make_shared<Table>(*g_table.load());
    next->entities.clear();
    put_table(std::move(next));
}

}  // namespace kitems::containers

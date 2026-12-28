// SPDX-License-Identifier: MIT
// gate: binder inventoryState (the game's own storage upgrade: what a mod's container can become, and what is paid for it)
// kiln.items: the storage upgrade of containers whose block says what they become (since 1.0; docs/re/rules.md 3.1).
//
// The player's window reads the opened container's UpgradeStorage from its template and shows a button per offer; the press
// sends the container, the target template and the recipe, and the server pays the recipe out of the player's bag and their
// base's stock, puts the target there and hands it the old container's pages. Only for templates listed here:
//
//  - the window's read (a player's game): the container's own offers, instead of the template's.
//  - the request, before anything is paid (the server's world): it has to be one of the container's offers. The game does not
//    check that. A refused one takes the game's own way out: the request is used up, nothing is paid.
//  - after the payment went into the transaction, before anything is committed: a container that becomes something bigger goes
//    the game's way from here. For crafting stock the game takes the path without a spawn.
//  - on that path replace the rollback of this particular transaction with a commit. Even an empty rollback reads the
//    program context that commit clears. The game must finish the transaction exactly once (docs/re/items.md 33).
//
// Threads: the requests run on a game worker thread, the window on the client's; offers are set from any thread.
#include "container_upgrade.h"

#include <windows.h>

#include <atomic>
#include <cstdio>
#include <cstring>
#include <memory>
#include <mutex>
#include <string>
#include <unordered_set>

#include "basestock.h"
#include "container_upgrade_logic.h"
#include "containers.h"
#include "engine.h"
#include "game_functions/gameplay.g.h"
#include "game_functions/items.g.h"
#include "game_functions/ui.g.h"
#include "game_functions/world.g.h"
#include "sets.h"  // items_server_world
#include "stations.h"
#include "xfer.h"

namespace kitems::upgrades {
namespace {

namespace gf = kiln::gate::functions;
using Actions = gf::gameplay::inventoryActions::tap_upgradeStorage;
using Paid = gf::gameplay::inventoryActions::tap_upgradePaid;

constexpr const char* kCap = "items.container_upgrade";

struct Fields {  // sigdb items/upgrade.*: the request's from the container's entity on, the frame's from its base
    int64_t target = 0, recipe = 0, player = 0, tx = 0, rec_id = 0, rec_template = 0;
};
Fields F;

std::mutex g_mu;
std::atomic<std::shared_ptr<const Table>> g_table{std::make_shared<const Table>()};
std::atomic<bool> g_any{false};
std::atomic<uint64_t> g_step{0};
std::vector<Row> g_rows;  // g_mu
std::unordered_set<uint32_t> g_claimed;  // g_mu, independent of the tick thread draining the rows
uint32_t g_claim_step = 0;
std::atomic<bool> g_waiting{false};
bool g_ready = false;
bool g_installed = false, g_failed = false;  // g_mu
std::string g_why = "not resolved";          // g_mu

using TemplatePart = void* (*)(void*, void*);
std::atomic<TemplatePart> g_next{};

// The request between its check and its payment: one frame of the game's function, on this thread.
struct Pending {
    const void* frame = nullptr;
    Ask ask = Ask::None;
    Row row;
    void* payment = nullptr;
    uintptr_t world = 0;
};
thread_local Pending t_pending;

template <typename T>
T rd(const void* p, int64_t off) {
    T v;
    std::memcpy(&v, static_cast<const uint8_t*>(p) + off, sizeof v);
    return v;
}

struct Request {
    uintptr_t storage = 0;
    uint32_t container = 0, player = 0, recipe = 0;
    Guid16 target;
};
bool read_request(const void* action, const void* ctx, const void* frame, Request* r) {
    __try {
        r->container = rd<uint32_t>(action, 0);
        std::memcpy(r->target.b, static_cast<const uint8_t*>(action) + F.target, 16);
        r->recipe = rd<uint32_t>(action, F.recipe);
        r->player = rd<uint32_t>(frame, F.player);
        void* job = rd<void*>(ctx, 0);
        const auto s = gf::items::jobStorage::call(items_owner(), job);
        r->storage = s.ok() ? reinterpret_cast<uintptr_t>(s.value) : 0;
        return r->storage != 0;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
struct PtrLen {
    void* ptr;
    uint64_t size;
};
bool read_links(uintptr_t world, uint32_t entity, uint32_t (*links)[kLinks]) {
    __try {
        PtrLen part{};
        const auto r = gf::world::getComponent::call(items_owner(), &part, reinterpret_cast<void*>(world), kHashInventorySetup, entity);
        if (!r.ok() || !part.ptr || part.size < sizeof *links) return false;
        std::memcpy(*links, part.ptr, sizeof *links);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
bool read_record(const void* record, uint32_t* entity, Guid16* guid) {
    __try {
        *entity = rd<uint32_t>(record, F.rec_id);
        const auto info = rd<const void*>(record, F.rec_template);
        if (!*entity || !info) return false;
        std::memcpy(guid->b, info, 16);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
bool rolls_back(const uint8_t* tx) {
    __try {
        return commit_rolls_back(tx);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return true;
    }
}

void note(const Row& row) {
    std::lock_guard lock(g_mu);
    // Refusals are only notices. A paid row is the tick thread's only way to keep the upgrade with the world.
    if (row.what == What::Refused && g_rows.size() >= kMaxRows) return;
    g_rows.push_back(row);
    g_waiting.store(true, std::memory_order_release);
}

// A second button can replace the container before the tick thread records the first payment. Reserve it across
// both kinds of request and all players, from before payment until the next step, unless payment fails.
bool reserve(Row& row) {
    std::lock_guard lock(g_mu);
    row.step = static_cast<uint32_t>(g_step.load(std::memory_order_relaxed));
    if (row.step != g_claim_step) {
        g_claimed.clear();
        g_claim_step = row.step;
    }
    return g_claimed.insert(row.container).second;
}

void unpaid(const Row& row) {
    std::lock_guard lock(g_mu);
    if (row.step == g_claim_step) g_claimed.erase(row.container);
}

// Before anything is paid. mayEdit 0 is the game's own refusal.
void on_request(Actions::ModifyEvent& ev) {
    t_pending = {};
    if (!ev.mayEdit || !g_any.load(std::memory_order_acquire)) return;
    Request r;
    if (!read_request(ev.action, ev.programCtx, ev.frameBase, &r)) {
        ev.mayEdit = 0;  // the container may be one of ours: nothing is paid for what could not be checked
        items_log(KILN_LOG_WARN, "containers: a storage upgrade could not be read and was refused");
        return;
    }
    const uintptr_t world = items_server_world();
    const uintptr_t source = r.storage - static_cast<uintptr_t>(E.world_storage);
    if (!source || (source != world && source != items_api()->world(KILN_WORLD_CLIENT) &&
                    source != items_api()->world(KILN_WORLD_PREDICTION))) {
        ev.mayEdit = 0;  // a closing server world is not a player's copy
        return;
    }
    Guid16 guid;
    if (!containers::template_of(r.storage, r.container, &guid)) {
        ev.mayEdit = 0;  // the game already found this entity, but we could not check its offers
        return;
    }
    const auto table = g_table.load();
    const auto it = table->find(guid);
    if (it == table->end()) return;  // the game's own chests
    const Ask ask = asked(it->second, r.recipe, r.target);
    if (source != world) {
        // a player's own copy of the world: only the server pays, and only the game's own upgrade may be shown ahead of it
        if (ask != Ask::Bigger) ev.mayEdit = 0;
        return;
    }
    Facts facts;
    KilnVec3 at{};
    Row row;
    row.container = r.container;
    row.player = r.player;
    row.step = static_cast<uint32_t>(g_step.load(std::memory_order_relaxed));
    row.incarnation = stations_incarnation(r.container);
    row.target = r.target;
    if (!stations_place(r.container, &at, &facts.base) || items_server_world() != world) {
        ev.mayEdit = 0;  // no safe way to identify its replacement
        row.why = Refuse::StockOff;
        return note(row);
    }
    row.at[0] = at.x, row.at[1] = at.y, row.at[2] = at.z;
    if (ask == Ask::Bigger) {
        uint32_t links[kLinks];
        facts.own_page = !read_links(world, r.container, &links) || own_page(links, r.container);
    } else {
        facts.stock_ok = basestock_can_add();
        facts.stock_now = basestock_is_stock(r.container, guid.b);
    }
    row.why = refuse(ask, facts);
    if (row.why == Refuse::No && !reserve(row)) row.why = Refuse::Busy;
    if (row.why != Refuse::No) {
        ev.mayEdit = 0;
        note(row);
        return;
    }
    row.what = ask == Ask::Bigger ? What::Bigger : What::Stock;
    t_pending = {ev.frameBase, ask, row, nullptr, world};
}

// The recipe's items are in the transaction (paid 1); paid 0 takes them back.
void on_paid(Paid::ModifyEvent& ev) {
    if (t_pending.ask == Ask::None) return;
    Pending p = t_pending;
    t_pending = {};
    if (p.frame != ev.frameBase || !ev.paid) return unpaid(p.row);
    if (items_server_world() != p.world || (p.row.incarnation && stations_incarnation(p.row.container) != p.row.incarnation)) {
        ev.paid = 0;  // let the game undo the price, with no replacement or notice in another world
        return unpaid(p.row);
    }
    if (p.ask == Ask::Bigger) return note(p.row);
    ev.paid = 0;  // no new container. The next call is InventoryRollback on this frame's transaction.
    p.payment = static_cast<uint8_t*>(ev.frameBase) + F.tx;
    t_pending = p;
}

void on_rollback(gf::items::inventoryRollback::BeforeEvent& ev) {
    if (!t_pending.payment || ev.tx != t_pending.payment) return;
    Pending p = t_pending;
    t_pending = {};
    auto* tx = static_cast<uint8_t*>(ev.tx);
    int32_t before = -1;
    if (items_server_world() != p.world || (p.row.incarnation && stations_incarnation(p.row.container) != p.row.incarnation))
        return unpaid(p.row);
    if (rolls_back(tx) || basestock_set_placed_stock(p.row.container, 1, &before) != KILN_OK || before == 1) {
        p.row.what = What::Refused;
        p.row.why = before == 1 ? Refuse::AlreadyStock : Refuse::StockOff;
        unpaid(p.row);
        return note(p.row);
    }
    const auto done = gf::items::inventoryCommit::call(items_owner(), tx);
    // The game returns void. Gate can report success for a cancelled call. A completed commit always clears tx[0]
    // (ProgramContext, as in access_from_tx_reads). A fault can have happened half way through, never replay the ops.
    if (done.status != KILN_GF_ERR_FAULTED && rd<void*>(tx, 0)) {
        basestock_set_placed_stock(p.row.container, before, nullptr);
        p.row.what = What::Refused;
        p.row.why = Refuse::StockOff;
        unpaid(p.row);
        return note(p.row);  // still open, let the game roll back
    }
    ev.cancel();
    if (!done.ok()) {
        items_log(KILN_LOG_ERROR, "containers: the payment for container %u's upgrade faulted: it is crafting stock, what was "
                                  "paid is not known", p.row.container);
    }
    note(p.row);
}

void* original_part(void* record, void* accessor) {
    __try {
        auto next = g_next.load();
        return next ? next(record, accessor) : nullptr;  // no part, no button
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return nullptr;
    }
}

// What the opened container can become. The window copies the answer at once.
void* offered(void* record, void* accessor) {
    if (record && g_any.load(std::memory_order_acquire)) {
        uint32_t entity = 0;
        Guid16 guid;
        if (read_record(record, &entity, &guid)) {
            const auto table = g_table.load();
            if (const auto it = table->find(guid); it != table->end()) {
                alignas(16) static thread_local uint8_t part[kPartSize];
                const bool hosting = items_server_world() != 0;
                fill(it->second, basestock_is_stock(entity, guid.b) || (hosting && !basestock_can_add()), part);
                return part;
            }
        }
    }
    return original_part(record, accessor);
}

// The first container with upgrades of its own: all of it, or none. The hooks pass straight through for every other template and
// are not taken out again.
bool install_locked() {
    if (g_installed) return true;
    if (g_failed || !g_ready) return false;
    auto request = Actions::modify(items_owner(), &on_request, 0, 0, "items/UpgradeStorage");
    auto paid = Paid::modify(items_owner(), &on_paid, 0, 0, "items/UpgradePaid");
    auto rollback = gf::items::inventoryRollback::before(items_owner(), &on_rollback, 0, 0, "items/UpgradeRollback");
    bool ok = request.ok() && paid.ok() && rollback.ok();
    if (ok && items_api()->side() == KILN_SIDE_CLIENT) {
        KilnHookOrder order{};
        order.size = sizeof order;
        order.label = KilnStr{"items/UpgradeOffered", 20};
        KilnHandle handle = 0;
        static_assert(sizeof g_next == sizeof(void*));
        ok = gf::ui::playerUiUpdate::call_storageUpgrade::wrap(items_owner(), &order, reinterpret_cast<void*>(&offered),
                                                               reinterpret_cast<void**>(&g_next), &handle) == KILN_OK;
    }
    if (!ok) {
        g_failed = true;
        g_why = "the game's storage upgrade could not be hooked";
        items_log(KILN_LOG_ERROR, "containers: %s: a mod's containers have no upgrades of their own", g_why.c_str());
        return false;
    }
    request.detach();
    paid.detach();
    rollback.detach();
    g_installed = true;
    items_log(KILN_LOG_INFO, "containers: storage upgrades of mods' containers are on");
    return true;
}

void put(std::shared_ptr<Table> next) {  // g_mu held
    g_any.store(!next->empty(), std::memory_order_release);
    g_table.store(std::shared_ptr<const Table>(std::move(next)));
}
bool offer_of(const KilnContainerOffer* o, Offer* out) {
    if (!o || !o->recipe_id) return true;  // not offered
    std::memcpy(out->recipe.b, o->recipe, 16);
    std::memcpy(out->target.b, o->target, 16);
    out->id = o->recipe_id;
    return !out->recipe.zero() && !out->target.zero();
}

}  // namespace

KilnResult set(const uint8_t* guid, const KilnContainerOffer* bigger, const KilnContainerOffer* stock) {
    Guid16 g;
    Kind k;
    if (guid) std::memcpy(g.b, guid, 16);
    if (g.zero() || !offer_of(bigger, &k.bigger) || !offer_of(stock, &k.stock)) return KILN_ERR_INVALID_ARGUMENT;
    if (k.bigger.on() && (k.bigger.target == g || (k.stock.on() && k.bigger.id == k.stock.id))) return KILN_ERR_INVALID_ARGUMENT;
    if (k.stock.on() && !(k.stock.target == g)) return KILN_ERR_INVALID_ARGUMENT;
    if (k.stock.on()) basestock_prepare();  // before anybody pays for it: whether it can work is known then
    std::lock_guard lock(g_mu);
    if (!install_locked()) return KILN_ERR_UNAVAILABLE;
    auto next = std::make_shared<Table>(*g_table.load());
    if (next->size() >= kMaxKinds && !next->count(g)) return KILN_ERR_BUFFER_TOO_SMALL;
    (*next)[g] = k;
    put(std::move(next));
    return KILN_OK;
}

KilnResult drop(const uint8_t* guid) {
    if (!guid) return KILN_ERR_INVALID_ARGUMENT;
    Guid16 g;
    std::memcpy(g.b, guid, 16);
    std::lock_guard lock(g_mu);
    auto next = std::make_shared<Table>(*g_table.load());
    if (!next->erase(g)) return KILN_ERR_NOT_FOUND;
    put(std::move(next));
    return KILN_OK;
}

uint32_t take(KilnContainerUpgrade* out, uint32_t capacity) {
    static_assert(sizeof(KilnContainerUpgrade) == sizeof(Row) && offsetof(KilnContainerUpgrade, at) == offsetof(Row, at) &&
                  offsetof(KilnContainerUpgrade, target) == offsetof(Row, target) && offsetof(KilnContainerUpgrade, step) == offsetof(Row, step));
    static_assert(KILN_UPGRADE_BIGGER == uint32_t(What::Bigger) && KILN_UPGRADE_STOCK == uint32_t(What::Stock) &&
                  KILN_UPGRADE_REFUSED == uint32_t(What::Refused) && KILN_UPGRADE_NOT_OFFERED == uint32_t(Refuse::NotOffered) &&
                  KILN_UPGRADE_NO_BASE == uint32_t(Refuse::NoBase) && KILN_UPGRADE_ALREADY_STOCK == uint32_t(Refuse::AlreadyStock) &&
                  KILN_UPGRADE_STOCK_OFF == uint32_t(Refuse::StockOff) && KILN_UPGRADE_OWN_PAGE == uint32_t(Refuse::OwnPage) &&
                  KILN_UPGRADE_BUSY == uint32_t(Refuse::Busy));
    if (!out || !capacity || !g_waiting.load(std::memory_order_acquire)) return 0;
    std::lock_guard lock(g_mu);
    const uint32_t n = static_cast<uint32_t>(std::min<size_t>(capacity, g_rows.size()));
    for (uint32_t i = 0; i < n; ++i) std::memcpy(&out[i], &g_rows[i], sizeof(Row));
    g_rows.erase(g_rows.begin(), g_rows.begin() + n);
    g_waiting.store(!g_rows.empty(), std::memory_order_release);
    return n;
}

uint32_t status(char* why, uint32_t capacity) {
    std::lock_guard lock(g_mu);
    if (why && capacity) std::snprintf(why, capacity, "%s", g_why.c_str());
    return g_ready && !g_failed ? 1 : 0;
}

void set_step(uint64_t step) { g_step.store(step, std::memory_order_relaxed); }

void resolve() {
    const KilnApi* api = items_api();
    auto cst = [&](const char* name, int64_t* out) { return api->constant(KilnStr{name, std::strlen(name)}, out) == KILN_OK; };
    Fields f;
    int64_t entity = 0;
    const bool got = api->feature(KilnStr{kCap, std::strlen(kCap)}) && cst("items/upgrade.entity", &entity) &&
                     cst("items/upgrade.target", &f.target) && cst("items/upgrade.recipe", &f.recipe) &&
                     cst("items/upgrade.player", &f.player) && cst("items/upgrade.tx", &f.tx) &&
                     cst("spawn/record.id", &f.rec_id) && cst("spawn/record.template", &f.rec_template);
    f.target -= entity;
    f.recipe -= entity;
    std::lock_guard lock(g_mu);
    g_why.clear();
    if (!got) g_why = "the game's storage upgrade did not resolve on this build";
    // the request as the game's own type has it: the container, 16 bytes of template, the recipe
    else if (f.target != 4 || f.recipe != 20 || f.player <= 0 || f.tx <= 0 || f.rec_id < 0 || f.rec_template <= 0)
        g_why = "the game's storage upgrade request does not look as expected on this build";
    else if (!E.tx_layout_ok || !containers::templates_known() || !gf::items::inventoryCommit::is_resolved() ||
             !gf::items::jobStorage::is_resolved() || !gf::world::getComponent::is_resolved())
        g_why = "the game's inventory transactions are not available on this build";
    F = f;
    g_ready = g_why.empty();
    if (!g_ready) items_log(KILN_LOG_WARN, "containers: upgrades of mods' containers are unavailable: %s", g_why.c_str());
}

void world_closed() {
    std::lock_guard lock(g_mu);
    g_claimed.clear();
    g_rows.clear();
    g_waiting.store(false, std::memory_order_release);
}

}  // namespace kitems::upgrades

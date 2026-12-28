// SPDX-License-Identifier: MIT
// gate: binder inventoryState (items received: the game's inventory commit read for what arrived in players' inventories)
// kiln.items.received v1 (kiln_items_received.h, 0.2.0-dev.32.11): a hook on the game's inventory commit (items/
// InventoryCommit, the commit every inventory change goes through) reads each committed transaction of the server world:
// its op list (the arrivals the way the commit's own event step counts them, the takes), each slot's holder, the pickup
// bit, operator and source. received_logic.h decides the rows; they are queued here and delivered on the tick thread in
// the next Pre. Evidence: docs/re/items.md section 25. v2 (0.2.0-dev.32.11): the rows are queued as KilnItemsReceivedV2,
// with the item a replacement kiln.items declared took the place of (replaced_begin: set by run_give around that commit
// only; the link is what the op list shows), and listen_v2 delivers them whole (listen: their first 72 bytes). v3
// (0.2.0-dev.32.12): the rows are queued as KilnItemsReceivedV3, with who made a WORLD row's source: before the original
// commit (the loose entity is still there: PickupToInventory commits before it marks the pickup, docs/re/items.md section
// 25) the hook asks kiln.spawn's origin() about tx.source, once per transaction with a WORLD row, under a guard of its own;
// listen_v3 delivers them whole, listen_v2 their first 96 bytes. v4 (1.0.0): listen_contents, the other side of the same
// commits: what came into and went out of every holder that is no player (contents_logic.h). Its listeners have a switch of
// their own (g_watch): the hook reads takes too while one exists, and a before hook on the game's destroyItemStack notes the
// count of a stack that is thrown away, which that call sets to 0 before the commit. v5 (1.0.0): listen_v5, the same rows with
// the fresh reward they are, from the notes kiln.gather's places leave (gather_mark.h) while such a listener exists.
//
// Threads: the hook runs on whatever game thread commits (game programs on worker threads, kiln.items' own programs).
// Game reads under a structured-exception guard go into reusable per-thread scratch. Queues grow under one lock.
// Nothing is called back inside the game's transaction.
#include "../owner_retire.h"
#include <windows.h>

#include <algorithm>
#include <atomic>
#include <cstdio>
#include <cstring>
#include <memory>
#include <mutex>
#include <new>
#include <vector>

#include "contents_logic.h"
#include "engine.h"
#include "game_functions/items.g.h"
#include "game_functions/world.g.h"
#include "gather_mark.h"
#include "gear.h"
#include "history.h"
#include "instances.h"
#include "inventory_kinds_logic.h"
#include "received.h"
#include "received_logic.h"
#include "xfer.h"
#include "xfer_logic.h"

namespace kitems {
// Inside a namespace of its own: the host test compiles this file into one unit with engine.cpp and xfer.cpp.
namespace rcv {
namespace {

namespace gf = kiln::gate::functions;
thread_local bool t_rcv_gf_faulted = false;

constexpr uint32_t kMaxOps = 512;      // ops read per transaction (more: truncated)
constexpr uint32_t kMaxRows = 64;      // rows per transaction
constexpr size_t kMaxQueued = 4096;    // rows waiting for delivery
constexpr size_t kMaxListeners = 64;
constexpr uint64_t kMaxFaults = 8;     // faulted reads before the event is turned off until a restart
constexpr uint32_t kMaxHolders = 32;   // distinct inventories per transaction whose holder is remembered
constexpr uint32_t kMaxThrown = 256;   // stacks thrown away and not committed yet, per thread (v4)
constexpr uint32_t kMaxWalk = 8;       // OwnerRelationship steps from an inventory up to its holder
constexpr uint8_t kPutNew = 0;  // kiln-game-value: sigdb @items/CommitEvents.arrivals (its test al,al: the arrival kind besides items/op.put_moved)

template <typename T>
T rd(const void* p, int64_t off) {
    T v;
    std::memcpy(&v, static_cast<const uint8_t*>(p) + off, sizeof v);
    return v;
}

// ---- state ----
struct Listener {
    uint64_t handle = 0;
    KilnOwner owner = 0;
    KilnItemsReceivedFn fn = nullptr;      // v1: 72-byte rows
    KilnItemsReceivedV2Fn fn2 = nullptr;   // v2 (listen_v2, 0.2.0-dev.32.11): 96-byte rows
    KilnItemsReceivedV3Fn fn3 = nullptr;   // v3 (listen_v3, 0.2.0-dev.32.12): 184-byte rows
    KilnItemsReceivedV5Fn fn5 = nullptr;   // v5 (listen_v5, 1.0.0): 200-byte rows
    KilnItemsContentsFn contents = nullptr;  // v4 (listen_contents, 1.0.0): 48-byte rows of the other holders, no received rows
    void* user = nullptr;
    std::atomic<bool> ended{false};
};

std::mutex g_mu;  // listeners, the queue, the detail; never held while calling the game or a listener
std::mutex g_deliver_mu;  // held while listeners are called: end() from another thread waits for a call in progress
std::vector<std::shared_ptr<Listener>> g_listeners;
std::vector<KilnItemsReceivedV5> g_queue;  // v5 rows; a v1 listener gets their first 72 bytes, a v2 one 96, a v3 one 184
char g_detail[160] = "";
bool g_install_failed = false;  // g_mu
std::atomic<bool> g_hook_broken{false};  // g_install_failed, for any thread (history_available, take-unchanged)
std::atomic<bool> g_on{false};         // a listener exists and the event is on: the hook reads commits
std::atomic<bool> g_watch{false};      // the same for listen_contents (v4)
std::atomic<uint64_t> g_watch_epoch{1};  // a closed world or a new audience must not inherit an old count or commit
contents::Step g_contents;             // g_mu: what changed in this step, per holder (v4)
std::atomic<bool> g_destroy_in{false};  // the hook on destroyItemStack is in (v4)
std::atomic<bool> g_off{false};        // turned off (faults) until a restart
std::atomic<bool> g_installed{false};
bool g_rollback_in = false;  // g_mu, only v5 needs rollback notes
std::atomic<uint64_t> g_next{1ull << 41};
std::atomic<uint64_t> g_step{0};
std::atomic<uint64_t> g_commits{0}, g_rows{0}, g_dropped{0}, g_truncated{0}, g_faults{0}, g_unread{0}, g_nested{0};
// kiln.spawn's table for the source origin (v3): looked up outside the game's transactions (listen, status, the Pre's
// delivery) and kept; the hook only loads it. Null: no kiln.spawn yet, or one without origin() (the rows say UNKNOWN).
std::atomic<const KilnSpawnApi*> g_spawn{nullptr};
std::atomic<uint64_t> g_origin_faults{0};
uint64_t g_spawn_tries = 0;  // the Pre's lookups while there is none (the tick thread)

thread_local bool t_kiln = false;  // ReceivedTag
thread_local KilnOwner t_owner = 0;
thread_local uint64_t t_ticket = 0;
thread_local uint32_t t_depth = 0;  // inside a commit this hook reads
thread_local bool t_delivering = false;
// An observer can remove a listener before explicit cancellation comes in to drain its current call.
std::atomic<KilnOwner> g_calling{0};
thread_local bool t_replaced = false;  // replaced_begin .. replaced_end: kiln.items' declared replacement for the commit
thread_local ReplacedDecl t_replace{};

// What one commit needs, per thread (allocated at the thread's first commit read, kept for the process).
struct Scratch {
    Access a;
    received::Op ops[kMaxOps];
    bool used[kMaxOps];
    received::Row rows[kMaxRows];
    uint32_t nrows = 0;
    gather::Mark mark;  // v5: the reward this transaction carries, as its place noted it
    struct Held {
        uint32_t inventory, holder;
        bool player;
    } held[kMaxHolders];
    uint32_t nheld = 0;
    PageSet pages;  // a holder's pages, read after the commit for created gear
    // v4 (listen_contents): this commit's ops as before() read them (they stay valid until after()), who its operator is, and
    // the stacks this thread's transactions threw away and have not committed yet, by op in the transaction
    uint32_t nops = 0;
    bool cut = false;
    bool contents = false;
    uint32_t operator_player = 0;
    received::Tx info;
    struct Thrown {
        const void* tx;
        uint64_t slot, op;
        uint32_t item, count;
    } thrown[kMaxThrown];
    uint32_t nthrown = 0;
    uint64_t epoch = 0, throw_step = 0;
    void audience() {
        const auto now = g_watch_epoch.load(std::memory_order_acquire);
        const auto step = g_step.load(std::memory_order_relaxed);
        if (epoch != now || throw_step != step) nthrown = 0;
        epoch = now;
        throw_step = step;
    }
    void forget(const void* tx) {
        uint32_t keep = 0;
        for (uint32_t i = 0; i < nthrown; ++i)
            if (thrown[i].tx != tx) thrown[keep++] = thrown[i];
        nthrown = keep;
    }
};
thread_local Scratch* t_scratch = nullptr;

void set_detail(const char* text) {
    std::lock_guard lock(g_mu);
    std::snprintf(g_detail, sizeof g_detail, "%s", text);
}

// kiln.spawn's table when it has origin() (any thread but the hook's: the core's service lookup takes a lock).
const KilnSpawnApi* spawn_lookup() {
    if (const KilnSpawnApi* s = g_spawn.load(std::memory_order_acquire)) return s;
    const KilnApi* api = items_api();
    if (!api || !api->service) return nullptr;
    const auto* s = static_cast<const KilnSpawnApi*>(
        api->service(KilnStr{KILN_SPAWN_SERVICE, sizeof(KILN_SPAWN_SERVICE) - 1}, KILN_SPAWN_VERSION));
    if (!s || s->header.size < offsetof(KilnSpawnApi, origin) + sizeof(s->origin) || !s->origin) return nullptr;
    g_spawn.store(s, std::memory_order_release);
    return s;
}

void fault(unsigned long code) {
    const uint64_t n = g_faults.fetch_add(1) + 1;
    if (n < kMaxFaults) return;
    if (g_off.exchange(true)) return;
    char b[160];
    std::snprintf(b, sizeof b, "turned off until a restart: reading the game's commit faulted %llu times (last 0x%08lx)",
                  static_cast<unsigned long long>(n), code);
    {
        // under g_mu, after g_off: a listen() in refresh_on_locked either saw g_off or is overwritten here
        // (review-items-received: g_on stored outside the lock could be turned back on for good by a racing listen)
        std::lock_guard lock(g_mu);
        g_on.store(false, std::memory_order_release);
        g_watch.store(false, std::memory_order_release);
        gather::marking(false);
        std::snprintf(g_detail, sizeof g_detail, "%s", b);
    }
    items_log(KILN_LOG_ERROR, "items received: %s", b);
}

// The world's type index of accessor `which` (a pointer to the component's u16 type index, docs/re/items.md section 5).
bool accessor_ok(const Access& a, int which) {
    if (!a.acc[which] || !a.storage) return false;
    void* registry = *static_cast<void**>(a.storage);
    if (!registry) return false;
    const uint32_t hash = kAccHashes[which];
    const auto mr = gf::items::componentMapFind::call(items_owner(), static_cast<uint8_t*>(registry) + E.registry_components, &hash);
    if (mr.status == KILN_GF_ERR_FAULTED) {
        t_rcv_gf_faulted = true;
        return false;
    }
    const auto* want = mr.ok() ? static_cast<const uint16_t*>(mr.value) : nullptr;
    return want && rd<uint16_t>(reinterpret_cast<const void*>(a.acc[which]), 0) == *want;
}

const void* read_comp(const Access& a, int which, uint32_t entity) {
    PtrSize ps{};
    const auto r = gf::world::readOther::call(items_owner(), &ps, a.storage, a.acc[which], entity);
    if (r.status == KILN_GF_ERR_FAULTED) {
        t_rcv_gf_faulted = true;
        return nullptr;
    }
    return r.ok() && ps.size ? ps.ptr : nullptr;
}

// Whether item entity `e` lies in a slot of `owner`'s Inventory (the slot's item entity is e): how a worn backpack, an
// item entity with an InventorySetup of its own, is told from a holder when the transaction has no ItemState accessor.
// A chest or a tame animal (OwnerRelationship: its session owner) never lies in a slot.
bool lies_in_slot(const Access& a, uint32_t e, uint32_t owner) {
    PtrSize ps{};
    const auto r = gf::world::readOther::call(items_owner(), &ps, a.storage, a.acc[A_INVENTORY], owner);
    if (r.status == KILN_GF_ERR_FAULTED) {
        t_rcv_gf_faulted = true;
        return false;
    }
    if (!r.ok() || !ps.ptr || ps.size < kInventorySize) return false;
    for (uint32_t k = 0; k < kInventorySize / 12; ++k)
        if (rd<uint32_t>(ps.ptr, 12 * k + 8) == e) return true;
    return false;
}

// The holder of an inventory (kiln_items_received.h): its OwnerRelationship up to the first entity with an InventorySetup
// that is not an item entity (no ItemState; without the transaction's ItemState accessor, not lying in a slot of its
// owner's inventory). False when none is found within kMaxWalk steps.
bool holder_of(const Access& a, uint32_t inventory, uint32_t* holder, bool* player) {
    uint32_t e = inventory;
    for (uint32_t step = 0; step < kMaxWalk && e; ++step) {
        const void* owner = nullptr;
        if (read_comp(a, A_SETUP, e)) {
            bool item_entity = false;
            if (a.acc[A_ITEMSTATE]) {
                item_entity = read_comp(a, A_ITEMSTATE, e) != nullptr;
            } else {  // review-items-received: a worn backpack without ItemState (else its page's items were no player's)
                owner = read_comp(a, A_OWNER, e);
                item_entity = owner && lies_in_slot(a, e, rd<uint32_t>(owner, 0));
            }
            if (!item_entity) {
                uint8_t flags = 0;
                kinds::Facts f;
                f.setup = setup_flags(a, e, &flags);
                f.setup_flags = flags;
                *holder = e;
                *player = kinds::classify(f) == KILN_INVENTORY_KIND_PLAYER;
                return true;
            }
        }
        if (!owner) owner = read_comp(a, A_OWNER, e);
        if (!owner) return false;
        const uint32_t next = rd<uint32_t>(owner, 0);
        if (next == e) return false;
        e = next;
    }
    return false;
}

void hold(Scratch* s, uint64_t slot, received::Op* op) {
    const uint32_t inventory = KILN_SLOT_INVENTORY(slot);
    for (uint32_t i = 0; i < s->nheld; ++i)
        if (s->held[i].inventory == inventory) {
            op->holder = s->held[i].holder;
            op->player = s->held[i].player;
            return;
        }
    uint32_t holder = 0;
    bool player = false;
    if (!holder_of(s->a, inventory, &holder, &player)) holder = 0, player = false;
    op->holder = holder;
    op->player = player;
    if (s->nheld < kMaxHolders) s->held[s->nheld++] = {inventory, holder, player};
}

received::OpKind kind_of(uint8_t k, bool watch) {
    if (k == kPutNew) return received::OpKind::PutNew;
    if (k == E.op_put_moved) return received::OpKind::PutMoved;
    if (k == E.op_take_moved) return received::OpKind::TakeMoved;
    if (k == E.op_take) return received::OpKind::Take;
    if (watch && E.contents_ok && k == E.op_destroy) return received::OpKind::Destroy;
    return received::OpKind::Other;
}

// v4: how many a thrown-away stack held (on_destroy noted it on this thread before the game set the count to 0); 0: not seen.
uint32_t thrown_count(const Scratch* s, const void* tx, uint32_t op, uint64_t slot, uint32_t item) {
    for (uint32_t i = s->nthrown; i > 0; --i) {
        const Scratch::Thrown& t = s->thrown[i - 1];
        if (t.tx == tx && t.op == op) return t.slot == slot && t.item == item ? t.count : 0;
    }
    return 0;
}

// Before the original commit: what the transaction will commit. False: nothing for a listener (nothing arrives or, for
// listen_contents, leaves; a rollback, another world, a transaction this Kiln cannot read). `received`: rows for the received
// listeners; `watch`: the ops for listen_contents. Not guarded (before() is).
bool before_impl(void* tx, Scratch* s, bool received_rows, bool watch) {
    s->nrows = 0;
    s->nops = 0;
    s->contents = false;
    const auto* t = static_cast<const uint8_t*>(tx);
    // first, whatever becomes of this commit: a note left behind could name a later transaction at the same address
    s->mark = gather::g_marking.load(std::memory_order_acquire)
                  ? gather::take_tx(tx, rd<uint32_t>(t, E.tx_source), g_step.load(std::memory_order_relaxed))
                  : gather::Mark{};
    const uint8_t* ops = nullptr;
    uint64_t n = 0;
    tx_op_list(t, &ops, &n);
    if (!ops || n == 0) return false;
    const uint32_t m = static_cast<uint32_t>(n < kMaxOps ? n : kMaxOps);
    bool arrival = false, leaves = false;
    for (uint32_t i = 0; i < m && !arrival; ++i) {
        const uint8_t k = ops[i * E.op_stride + E.op_type];
        arrival = k == kPutNew || k == E.op_put_moved;
        leaves = leaves || (watch && contents::out(kind_of(k, watch)));
    }
    if (!(arrival || leaves) || commit_rolls_back(t)) return false;
    TxWhy why;
    if (!access_from_tx_reads(tx, &s->a, &why)) {
        if (why.check != TxCheck::OtherWorld) g_unread.fetch_add(1, std::memory_order_relaxed);
        return false;  // another world's (a hosting player's prediction or client world), or not readable: untouched
    }
    if (!accessor_ok(s->a, A_OWNER)) {  // every transaction that touches an inventory has it (the commit's touch walk reads it)
        g_unread.fetch_add(1, std::memory_order_relaxed);
        return false;
    }
    // ItemState only tells an item entity holding an inventory (a worn backpack) from its holder; without it the walk ends
    // at the first entity with an InventorySetup
    if (!accessor_ok(s->a, A_ITEMSTATE)) s->a.acc[A_ITEMSTATE] = 0;
    g_commits.fetch_add(1, std::memory_order_relaxed);
    if (n > kMaxOps) g_truncated.fetch_add(1, std::memory_order_relaxed);
    s->nheld = 0;
    for (uint32_t i = 0; i < m; ++i) {
        const uint8_t* op = ops + i * E.op_stride;
        received::Op& o = s->ops[i];
        o = received::Op{};
        o.kind = kind_of(op[E.op_type], watch);
        if (o.kind == received::OpKind::Other) continue;
        o.slot = rd<uint64_t>(op, 0);
        o.item = rd<uint32_t>(op, E.op_item);
        o.amount = rd<uint16_t>(op, E.op_amount);
        o.pide = rd<uint32_t>(op, E.op_pide);
        if (o.kind == received::OpKind::Destroy) o.amount = thrown_count(s, tx, i, o.slot, o.item);
        hold(s, o.slot, &o);
    }
    received::Tx info;
    info.operator_entity = rd<uint32_t>(t, E.tx_operator);
    info.source = rd<uint32_t>(t, E.tx_source);
    info.pickup = (t[E.tx_flags] & E.tx_pickup) != 0;
    info.kiln = t_kiln;
    info.owner = t_owner;
    info.ticket = t_ticket;
    info.step = g_step.load(std::memory_order_relaxed);
    if (t_replaced) {  // a hint of what to look for; classify links only what the op list itself shows
        info.replace.holder = t_replace.holder;
        info.replace.pide = t_replace.pide;
        info.replace.stamp = t_replace.stamp;
        info.replace.item = t_replace.item;
        info.replace.slot = t_replace.slot;
        info.replace.new_item = t_replace.new_item;
    }
    if (watch) {
        for (uint32_t i = 0; i < m && !s->contents; ++i) s->contents = contents::counts(s->ops[i]);
        if (s->contents) {
            s->nops = m;
            s->cut = n > kMaxOps;
            s->info = info;
            uint8_t flags = 0;
            kinds::Facts f;
            f.setup = info.operator_entity && setup_flags(s->a, info.operator_entity, &flags);
            f.setup_flags = flags;
            s->operator_player = kinds::classify(f) == KILN_INVENTORY_KIND_PLAYER ? info.operator_entity : 0;
        }
    }
    if (!received_rows || !arrival) return s->contents;
    const received::Result r = received::classify(s->ops, m, info, s->rows, kMaxRows, s->used);
    if (r.truncated) g_truncated.fetch_add(1, std::memory_order_relaxed);
    s->nrows = r.rows;
    return r.rows != 0 || s->contents;
}

bool before(void* tx, Scratch* s, bool received_rows, bool watch) {
    const bool prev = t_rcv_gf_faulted;
    t_rcv_gf_faulted = false;
    unsigned long code = 0;
    bool seh_ok = false;
    bool ok = false;
    __try {
        ok = before_impl(tx, s, received_rows, watch);
        seh_ok = true;
    } __except (code = GetExceptionCode(), EXCEPTION_EXECUTE_HANDLER) {
    }
    const bool gf_fault = t_rcv_gf_faulted;
    t_rcv_gf_faulted = prev;
    if (!seh_ok) {
        fault(code);
        return false;
    }
    if (gf_fault) {
        fault(static_cast<unsigned long>(KILN_GF_ERR_FAULTED));
        return false;
    }
    return ok;
}

// Before the original commit, when a row is WORLD: who made its source (kiln.spawn's origin(), any thread). A fault in that
// call leaves the rows UNKNOWN; it never counts against the hook (a fault of kiln.spawn's, not of the commit's reads).
void ask_origin(Scratch* s) {
    const uint32_t source = received::world_source(s->rows, s->nrows);
    const KilnSpawnApi* sp = source ? g_spawn.load(std::memory_order_acquire) : nullptr;
    if (!sp) return;
    KilnSpawnOrigin o{};
    o.size = sizeof o;
    KilnResult rc = KILN_ERR_UNAVAILABLE;
    __try {
        rc = sp->origin(source, &o);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        rc = KILN_ERR_INTERNAL;
        g_origin_faults.fetch_add(1, std::memory_order_relaxed);
    }
    received::apply_origin(s->rows, s->nrows, source, received::origin_from(rc, o));
}

// After the original commit: the item entity of each created piece of gear (the commit wrote it into the stack), then
// the rows go to the queue.
void after_impl(Scratch* s) {
    uint32_t read_holder = 0;
    for (uint32_t i = 0; i < s->nrows; ++i) {
        received::Row& row = s->rows[i];
        if (!row.read_after) continue;
        if (read_holder != row.r.player) {
            bool init = false;
            if (!read_pages(s->a, row.r.player, &s->pages, &init)) s->pages.n = 0;
            read_holder = row.r.player;
        }
        for (uint32_t p = 0; p < s->pages.n; ++p)
            for (const Stack& st : s->pages.p[p].s)
                if (st.slot == row.r.slot && st.item == row.r.item) row.r.pide = st.pide;
    }
}

void after(Scratch* s) {
    unsigned long code = 0;
    __try {
        after_impl(s);
    } __except (code = GetExceptionCode(), EXCEPTION_EXECUTE_HANDLER) {
        for (uint32_t i = 0; i < s->nrows; ++i)
            if (s->rows[i].read_after) s->rows[i].r.pide = 0;
        fault(code);
    }
}

// v4, after the original commit: the item entity of each piece of gear the commit created in a holder that is no player, from
// the slot it arrived in; then the commit joins the step's changes.
void contents_after_impl(Scratch* s) {
    for (uint32_t i = 0; i < s->nops; ++i) {
        received::Op& o = s->ops[i];
        if (o.kind != received::OpKind::PutNew || !contents::counts(o)) continue;
        PtrSize ps{};
        const auto r = gf::world::readOther::call(items_owner(), &ps, s->a.storage, s->a.acc[A_INVENTORY], KILN_SLOT_INVENTORY(o.slot));
        const uint32_t k = KILN_SLOT_INDEX(o.slot);
        if (!r.ok() || !ps.ptr || ps.size < kInventorySize || k >= kInventorySize / 12) {
            s->cut = true;
            continue;
        }
        if (rd<uint32_t>(ps.ptr, 12 * k) == o.item) o.pide = rd<uint32_t>(ps.ptr, 12 * k + 8);
    }
}

void contents_after(Scratch* s) {
    unsigned long code = 0;
    __try {
        contents_after_impl(s);
    } __except (code = GetExceptionCode(), EXCEPTION_EXECUTE_HANDLER) {
        s->cut = true;
        fault(code);  // the pieces stay without their item entity: counted as plain ones
    }
}

void contents_queue(Scratch* s) {
    std::lock_guard lock(g_mu);
    if (!g_watch.load(std::memory_order_relaxed) || s->epoch != g_watch_epoch.load(std::memory_order_relaxed)) return;
    if (const uint32_t n = g_contents.add(s->ops, s->nops, s->info, s->operator_player, s->cut))
        g_dropped.fetch_add(n, std::memory_order_relaxed);
}

// v4: the game is about to throw the stack in `slot` away in transaction `tx`: its count, while it is still there.
void on_destroy_impl(void* tx, uint64_t slot, Scratch* s) {
    Access a;
    TxWhy why;
    if (!access_from_tx_reads(tx, &a, &why)) return;  // another world's, or not readable: the commit leaves it alone too
    PtrSize ps{};
    const auto r = gf::world::readOther::call(items_owner(), &ps, a.storage, a.acc[A_INVENTORY], KILN_SLOT_INVENTORY(slot));
    const uint32_t k = KILN_SLOT_INDEX(slot);
    if (!r.ok() || !ps.ptr || ps.size < kInventorySize || k >= kInventorySize / 12) return;
    const uint32_t item = rd<uint32_t>(ps.ptr, 12 * k);
    if (!item) return;
    const uint8_t* ops = nullptr;
    uint64_t op = 0;
    tx_op_list(static_cast<const uint8_t*>(tx), &ops, &op);
    if (s->nthrown < kMaxThrown)
        s->thrown[s->nthrown++] = {tx, slot, op, item, rd<uint32_t>(ps.ptr, 12 * k + 4)};
}

void queue(Scratch* s) {
    // The original commit ran. A cancelled pickup leaves the drop (and its mark) for another attempt.
    if (gather::g_marking.load(std::memory_order_acquire)) {
        if (!s->mark.reward) s->mark = gather::ground().take(received::world_source(s->rows, s->nrows));
        received::apply_reward(s->rows, s->nrows, s->mark.reward, s->mark.source, s->mark.ground);
    }
    const uint32_t n = received::finish(s->rows, s->nrows);
    std::lock_guard lock(g_mu);
    for (uint32_t i = 0; i < n; ++i) {
        if (g_queue.size() >= kMaxQueued) {
            g_dropped.fetch_add(n - i, std::memory_order_relaxed);
            break;
        }
        g_queue.push_back(received::to_v5(s->rows[i]));
        g_rows.fetch_add(1, std::memory_order_relaxed);
    }
}

Scratch* scratch() {
    if (!t_scratch) t_scratch = new (std::nothrow) Scratch();
    return t_scratch;
}

void on_destroy(void* tx, uint64_t slot) {
    if (!g_watch.load(std::memory_order_acquire) || t_depth) return;
    Scratch* s = scratch();
    if (!s) return;
    s->audience();
    unsigned long code = 0;
    __try {
        on_destroy_impl(tx, slot, s);
    } __except (code = GetExceptionCode(), EXCEPTION_EXECUTE_HANDLER) {
        fault(code);
    }
}

void on_commit_before(void* tx);
void on_commit_after(void* tx, bool cancelled);

// An explicit rollback bypasses InventoryCommit. The next transaction on this stack may have
// the same address, step and source (a dig and a craft both have no source entity).
void install_rollback_locked() {
    if (g_rollback_in) return;
    auto sub = gf::items::inventoryRollback::after(
        items_owner(),
        [](gf::items::inventoryRollback::AfterEvent& ev) {
            if (gather::t_tx.tx == ev.tx) gather::t_tx = {};
        },
        0, 0, "items/InventoryRollback");
    if (!sub) {
        gather::g_marks_work.store(false, std::memory_order_release);
        items_log(KILN_LOG_ERROR, "items received: no fresh reward marks without inventory rollback (status %d)",
                  static_cast<int>(sub.status()));
        return;
    }
    sub.detach();
    g_rollback_in = true;
}

// v4: the first contents listener also puts the before hook on destroyItemStack (g_mu held). It is never removed.
bool install_destroy_locked() {
    if (g_destroy_in.load()) return true;
    auto sub = gf::items::inventoryDestroyStack::before(
        items_owner(),
        [](gf::items::inventoryDestroyStack::BeforeEvent& ev) { on_destroy(ev.tx, ev.slot); },
        0, 0, "items/InventoryDestroyStack");
    if (!sub) {
        items_log(KILN_LOG_ERROR, "container contents: the hook on the game's destroyItemStack could not be placed (status %d)",
                  static_cast<int>(sub.status()));
        return false;
    }
    sub.detach();
    g_destroy_in.store(true);
    return true;
}

// The first listener (or the move history's start, take-unchanged) installs the hook (g_mu held). It is never removed.
// Subscribe after first, then before, so an in-flight commit never sees an unmatched after without before.
bool install_locked() {
    if (g_installed.load()) return true;
    if (g_install_failed) return false;
    auto sub_after = gf::items::inventoryCommit::after(
        items_owner(),
        [](gf::items::inventoryCommit::AfterEvent& ev) { on_commit_after(ev.tx, ev.cancelled()); },
        0, 0, "items/InventoryCommit");
    auto sub_before = sub_after ? gf::items::inventoryCommit::before(
        items_owner(),
        [](gf::items::inventoryCommit::BeforeEvent& ev) { on_commit_before(ev.tx); },
        0, 0, "items/InventoryCommit")
        : gf::Subscription{};
    if (!sub_after || !sub_before) {
        const KilnResult err = !sub_after ? sub_after.status() : sub_before.status();
        sub_before.reset();
        sub_after.reset();
        g_install_failed = true;
        g_hook_broken.store(true);
        std::snprintf(g_detail, sizeof g_detail, "the hook on the game's inventory commit could not be placed (status %d)",
                      static_cast<int>(err));
        items_log(KILN_LOG_ERROR, "items received: %s", g_detail);
        return false;
    }
    sub_after.detach();
    sub_before.detach();
    g_installed.store(true);
    items_log(KILN_LOG_INFO, "items received: the hook on the game's inventory commit is in");
    return true;
}

const char* off_reason() {
    return !E.tx_ok ? "the game's inventory transaction is not available on this build (items.transaction)"
           : !E.received_ok ? "items.received is off on this build (sigdb)"
                            : nullptr;
}

void refresh_on_locked() {
    bool any = false, watch = false, rewards = false;
    for (const auto& l : g_listeners)
        if (!l->ended.load()) {
            (l->contents ? watch : any) = true;
            rewards = rewards || l->fn5;
        }
    const bool works = !g_off.load() && g_installed.load();
    g_on.store(any && works, std::memory_order_release);
    gather::marking(rewards && works && g_rollback_in);
    if (g_watch.exchange(watch && works, std::memory_order_acq_rel) && !watch)
        g_watch_epoch.fetch_add(1, std::memory_order_release);
    if (!any) g_queue.clear();
    if (!watch) g_contents.clear();
}

const char* contents_off_reason() {
    if (const char* why = off_reason()) return why;
    return E.contents_ok && gf::items::inventoryDestroyStack::is_resolved() ? nullptr : "items.contents is off on this build (sigdb)";
}

// ---- the table ----
KilnResult listen_any(KilnOwner owner, KilnItemsReceivedFn fn, KilnItemsReceivedV2Fn fn2, KilnItemsReceivedV3Fn fn3, void* user,
                      uint64_t* out, KilnItemsContentsFn contents = nullptr, KilnItemsReceivedV5Fn fn5 = nullptr) {
    *out = 0;
    if (const char* why = contents ? contents_off_reason() : off_reason()) {
        set_detail(why);
        return KILN_ERR_UNAVAILABLE;
    }
    if (g_off.load()) return KILN_ERR_UNAVAILABLE;
    spawn_lookup();  // before the first commit this listener makes the hook read (not under g_mu: the core's lookup locks)
    if (fn5)
        if (void (*want)() = gather::g_want.load(std::memory_order_acquire)) want();  // kiln.gather's hooks; without them reward 0
    std::lock_guard lock(g_mu);
    if (kiln::retire::gone(owner)) return KILN_ERR_REVOKED;
    if (g_listeners.size() >= kMaxListeners) return KILN_ERR_UNAVAILABLE;
    if (!install_locked() || (contents && !install_destroy_locked())) return KILN_ERR_UNAVAILABLE;
    if (fn5) install_rollback_locked();
    auto l = std::make_shared<Listener>();
    l->handle = g_next.fetch_add(1);
    l->owner = owner;
    l->fn = fn;
    l->fn2 = fn2;
    l->fn3 = fn3;
    l->fn5 = fn5;
    l->contents = contents;
    l->user = user;
    g_listeners.push_back(l);
    refresh_on_locked();
    *out = l->handle;
    return KILN_OK;
}

KilnResult KILN_CALL t_listen(KilnOwner owner, KilnItemsReceivedFn fn, void* user, uint64_t* out) {
    if (!fn || !out) return KILN_ERR_INVALID_ARGUMENT;
    return listen_any(owner, fn, nullptr, nullptr, user, out);
}

// v2 (0.2.0-dev.32.11): rows of exactly sizeof(KilnItemsReceivedV2); any other size is refused, never changed
KilnResult KILN_CALL t_listen_v2(KilnOwner owner, uint32_t record_size, KilnItemsReceivedV2Fn fn, void* user, uint64_t* out) {
    if (!fn || !out || record_size != sizeof(KilnItemsReceivedV2)) return KILN_ERR_INVALID_ARGUMENT;
    return listen_any(owner, nullptr, fn, nullptr, user, out);
}

// v3 (0.2.0-dev.32.12): rows of exactly sizeof(KilnItemsReceivedV3), with the source's origin
KilnResult KILN_CALL t_listen_v3(KilnOwner owner, uint32_t record_size, KilnItemsReceivedV3Fn fn, void* user, uint64_t* out) {
    if (!fn || !out || record_size != sizeof(KilnItemsReceivedV3)) return KILN_ERR_INVALID_ARGUMENT;
    return listen_any(owner, nullptr, nullptr, fn, user, out);
}

// v4 (1.0.0): rows of exactly sizeof(KilnItemsContents), for the holders that are not players
KilnResult KILN_CALL t_listen_contents(KilnOwner owner, uint32_t record_size, KilnItemsContentsFn fn, void* user, uint64_t* out) {
    if (!fn || !out || record_size != sizeof(KilnItemsContents)) return KILN_ERR_INVALID_ARGUMENT;
    return listen_any(owner, nullptr, nullptr, nullptr, user, out, fn);
}

// v5 (1.0.0): rows of exactly sizeof(KilnItemsReceivedV5), with the fresh reward
KilnResult KILN_CALL t_listen_v5(KilnOwner owner, uint32_t record_size, KilnItemsReceivedV5Fn fn, void* user, uint64_t* out) {
    if (!fn || !out || record_size != sizeof(KilnItemsReceivedV5)) return KILN_ERR_INVALID_ARGUMENT;
    return listen_any(owner, nullptr, nullptr, nullptr, user, out, nullptr, fn);
}

KilnResult end_where(bool (*match)(const Listener&, uint64_t), uint64_t key,
                     bool drain = true, KilnOwner owner = 0) {
    bool found = false;
    {
        std::lock_guard lock(g_mu);
        for (auto it = g_listeners.begin(); it != g_listeners.end();) {
            if (match(**it, key)) {
                (*it)->ended.store(true);
                it = g_listeners.erase(it);
                found = true;
            } else {
                ++it;
            }
        }
        refresh_on_locked();
    }
    // a call in progress on another thread finishes before end returns; from inside a listener there is nothing to wait for
    if (drain && !t_delivering && (found || (owner && g_calling.load() == owner))) {
        std::lock_guard wait(g_deliver_mu);
    }
    return found ? KILN_OK : KILN_ERR_NOT_FOUND;
}

KilnResult KILN_CALL t_end(uint64_t handle) {
    return end_where([](const Listener& l, uint64_t h) { return l.handle == h; }, handle);
}

KilnResult KILN_CALL t_status(KilnItemsReceivedStatus* out) {
    if (!out || out->size < sizeof(KilnItemsReceivedStatus)) return KILN_ERR_INVALID_ARGUMENT;
    std::memset(out, 0, sizeof *out);
    out->size = sizeof *out;
    const char* why = off_reason();
    // v3: the rows can say MOD (a kiln.spawn with origin() that can check entities); asked before g_mu (lookups lock)
    const KilnSpawnApi* sp = spawn_lookup();
    const bool origins = sp && sp->header.size >= offsetof(KilnSpawnApi, capabilities) + sizeof(sp->capabilities) &&
                         sp->capabilities && (sp->capabilities() & KILN_SPAWN_CAP_ORIGIN) != 0;
    out->reserved2 = origins ? static_cast<uint32_t>(KILN_RECEIVED_HAS_SOURCE_ORIGIN) : 0u;
    if (!contents_off_reason() && !g_off.load() && !g_hook_broken.load())
        out->reserved2 |= static_cast<uint32_t>(KILN_RECEIVED_HAS_CONTENTS);
    if (gather::g_marks_work.load(std::memory_order_acquire)) out->reserved2 |= static_cast<uint32_t>(KILN_RECEIVED_HAS_REWARDS);
    std::lock_guard lock(g_mu);
    out->available = !why && !g_off.load() && !g_install_failed ? 1 : 0;
    out->hooked = g_installed.load() ? 1 : 0;
    out->listeners = static_cast<uint32_t>(g_listeners.size());
    out->commits = g_commits.load();
    out->rows = g_rows.load();
    out->dropped = g_dropped.load();
    out->truncated = g_truncated.load();
    out->faults = g_faults.load();
    std::snprintf(out->detail, sizeof out->detail, "%s", why ? why : g_detail);
    return KILN_OK;
}

bool call_listener(const Listener& l, const KilnItemsReceived* rows, const KilnItemsReceivedV2* rows2,
                   const KilnItemsReceivedV3* rows3, const KilnItemsReceivedV5* rows5, uint32_t n, unsigned long* code) {
    __try {
        if (l.fn5) l.fn5(rows5, n, l.user);
        else if (l.fn3) l.fn3(rows3, n, l.user);
        else if (l.fn2) l.fn2(rows2, n, l.user);
        else l.fn(rows, n, l.user);
        return true;
    } __except (*code = GetExceptionCode(), EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool call_contents(const Listener& l, const KilnItemsContents* rows, uint32_t n, unsigned long* code) {
    __try {
        l.contents(rows, n, l.user);
        return true;
    } __except (*code = GetExceptionCode(), EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

std::atomic<bool> g_listener_fault_warned{false};


// ---- the move history (0.2.0-dev.32.12, lane take-unchanged; history.h, kiln_items.h "move marks") ----
// While it runs, the hook reads every commit's op list before the original commit (nested ones too; every world's, the
// conservative side) and gives each item entity a move takes or puts the commit's new mark. Whatever cannot be read whole
// forgets every mark (a take naming an old one is refused); 8 faults turn it off until a restart.
constexpr uint64_t kMaxHistoryOps = 16384;  // ops of one commit (more: not read whole)
constexpr uint32_t kMaxHistoryIds = 4096;   // item entities one commit moves (more: not read whole)

MoveHistory g_history;
std::atomic<bool> g_hist{false};  // the hook records moves (history_start; false again when the history dies)
std::atomic<uint64_t> g_hist_faults{0}, g_hist_lost{0};
thread_local std::unique_ptr<uint32_t[]> t_hist_ids;  // lazy scratch, freed when its commit thread exits

// The item entities `tx`'s moves take or put (op kinds items/op.take_moved and items/op.put_moved, item entity at
// items/op.pide). False: the read faulted (*code). *whole false: an op list too long, records missing, or too many item
// entities. No C++ object with a destructor lives here (SEH).
bool history_read(const void* tx, uint32_t* ids, uint32_t* n, bool* whole, unsigned long* code) {
    __try {
        const uint8_t* ops = nullptr;
        uint64_t count = 0;
        tx_op_list(static_cast<const uint8_t*>(tx), &ops, &count);
        if (count == 0) return true;
        if (!ops || count > kMaxHistoryOps) {
            *whole = false;
            return true;
        }
        for (uint64_t i = 0; i < count; ++i) {
            const uint8_t* op = ops + i * static_cast<uint64_t>(E.op_stride);
            const uint8_t k = op[E.op_type];
            if (k != E.op_take_moved && k != E.op_put_moved) continue;
            const uint32_t pide = rd<uint32_t>(op, E.op_pide);
            if (pide == 0 || pide == 0xFFFFFFFFu) continue;  // a plain stack (either "no item entity" word)
            if (*n && ids[*n - 1] == pide) continue;         // the put of the take just read
            if (*n >= kMaxHistoryIds) {
                *whole = false;
                return true;
            }
            ids[(*n)++] = pide;
        }
        return true;
    } __except (*code = GetExceptionCode(), EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

void history_lost(const char* why, bool forgotten = false) {
    if (!forgotten) g_history.forget();
    const uint64_t n = g_hist_lost.fetch_add(1) + 1;
    if (n <= 8 || (n & 1023) == 0)
        items_log(KILN_LOG_WARN, "move history: every move mark so far is stale (%s; %llu time(s))", why,
                  static_cast<unsigned long long>(n));
}

void history_fault(unsigned long code) {
    const uint64_t n = g_hist_faults.fetch_add(1) + 1;
    if (n < kMaxFaults) {
        g_history.forget();
        items_log(KILN_LOG_WARN, "move history: reading a commit faulted (0x%08lx): every move mark so far is stale", code);
        return;
    }
    g_hist.store(false, std::memory_order_release);
    g_history.kill();
    items_log(KILN_LOG_ERROR, "move history: turned off until a restart: reading the game's commit faulted %llu times "
                              "(last 0x%08lx); takes that name a move mark are Unavailable", static_cast<unsigned long long>(n), code);
}

// Before the original commit: what it moves gets a new mark.
void history_note(void* tx) {
    if (!t_hist_ids) t_hist_ids.reset(new (std::nothrow) uint32_t[kMaxHistoryIds]);
    if (!t_hist_ids) return history_lost("no memory to read a commit");
    uint32_t n = 0;
    bool whole = true;
    unsigned long code = 0;
    if (!history_read(tx, t_hist_ids.get(), &n, &whole, &code)) return history_fault(code);
    if (!whole) return history_lost("a commit's op list could not be read whole");
    if (!g_history.moved(t_hist_ids.get(), n)) history_lost("no memory to remember a commit", true);
}

bool history_available_impl() { return E.received_ok && E.tx_ok && !g_hook_broken.load() && !g_history.dead(); }

bool history_start_impl() {
    if (g_hist.load(std::memory_order_acquire)) return true;
    if (!history_available_impl()) return false;
    {
        std::lock_guard lock(g_mu);
        if (!install_locked()) return false;
    }
    // recording first, then the floor: a read after this returns marks every later move changes
    g_hist.store(true, std::memory_order_release);
    if (!g_history.start()) {
        g_hist.store(false, std::memory_order_release);
        return false;
    }
    items_log(KILN_LOG_INFO, "move history: on (the hook on the game's inventory commit gives every moved item a new move mark)");
    return true;
}

struct CommitFrame {
    void* tx = nullptr;
    bool hist_active = false;
    bool depth_bumped = false;
    bool has_rows = false;      // something of this commit waits in the scratch: received rows, changed holders or both
    Scratch* scratch_ptr = nullptr;
};
constexpr uint32_t kMaxCommitFrames = 16;
struct CommitStack {
    CommitFrame frames[kMaxCommitFrames]{};
    uint32_t depth = 0;
    uint32_t overflow_depth = 0;
};
thread_local CommitStack t_commit_stack{};

void on_commit_before(void* tx) {
    CommitFrame f{};
    f.tx = tx;
    if (g_hist.load(std::memory_order_acquire)) {
        g_history.commit_begin();
        f.hist_active = true;
        history_note(tx);  // before the original commit, nested ones too
    }
    const bool rows = g_on.load(std::memory_order_acquire), watch = g_watch.load(std::memory_order_acquire);
    if (rows || watch) {
        if (t_depth) {  // a commit inside a commit (not seen in the game): not read
            g_nested.fetch_add(1, std::memory_order_relaxed);
        } else if (Scratch* s = scratch()) {
            ++t_depth;
            f.depth_bumped = true;
            f.scratch_ptr = s;
            if (watch) s->audience();
            f.has_rows = before(tx, s, rows, watch);
            if (watch && s->nthrown) s->forget(tx);  // includes a rollback, cancellation or unreadable transaction
            if (f.has_rows && s->nrows) ask_origin(s);
        }
    }
    if (t_commit_stack.overflow_depth > 0 || t_commit_stack.depth >= kMaxCommitFrames) {
        // Fallback if nesting exceeds 16: clean up immediately so counters never leak.
        ++t_commit_stack.overflow_depth;
        if (f.depth_bumped) --t_depth;
        if (f.hist_active) g_history.commit_end();
    } else {
        t_commit_stack.frames[t_commit_stack.depth++] = f;
    }
}

void on_commit_after(void* tx, bool cancelled) {
    if (t_commit_stack.overflow_depth > 0) {
        --t_commit_stack.overflow_depth;
        return;
    }
    if (t_commit_stack.depth == 0) return;
    if (t_commit_stack.frames[t_commit_stack.depth - 1].tx != tx) return;
    const CommitFrame f = t_commit_stack.frames[--t_commit_stack.depth];
    if (f.depth_bumped) --t_depth;
    if (f.has_rows && f.scratch_ptr) {
        if (!cancelled) {
            after(f.scratch_ptr);
            if (f.scratch_ptr->nrows) queue(f.scratch_ptr);
            if (f.scratch_ptr->contents) {
                contents_after(f.scratch_ptr);
                contents_queue(f.scratch_ptr);
            }
        }
        f.scratch_ptr->nrows = 0;
        f.scratch_ptr->contents = false;
    }
    if (f.hist_active) g_history.commit_end();
}

void set_step(uint64_t step) { g_step.store(step, std::memory_order_relaxed); }

void deliver_received() {
    // kiln.spawn may register after the first listen: look again now and then (the tick thread, outside any commit)
    if (!g_spawn.load(std::memory_order_acquire) && g_on.load(std::memory_order_acquire) && (g_spawn_tries++ & 63) == 0)
        spawn_lookup();
    std::vector<KilnItemsReceivedV5> rows;
    std::vector<std::shared_ptr<Listener>> ls;
    {
        std::lock_guard lock(g_mu);
        if (g_queue.empty()) return;
        rows.swap(g_queue);
        ls = g_listeners;
    }
    if (ls.empty()) return;
    // gear: its stamp and its level and rarity, read now that the item entities the commits made exist
    for (KilnItemsReceivedV5& v : rows) {
        KilnItemsReceived& r = v.v3.v2.row;
        if (!r.pide) continue;
        r.stamp = stamp_for(r.pide, r.item);
        KilnItemsGearState st{};
        if (gear_read(r.pide, 0, &st) == KILN_OK && st.item == r.item) {
            r.level = static_cast<uint16_t>((st.flags & KILN_ITEMS_GEAR_HAS_LEVEL) ? st.level : st.level_ui);
            r.rarity = st.rarity;
            r.flags |= KILN_RECEIVED_LEVEL;
        }
    }
    // v1 listeners get the 72-byte rows (the replaced item only as the REPLACES flag), v2 listeners the 96-byte ones, v3 the
    // 184-byte ones
    std::vector<KilnItemsReceived> v1;
    std::vector<KilnItemsReceivedV2> v2;
    std::vector<KilnItemsReceivedV3> v3;
    for (const auto& l : ls) {
        if (l->fn && v1.empty()) {
            v1.reserve(rows.size());
            for (const KilnItemsReceivedV5& v : rows) v1.push_back(v.v3.v2.row);
        }
        if (l->fn2 && v2.empty()) {
            v2.reserve(rows.size());
            for (const KilnItemsReceivedV5& v : rows) v2.push_back(v.v3.v2);
        }
        if (l->fn3 && v3.empty()) {
            v3.reserve(rows.size());
            for (const KilnItemsReceivedV5& v : rows) v3.push_back(v.v3);
        }
    }
    std::lock_guard calls(g_deliver_mu);
    t_delivering = true;
    for (const auto& l : ls) {
        if (l->contents) continue;
        g_calling.store(l->owner);
        if (l->ended.load() || kiln::retire::gone(l->owner)) continue;
        unsigned long code = 0;
        if (!call_listener(*l, v1.data(), v2.data(), v3.data(), rows.data(), static_cast<uint32_t>(rows.size()), &code) &&
            !g_listener_fault_warned.exchange(true))
            items_log(KILN_LOG_ERROR, "items received: a listener (owner %llu) faulted (0x%08lx); it stays registered",
                      static_cast<unsigned long long>(l->owner), code);
    }
    g_calling.store(0);
    t_delivering = false;
}

// v4: the step's changed holders, one batch per contents listener.
void deliver_contents() {
    if (!g_watch.load(std::memory_order_acquire)) return;
    std::vector<KilnItemsContents> rows;
    std::vector<std::shared_ptr<Listener>> ls;
    {
        std::lock_guard lock(g_mu);
        if (g_contents.empty()) return;
        g_contents.take(&rows);
        ls = g_listeners;
    }
    if (rows.empty()) return;
    std::lock_guard calls(g_deliver_mu);
    t_delivering = true;
    for (const auto& l : ls) {
        if (!l->contents) continue;
        g_calling.store(l->owner);
        if (l->ended.load() || kiln::retire::gone(l->owner)) continue;
        unsigned long code = 0;
        if (!call_contents(*l, rows.data(), static_cast<uint32_t>(rows.size()), &code) && !g_listener_fault_warned.exchange(true))
            items_log(KILN_LOG_ERROR, "container contents: a listener (owner %llu) faulted (0x%08lx); it stays registered",
                      static_cast<unsigned long long>(l->owner), code);
    }
    g_calling.store(0);
    t_delivering = false;
}

void deliver() {
    deliver_received();
    deliver_contents();
}

void cancel_owner(KilnOwner owner, bool drain) {
    end_where([](const Listener& l, uint64_t o) { return l.owner == o; }, owner, drain, owner);
}

void world_closed() {
    std::lock_guard lock(g_mu);
    g_watch_epoch.fetch_add(1, std::memory_order_release);
    g_queue.clear();
    g_contents.clear();
}

}  // namespace
}  // namespace rcv

const KilnItemsReceivedApi kReceivedTable = {
    {sizeof(KilnItemsReceivedApi), KILN_ITEMS_RECEIVED_VERSION},
    &rcv::t_listen,
    &rcv::t_end,
    &rcv::t_status,
    &rcv::t_listen_v2,  // v2, 0.2.0-dev.32.11
    &rcv::t_listen_v3,  // v3, 0.2.0-dev.32.12
    &rcv::t_listen_contents,  // v4, 1.0.0
    &rcv::t_listen_v5,  // v5, 1.0.0
};

bool inventory_holder(const Access& given, uint32_t inventory, uint32_t* holder, bool* player) {
    Access a = given;
    const bool before = rcv::t_rcv_gf_faulted;
    bool ok = rcv::accessor_ok(a, A_OWNER);
    if (ok) {
        if (!rcv::accessor_ok(a, A_ITEMSTATE)) a.acc[A_ITEMSTATE] = 0;
        ok = rcv::holder_of(a, inventory, holder, player);
    }
    rcv::t_rcv_gf_faulted = before;
    return ok;
}

ReceivedTag::ReceivedTag(KilnOwner owner, uint64_t ticket) : active_(rcv::t_kiln), owner_(rcv::t_owner), ticket_(rcv::t_ticket) {
    rcv::t_kiln = true;
    rcv::t_owner = owner;
    rcv::t_ticket = ticket;
}

ReceivedTag::~ReceivedTag() {
    rcv::t_kiln = active_;
    rcv::t_owner = owner_;
    rcv::t_ticket = ticket_;
}

void replaced_begin(const ReplacedDecl& d) {
    rcv::t_replace = d;
    rcv::t_replaced = true;
}
void replaced_end() {
    rcv::t_replaced = false;
    rcv::t_replace = ReplacedDecl{};
}
bool replaced_tag_open() { return rcv::t_replaced; }

void received_on_commit(void* tx, CommitFn original) {
    rcv::on_commit_before(tx);
    bool completed = false;
    __try {
        original(tx);
        completed = true;
    } __finally {
        rcv::on_commit_after(tx, !completed);
    }
}
void received_set_step(uint64_t step) { rcv::set_step(step); }
void received_deliver() { rcv::deliver(); }
void received_cancel_owner(KilnOwner owner, bool drain) { rcv::cancel_owner(owner, drain); }
void received_world_closed() { rcv::world_closed(); }

// the move history (take-unchanged, history.h)
MoveHistory& move_history() { return rcv::g_history; }
bool history_available() { return rcv::history_available_impl(); }
bool history_start() { return rcv::history_start_impl(); }
uint64_t history_read_begin() { return history_start() ? rcv::g_history.now() : 0; }
void history_read_marks(const KilnItemsSlot* slots, uint32_t n, uint64_t snapshot, uint64_t* marks) {
    for (uint32_t i = 0; i < n; ++i) {
        const KilnItemsSlot& sl = slots[i];
        const bool gear = sl.item && sl.count && sl.pide && sl.pide != 0xFFFFFFFFu;
        marks[i] = snapshot && gear ? rcv::g_history.mark_seen(sl.pide, snapshot) : 0;
    }
}
int history_check(uint32_t pide, uint64_t mark) {
    if (!rcv::g_hist.load(std::memory_order_acquire)) return 2;
    const uint64_t now = rcv::g_history.mark(pide);
    if (now == 0) return 2;
    return now == mark ? 0 : 1;
}
void history_forget(const char* why) {
    if (!rcv::g_history.on()) return;
    rcv::g_history.forget();
    items_log(KILN_LOG_INFO, "move history: every move mark so far is stale (%s)", why);
}

}  // namespace kitems

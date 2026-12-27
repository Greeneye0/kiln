// SPDX-License-Identifier: MIT
// gate: binder inventoryState (quick stack and move all: the game's own transfers, their rules and events)
// kiln.items: the hooks on the game's quick stack and move all, and transfer rules, handlers and reports
// (docs/re/items.md section 13).
//
// Behaviour ported from shroudlink's inventory events (MIT, bjck/shroudlink v0.8.0, native/plugins/shroudlink/upstream/
// server/src/events.rs and game_api.rs): the two functions are hooked, the mods may keep stacks and move stacks first, then
// the game's own transfer runs with the kept stacks hidden from it (their count reads 0 for the call). Differences: the
// game's own caller is never changed (no player stacks are hidden unless a rule or handler says so), a cancel skips the
// game's transfer, rules are data (no code runs), and a report goes to the tick thread afterwards.
//
// Threads: the hooks run inside the game's inventory program, on a game worker thread. The registry is a snapshot
// replaced as a whole (a registration copies it), so the hook never takes a lock. Handlers run there; reports are
// queued and delivered in Pre.
//
// Worlds (EMBER #1): a hosting client runs the player's transfer twice in one process, in its server world and as its
// prediction (inventory_actions is a predicted program). Only the server world's transfer is the real one: another
// world's passes straight through, and the hooks stay on. Only a server-world transaction whose layout does not check out
// turns them off (until a restart), lowers Items.Transfers.Available and names the check.
//
// Fuel (KR-3B7E): the game's own quick stack and move all transactions have no Fuel accessor (a player's, and a Quick
// Stack Station's deposit; docs/re/items.md section 13), so access_from_tx takes one without it, on every call. Nothing
// here reads Fuel: the hooks read pages, setups, slot selections and item states, and a handler's move runs the game's
// slot transfer on the game's own transaction.
//
// The sort (EMBER #1): the game's sort of an inventory (Sort Inventory) leaves the stacks of KEEP_SLOT and KEEP_ITEM
// rules in their slots, through three mid hooks in its handler installed with the transfer hooks (sort_* below).
#include "../owner_retire.h"
#include <windows.h>

#include <algorithm>
#include <atomic>
#include <cstdio>
#include <cstring>
#include <deque>
#include <memory>
#include <mutex>
#include <new>
#include <vector>

#include "containers.h"
#include "engine.h"
#include "game_functions/gameplay.g.h"
#include "game_functions/items.g.h"
#include "game_functions/world.g.h"
#include "names.h"
#include "xfer.h"
#include "xfer_logic.h"

namespace kitems {

// ---- the mark a kiln.items move leaves for the hook ----
namespace {
thread_local bool t_by_mod = false;
thread_local bool t_silent = false;
thread_local bool t_canceled = false;
thread_local bool t_dry_run = false;
thread_local bool t_for_player = false;
}  // namespace

bool xfer_for_player() { return !t_by_mod || t_for_player; }

void xfer_mod_begin(bool silent, bool dry_run, bool for_player) {
    t_for_player = for_player;
    t_by_mod = true;
    t_silent = silent;
    t_canceled = false;
    t_dry_run = dry_run;
}

bool xfer_mod_end() {
    const bool c = t_canceled;
    t_by_mod = t_silent = t_canceled = t_dry_run = t_for_player = false;
    return c;
}

namespace {

namespace gf = kiln::gate::functions;

constexpr uint32_t kMaxPerKind = 256;
constexpr size_t kMaxReports = 256;

// Shared by every registry snapshot containing the callback. A lease cannot start after stop(), and an external
// cancellation waits for every lease that started before it. Reentrant cancellation only invalidates: waiting from
// inside a callback could deadlock itself or another callback that is waiting on it.
struct CallbackLife {
    static constexpr uint64_t Stopped = 1ull << 63;
    std::atomic<uint64_t> state{0};
    bool enter() {
        auto n = state.load(std::memory_order_acquire);
        while (!(n & Stopped))
            if (state.compare_exchange_weak(n, n + 1, std::memory_order_acq_rel)) return true;
        return false;
    }
    void leave() {
        state.fetch_sub(1, std::memory_order_release);
        state.notify_all();
    }
    void stop() { state.fetch_or(Stopped, std::memory_order_acq_rel); }
    bool idle() const { return (state.load(std::memory_order_acquire) & ~Stopped) == 0; }
    void drain() {
        auto n = state.load(std::memory_order_acquire);
        while (n & ~Stopped) {
            state.wait(n, std::memory_order_acquire);
            n = state.load(std::memory_order_acquire);
        }
    }
};
thread_local uint32_t t_callback_depth = 0;

struct RuleRec {
    uint64_t handle;
    KilnOwner owner;
    KilnItemsTransferRule r;
};
struct HandlerRec {
    uint64_t handle;
    KilnOwner owner;
    KilnItemsTransferFn fn;
    void* user;
    std::shared_ptr<CallbackLife> life;
};
struct ReporterRec {
    uint64_t handle;
    KilnOwner owner;
    KilnItemsTransferReportFn fn;
    void* user;
    std::shared_ptr<CallbackLife> life;
};
struct Registry {
    std::vector<RuleRec> rules;
    std::vector<RuleView> views;  // the rules, as the logic module reads them
    std::vector<HandlerRec> handlers;
    std::vector<ReporterRec> reporters;
};

std::mutex g_mu;  // writers (registrations); the hooks only read the snapshot
struct RetiredCallback { uint64_t handle; KilnOwner owner; std::shared_ptr<CallbackLife> life; };
std::vector<RetiredCallback> g_retired;  // g_mu: cancellation also drains callbacks another thread already removed

void prune_retired() {  // g_mu held; stopped callbacks can never become active again
    std::erase_if(g_retired, [](const auto& r) { return r.life->idle(); });
}
void finish_retirement(const std::vector<std::shared_ptr<CallbackLife>>& lives) {
    if (t_callback_depth != 0 || lives.empty()) return;
    for (const auto& life : lives) life->drain();
    std::lock_guard lock(g_mu);
    prune_retired();
}
std::atomic<std::shared_ptr<const Registry>> g_reg{std::make_shared<const Registry>()};
std::atomic<uint32_t> g_active{0};  // rules + handlers + reporters: 0 = the hooks pass straight through
std::atomic<bool> g_amounts{false};
std::atomic<uint64_t> g_next{1ull << 40};
std::atomic<uint64_t> g_seen{0}, g_canceled{0};
std::atomic<uint64_t> g_step{0};
std::atomic<bool> g_installed{false};
bool g_install_failed = false;  // g_mu
std::atomic<bool> g_broken{false};  // a server-world transaction did not match what the hook expects: pass through
char g_detail[160] = "";         // g_mu
TxWhy g_broken_tx;               // g_mu: the check that failed (set once, with g_broken): the status detail (broken_detail)
std::atomic<uint64_t> g_other_world{0};  // calls of another world (a hosting client's prediction) passed through

// The game's sort (EMBER #1): its three mid-function taps, all in or none (g_sort_on), installed with the transfer hooks.
std::atomic<bool> g_sort_on{false};
bool g_sort_failed = false;       // g_mu
char g_sort_detail[120] = "";     // g_mu
std::atomic<bool> g_sort_warned{false};
std::atomic<uint64_t> g_sorts_kept{0};  // sorts that kept a stack in place

std::deque<KilnItemsTransferReport> g_reports;  // g_mu
std::atomic<uint32_t> g_reporters{0};

std::shared_ptr<const Registry> snapshot() { return g_reg.load(); }

void rebuild(std::shared_ptr<Registry> r) {  // g_mu held
    r->views.clear();
    for (const RuleRec& x : r->rules)
        r->views.push_back(RuleView{x.r.type, x.r.kinds, x.r.entity, x.r.item, x.r.slot});
    g_active.store(static_cast<uint32_t>(r->rules.size() + r->handlers.size() + r->reporters.size()), std::memory_order_release);
    g_reporters.store(static_cast<uint32_t>(r->reporters.size()), std::memory_order_release);
    g_amounts.store(std::any_of(r->rules.begin(), r->rules.end(), [](const RuleRec& rec) {
        return rec.r.type == KILN_TRANSFER_KEEP_AMOUNT;
    }), std::memory_order_release);
    g_reg.store(std::shared_ptr<const Registry>(std::move(r)));
}

// ---- what one hooked call knows ----
struct Hidden {
    uint8_t* stack[kMaxKeeps];
    uint32_t count[kMaxKeeps];
    uint32_t n = 0;
};

struct Call {
    void* tx = nullptr;
    Access a;
    uint32_t kind = 0, from = 0, to = 0, player = 0, flags = 0;
    PageSet from_pages;
    Verdict verdict;
    const Registry* rules = nullptr;  // snapshot pinned for the duration of around()
    uint32_t extra_moved = 0;
    Hidden hidden;
};

// ---- guarded game access (plain data in, plain data out) ----
// What the transaction is: the server world's (Ok, then the call is read), another world's, or a layout the hooks do
// not know (the failed check).
__declspec(noinline) bool prepare_guarded(Call* c, TxWhy* why) {
    __try {
        if (!access_from_tx(c->tx, &c->a, why)) return false;
        bool init = false;
        if (!read_pages(c->a, c->from, &c->from_pages, &init)) c->from_pages.n = 0;
        PlayerGuard gf, gt;
        player_guard(c->a, c->from, &gf);
        player_guard(c->a, c->to, &gt);
        c->player = gf.is_player ? c->from : gt.is_player ? c->to : 0;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        why->check = TxCheck::Fault;
        return false;
    }
}
TxWhy prepare(Call* c) { TxWhy why; prepare_guarded(c, &why); return why; }

// A server-world transaction that does not check out: the hooks pass through from now on (until a restart), the status
// says why, and Items.Transfers.Available follows (kiln.items' status: transfer_hooks 0).
void break_hooks(const TxWhy& why) {
    if (g_broken.load(std::memory_order_acquire)) return;
    char text[120];
    tx_why_text(why, kAccNames, A_COUNT, text, sizeof text);
    {
        std::lock_guard lock(g_mu);
        if (g_broken.load(std::memory_order_relaxed)) return;
        g_broken_tx = why;
        g_broken.store(true, std::memory_order_release);
    }
    items_log(KILN_LOG_WARN, "transfer hooks: the game's transaction does not match the layout kiln.items knows (%s); quick stack "
              "and move all pass straight through until a restart, and the transfer rules are off (Items.Transfers.Available "
              "is false)", text);
}

// Items the source lost since prepare() read it (handlers' own moves and the game's transfer together): the game's own
// result is not an item count for every function (move all reports something else).
uint32_t lost_items(Call* c) {
    __try {
        PageSet after;
        bool init = false;
        if (!read_pages(c->a, c->from, &after, &init) || after.n != c->from_pages.n) return 0;
        uint64_t before = 0, now = 0;
        for (uint32_t i = 0; i < after.n; ++i)
            for (uint32_t k = 0; k < kSlotsPerPage; ++k) {
                before += is_empty(c->from_pages.p[i].s[k]) ? 0 : c->from_pages.p[i].s[k].count;
                now += is_empty(after.p[i].s[k]) ? 0 : after.p[i].s[k].count;
            }
        return before > now ? static_cast<uint32_t>(before - now) : 0;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return 0;
    }
}

uint8_t* live_stack_ptr(const Access& a, uint64_t slot) {
    if ((slot >> 40) != 0 || KILN_SLOT_INDEX(slot) > 7) return nullptr;
    PtrSize ps{};
    const auto r = gf::world::readOther::call(items_owner(), &ps, a.storage, a.acc[A_INVENTORY], KILN_SLOT_INVENTORY(slot));
    if (!r.ok() || !ps.ptr || ps.size < kInventorySize) return nullptr;
    return static_cast<uint8_t*>(ps.ptr) + 12 * KILN_SLOT_INDEX(slot);
}

bool source_slot(const Call& c, uint64_t slot) {
    if ((slot >> 40) != 0 || KILN_SLOT_INDEX(slot) >= kSlotsPerPage) return false;
    for (uint32_t p = 0; p < c.from_pages.n; ++p)
        if (c.from_pages.p[p].entity == KILN_SLOT_INVENTORY(slot)) return true;
    return false;
}

bool has_item(const PageSet& pages, uint32_t item);

// Every stack the container does not take is kept back, worn things and action bars too (the game never sends those). Told
// are only the stacks the game would have moved. A source or container that cannot be read is left to the game: its slot
// transfer asks for each stack again.
uint32_t keep_unwanted(Call& c, const containers::Filter& takes, uint32_t* kinds) {
    PageSet there;
    bool init = false;
    const bool known = c.kind != KILN_TRANSFER_QUICK_STACK || read_pages(c.a, c.to, &there, &init);
    PlayerGuard player;
    player_guard(c.a, c.from, &player);
    return containers::keep_refused(
        takes, c.from_pages.p, c.from_pages.n,
        [&](size_t p) {
            const uint32_t page = c.from_pages.p[p].entity;
            return c.from_pages.cat[p] == kLinkGeneric && page != player.actionbar[0] && page != player.actionbar[1];
        },
        [&](uint32_t item) { return c.kind != KILN_TRANSFER_QUICK_STACK || (known && has_item(there, item)); }, &c.verdict, kinds);
}

uint32_t kept_amount(const Registry& rules, uint32_t source, uint32_t item, uint32_t kind) {
    uint32_t keep = 0;
    for (const auto& rec : rules.rules) {
        const auto& r = rec.r;
        if (r.type == KILN_TRANSFER_KEEP_AMOUNT && (!r.entity || r.entity == source) && r.item == item &&
            (!r.kinds || (r.kinds & kind)))
            keep = std::max(keep, r.reserved);
    }
    return keep;
}

// A partial stack must never enter the game's undo log with a reduced count. Keep it whole through the existing
// keep-slot path, then move just the excess through the game's slot transfer in the same transaction.
struct Surplus {
    Stack stack;
    uint32_t move;
};
void reserve_amounts(Call& c, std::vector<Surplus>& parts) {
    if (!c.rules) return;
    PageSet pages;
    bool init = false;
    if (!read_pages(c.a, c.from, &pages, &init) || !init) {
        c.verdict.deny = true;
        return;
    }
    PlayerGuard player;
    player_guard(c.a, c.from, &player);
    std::vector<uint32_t> seen;
    for (const auto& rec : c.rules->rules) {
        const auto& r = rec.r;
        if (r.type != KILN_TRANSFER_KEEP_AMOUNT || (r.entity && r.entity != c.from) ||
            (r.kinds && !(r.kinds & c.kind)) || std::find(seen.begin(), seen.end(), r.item) != seen.end()) continue;
        seen.push_back(r.item);
        uint32_t need = kept_amount(*c.rules, c.from, r.item, c.kind);
        // A locked slot already counts towards the amount. Never use equipment or an action bar to satisfy it.
        for (int pass = 0; pass < 2 && need; ++pass) {
            for (uint32_t p = 0; p < pages.n && need; ++p) {
                const Page& page = pages.p[p];
                if (pages.cat[p] != kLinkGeneric || page.entity == player.actionbar[0] || page.entity == player.actionbar[1])
                    continue;
                for (const Stack& s : page.s) {
                    if (!need || s.item != r.item || is_empty(s)) continue;
                    const bool locked = slot_kept(c.verdict.keep, c.verdict.keep_count, s.slot);
                    if (locked != (pass == 0)) continue;
                    if (!locked) {
                        if (c.verdict.keep_count >= kMaxKeeps) {
                            c.verdict.deny = true;
                            return;
                        }
                        keep_slot(&c.verdict, s.slot);
                        if (s.count > need && !pide_of(s)) parts.push_back({s, s.count - need});
                    }
                    need -= std::min(need, s.count);
                }
            }
        }
    }
}

bool has_item(const PageSet& pages, uint32_t item) {
    for (uint32_t p = 0; p < pages.n; ++p)
        for (const auto& s : pages.p[p].s)
            if (s.item == item && !is_empty(s)) return true;
    return false;
}

void move_surplus(Call& c, const Surplus& part, Result12& result) {
    PageSet pages;
    bool init = false;
    if (!read_pages(c.a, c.from, &pages, &init) || !init) return;
    const auto& s = part.stack;
    bool same = false;
    for (uint32_t p = 0; p < pages.n; ++p)
        for (const auto& now : pages.p[p].s)
            if (now.slot == s.slot && now.item == s.item && now.count == s.count && now.pide == s.pide) same = true;
    if (!same || (c.kind == KILN_TRANSFER_QUICK_STACK &&
                  (!read_pages(c.a, c.to, &pages, &init) || !init || !has_item(pages, s.item)))) return;
    MoveOutcome mo;
    c.extra_moved += move_stack_in(c.a, c.tx, c.from, s.slot, c.to, part.move, 0, false, false, &mo);
    // A failure after a take must reach the transaction owner, which rolls the entire transaction back.
    if (mo.error || mo.status == KILN_ITEMS_UNAVAILABLE) result.error = mo.error ? static_cast<uint8_t>(mo.error) : 1;
}

void hide(Call* c) {
    c->hidden.n = 0;
    for (uint32_t i = 0; i < c->verdict.keep_count && c->hidden.n < kMaxKeeps; ++i) {
        if (!source_slot(*c, c->verdict.keep[i])) {
            if (c->rules) c->verdict.deny = true;
            continue;
        }
        uint8_t* st = live_stack_ptr(c->a, c->verdict.keep[i]);
        if (!st) {
            if (c->rules) c->verdict.deny = true;
            continue;
        }
        uint32_t cnt;
        std::memcpy(&cnt, st + 4, 4);
        if (cnt == 0) continue;
        const uint32_t zero = 0;
        std::memcpy(st + 4, &zero, 4);
        // A failed write changed nothing: only successfully hidden stacks need restoring.
        c->hidden.stack[c->hidden.n] = st;
        c->hidden.count[c->hidden.n++] = cnt;
    }
}

void restore(Call* c) {
    for (uint32_t i = 0; i < c->hidden.n; ++i) std::memcpy(c->hidden.stack[i] + 4, &c->hidden.count[i], 4);
    c->hidden.n = 0;
}

using Vanilla = Result12* (*)(void*);

// The game's call with the kept stacks hidden; they come back even when the game's code faults.
Result12* call_hidden(Call* c, Vanilla vanilla, void* arg, Result12* out = nullptr) {
    Result12* r = nullptr;
    __try {
        __try {
            hide(c);
        } __except (EXCEPTION_EXECUTE_HANDLER) {
            // hide can fault after it already zeroed earlier stacks. Put those back before passing through.
            restore(c);
            if (c->rules) c->verdict.deny = true;
        }
        if (c->verdict.deny && out) {
            *out = {};
            r = out;
        } else r = vanilla(arg);
    } __finally {
        restore(c);
    }
    return r;
}

// ---- what a handler may call ----
Call* as_call(KilnItemsTransferCtx* ctx) { return reinterpret_cast<Call*>(ctx); }

uint32_t KILN_CALL host_read(KilnItemsTransferCtx* ctx, KilnEntity entity, KilnItemsSlot* out, uint32_t capacity) {
    Call* c = as_call(ctx);
    if (!c || !out || !capacity) return 0;
    return read_slots(c->a, entity, out, capacity);
}
void KILN_CALL host_keep(KilnItemsTransferCtx* ctx, KilnSlotId slot) {
    if (Call* c = as_call(ctx); c && source_slot(*c, slot)) keep_slot(&c->verdict, slot);
}
void KILN_CALL host_cancel(KilnItemsTransferCtx* ctx) {
    if (Call* c = as_call(ctx)) c->verdict.deny = true;
}
uint32_t KILN_CALL host_move(KilnItemsTransferCtx* ctx, KilnSlotId slot, KilnEntity to, uint32_t count) {
    Call* c = as_call(ctx);
    if (!c || to == 0) return 0;
    MoveOutcome mo;
    const uint32_t moved = move_stack_in(c->a, c->tx, c->from, slot, to, count, 0, false, false, &mo, c->kind);
    c->extra_moved += moved;
    return moved;
}
uint32_t KILN_CALL host_name(KilnItemsTransferCtx* ctx, KilnEntity entity, char* buf, uint32_t capacity) {
    Call* c = as_call(ctx);
    if (!c || !buf || !capacity) return 0;
    const uintptr_t world = reinterpret_cast<uintptr_t>(c->a.storage) - static_cast<uintptr_t>(E.world_storage);
    uint32_t len = 0;
    const KilnResult rc = name_of(world, entity, buf, capacity, &len);
    return (rc == KILN_OK || rc == KILN_ERR_BUFFER_TOO_SMALL) ? len : 0;
}

const KilnItemsTransferHost g_host = {sizeof(KilnItemsTransferHost), &host_read, &host_keep, &host_cancel, &host_move,
                                      &host_name};

std::atomic<bool> g_handler_fault_warned{false};

bool call_reporter(const ReporterRec& l, const KilnItemsTransferReport* r, unsigned long* code) {
    __try {
        l.fn(r, l.user);
        return true;
    } __except (*code = GetExceptionCode(), EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool call_handler(const HandlerRec& h, const KilnItemsTransferEvent* ev, unsigned long* code) {
    __try {
        h.fn(ev, &g_host, h.user);
        return true;
    } __except (*code = GetExceptionCode(), EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

// ---- the hook proper ----
// Only move all advances when a refused stack doesn't change. Quick stack would select it again (items.md 33).
template <class Event>
void call_whole(Event* ev, bool move_all) {
    const auto previous = containers::t_whole;
    containers::t_whole = move_all;
    __try {
        ev->call_original();
    } __finally {
        containers::t_whole = previous;
    }
}
Result12* vanilla_qs_ev(void* p) {
    auto* ev = static_cast<gf::items::quickStack::OverrideEvent*>(p);
    call_whole(ev, false);
    return static_cast<Result12*>(ev->result());
}
Result12* vanilla_ma_ev(void* p) {
    auto* ev = static_cast<gf::items::moveAll::OverrideEvent*>(p);
    call_whole(ev, true);
    return static_cast<Result12*>(ev->result());
}

void queue_report(const Call& c, uint32_t flags, uint32_t moved) {
    KilnItemsTransferReport r{};
    r.size = sizeof r;
    r.kind = c.kind;
    r.from = c.from;
    r.to = c.to;
    r.player = c.player;
    r.flags = flags;
    r.moved = moved;
    r.kept = c.verdict.keep_count;
    r.step = g_step.load(std::memory_order_relaxed);
    std::lock_guard lock(g_mu);
    if (g_reports.size() >= kMaxReports) g_reports.pop_front();
    g_reports.push_back(r);
}

Result12* around(uint32_t kind, void* tx, uint32_t from, uint32_t to, Vanilla vanilla, void* arg, Result12* out) {
    g_seen.fetch_add(1, std::memory_order_relaxed);
    if (g_broken.load(std::memory_order_relaxed)) return vanilla(arg);
    const bool by_mod = t_by_mod;
    const bool report = !(by_mod && t_dry_run);
    if (by_mod && t_silent) return vanilla(arg);
    const auto reg = snapshot();
    const bool plain = !reg || (reg->rules.empty() && reg->handlers.empty() && reg->reporters.empty());
    // a container that takes only some items (containers.cpp): a player's transfer into it keeps the rest back
    const auto filters = containers::active() && xfer_for_player() ? containers::snapshot() : nullptr;
    if (plain && !filters) return vanilla(arg);

    Call c;
    c.tx = tx;
    c.kind = kind;
    c.from = from;
    c.to = to;
    c.flags = by_mod ? (KILN_TRANSFER_BY_MOD | (t_dry_run ? KILN_TRANSFER_DRY_RUN : 0u)) : 0u;
    switch (const TxWhy why = prepare(&c); tx_action(why.check)) {
        case TxAction::Run:
            break;
        case TxAction::PassThrough:  // a hosting client's own copy of the transfer: the server world's is the real one
            g_other_world.fetch_add(1, std::memory_order_relaxed);
            return vanilla(arg);
        case TxAction::Broken:
            break_hooks(why);
            return vanilla(arg);
    }
    const containers::Filter* takes = filters ? containers::filter_of(*filters, c.a, to) : nullptr;
    if (plain && !takes) return vanilla(arg);
    apply_rules(reg->views.data(), reg->views.size(), kind, from, to, c.from_pages.p, c.from_pages.n, &c.verdict);
    if (std::any_of(reg->rules.begin(), reg->rules.end(), [&](const RuleRec& rr) {
            const auto& r = rr.r;
            return r.type == KILN_TRANSFER_KEEP_AMOUNT && (!r.entity || r.entity == from) && (!r.kinds || (r.kinds & kind));
        })) c.rules = reg.get();
    for (const HandlerRec& h : reg->handlers) {
        if (!h.life->enter()) continue;
        KilnItemsTransferEvent ev{};
        ev.size = sizeof ev;
        ev.kind = kind;
        ev.from = from;
        ev.to = to;
        ev.player = c.player;
        ev.flags = c.flags;
        ev.ctx = reinterpret_cast<KilnItemsTransferCtx*>(&c);
        unsigned long code = 0;
        ++t_callback_depth;
        const bool ok = call_handler(h, &ev, &code);
        --t_callback_depth;
        h.life->leave();
        if (!ok && !g_handler_fault_warned.exchange(true))
            items_log(KILN_LOG_ERROR, "a transfer handler (owner %llu) faulted (0x%08lx); it is skipped for this transfer",
                      static_cast<unsigned long long>(h.owner), code);
    }
    uint32_t moved = 0;
    uint32_t flags = c.flags;
    std::vector<Surplus> parts;
    uint32_t refused = 0, refused_kinds = 0;
    if (!c.verdict.deny && takes) refused = keep_unwanted(c, *takes, &refused_kinds);
    if (!c.verdict.deny) reserve_amounts(c, parts);
    if (c.verdict.deny) {
        g_canceled.fetch_add(1, std::memory_order_relaxed);
        if (by_mod) t_canceled = true;
        flags |= KILN_TRANSFER_CANCELED;
        std::memset(out, 0, sizeof(Result12));  // ok, nothing moved by the game
        out->value = c.extra_moved;
        moved = lost_items(&c);
    } else {
        Result12* r = call_hidden(&c, vanilla, arg, out);
        if (c.verdict.deny) {
            flags |= KILN_TRANSFER_CANCELED;
            if (by_mod) t_canceled = true;
            parts.clear();
        }
        for (const auto& part : parts)
            if (r && !r->error) move_surplus(c, part, *r);
        if (r && r->error == 0) {
            r->value += c.extra_moved;
            moved = reg->reporters.empty() ? r->value : lost_items(&c);
            if (refused && !by_mod) containers::note(to, containers::acting_player(tx), refused, refused_kinds);
        }
        out = r;
    }
    if (report && !reg->reporters.empty()) queue_report(c, flags, moved);
    return out;
}

bool idle() { return g_active.load(std::memory_order_acquire) == 0 && !containers::active(); }

void on_quick_stack(gf::items::quickStack::OverrideEvent& ev) {
    if (idle()) {
        ev.call_original();
        return;
    }
    auto* out = static_cast<Result12*>(ev.resultOut);
    Result12* r = around(KILN_TRANSFER_QUICK_STACK, ev.tx, ev.fromEntity, ev.toEntity, &vanilla_qs_ev, &ev, out);
    ev.set_result(r);
}

void on_move_all(gf::items::moveAll::OverrideEvent& ev) {
    if (idle()) {
        ev.call_original();
        return;
    }
    auto* out = static_cast<Result12*>(ev.resultOut);
    Result12* r = around(KILN_TRANSFER_MOVE_ALL, ev.tx, ev.fromEntity, ev.toEntity, &vanilla_ma_ev, &ev, out);
    ev.set_result(r);
}

// ---- the game's sort (EMBER #1): kept stacks stay in their slots ----
// The sort handler (gameplay/InventorySort; docs/re/items.md section 13) takes every stack off the inventory's Generic
// pages, orders and merges them and puts them back one after another: stack i into page i / 8, slot i % 8 of the pages it
// took from. Its own transaction lives in its frame (rbp + items/sort.tx), its page array too (rbp + items/sort.pages:
// {Page** data, u64 count}). Three mid hooks on the game's worker thread:
//  - items/SortTxReady, after the transaction's init: the sorted inventory (PlayerInput's SortInventoryAction target)
//    and the slots the keep rules hold (xfer_logic.h sort_keeps). Another world's sort (a hosting client's prediction)
//    is left alone;
//  - items/SortTake, at each slot's take (ebx the page entity, dil the index): a kept slot's take is skipped
//    (rip = items/SortTakeNext, the branch a failed take takes), so its stack stays;
//  - items/SortPut, after the put's slot id is made (rax): the r15-th stack goes to the r15-th slot that is not kept.
// Nothing else changes: the game's ordering, merging, selection tracking and commit run as they are. No event, report or
// handler call (they stay quick stack and move all).
struct SortCall {
    bool armed = false;
    uint32_t inventory = 0;
    uint32_t skipped_n = 0;
    uint64_t skipped[kMaxKeeps];  // the kept slots whose take was skipped, in the game's order
    Verdict keep;                 // the slots the rules keep
    PageSet pages;                // the sorted inventory's pages (Kiln's read, for the rules)
};
// One per thread that ever sorted with a keep rule (about 14 KB, so not in every game thread's TLS); never freed.
thread_local SortCall* t_sort = nullptr;

enum class SortRead { Ok, OtherWorld, Failed };
// The sorted inventory and its pages, from the sort's transaction (no Fuel accessor: access_from_tx_reads) and its
// program context (r14). Plain data only: SEH-guarded.
SortRead sort_read(uintptr_t rbp, uintptr_t ctx, SortCall* s, TxWhy* why) {
    __try {
        Access a;
        void* tx = reinterpret_cast<uint8_t*>(rbp) + E.sort_tx;
        if (!access_from_tx_reads(tx, &a, why)) return why->check == TxCheck::OtherWorld ? SortRead::OtherWorld : SortRead::Failed;
        const auto* input = *reinterpret_cast<const uint8_t* const*>(reinterpret_cast<const uint8_t*>(ctx) + E.sort_input);
        if (!input) return why->check = TxCheck::NoContext, SortRead::Failed;
        std::memcpy(&s->inventory, input + E.sort_target, 4);
        bool init = false;
        if (!s->inventory || !read_pages(a, s->inventory, &s->pages, &init)) return why->check = TxCheck::Fault, SortRead::Failed;
        return SortRead::Ok;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        why->check = TxCheck::Fault;
        return SortRead::Failed;
    }
}

bool any_sort_keep(const Registry& reg) {
    for (const RuleView& v : reg.views)
        if ((v.type == KILN_TRANSFER_KEEP_SLOT || v.type == KILN_TRANSFER_KEEP_ITEM) && kinds_cover_sort(v.kinds)) return true;
    return false;
}

void sort_ready_mid(const gf::gameplay::inventorySort::tap_sortTxReady::Event& ev) {
    if (SortCall* last = t_sort) last->armed = false, last->skipped_n = 0;
    if (!g_sort_on.load(std::memory_order_acquire) || g_broken.load(std::memory_order_relaxed)) return;
    const auto reg = snapshot();
    if (!reg || !any_sort_keep(*reg)) return;
    if (!t_sort) t_sort = new (std::nothrow) SortCall();
    if (!t_sort) return;
    SortCall& s = *t_sort;
    TxWhy why;
    switch (sort_read(reinterpret_cast<uintptr_t>(ev.frameBase), reinterpret_cast<uintptr_t>(ev.programCtx), &s, &why)) {
        case SortRead::OtherWorld: return;
        case SortRead::Failed:
            if (!g_sort_warned.exchange(true)) {
                char text[120];
                tx_why_text(why, kAccNames, A_COUNT, text, sizeof text);
                items_log(KILN_LOG_WARN, "transfer hooks: a sort's transaction did not check out (%s): this sort ignores the keep "
                          "rules (said once)", text);
            }
            return;
        case SortRead::Ok:
            break;
    }
    s.keep.deny = false;
    s.keep.keep_count = 0;
    sort_keeps(reg->views.data(), reg->views.size(), s.inventory, s.pages.p, s.pages.n, &s.keep);
    s.armed = s.keep.keep_count > 0;
}

void sort_take_mid(gf::gameplay::inventorySort::tap_sortTake::ModifyEvent& ev) {
    if (!t_sort || !t_sort->armed) return;
    SortCall& s = *t_sort;
    const uint64_t slot = KILN_SLOT_ID(ev.pageEntity, ev.slotIndex);
    if (!slot_kept(s.keep.keep, s.keep.keep_count, slot) || s.skipped_n >= kMaxKeeps) return;
    s.skipped[s.skipped_n++] = slot;
    ev.nextIp = E.sort_take_next;  // the take is skipped: the stack stays, and the game goes on with the next slot
}

// The page entities of the sort's page array (plain data: SEH-guarded); 0 pages when it cannot be read.
uint32_t sort_page_ids(uintptr_t rbp, uint32_t* out, uint32_t cap) {
    __try {
        const auto* arr = reinterpret_cast<const uint8_t*>(rbp) + E.sort_pages;
        const auto* const* data = *reinterpret_cast<const uint32_t* const* const*>(arr);
        const uint64_t count = *reinterpret_cast<const uint64_t*>(arr + 8);
        if (!data || count > cap) return 0;
        for (uint64_t i = 0; i < count; ++i) out[i] = *data[i];
        return static_cast<uint32_t>(count);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return 0;
    }
}

void sort_put_mid(gf::gameplay::inventorySort::tap_sortPut::ModifyEvent& ev) {
    if (!t_sort || !t_sort->armed || t_sort->skipped_n == 0) return;
    SortCall& s = *t_sort;
    uint32_t pages[KILN_ITEMS_MAX_INVENTORIES];
    const uint32_t n = sort_page_ids(reinterpret_cast<uintptr_t>(ev.frameBase), pages, KILN_ITEMS_MAX_INVENTORIES);
    // none (an unreadable array, or every slot kept): the game's own slot, a kept one; its put fails and the game rolls
    // the whole sort back, so nothing is sorted over a kept stack
    const uint64_t slot = n ? sort_put_slot(pages, n, s.skipped, s.skipped_n, ev.stackIndex) : 0;
    if (!slot) return;
    ev.targetSlot = slot;
    if (ev.stackIndex == 0) g_sorts_kept.fetch_add(1, std::memory_order_relaxed);
}

// g_mu held, after the transfer hooks went in: the sort's three taps, last the one that arms them, so the other two never
// see an armed sort before all three are in. A failure takes back what went in; the transfer hooks are not affected.
void install_sort_locked() {
    if (g_sort_on.load() || g_sort_failed) return;
    if (!E.sort_ok) {
        g_sort_failed = true;
        std::snprintf(g_sort_detail, sizeof g_sort_detail, "the sort's hook points (items.transfer.sort) are not available on this build");
        items_log(KILN_LOG_INFO, "transfer hooks: a sort ignores the keep rules on this build (items.transfer.sort is off)");
        return;
    }
    auto sub_put = gf::gameplay::inventorySort::tap_sortPut::modify(items_owner(), &sort_put_mid, 0, 0, "items/SortPut");
    auto sub_take = sub_put ? gf::gameplay::inventorySort::tap_sortTake::modify(items_owner(), &sort_take_mid, 0, 0, "items/SortTake")
                            : gf::Subscription{};
    auto sub_ready = sub_take ? gf::gameplay::inventorySort::tap_sortTxReady::observe(items_owner(), &sort_ready_mid, 0, 0, "items/SortTxReady")
                              : gf::Subscription{};
    if (!sub_put || !sub_take || !sub_ready) {
        const KilnResult err = !sub_put ? sub_put.status() : !sub_take ? sub_take.status() : sub_ready.status();
        sub_ready.reset();
        sub_take.reset();
        sub_put.reset();
        g_sort_failed = true;
        std::snprintf(g_sort_detail, sizeof g_sort_detail, "hooking the game's sort failed (status %d)", static_cast<int>(err));
        items_log(KILN_LOG_WARN, "transfer hooks: hooking the game's sort failed (status %d); a sort ignores the keep rules, quick stack and "
                  "move all keep them", static_cast<int>(err));
        return;
    }
    sub_put.detach();
    sub_take.detach();
    sub_ready.detach();
    g_sort_on.store(true, std::memory_order_release);
    items_log(KILN_LOG_INFO, "transfer hooks: the game's sort keeps the stacks of keep rules in place (items/SortTxReady %p, SortTake %p, "
              "SortPut %p)", reinterpret_cast<void*>(gf::gameplay::inventorySort::tap_sortTxReady::address()),
              reinterpret_cast<void*>(gf::gameplay::inventorySort::tap_sortTake::address()),
              reinterpret_cast<void*>(gf::gameplay::inventorySort::tap_sortPut::address()));
}

// The first registration subscribes quick stack and move all through kiln.gate.functions (g_mu held).
bool install_locked() {
    if (g_installed.load()) return true;
    if (g_install_failed) return false;
    if (!E.transfer_ok) {
        g_install_failed = true;
        std::snprintf(g_detail, sizeof g_detail, "the quick-stack / move-all hook points are not available on this build");
        return false;
    }
    // Subscriptions are live as soon as registered, and both handlers pass straight through while g_active is zero, so
    // a half-installed pair is safe: if the second fails, the first stays detached (never torn down mid-call).
    auto sub_qs = gf::items::quickStack::override_fn(items_owner(), &on_quick_stack, 0, 0, "items/QuickStack");
    auto sub_ma = gf::items::moveAll::override_fn(items_owner(), &on_move_all, 0, 0, "items/MoveAll");
    if (!sub_qs || !sub_ma) {
        // kept on purpose: a half-installed pair is never taken apart
        sub_qs.detach();
        sub_ma.detach();
        g_install_failed = true;
        std::snprintf(g_detail, sizeof g_detail, "hooking quick stack / move all failed");
        items_log(KILN_LOG_ERROR, "transfer hooks: hooking the game's quick stack / move all failed; transfer rules, handlers and "
                  "reports are off");
        return false;
    }
    sub_qs.detach();
    sub_ma.detach();
    g_installed.store(true);
    items_log(KILN_LOG_INFO, "transfer hooks: quick stack %p and move all %p hooked (via kiln.gate.functions; never removed)",
              reinterpret_cast<void*>(gf::items::quickStack::address()),
              reinterpret_cast<void*>(gf::items::moveAll::address()));
    install_sort_locked();
    return true;
}

bool rule_ok(const KilnItemsTransferRule* r) {
    if (!r || r->size < sizeof(KilnItemsTransferRule) || (r->reserved != 0) != (r->type == KILN_TRANSFER_KEEP_AMOUNT)) return false;
    if (r->kinds & ~static_cast<uint32_t>(KILN_TRANSFER_ANY | KILN_TRANSFER_SORT)) return false;
    switch (r->type) {
        case KILN_TRANSFER_KEEP_SLOT:
            return r->slot != 0 && (r->slot >> 40) == 0 && KILN_SLOT_INDEX(r->slot) <= 7 && KILN_SLOT_INVENTORY(r->slot) != 0;
        case KILN_TRANSFER_KEEP_ITEM:
            return r->item != 0;
        case KILN_TRANSFER_KEEP_AMOUNT:
            return r->item != 0 && !r->slot && r->kinds != KILN_TRANSFER_SORT;
        case KILN_TRANSFER_DENY:  // a sort moves nothing in or out: a deny of the sort alone denies nothing
            return r->entity != 0 && r->kinds != KILN_TRANSFER_SORT;
        default:
            return false;
    }
}

}  // namespace

// Lab switch: KILN_ITEMS_HOOKS=early installs the hooks at load, before another loader's hook (kiln-shroudlink starts
// later), so a lab can run the hook chain in both orders. Normally the first registration installs them.
void xfer_init() {
    char v[16] = "";
    if (GetEnvironmentVariableA("KILN_ITEMS_HOOKS", v, sizeof v) == 0 || std::strcmp(v, "early") != 0) return;
    std::lock_guard lock(g_mu);
    if (install_locked()) items_log(KILN_LOG_INFO, "transfer hooks: installed early (KILN_ITEMS_HOOKS=early, a lab switch)");
}

bool xfer_install() {
    std::lock_guard lock(g_mu);
    return !g_broken.load() && install_locked();
}

void xfer_set_step(uint64_t step) { g_step.store(step, std::memory_order_relaxed); }

uint32_t KILN_CALL xfer_kept_amount(KilnEntity source, KilnItemId item, uint32_t kind) {
    if (!g_amounts.load(std::memory_order_acquire)) return 0;
    return kept_amount(*snapshot(), source, item, kind ? kind : KILN_TRANSFER_ANY);
}

bool xfer_slot_protected(KilnEntity source, KilnItemId item, KilnSlotId slot) {
    if (!g_active.load(std::memory_order_acquire)) return false;
    const auto rules = snapshot();
    for (const auto& r : rules->views) {
        if (r.kinds && !(r.kinds & KILN_TRANSFER_QUICK_STACK)) continue;
        if ((r.type == KILN_TRANSFER_KEEP_SLOT && r.slot == slot) ||
            (r.type == KILN_TRANSFER_KEEP_ITEM && r.item == item && (!r.entity || r.entity == source))) return true;
    }
    return false;
}

KilnResult xfer_add_rule(KilnOwner owner, const KilnItemsTransferRule* rule, uint64_t* handle) {
    if (!rule_ok(rule) || !handle) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lock(g_mu);
    if (kiln::retire::gone(owner)) return KILN_ERR_REVOKED;
    if (!E.transfer_ok || g_broken.load()) return KILN_ERR_UNAVAILABLE;  // broken: the status names the check
    auto cur = snapshot();
    if (cur->rules.size() >= kMaxPerKind) return KILN_ERR_UNAVAILABLE;
    if (!install_locked()) return KILN_ERR_UNAVAILABLE;
    auto next = std::make_shared<Registry>(*cur);
    RuleRec rec{g_next.fetch_add(1), owner, *rule};
    rec.r.size = sizeof(KilnItemsTransferRule);
    next->rules.push_back(rec);
    *handle = rec.handle;
    rebuild(std::move(next));
    return KILN_OK;
}

KilnResult xfer_add_handler(KilnOwner owner, KilnItemsTransferFn fn, void* user, uint64_t* handle) {
    if (!fn || !handle) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lock(g_mu);
    if (kiln::retire::gone(owner)) return KILN_ERR_REVOKED;
    if (!E.transfer_ok || g_broken.load()) return KILN_ERR_UNAVAILABLE;  // broken: the status names the check
    auto cur = snapshot();
    if (cur->handlers.size() >= kMaxPerKind) return KILN_ERR_UNAVAILABLE;
    if (!install_locked()) return KILN_ERR_UNAVAILABLE;
    auto next = std::make_shared<Registry>(*cur);
    prune_retired();
    HandlerRec rec{g_next.fetch_add(1), owner, fn, user, std::make_shared<CallbackLife>()};
    next->handlers.push_back(rec);
    *handle = rec.handle;
    rebuild(std::move(next));
    return KILN_OK;
}

KilnResult xfer_add_reporter(KilnOwner owner, KilnItemsTransferReportFn fn, void* user, uint64_t* handle) {
    if (!fn || !handle) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lock(g_mu);
    if (kiln::retire::gone(owner)) return KILN_ERR_REVOKED;
    if (!E.transfer_ok || g_broken.load()) return KILN_ERR_UNAVAILABLE;  // broken: the status names the check
    auto cur = snapshot();
    if (cur->reporters.size() >= kMaxPerKind) return KILN_ERR_UNAVAILABLE;
    if (!install_locked()) return KILN_ERR_UNAVAILABLE;
    auto next = std::make_shared<Registry>(*cur);
    prune_retired();
    ReporterRec rec{g_next.fetch_add(1), owner, fn, user, std::make_shared<CallbackLife>()};
    next->reporters.push_back(rec);
    *handle = rec.handle;
    rebuild(std::move(next));
    return KILN_OK;
}

KilnResult xfer_end(uint64_t handle) {
    std::vector<std::shared_ptr<CallbackLife>> drain;
    bool found = false;
    {
        std::lock_guard lock(g_mu);
        prune_retired();
        auto next = std::make_shared<Registry>(*snapshot());
        auto drop = [&](auto& v) {
            for (auto it = v.begin(); it != v.end(); ++it)
                if (it->handle == handle) {
                    if constexpr (requires { it->life; }) {
                        it->life->stop();
                        g_retired.push_back({it->handle, it->owner, it->life});
                    }
                    v.erase(it);
                    found = true;
                    return;
                }
        };
        drop(next->rules);
        if (!found) drop(next->handlers);
        if (!found) drop(next->reporters);
        if (found) rebuild(std::move(next));
        // Another thread may already have removed this handle but still be draining its callback.
        for (const auto& r : g_retired) if (r.handle == handle) drain.push_back(r.life);
    }
    finish_retirement(drain);  // never wait while holding the registry mutex
    return found ? KILN_OK : KILN_ERR_NOT_FOUND;
}

void xfer_end_owner(KilnOwner owner, bool wait) {
    std::vector<std::shared_ptr<CallbackLife>> drain;
    {
        std::lock_guard lock(g_mu);
        prune_retired();
        auto next = std::make_shared<Registry>(*snapshot());
        const size_t before = next->rules.size() + next->handlers.size() + next->reporters.size();
        auto gone = [owner](const auto& r) { return r.owner == owner; };
        std::erase_if(next->rules, gone);
        auto retire = [owner](const auto& r) {
            if (r.owner != owner) return false;
            r.life->stop();
            g_retired.push_back({r.handle, r.owner, r.life});
            return true;
        };
        std::erase_if(next->handlers, retire);
        std::erase_if(next->reporters, retire);
        if (next->rules.size() + next->handlers.size() + next->reporters.size() != before) rebuild(std::move(next));
        for (const auto& r : g_retired) if (r.owner == owner) drain.push_back(r.life);
    }
    if (wait) finish_retirement(drain);
}

void xfer_deliver() {
    if (g_reporters.load(std::memory_order_acquire) == 0) {
        std::lock_guard lock(g_mu);
        g_reports.clear();
        return;
    }
    std::deque<KilnItemsTransferReport> out;
    {
        std::lock_guard lock(g_mu);
        if (g_reports.empty()) return;
        out.swap(g_reports);
    }
    const auto reg = snapshot();
    for (const KilnItemsTransferReport& r : out) {
        for (const ReporterRec& l : reg->reporters) {
            if (!l.life->enter()) continue;
            unsigned long code = 0;
            ++t_callback_depth;
            const bool ok = call_reporter(l, &r, &code);
            --t_callback_depth;
            l.life->leave();
            if (!ok)
                items_log(KILN_LOG_ERROR, "a transfer report callback (owner %llu) faulted (0x%08lx); ignored",
                          static_cast<unsigned long long>(l.owner), code);
        }
    }
}

void xfer_status(KilnItemsStatus2* st) {
    const auto reg = snapshot();
    const bool broken = g_broken.load();
    std::lock_guard lock(g_mu);
    // 0 where the rules cannot work: no hook points, a failed install, or a server-world transaction that did not check out
    st->transfer_hooks = E.transfer_ok && !broken && !g_install_failed ? 1 : 0;
    st->hooks_installed = g_installed.load() ? 1 : 0;
    st->rules = static_cast<uint32_t>(reg->rules.size());
    st->handlers = static_cast<uint32_t>(reg->handlers.size());
    st->reporters = static_cast<uint32_t>(reg->reporters.size());
    st->transfers_seen = g_seen.load();
    st->transfers_canceled = g_canceled.load();
    // the sort keeps kept stacks where the sort hooks are (or can be) in, while the transfer hooks run
    if (E.transfer_ok && E.sort_ok && !broken && !g_sort_failed && !g_install_failed) st->reserved |= KILN_ITEMS_HAS_SORT_KEEP;
    if (broken) broken_detail(g_broken_tx, kAccNames, A_COUNT, st->detail, sizeof st->detail);
    else if (g_detail[0]) std::snprintf(st->detail, sizeof st->detail, "%s", g_detail);
    else if (g_sort_failed && E.transfer_ok) std::snprintf(st->detail, sizeof st->detail, "a sort ignores the keep rules: %s", g_sort_detail);
}

}  // namespace kitems

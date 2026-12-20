// SPDX-License-Identifier: MIT
// kiln.item_costs (kiln_item_costs.h) without game memory: the request checks, the wear arithmetic and the receipt table
// (tickets, request ids, settlement, acknowledgement, expiry, closed request ids, and since 0.2.0-dev.32.35 their export and
// import for a world's save). costs.cpp wraps the table in a mutex
// and publishes the service; gear.cpp runs the queued costs inside kiln_items_gear. Host test: tests/costs_test.cpp.
#pragma once
#include <algorithm>
#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <deque>
#include <unordered_map>
#include <unordered_set>
#include <vector>

#include "services/kiln_item_costs.h"

namespace kitems::costs {

constexpr uint32_t kMaxStack = 100000;      // as kiln.items' give/take
constexpr uint32_t kMaxWear = 32767;        // as kiln.toolwear's cost
constexpr uint32_t kMaxHeld = 1024;         // queued + unacknowledged receipts, process-wide
constexpr size_t kMaxClosed = 65536;        // closed request ids remembered (oldest forgotten first)
constexpr uint64_t kExpireMs = 10 * 60 * 1000;  // a settled receipt nobody acknowledges is let go after this (expire)
constexpr uint64_t kNotRunSteps = 250;      // ~10 s at 24.5 Hz without a program update: NOT_RUN

inline bool is_stack(uint32_t kind) { return kind == KILN_COST_STACK_TAKE || kind == KILN_COST_STACK_REFUND; }
inline bool is_gear(uint32_t kind) { return kind == KILN_COST_GEAR_WEAR || kind == KILN_COST_GEAR_RESTORE; }

// A slot id kiln.items accepts: an inventory entity, index 0..7, nothing above bit 39.
inline bool slot_ok(uint64_t slot) {
    return static_cast<uint32_t>(slot) != 0 && ((slot >> 32) & 0xFFu) <= 7 && (slot >> 40) == 0;
}

// The shape of a cost (no world read). nullptr: fine; else why not.
inline const char* check_shape(const KilnSelectedCost& c) {
    if (c.size < sizeof(KilnSelectedCost)) return "the cost's size is smaller than KilnSelectedCost";
    if (c.kind < KILN_COST_STACK_TAKE || c.kind > KILN_COST_GEAR_RESTORE) return "no such cost kind";
    if (c.reserved != 0) return "reserved is not 0";
    if (c.holder == 0) return "no holder";
    if (c.item == 0) return "no item";
    if (c.world_epoch == 0) return "no world (world_epoch 0)";
    if (c.request_lo == 0 && c.request_hi == 0) return "no request id";
    const bool needs_slot = c.kind == KILN_COST_STACK_TAKE || c.kind == KILN_COST_GEAR_WEAR;
    if ((needs_slot || c.slot != 0) && !slot_ok(c.slot)) return "the slot is not an inventory slot id (index 0-7, nothing above bit 39)";
    switch (c.kind) {
        case KILN_COST_STACK_TAKE:
            if (c.amount < 1 || c.amount > kMaxStack) return "a stack take is 1 to 100000 items";
            if (c.expected_count < c.amount) return "the slot's expected count is smaller than the amount";
            if (c.item_entity || c.item_stamp) return "a stack has no item entity or stamp";
            if (c.allow_break) return "allow_break is for gear wear";
            return nullptr;
        case KILN_COST_GEAR_WEAR:
            if (c.amount > kMaxWear) return "a gear wear is 0 to 32767 units";
            if (c.expected_count != 1) return "a gear wear's expected count is 1";
            if (!c.item_entity || !c.item_stamp) return "a gear wear names the item entity and its stamp";
            if (c.allow_break > 1) return "allow_break is 0 or 1";
            return nullptr;
        case KILN_COST_STACK_REFUND:
            if (c.amount < 1 || c.amount > kMaxStack) return "a stack refund is 1 to 100000 items";
            if (c.expected_count || c.item_entity || c.item_stamp || c.allow_break) return "a stack refund has no expected count, item entity, stamp or allow_break";
            return nullptr;
        default:  // KILN_COST_GEAR_RESTORE
            if (c.amount < 1 || c.amount > kMaxWear) return "a gear restore is 1 to 32767 units";
            if (!c.item_entity || !c.item_stamp) return "a gear restore names the item entity and its stamp";
            if (c.expected_count || c.allow_break) return "a gear restore has no expected count or allow_break";
            return nullptr;
    }
}

// A cost's fingerprint (kiln_item_costs.h, since 0.2.0-dev.32.35): what it asked in words that mean the same in any
// session, FNV-1a 64 over kind, item, amount and allow_break as 4-byte little-endian words. A closed or restored request id
// keeps it, so a later submit of the id tells "the same cost again" (REQUEST_CLOSED) from "another cost" (REQUEST_CONFLICT).
inline uint64_t fingerprint(const KilnSelectedCost& c) {
    const uint32_t words[4] = {c.kind, c.item, c.amount, c.allow_break};
    uint64_t h = 0xcbf29ce484222325ull;
    for (uint32_t w : words)
        for (int i = 0; i < 4; ++i) h = (h ^ ((w >> (8 * i)) & 0xFFu)) * 0x100000001b3ull;
    return h;
}

// The session a player holder's cost carries: the player's connection handle and the step Kiln saw the join, as
// Kiln.Pets' owner sessions (a new connection or a new join is a new session).
inline uint64_t character_session(uint32_t handle, uint64_t joined_step) { return (static_cast<uint64_t>(handle) << 32) ^ joined_step; }

// The slot a stack refund gives into: the cost's own slot while it is one of the holder's slots now (preferred; stacks are
// fungible, the game may merge elsewhere); otherwise 0, the game's own slot choice as for any give. A slot that is not in
// the holder's inventory tree (a later session's inventories, a bag that went away) made the give refuse SLOT_CHANGED,
// so the refund failed GAME_REFUSED although the holder had room (TAME review, dev.32; TAME-2 fix).
inline uint64_t refund_slot(uint64_t cost_slot, bool in_holder_tree) { return in_holder_tree ? cost_slot : 0; }

// ---- the wear arithmetic -------------------------------------------------------------------------------------------
struct WearPlan {
    uint32_t refusal = KILN_COST_REFUSAL_NONE;  // not NONE: refuse, change nothing
    bool waived = false;                        // the world has durability off: commit with 0 applied
    int32_t delta = 0;                          // what to hand WearDelta (negative: a wear; positive: a restore)
    int32_t expect = 0;                         // the change the game should make (wear: units off; restore: units back)
    bool crosses_zero = false;                  // a wear that reaches 0 (allow_break): the tool breaks
    const char* why = "";
};

// A wear of `amount` from `before` (of `max`) in a world whose enableDurability is `enabled`.
inline WearPlan plan_wear(int32_t before, int32_t max, uint32_t amount, bool allow_break, bool enabled) {
    WearPlan p;
    (void)max;
    if (!enabled) {
        p.waived = true;
        return p;
    }
    if (before <= 0) {
        p.refusal = KILN_COST_BROKEN;
        p.why = "the item is broken (durability 0)";
        return p;
    }
    if (amount == 0) return p;  // a use that costs nothing: committed, 0 applied
    const int64_t after = static_cast<int64_t>(before) - amount;
    if (after < 1 && !allow_break) {
        p.refusal = KILN_COST_WOULD_BREAK;
        p.why = "the wear would leave the item below 1 (allow_break is off)";
        return p;
    }
    p.delta = -static_cast<int32_t>(amount);
    p.crosses_zero = after <= 0;
    p.expect = after <= 0 ? before : static_cast<int32_t>(amount);  // the game clamps at 0
    return p;
}

// A restore of up to `amount` to `before` (of `max`).
inline WearPlan plan_restore(int32_t before, int32_t max, uint32_t amount) {
    WearPlan p;
    if (max <= 0) {
        p.refusal = KILN_COST_NOT_GEAR;
        p.why = "the item has no maximum durability";
        return p;
    }
    if (before >= max) {
        p.refusal = KILN_COST_FULL;
        p.why = "the item is at its maximum durability";
        return p;
    }
    const int64_t room = static_cast<int64_t>(max) - (before < 0 ? 0 : before);
    p.delta = static_cast<int32_t>(room < amount ? room : amount);
    p.expect = p.delta;
    return p;
}

// The disposition of a gear change the program read back: exact when the game did what the plan expected.
inline uint32_t gear_disposition(const WearPlan& p, int32_t applied) {
    if (p.waived) return KILN_COST_WEAR_WAIVED_BY_WORLD;
    return applied == p.expect ? KILN_COST_EXACT : KILN_COST_MODIFIED_BY_OTHER;
}

// ---- the receipt table ----------------------------------------------------------------------------------------------
struct RequestKey {
    uint64_t owner, lo, hi;
    bool operator==(const RequestKey& o) const { return owner == o.owner && lo == o.lo && hi == o.hi; }
};
struct RequestKeyHash {
    size_t operator()(const RequestKey& k) const {
        uint64_t h = k.owner * 0x9E3779B97F4A7C15ull ^ k.lo;
        h = (h ^ (h >> 29)) * 0xBF58476D1CE4E5B9ull ^ k.hi;
        return static_cast<size_t>(h ^ (h >> 32));
    }
};

struct Job {
    uint64_t ticket = 0;
    KilnOwner owner = 0;
    KilnSelectedCost cost{};
    uint64_t submitted_step = 0;
};

inline void set_reason(KilnCostResult* r, const char* why) { std::snprintf(r->reason, sizeof r->reason, "%s", why ? why : ""); }

// A receipt with the cost's own fields filled and nothing settled.
inline KilnCostResult blank_result(uint64_t ticket, const KilnSelectedCost& c) {
    KilnCostResult r{};
    r.size = sizeof r;
    r.state = KILN_COST_QUEUED;
    r.ticket = ticket;
    r.kind = c.kind;
    r.item = c.item;
    r.slot = c.slot;
    r.item_entity = c.item_entity;
    r.item_stamp = c.item_stamp;
    r.world_epoch = c.world_epoch;
    r.request_lo = c.request_lo;
    r.request_hi = c.request_hi;
    r.wear_requested = is_gear(c.kind) ? c.amount : 0;
    r.durability_before = r.durability_after = -1;
    return r;
}

inline KilnCostResult refused(const Job& j, uint32_t refusal, const char* why, uint64_t step = 0) {
    KilnCostResult r = blank_result(j.ticket, j.cost);
    r.state = KILN_COST_REFUSED;
    r.refusal = refusal;
    r.step = step;
    set_reason(&r, why);
    return r;
}

// Not thread-safe: costs.cpp holds its mutex around every call.
class Table {
public:
    // KILN_OK and *ticket, or a KilnResult / KILN_ITEM_COSTS_* code. `step`: the server step now.
    KilnResult submit(KilnOwner owner, const KilnSelectedCost& c, uint64_t step, uint64_t* ticket) {
        const RequestKey key{owner, c.request_lo, c.request_hi};
        if (auto it = by_request_.find(key); it != by_request_.end()) {
            const Entry& e = entries_.at(it->second);
            if (std::memcmp(&e.job.cost, &c, sizeof c) != 0) return KILN_ITEM_COSTS_REQUEST_CONFLICT;
            *ticket = e.job.ticket;
            return KILN_OK;
        }
        if (auto it = closed_.find(key); it != closed_.end())
            return it->second.fingerprint == fingerprint(c) ? KILN_ITEM_COSTS_REQUEST_CLOSED : KILN_ITEM_COSTS_REQUEST_CONFLICT;
        if (entries_.size() >= kMaxHeld) return KILN_ITEM_COSTS_BUSY;
        Entry e;
        e.job.ticket = next_ticket_++;
        e.job.owner = owner;
        e.job.cost = c;
        e.job.cost.size = sizeof(KilnSelectedCost);
        e.job.submitted_step = step;
        e.result = blank_result(e.job.ticket, e.job.cost);
        by_request_[key] = e.job.ticket;
        queue_.push_back(e.job.ticket);
        *ticket = e.job.ticket;
        entries_.emplace(e.job.ticket, e);
        return KILN_OK;
    }

    // The program takes up to `max` queued costs (oldest first); they are running until settled.
    std::vector<Job> take(size_t max) {
        std::vector<Job> out;
        while (out.size() < max && !queue_.empty()) {
            const uint64_t t = queue_.front();
            queue_.pop_front();
            auto it = entries_.find(t);
            if (it == entries_.end() || it->second.result.state != KILN_COST_QUEUED) continue;
            it->second.running = true;
            out.push_back(it->second.job);
        }
        return out;
    }
    bool queued() const { return !queue_.empty(); }

    // The program's receipt for a running cost. `now_ms`: process time.
    void settle(const KilnCostResult& r, uint64_t now_ms) {
        auto it = entries_.find(r.ticket);
        if (it == entries_.end() || it->second.result.state != KILN_COST_QUEUED) return;
        Entry& e = it->second;
        e.result = r;
        e.result.size = sizeof(KilnCostResult);
        if (e.result.state == KILN_COST_QUEUED) e.result.state = KILN_COST_UNCERTAIN;  // a program never leaves one queued
        e.running = false;
        e.settled_ms = now_ms;
        count(e.result.state);
    }

    KilnResult peek(KilnOwner owner, uint64_t ticket, KilnCostResult* out) const {
        auto it = entries_.find(ticket);
        if (it == entries_.end() || it->second.job.owner != owner) return KILN_ERR_NOT_FOUND;
        *out = it->second.result;
        return KILN_OK;
    }

    KilnResult acknowledge(KilnOwner owner, uint64_t ticket) {
        auto it = entries_.find(ticket);
        if (it == entries_.end() || it->second.job.owner != owner) return KILN_ERR_NOT_FOUND;
        if (it->second.result.state == KILN_COST_QUEUED) return KILN_ERR_INVALID_ARGUMENT;
        close(it);
        return KILN_OK;
    }

    // Tick thread: what did not run ends here. A world that closed (`world_closed`): every queued cost of an older
    // world, WORLD_ENDED. A program that did not run for kNotRunSteps since a cost was submitted (`last_update` is the
    // step of its last update): NOT_RUN. Switched off (`off`): every queued cost, NOT_RUN with `why`.
    void end_queued(uint64_t step, uint64_t last_update, uint64_t world_epoch_now, bool off, const char* off_why, uint64_t now_ms) {
        for (auto& [t, e] : entries_) {
            if (e.result.state != KILN_COST_QUEUED || e.running) continue;
            if (e.job.cost.world_epoch != world_epoch_now) {
                settle_as(e, refused(e.job, KILN_COST_WORLD_ENDED, "the server world closed before the cost ran"), now_ms);
            } else if (off) {
                settle_as(e, refused(e.job, KILN_COST_NOT_RUN, off_why), now_ms);
            } else if (step > e.job.submitted_step + kNotRunSteps && last_update < e.job.submitted_step + kNotRunSteps) {
                settle_as(e, refused(e.job, KILN_COST_NOT_RUN, "the server world did not run kiln_items_gear for 10 s"), now_ms);
            }
        }
    }

    // Every Pre: settled receipts nobody acknowledged for kExpireMs are let go (their request ids stay closed). The time
    // counts from the first Pre that finds the receipt settled, not from the step that settled it: a world paused, or a PC
    // asleep, for 10 minutes between the two took the receipt before its owner had one tick to read it.
    void expire(uint64_t now_ms) {
        for (auto it = entries_.begin(); it != entries_.end();) {
            Entry& e = it->second;
            if (e.result.state != KILN_COST_QUEUED && !e.readable) {
                e.readable = true;
                e.settled_ms = now_ms;
            }
            if (e.readable && now_ms >= e.settled_ms + kExpireMs) it = close(it);
            else ++it;
        }
    }

    // An owner went away: its settled receipts are let go now; its queued ones run and settle first (never forgotten
    // before they settled), then go at the next expiry.
    void owner_gone(KilnOwner owner) {
        for (auto it = entries_.begin(); it != entries_.end();) {
            if (it->second.job.owner == owner && it->second.result.state != KILN_COST_QUEUED) it = close(it);
            else ++it;
        }
    }

    uint32_t held() const { return static_cast<uint32_t>(entries_.size()); }
    uint64_t committed() const { return committed_; }
    uint64_t refused_count() const { return refused_; }
    uint64_t uncertain() const { return uncertain_; }
    size_t closed_count() const { return closed_.size(); }

    // ---- durable receipts (since 0.2.0-dev.32.35, kiln#248) ----

    // export_settled: the owner's closed ids of `world_epoch` and its restored ones (oldest first), then its held receipts
    // of that world by ticket. *count = all of them; the first `capacity` are written.
    KilnResult export_settled(KilnOwner owner, uint64_t world_epoch, KilnCostSettled* out, uint32_t capacity, uint32_t* count) const {
        if (!count || (capacity && !out)) return KILN_ERR_INVALID_ARGUMENT;
        uint32_t n = 0;
        auto put = [&](const KilnCostSettled& s) {
            if (n < capacity) out[n] = s;
            ++n;
        };
        for (const RequestKey& k : closed_order_) {
            if (k.owner != owner) continue;
            auto it = closed_.find(k);
            if (it == closed_.end() || (!it->second.restored && it->second.world_epoch != world_epoch)) continue;
            KilnCostSettled s{};
            s.size = sizeof s;
            s.state = it->second.state;
            s.kind = it->second.kind;
            s.flags = it->second.restored ? KILN_COST_SETTLED_RESTORED : 0;
            s.request_lo = k.lo;
            s.request_hi = k.hi;
            s.fingerprint = it->second.fingerprint;
            s.world_epoch = it->second.restored ? 0 : it->second.world_epoch;
            put(s);
        }
        std::vector<const Entry*> held;
        for (const auto& [t, e] : entries_)
            if (e.job.owner == owner && e.job.cost.world_epoch == world_epoch) held.push_back(&e);
        std::sort(held.begin(), held.end(), [](const Entry* a, const Entry* b) { return a->job.ticket < b->job.ticket; });
        for (const Entry* e : held) {
            KilnCostSettled s{};
            s.size = sizeof s;
            s.state = e->result.state;
            s.kind = e->job.cost.kind;
            s.flags = KILN_COST_SETTLED_HELD;
            s.request_lo = e->job.cost.request_lo;
            s.request_hi = e->job.cost.request_hi;
            s.fingerprint = fingerprint(e->job.cost);
            s.world_epoch = e->job.cost.world_epoch;
            put(s);
        }
        *count = n;
        return KILN_OK;
    }

    // import_settled: the owner's restored entries become these (count 0: none). All are checked before anything changes.
    KilnResult import_settled(KilnOwner owner, const KilnCostSettled* in, uint32_t count) {
        if (count && !in) return KILN_ERR_INVALID_ARGUMENT;
        for (uint32_t i = 0; i < count; ++i) {
            const KilnCostSettled& s = in[i];
            if (s.size < sizeof(KilnCostSettled) || (s.request_lo == 0 && s.request_hi == 0)) return KILN_ERR_INVALID_ARGUMENT;
            if (s.state != KILN_COST_COMMITTED && s.state != KILN_COST_REFUSED && s.state != KILN_COST_UNCERTAIN) return KILN_ERR_INVALID_ARGUMENT;
        }
        for (auto it = closed_.begin(); it != closed_.end();) {
            if (it->first.owner == owner && it->second.restored) it = closed_.erase(it);
            else ++it;
        }
        std::deque<RequestKey> order;
        for (uint32_t i = 0; i < count; ++i) {
            const KilnCostSettled& s = in[i];
            const RequestKey key{owner, s.request_lo, s.request_hi};
            if (by_request_.count(key) || closed_.count(key)) continue;  // held, closed here, or twice in the list: the first stays
            closed_.emplace(key, Closed{s.fingerprint, s.state, s.kind, 0, true});
            order.push_back(key);
        }
        for (const RequestKey& k : closed_order_) {
            auto it = closed_.find(k);
            if (it != closed_.end() && !(k.owner == owner && it->second.restored)) order.push_back(k);
        }
        closed_order_.swap(order);
        trim_closed();
        return KILN_OK;
    }

private:
    struct Entry {
        Job job;
        KilnCostResult result{};
        bool running = false;
        bool readable = false;    // a Pre came since it settled: its owner could read it
        uint64_t settled_ms = 0;  // readable: that Pre's time (expire)
    };
    // A request id that will never run again: what its cost asked (fingerprint), how it ended and where.
    struct Closed {
        uint64_t fingerprint = 0;
        uint32_t state = 0;
        uint32_t kind = 0;
        uint64_t world_epoch = 0;
        bool restored = false;
    };
    using Map = std::unordered_map<uint64_t, Entry>;

    void trim_closed() {
        while (closed_.size() > kMaxClosed && !closed_order_.empty()) {
            closed_.erase(closed_order_.front());
            closed_order_.pop_front();
        }
    }

    void count(uint32_t state) {
        if (state == KILN_COST_COMMITTED) ++committed_;
        else if (state == KILN_COST_REFUSED) ++refused_;
        else ++uncertain_;
    }
    void settle_as(Entry& e, const KilnCostResult& r, uint64_t now_ms) {
        e.result = r;
        e.settled_ms = now_ms;
        count(r.state);
    }
    Map::iterator close(Map::iterator it) {
        const RequestKey key{it->second.job.owner, it->second.job.cost.request_lo, it->second.job.cost.request_hi};
        by_request_.erase(key);
        const Entry& e = it->second;
        if (closed_.emplace(key, Closed{fingerprint(e.job.cost), e.result.state, e.job.cost.kind, e.job.cost.world_epoch, false}).second) {
            closed_order_.push_back(key);
            trim_closed();
        }
        return entries_.erase(it);
    }

    Map entries_;
    std::unordered_map<RequestKey, uint64_t, RequestKeyHash> by_request_;
    std::unordered_map<RequestKey, Closed, RequestKeyHash> closed_;
    std::deque<RequestKey> closed_order_;
    std::deque<uint64_t> queue_;
    uint64_t next_ticket_ = 1;
    uint64_t committed_ = 0, refused_ = 0, uncertain_ = 0;
};

}  // namespace kitems::costs

// SPDX-License-Identifier: MIT
// gate: binder event (kiln.decisions: the walk-over hook's reads at the helper's entry, pickup.cpp's, under its SEH guard)
// kiln.decisions, the walk-over pickup producer (kind 2): sampled exposures, what the hook at the range pickup helper
// does with a visit, and the explicit reset, with nothing of the game or of Windows in it. pickup.cpp gives it the
// game (the "ports"); tests/pickup_test.cpp runs it on the host.
//
// The hook sits at the entry of the helper the game's walk-over program (loot_pickup_in_range) calls for a drop whose
// DynamicIsPlayerInRange names a receiver (chapter 07 §1 "Walk-over pickup", §2). It never touches the interaction
// helper (LootEvent covers interaction loot). Only the server world's own invocations are looked at (world_gate.h):
// a hosting client's client and prediction worlds, and a joined client, pass untouched. A visit ends one of two ways:
//   Pass    the helper runs as without Kiln;
//   Refuse  the helper returns its own ordinary "nothing added" result ({error 0x15, zero}, 8 bytes) without running:
//           inventory and drop stay as they are, and the game tries again at its next attempt.
//
// Exposure (§4.3). One per drop: (world epoch, drop and its key, receiver and its key, exposure epoch, item, raw
// amount). A permit or a refusal never crosses drops, receivers, lives, worlds or item/amount changes: a visit whose
// receiver, item or amount differ from the drop's exposure closes it and starts a new one. Both window calls read the
// drop's DynamicIsPlayerInRange and its item (the build's components: DropLayout) legally (no world job is live):
// receiver 0, another receiver, the drop gone or another item/amount close the exposure; window_begin also checks that
// both lives are still the ones keyed.
// What happens wholly between two samples (leaving and coming back) is not seen: the exposure is SAMPLED.
//
// States of an exposure: Open (no request yet) -> Pending (a request is filed; visits are refused) -> Suppressed (a
// handler canceled; visits are refused until the exposure closes or Decisions.ReevaluatePickup reopens it), or a
// one-shot pass. §4.3: "After a Pre allow, a one-shot permit runs the original only for that complete key on the next
// fresh visit. A permit expires at deadline or any metadata mismatch." So an allow lets exactly one visit run the
// helper, before the request's deadline (capture + 2; unused by then, the window sample at capture + 3 lets it expire),
// and the exposure is Open again under a new exposure epoch. The hook does not see the helper's result: a grant takes
// the drop (the next sample closes the exposure), a partial grant changes the amount (a new exposure), and a failure
// (no room) leaves the drop for the game's next attempt, which, the permit being spent, is a new decision (the chapter
// does not say what a retry after a failed helper call is; this is the reading that never lets an attempt through on
// an old answer). A decision that ended without an answer (a timeout, the consumer gone, a full queue) is released the
// same way: one attempt runs, fail open, and the next one asks again.
#pragma once
#include "bounded_mutex.h"
#include <atomic>
#include <cstdint>
#include <cstring>
#include <mutex>
#include <string>
#include <string_view>
#include <unordered_map>

#include "kiln_game_enum.hpp"
#include "metadata.h"
#include "queue.h"

namespace kiln::decisions::pickup {

// The walk-over helper's contract on the running build: where events/PickupInRange's receiver and feedback arguments are
// at entry, where it reads the drop's item and raw amount, and which components hold them. The stack slots and the item
// reads are sigdb captures (events/pickup.*, decisions.json: the caller's stores, the helper's own
// loads); the components come from the build's reflection (kiln.types), and the helper's amount load must sit where the
// reflection puts pickupAmount. Two contracts are known:
//   server 26430253 / client 26430625: Result8* f(out, ctx, source, other, singletons, senders, u32 receiver, u8
//     feedback): receiver [rsp+0x38], feedback [rsp+0x40] at entry; *(source+8) is the drop's keen::ecs::PickupItem
//     (28 bytes: itemId u32 +0, pickupAmount u16 +0x1a).
//   server 27054986: one argument more (the program's template slot, 4th): receiver [rsp+0x40], feedback [rsp+0x48];
//     *(source+8) is the drop's DynamicRuntimePickupItem { PickupItemData data } (itemId u32 +0, pickupAmount u16 +6),
//     and when its itemId is 0 the helper takes the template's RuntimePickupItem (same PickupItemData) from *(arg 4).
// Anything else (or no kiln.types) keeps the producer out, with the reason.
struct DropCaptures {
    int64_t receiver_arg = -1, feedback_arg = -1;  // the caller's stores: [rsp+X] before the call
    int64_t source_item = -1, item_amount = -1;    // the helper's loads: *(source+X); the raw amount at +X of that record
};
struct DropLayout {
    uint32_t receiver_at = 0, feedback_at = 0;  // [rsp+X] at the helper's entry (the caller's slot + the return address)
    uint32_t source_item = 0;                   // the item record's pointer at source slice + X
    uint32_t item_id = 0, amount = 0;           // in the record: u32 item id, u16 raw amount
    bool template_fallback = false;             // an item id 0 in the drop's record: the template's record (arg 4's slot)
    std::string component, template_component;  // what the window samples read: per-entity component, template one
    uint32_t template_size = 0;                 // the template component's size (reflection)
};

namespace detail {
inline bool same(KilnStr a, std::string_view b) { return a.ptr && a.len == b.size() && std::memcmp(a.ptr, b.data(), b.size()) == 0; }
// The qualified name of an own field's type (typedefs kept: the reflection names the struct itself here).
inline bool field_type(const KilnTypesApi* t, std::string_view type, std::string_view name, std::string* out) {
    if (!t || !t->type_field) return false;
    const KilnType* st = t->type_by_name(KilnStr{type.data(), type.size()});
    KilnTypeInfo ti{};
    ti.size = sizeof ti;
    if (!st || t->type_info(st, &ti) != KILN_OK || ti.kind != KILN_TYPE_STRUCT) return false;
    for (uint32_t i = 0; i < ti.field_count; ++i) {
        KilnTypeField f{};
        if (t->type_field(st, i, &f) != KILN_OK || !same(f.name, name) || !f.type) continue;
        KilnTypeInfo fi{};
        fi.size = sizeof fi;
        if (t->type_info(f.type, &fi) != KILN_OK || !fi.qualified_name.ptr) return false;
        out->assign(fi.qualified_name.ptr, fi.qualified_name.len);
        return true;
    }
    return false;
}
// DynamicRuntimePickupItem and RuntimePickupItem both { data } of one struct type at one offset: that type and offset.
inline bool runtime_data(const KilnTypesApi* t, std::string* type, uint64_t* at) {
    std::string tpl;
    uint64_t d = 0, td = 0;
    uint32_t n = 0, tn = 0;
    return field_type(t, "keen::ecs::DynamicRuntimePickupItem", "data", type) && field_type(t, "keen::ecs::RuntimePickupItem", "data", &tpl) &&
           *type == tpl && kiln::game_enum::field(t, "keen::ecs::DynamicRuntimePickupItem", "data", &d, &n) &&
           kiln::game_enum::field(t, "keen::ecs::RuntimePickupItem", "data", &td, &tn) && d == td && n == tn && (*at = d, true);
}
// itemId (u32) and pickupAmount (u16) of `type`, at `base` + their offsets.
inline bool item_fields(const KilnTypesApi* t, std::string_view type, uint64_t base, uint64_t* id, uint64_t* amount) {
    uint64_t at = 0;
    uint32_t n = 0;
    if (!kiln::game_enum::field(t, type, "itemId", &at, &n) || n != 4) return false;
    *id = base + at;
    if (!kiln::game_enum::field(t, type, "pickupAmount", &at, &n) || n != 2) return false;
    *amount = base + at;
    return true;
}
}  // namespace detail

inline bool drop_layout(const KilnTypesApi* t, const DropCaptures& c, DropLayout* out, std::string* why) {
    auto no = [&](std::string w) {
        if (why) *why = std::move(w);
        return false;
    };
    // stack arguments start at [rsp+0x20] before the call (after the home space); each is an 8-byte slot
    auto slot = [](int64_t v) { return v >= 0x20 && v < 0x100 && v % 8 == 0; };
    if (!slot(c.receiver_arg) || !slot(c.feedback_arg) || c.receiver_arg == c.feedback_arg)
        return no("the walk-over program's call of events/PickupInRange does not pass the receiver and feedback in stack slots this "
                  "build's captures name (events/pickup.receiver_arg, events/pickup.feedback_arg)");
    if (c.source_item < 0 || c.source_item >= 0x40 || c.source_item % 8 != 0)
        return no("events/PickupInRange does not read the drop's item record from a slot of its source slice (events/pickup.source_item)");
    if (c.item_amount < 0 || c.item_amount >= 0x40) return no("events/PickupInRange's amount load was not captured (events/pickup.item_amount)");
    if (!t || !t->type_by_name || !t->type_info) return no("kiln.types is not loaded: the drop's item components cannot be checked");
    DropLayout L;
    L.receiver_at = static_cast<uint32_t>(c.receiver_arg + 8);
    L.feedback_at = static_cast<uint32_t>(c.feedback_arg + 8);
    L.source_item = static_cast<uint32_t>(c.source_item);
    uint64_t id = 0, amount = 0, data_at = 0;
    std::string data_type;
    if (detail::item_fields(t, "keen::ecs::PickupItem", 0, &id, &amount)) {
        // server 26430253 / client 26430625: the drop's own PickupItem holds the item
        if (id != 0 || static_cast<int64_t>(amount) != c.item_amount)
            return no("this build's keen::ecs::PickupItem (itemId +" + std::to_string(id) + ", pickupAmount +" + std::to_string(amount) +
                      ") is not where events/PickupInRange reads the item (+0) and the amount (+" + std::to_string(c.item_amount) + ")");
        L.item_id = 0, L.amount = static_cast<uint32_t>(amount);
        L.component = "PickupItem";
    } else if (detail::runtime_data(t, &data_type, &data_at) && detail::item_fields(t, data_type, data_at, &id, &amount)) {
        // server 27054986: DynamicRuntimePickupItem's PickupItemData, the template's RuntimePickupItem when its itemId is 0
        if (id != 0 || static_cast<int64_t>(amount) != c.item_amount)
            return no("this build's " + data_type + " (itemId +" + std::to_string(id) + ", pickupAmount +" + std::to_string(amount) +
                      " in DynamicRuntimePickupItem) is not where events/PickupInRange reads the item (+0) and the amount (+" +
                      std::to_string(c.item_amount) + ")");
        L.item_id = 0, L.amount = static_cast<uint32_t>(amount);
        L.template_fallback = true;
        L.component = "DynamicRuntimePickupItem";
        L.template_component = "RuntimePickupItem";
        L.template_size = kiln::game_enum::type_size(t, "keen::ecs::RuntimePickupItem");
    } else {
        return no("this build's reflection has neither keen::ecs::PickupItem with an itemId nor DynamicRuntimePickupItem / "
                  "RuntimePickupItem { PickupItemData data }: the walk-over producer does not know where the drop's item is");
    }
    *out = std::move(L);
    return true;
}

// At the helper's entry (rsp = the entry stack pointer). The hook body runs under an SEH guard (pickup.cpp).
inline uint32_t entry_receiver(const DropLayout& L, uintptr_t rsp) {
    uint32_t v;
    std::memcpy(&v, reinterpret_cast<const void*>(rsp + L.receiver_at), sizeof v);
    return v;
}
inline uint32_t entry_feedback(const DropLayout& L, uintptr_t rsp) { return *reinterpret_cast<const uint8_t*>(rsp + L.feedback_at); }

// The item and raw amount of the visit, as the build's helper reads them: the record at *(source + source_item); with
// template_fallback, an item id 0 there means the template's record at *(arg4). False: a record pointer is null.
inline bool hook_item(const DropLayout& L, uintptr_t source, uintptr_t arg4, uint32_t* item, uint32_t* amount) {
    if (!source) return false;
    const uint8_t* rec = *reinterpret_cast<const uint8_t* const*>(source + L.source_item);
    if (!rec) return false;
    uint32_t id;
    std::memcpy(&id, rec + L.item_id, sizeof id);
    if (L.template_fallback && id == 0) {
        rec = arg4 ? *reinterpret_cast<const uint8_t* const*>(arg4) : nullptr;
        if (!rec) return false;
        std::memcpy(&id, rec + L.item_id, sizeof id);
    }
    uint16_t a;
    std::memcpy(&a, rec + L.amount, sizeof a);
    *item = id;
    *amount = a;
    return true;
}

// The same item from the drop's components, for the window samples: `rec` (n bytes) is the drop's per-entity component
// (L.component); with template_fallback and an item id 0 there, tpl(&n) gives the template component's bytes (null: none).
template <class Tpl>
inline bool sample_item(const DropLayout& L, const uint8_t* rec, uint32_t n, Tpl&& tpl, uint32_t* item, uint32_t* amount) {
    auto fits = [&](const uint8_t* r, uint32_t size) { return r && size >= L.item_id + 4 && size >= L.amount + 2; };
    if (!fits(rec, n)) return false;
    uint32_t id;
    std::memcpy(&id, rec + L.item_id, sizeof id);
    if (L.template_fallback && id == 0) {
        uint32_t tn = 0;
        rec = tpl(&tn);
        if (!fits(rec, tn)) return false;
        std::memcpy(&id, rec + L.item_id, sizeof id);
    }
    uint16_t a;
    std::memcpy(&a, rec + L.amount, sizeof a);
    *item = id;
    *amount = a;
    return true;
}

enum class Visit { Pass, Refuse };
enum class State : uint8_t { Open, Pending, Suppressed, Released };  // Released: reopen() only (the reset of a spent pass)

struct Exposure {
    uint64_t world_epoch = 0, exposure_epoch = 0, request_id = 0;
    uint64_t deadline_step = 0;  // the pending request's deadline (capture + 2, queue.h): an allow unused by then expires
    uint32_t receiver = 0, item = 0, amount = 0;
    KilnEventEntityKey drop_key{}, receiver_key{};
    uint32_t has_position = 0;
    double position[3] = {};
    State state = State::Open;
};

struct Stats {
    std::atomic<uint64_t> lock_bypasses{0};
    std::atomic<uint64_t> visits{0}, filed{0}, refused{0}, permitted{0}, released{0}, misses{0}, dropped{0}, closed{0}, reopened{0};
    std::atomic<uint64_t> foreign{0};  // visits of another world (client, prediction) or with no server world: passed
    std::atomic<uint64_t> expired{0};  // permits no visit used before their deadline
};

class Exposures {
public:
    // One visit of the range helper. P gives, lazily and in this order of need:
    //   bool armed(); bool server_world(); uint32_t receiver(); bool any_interest(); uint32_t entity();
    //   bool interested(uint32_t entity); bool item(uint32_t* item, uint32_t* amount); uint32_t feedback();
    //   uint64_t epoch(); uint64_t step(); bool holding(); bool row(uint32_t entity, uint64_t epoch, Row* out);
    template <class P>
    Visit visit(P& p, Broker& broker) {
        try { return visit_locked(p, broker); }
        catch (const LockUnavailable&) {
            stats.lock_bypasses.fetch_add(1, std::memory_order_relaxed);
            return Visit::Pass;
        }
    }
    template <class P>
    Visit visit_locked(P& p, Broker& broker) {
        if (!p.armed()) return Visit::Pass;
        // Not the server world's own invocation (a hosting client's client or prediction world, ids overlapping the
        // server world's; a joined client without a server world): the game's own pickup, nothing read (world_gate.h).
        if (!p.server_world()) {
            stats.foreign.fetch_add(1, std::memory_order_relaxed);
            return Visit::Pass;
        }
        const uint32_t r = p.receiver();
        if (r == 0 || !p.any_interest()) return Visit::Pass;  // the zero-interest exit
        const uint32_t d = p.entity();
        if (d == 0 || !(p.interested(r) || p.interested(d))) return Visit::Pass;
        uint32_t item = 0, amount = 0;
        if (!p.item(&item, &amount)) return Visit::Pass;
        stats.visits.fetch_add(1, std::memory_order_relaxed);
        const uint64_t epoch = p.epoch();
        std::lock_guard lock(m_);
        auto it = map_.find(d);
        if (it != map_.end() && (it->second.world_epoch != epoch || it->second.receiver != r || it->second.item != item ||
                                 it->second.amount != amount)) {
            close(it, broker, KILN_DECISION_SOURCE_CHANGED, "the drop's receiver, item or amount changed under the hold", p.step());
            it = map_.end();
        }
        if (it == map_.end()) {
            if (!p.holding()) return Visit::Pass;
            Row dr, rr;
            if (!p.row(d, epoch, &dr) || !p.row(r, epoch, &rr)) {
                stats.misses.fetch_add(1, std::memory_order_relaxed);
                broker.count_metadata_miss();
                return Visit::Pass;  // a drop or receiver first seen this step: fail open until a sample exists
            }
            Exposure x;
            x.world_epoch = epoch;
            x.exposure_epoch = ++next_epoch_;
            x.receiver = r;
            x.item = item;
            x.amount = amount;
            x.drop_key = dr.key;
            x.receiver_key = rr.key;
            x.has_position = dr.has_position;
            std::memcpy(x.position, dr.position, sizeof x.position);
            it = map_.emplace(d, x).first;
        }
        Exposure& x = it->second;
        switch (x.state) {
            case State::Released: spend(x); return Visit::Pass;
            case State::Suppressed: return refuse();
            case State::Pending: {
                const uint32_t st = broker.status_of(x.request_id);
                if (st == 0) return refuse();
                if (st == KILN_DECISION_PREVENTED) {
                    x.state = State::Suppressed;
                    return refuse();
                }
                // allowed (the one-shot permit of this key, before its deadline: sample() lets a late one expire), or
                // released by a timeout or a failure: this visit runs the helper, the next attempt asks again
                (st == KILN_DECISION_ALLOWED ? stats.permitted : stats.released).fetch_add(1, std::memory_order_relaxed);
                spend(x);
                return Visit::Pass;
            }
            case State::Open: break;
        }
        KilnDecisionRequestV1 q{};
        q.size = sizeof q;
        q.version = 1;
        q.kind = KILN_DECISION_WALKOVER;
        q.payload_bytes = sizeof(KilnPickupRequestV1);
        q.subject = x.drop_key;
        q.actor = x.receiver_key;
        q.exposure_epoch = x.exposure_epoch;
        q.payload.pickup.item_id = item;
        q.payload.pickup.raw_count = amount;
        q.payload.pickup.feedback = p.feedback();
        q.payload.pickup.entry = 1;  // the range helper
        if (x.has_position) {
            q.flags |= KILN_DECISION_FLAG_HAS_POSITION;
            std::memcpy(q.payload.pickup.position, x.position, sizeof x.position);
        }
        uint64_t id = 0;
        KilnResult rc;
        try { rc = broker.file(q, epoch, p.step(), &id); }
        catch (const LockUnavailable&) {
            // No request was filed. Do not retain an exposure created by a
            // visit that bypassed a poisoned/contended broker.
            map_.erase(it);
            stats.lock_bypasses.fetch_add(1, std::memory_order_relaxed);
            return Visit::Pass;
        }
        if (rc != KILN_OK) {
            if (rc == KILN_ERR_BUFFER_TOO_SMALL) stats.dropped.fetch_add(1, std::memory_order_relaxed);
            return Visit::Pass;  // fail open for this attempt (the exposure stays Open: the next one tries to file again)
        }
        x.state = State::Pending;
        x.request_id = id;
        x.deadline_step = p.step() + 2;  // as the broker sets it for a hooked kind (queue.h file_locked)
        stats.filed.fetch_add(1, std::memory_order_relaxed);
        return refuse();
    }

    // Both window calls (world thread, no world job live). S gives:
    //   bool read(uint32_t drop, uint32_t* receiver, uint32_t* item, uint32_t* amount)   false: the drop or its
    //        DynamicIsPlayerInRange / PickupItem is gone
    //   bool same_life(const KilnEventEntityKey& key)    asked only when `lives` (window_begin)
    //   bool interested(uint32_t entity)
    template <class S>
    void sample(uint64_t epoch, uint64_t step, Broker& broker, S& s, bool lives) {
        std::lock_guard lock(m_);
        for (auto it = map_.begin(); it != map_.end();) {
            Exposure& x = it->second;
            uint32_t r = 0, item = 0, amount = 0;
            const char* why = nullptr;
            uint32_t status = KILN_DECISION_SOURCE_CHANGED;
            if (x.world_epoch != epoch) why = "the world ended", status = KILN_DECISION_WORLD_ENDED;
            else if (!s.read(it->first, &r, &item, &amount)) why = "the drop is gone", status = KILN_DECISION_STALE_ENTITY;
            else if (r != x.receiver) why = r == 0 ? "the receiver left the drop's range" : "another receiver is in the drop's range";
            else if (item != x.item || amount != x.amount) why = "the drop's item or amount changed";
            else if (lives && (!s.same_life(x.drop_key) || !s.same_life(x.receiver_key)))
                why = "the drop or the receiver is another life now", status = KILN_DECISION_STALE_ENTITY;
            else if (!s.interested(x.receiver) && !s.interested(it->first)) {
                // nobody listens for this pair any more: a pending hold is released, a suppression is forgotten
                why = "nobody listens for this pickup any more", status = KILN_DECISION_CAPABILITY_RELEASED;
            }
            if (why) {
                it = close(it, broker, status, why, step);
                continue;
            }
            // an allow that no visit used by its deadline expires (§4.3): the next attempt asks again
            if (x.state == State::Pending && step > x.deadline_step && broker.status_of(x.request_id) == KILN_DECISION_ALLOWED) {
                stats.expired.fetch_add(1, std::memory_order_relaxed);
                spend(x);
            }
            ++it;
        }
    }

    // Decisions.ReevaluatePickup: reopens the exposures of (drop, receiver) (0 = any) that are not pending, each with a
    // new exposure epoch, so the next visit asks again. Returns how many were reopened.
    uint32_t reopen(uint32_t drop, uint32_t receiver) {
        std::lock_guard lock(m_);
        uint32_t n = 0;
        for (auto& [d, x] : map_) {
            if ((drop && d != drop) || (receiver && x.receiver != receiver) || x.state == State::Pending || x.state == State::Open) continue;
            x.state = State::Open;
            x.exposure_epoch = ++next_epoch_;
            x.request_id = 0;
            ++n;
        }
        stats.reopened.fetch_add(n, std::memory_order_relaxed);
        return n;
    }

    // World-safe reset: consult the broker even before the next helper visit.
    uint32_t reopen(uint32_t drop, uint32_t receiver, Broker& broker) {
        {
            std::lock_guard lock(m_);
            for (auto& [d, x] : map_) {
                if ((drop && d != drop) || (receiver && x.receiver != receiver) || x.state != State::Pending) continue;
                const uint32_t status = broker.status_of(x.request_id);
                if (status == 0) continue;
                x.state = status == KILN_DECISION_PREVENTED ? State::Suppressed : State::Released;
            }
        }
        return reopen(drop, receiver);
    }

    void clear() {
        std::lock_guard lock(m_);
        map_.clear();
    }
    // The shutdown after a fault: clears unless a fault left the lock held (false then).
    bool try_clear() {
        std::unique_lock lock(m_, std::try_to_lock);
        if (!lock.owns_lock()) return false;
        map_.clear();
        return true;
    }
    size_t size() const {
        std::lock_guard lock(m_);
        return map_.size();
    }
    bool has_exposure(uint32_t drop) const {
        std::lock_guard lock(m_);
        return map_.find(drop) != map_.end();
    }
    // A copy of one exposure (tests, diagnostics); false when the drop has none.
    bool get(uint32_t drop, Exposure* out) const {
        std::lock_guard lock(m_);
        auto it = map_.find(drop);
        if (it == map_.end()) return false;
        *out = it->second;
        return true;
    }

    std::unique_lock<BoundedMutex> lock_for_tests() { return std::unique_lock(m_); }
    Stats stats;

private:
    using Map = std::unordered_map<uint32_t, Exposure>;

    Visit refuse() {
        stats.refused.fetch_add(1, std::memory_order_relaxed);
        return Visit::Refuse;
    }

    // A one-shot pass is used (or an allow expired): the exposure is Open again under a new epoch, so the next attempt
    // is a new decision with a key of its own.
    void spend(Exposure& x) {
        x.state = State::Open;
        x.exposure_epoch = ++next_epoch_;
        x.request_id = 0;
        x.deadline_step = 0;
    }

    Map::iterator close(Map::iterator it, Broker& broker, uint32_t status, const char* why, uint64_t step) {
        if (it->second.state == State::Pending) broker.complete(it->second.request_id, status, why, step);
        stats.closed.fetch_add(1, std::memory_order_relaxed);
        return map_.erase(it);
    }

    mutable BoundedMutex m_;
    Map map_;
    uint64_t next_epoch_ = 0;  // process-wide, never 0 for an exposure
};

}  // namespace kiln::decisions::pickup

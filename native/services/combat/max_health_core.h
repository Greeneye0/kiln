// SPDX-License-Identifier: MIT
// kiln.combat max health (Combat.RaiseMaxHealth, since 0.2.0-dev.32.11; Combat.SetMaxHealth, since 0.2.0-dev.33.28): the
// portable part. Each owner says one thing of an entity: "at least T" (a raise) or "exactly T" (a set, higher or lower).
// Kiln's share of the creature's <Health>_Max_Adder slot (the game's own max-health modifier, where food, rings and armour
// add theirs) is max(0, highest "at least" - natural) with raises only, and (highest of every value) - natural, negative
// when it lowers, once a set is held. natural = the max without Kiln's share. Each Pre the service reads the
// raised creatures and carries out plan(): follow the natural max (level, player count, the game's buffs), give the share
// back when the raises end, put the current value back at its share after the game's enemy scaling re-based it, and forget
// an entity that is no longer the one raised. Evidence: docs/re/combat.md "Maximum health". Host test:
// tests/max_health_test.cpp. No Windows, no game.
//
// Accounting (Sol review, 12-02): Kiln's share (`applied`) is what Kiln itself added to the slot, and only Kiln's own
// writes change it. A smaller Adder slot is never read as a rebuild: the game's and other mods' modifiers are signed, so
// natural = max - applied whatever the slot holds, and a release removes exactly `applied`. A new entity under the id is the
// only "rebuild" Kiln acts on, and only on positive evidence (match(): kiln.world's generation of the id, else kiln.spawn's
// identity stamp); an entity with neither is never raised (fail closed), and a check that cannot be made writes nothing.
#pragma once
#include <algorithm>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <map>
#include <unordered_map>
#include <vector>

#include "services/kiln_combat.h"  // KILN_MAX_HEALTH_REFUSAL_*, KILN_ERR_* (kiln_api.h)
#include "services/kiln_world.h"   // entity_open, KILN_ECS_ERR_STALE

namespace kc::maxhp {

inline constexpr int32_t kMaxTarget = 1000000000;  // the range of creatureState's health (KILN_MAX_HEALTH_TARGET_MAX)
inline constexpr size_t kMaxEntities = 4096;       // raised entities at once

// Who an entity is, as Kiln can prove it: kiln.world's generation of the id (verified ECS reads, every entity, loaded from
// the save or spawned), and kiln.spawn's identity stamp (core/src/entity_stamp.h: its SpawnTime, or its tracker record's
// serial; 0 = none). An identity with neither is unknown: such an entity is never raised.
struct Identity {
    bool has_gen = false;
    uint32_t gen = 0;
    uint64_t stamp = 0;
    bool known() const { return has_gen || stamp != 0; }
};

// What the service read about the id now.
struct IdentityNow {
    bool absent = false;    // no entity under the id (kiln.world's open: not found)
    bool gen_read = false;  // kiln.world answered with a generation
    uint32_t gen = 0;
    uint64_t stamp = 0;     // kiln.spawn's stamp now (0: none, or kiln.spawn not here)
};

// The generation read used by the service, over kiln.world's entity_open (injected in the host tests). Only an OK
// read supplies an identity; a layout that keeps moving is refused after three attempts, never trusted from a failed ref.
template <class Open>
inline KilnResult open_identity(KilnOwner owner, KilnEntity entity, IdentityNow* now, Open&& open) {
    KilnObjectRef ref{};
    ref.size = sizeof ref;
    KilnResult rc = KILN_ERR_UNAVAILABLE;
    for (int attempt = 0; attempt < 3; ++attempt) {
        // kiln.combat's creatureState binder uses this same owner at epoch 1 (gate_binder.cpp): epoch 0 stays STALE
        // after that binder's first read, regardless of retries. Share its epoch; neither part hot-reloads on its own.
        rc = open(owner, 1, KILN_WORLD_SERVER, 0, entity, &ref);
        if (rc != KILN_ECS_ERR_STALE) break;
    }
    if (rc == KILN_OK) now->gen_read = true, now->gen = ref.generation;
    else if (rc == KILN_ERR_NOT_FOUND) now->absent = true;
    return rc;
}

enum class Match { Same, Other, Unknown };

// Is the entity under the id now the one raised? Other only on positive evidence (absent, another generation, another
// stamp); Unknown when the check could not be made (kiln.world did not answer for an entity that has no stamp).
inline Match match(const Identity& raised, const IdentityNow& now) {
    if (now.absent) return Match::Other;
    if (raised.has_gen && now.gen_read) return now.gen == raised.gen ? Match::Same : Match::Other;
    // kiln.world did not answer this time: the spawn stamp decides when the raised entity had one, else nothing is proven
    if (raised.has_gen && raised.stamp == 0) return Match::Unknown;
    if (raised.stamp != 0) return now.stamp == raised.stamp ? Match::Same : Match::Other;  // a stamp names one spawn
    return Match::Other;  // never raised without an identity; an entry without one is not this entity
}

// One raised entity's Health slots now.
struct Reading {
    int32_t current = 0, max = 0, base = 0, adder = 0;
    Match match = Match::Same;      // the entity under the id against the one raised (the service's match())
    bool rescaled_by_game = false;  // it has DynamicEnemyScaling: the game's enemy_scaling re-bases its health
};

struct Entry {
    std::map<uint64_t, int32_t> targets;  // owner -> at least
    std::map<uint64_t, int32_t> exact;    // owner -> exactly (an owner is in one of the two)
    int32_t applied = 0;                  // Kiln's own contribution to the Adder slot (only Kiln's writes change it)
    Identity id;                          // who was raised
    int32_t last_base = 0;                // <Health>_Max_Base at the last pass
    bool base_known = false;
    int32_t last_current = 0, last_max = 0;  // the current value and the max after the last pass
    bool held() const { return !targets.empty() || !exact.empty(); }
    // The highest value any owner asks for, of either kind: the max Kiln holds once one of them is "exactly".
    int32_t target() const {
        int32_t t = 0;
        for (const auto& [owner, v] : targets) t = std::max(t, v);
        for (const auto& [owner, v] : exact) t = std::max(t, v);
        return t;
    }
};

struct Plan {
    bool gone = false;          // another entity under the id (positive evidence): forget it, never write
    bool wait = false;          // the identity could not be checked now: write nothing, keep everything, try next Pre
    int32_t natural = 0;        // the max without Kiln's share
    int32_t bonus = 0;          // Kiln's share after the write
    int32_t adder_delta = 0;    // to add to the Adder slot (the game's attrAdd re-runs the max's formula)
    bool set_current = false;   // then set the current value to `current`
    int32_t current = 0;
};

inline Plan plan(const Entry& e, const Reading& r) {
    Plan p;
    if (r.match == Match::Other) return p.gone = true, p;
    if (r.match == Match::Unknown) return p.wait = true, p;
    const int32_t applied = e.applied;  // never inferred from the slot: other modifiers there are signed
    const int64_t natural = static_cast<int64_t>(r.max) - applied;
    const int64_t others = static_cast<int64_t>(r.adder) - applied;  // the game's own modifiers in the slot
    // No owners means no contribution, even when another modifier makes the natural max negative: zero is not a target.
    int64_t bonus = e.held() ? static_cast<int64_t>(e.target()) - natural : 0;
    if (e.exact.empty()) bonus = std::max<int64_t>(bonus, 0);  // raises alone never lower
    bonus = std::min<int64_t>(bonus, static_cast<int64_t>(INT32_MAX) - std::max<int64_t>(others, 0));  // the slot stays s32
    bonus = std::min<int64_t>(bonus, static_cast<int64_t>(INT32_MAX) - std::max<int64_t>(natural, 0));  // and so does the max
    bonus = std::max<int64_t>(bonus, static_cast<int64_t>(INT32_MIN) - std::min<int64_t>(others, 0));
    p.natural = static_cast<int32_t>(std::clamp<int64_t>(natural, INT32_MIN, INT32_MAX));
    p.bonus = static_cast<int32_t>(bonus);
    p.adder_delta = static_cast<int32_t>(bonus - applied);
    // The game's enemy_scaling (a level or player-count change) wrote <Health>_Max_Base and then the current value as
    // trunc(base x old current / old max): its share of the BASE, not of the max with the Adder (docs/re/combat.md). Put it
    // back at that share of the new max. Only with a share of Kiln's in the slot, on a creature the game scales, alive.
    // A lowered creature's max is under the base, so the game's write can end at the max and hide the share: the share of
    // the last pass then.
    if (r.rescaled_by_game && e.base_known && r.base != e.last_base && applied != 0 && r.base > 0 && r.current > 0) {
        const int64_t new_max = natural + bonus;
        const bool hidden = applied < 0 && r.current >= r.max && e.last_max > 0;
        const double share = std::min(1.0, hidden ? static_cast<double>(e.last_current) / e.last_max : static_cast<double>(r.current) / r.base);
        p.set_current = new_max > 0;
        p.current = static_cast<int32_t>(std::clamp<int64_t>(std::llround(share * static_cast<double>(new_max)), 1, std::max<int64_t>(new_max, 1)));
    }
    return p;
}

// The raises of every entity. Not thread-safe: the service guards it.
class Book {
public:
    // Owner `owner` raises entity `e` (identity `id`, as read now) to at least `target`. nullptr with *refusal
    // KILN_MAX_HEALTH_REFUSAL_NO_IDENTITY for an entity Kiln cannot identify (nothing is kept), _FULL when kMaxEntities
    // other entities are raised already. A known entity must be the same one (the service drops another one first).
    // `exactly`: a set instead of a raise. The owner's later call replaces its earlier one of either kind.
    Entry* raise(uint32_t e, uint64_t owner, int32_t target, const Identity& id, uint32_t* refusal, bool exactly = false) {
        *refusal = KILN_MAX_HEALTH_REFUSAL_NONE;
        if (!id.known()) return *refusal = KILN_MAX_HEALTH_REFUSAL_NO_IDENTITY, nullptr;
        auto it = m_.find(e);
        if (it == m_.end()) {
            if (m_.size() >= kMaxEntities) return *refusal = KILN_MAX_HEALTH_REFUSAL_FULL, nullptr;
            it = m_.emplace(e, Entry{}).first;
            it->second.id = id;
        }
        (exactly ? it->second.exact : it->second.targets)[owner] = target;
        (exactly ? it->second.targets : it->second.exact).erase(owner);
        return &it->second;
    }
    Entry* find(uint32_t e) {
        auto it = m_.find(e);
        return it == m_.end() ? nullptr : &it->second;
    }
    // The owner's raise or set of `e` ends (the next plan gives back what no other needs). false: it had none.
    bool release(uint32_t e, uint64_t owner) {
        Entry* en = find(e);
        return en && en->targets.erase(owner) + en->exact.erase(owner) > 0;
    }
    // Every raise and set of `owner` ends; returns how many.
    size_t release_owner(uint64_t owner) {
        size_t n = 0;
        for (auto& [e, en] : m_) n += en.targets.erase(owner) + en.exact.erase(owner);
        return n;
    }
    // After the plan's writes: Kiln's share and the base it saw; an entity with no raise and no share left is forgotten.
    void commit(uint32_t e, const Plan& p, const Reading& after) {
        Entry* en = find(e);
        if (!en) return;
        en->applied = p.bonus;
        en->last_base = after.base;
        en->base_known = true;
        en->last_current = after.current;
        en->last_max = after.max;
        if (!en->held() && en->applied == 0) m_.erase(e);
    }
    void erase(uint32_t e) { m_.erase(e); }
    void clear() { m_.clear(); }
    size_t size() const { return m_.size(); }
    std::vector<uint32_t> entities() const {
        std::vector<uint32_t> v;
        v.reserve(m_.size());
        for (const auto& [e, en] : m_) v.push_back(e);
        return v;
    }

private:
    std::unordered_map<uint32_t, Entry> m_;
};

// The start of every max_health_* call, in order (host-tested): `out`, then a call from inside a game program's step
// (kiln.world's in_program: WRONG_THREAD before any Health read or write), availability, arguments, thread.
struct EnterState {
    bool out_ok = true;            // out set, out->size big enough
    bool in_program = false;       // kiln.world: the calling thread is inside a world program's update / wrap stage
    int attr_state = 1;            // 0 not resolved yet, 1 ready, 2 failed
    bool mh_on = true;             // the modifier slot resolved on this build
    bool health_ok = true;         // the health functions resolved
    bool world_ready = true;       // a server world with its attribute registry
    bool identity_source = true;   // kiln.world's entity reads or kiln.spawn's entity_info are here
    bool write = false;            // raise / release (get reads players and needs no owner)
    uint64_t owner = 0;
    uint32_t entity = 0;
    bool player = false;           // ids 1..1023
    bool on_tick = true;
};
struct EnterResult {
    int32_t rc = KILN_OK;
    uint32_t refusal = KILN_MAX_HEALTH_REFUSAL_NONE;
};
inline EnterResult enter(const EnterState& s) {
    auto no = [](int32_t rc, uint32_t why) { return EnterResult{rc, why}; };
    if (!s.out_ok) return no(KILN_ERR_INVALID_ARGUMENT, KILN_MAX_HEALTH_REFUSAL_NONE);
    if (s.in_program) return no(KILN_ERR_WRONG_THREAD, KILN_MAX_HEALTH_REFUSAL_NONE);
    // availability before the arguments: Kiln.Combat's capability row asks get(0, 0) and reads UNAVAILABLE (off) or
    // INVALID_ARGUMENT (on)
    if (s.attr_state == 2 || (s.attr_state == 1 && !s.mh_on) || !s.health_ok || !s.identity_source)
        return no(KILN_ERR_UNAVAILABLE, KILN_MAX_HEALTH_REFUSAL_UNAVAILABLE);
    if (!s.world_ready || s.attr_state != 1) return no(KILN_ERR_UNAVAILABLE, KILN_MAX_HEALTH_REFUSAL_NO_WORLD);
    if ((s.write && !s.owner) || !s.entity) return no(KILN_ERR_INVALID_ARGUMENT, KILN_MAX_HEALTH_REFUSAL_VALUE);
    if (s.write && s.player) return no(KILN_ERR_INVALID_ARGUMENT, KILN_MAX_HEALTH_REFUSAL_PLAYER);
    if (!s.on_tick) return no(KILN_ERR_WRONG_THREAD, KILN_MAX_HEALTH_REFUSAL_NONE);
    return {};
}

}  // namespace kc::maxhp

// SPDX-License-Identifier: MIT
// gate: binder creatureState (kiln.combat's hit records: where the entity ids of a hit lie, read from the build for combat.cpp)
// kiln.combat's entity pre-test of held hits (since 0.2.0-dev.27, kiln_combat.h hold_filter): the listener's handlers
// watch some entities (managed event filters), so only a hit that names one of them waits a step for them. Header-only,
// so the host test (tests/hold_test.cpp) checks the same code.
#pragma once
#include <algorithm>
#include <cstdint>
#include <cstring>
#include <unordered_set>
#include <vector>

namespace kc {

// The entity fields of a HitCandidate: each a u32 entity or impact id. Since 0.2.0-dev.32.16 they come from the build,
// captured by sigdb from the conclusion's own repeat test and merge key (@combat/HitConclusion.entities:
// combat/hit.target, .root_target, .source, .root_source, .impact; inputs of combat.hits), with no compiled fallback: -1
// until combat.cpp's resolve() reads them, and nothing here runs before it did (combat.hits stays off without them).
// part (since mod API 0.2.80, @combat/ApplyDamage.part: the struck child, saved when applyDamage overwrites target with
// ImpactHierarchy.parentImpactId) is an input of creatures.hit_shapes only: without it a hit names its target, as before.
struct HitFields {
    int64_t target = -1, part = -1, root_target = -1, source = -1, root_source = -1, impact = -1;
    // every required id inside a record of `size` bytes, and `part` too when set (subtraction, not offset + width)
    bool fits(int64_t size) const {
        for (const int64_t o : {target, root_target, source, root_source, impact})
            if (o < 0 || size < 4 || o > size - 4) return false;
        if (part >= 0 && (size < 4 || part > size - 4)) return false;
        return true;
    }
};

// Reads them from the build (`cst`: a constant's value by name, false when it didn't resolve). False: one that hits can't do
// without is missing or outside the record. `part` is never such a one.
template <class Constant>
bool read_hit_fields(HitFields& f, int64_t size, Constant&& cst) {
    if (!cst("combat/hit.part", &f.part) || f.part < 0 || size < 4 || f.part > size - 4) f.part = -1;
    return cst("combat/hit.target", &f.target) && cst("combat/hit.root_target", &f.root_target) &&
           cst("combat/hit.source", &f.source) && cst("combat/hit.root_source", &f.root_source) &&
           cst("combat/hit.impact", &f.impact) && f.fits(size);
}

// The entity a hit physically landed on: when applyDamage propagated a hit from a child collider (handleHits == 0,
// propagateHits == 1 with ImpactHierarchy), it overwrote `target` with the parent and saved the struck child at `part`
// (+0x148). Ordinary hits leave `part` == 0, so we fall back to `target`.
inline uint32_t hit_part_id(const uint8_t* rec, const HitFields& f) {
    if (f.part >= 0) {
        uint32_t p = 0;
        std::memcpy(&p, rec + f.part, 4);
        if (p != 0) return p;
    }
    uint32_t t = 0;
    std::memcpy(&t, rec + f.target, 4);
    return t;
}

// The entities a hit names, as kiln.combat's events report them (fill_from_hit) and as the hold filter tests them: one
// definition for both, so a held hit is always one whose event a filtered handler gets (Kiln.Combat's
// PendingHitEvent.Involves tests these four). target: the entity whose health the hit changes (the root target when the
// record has one: a creature, not its weak spot); part: what the hit landed on (a weak spot, custom hit-shape child
// collider, or the creature itself); attacker: the root source (a player, a creature); source: the direct source (a
// swing's impact, a projectile, the attacker itself). A creature's own attack on a player names the creature as
// attacker: it is a hit about it too.
struct HitEntities {
    uint32_t target, part, attacker, source;
};

inline HitEntities hit_entities(const uint8_t* rec, const HitFields& f) {
    uint32_t t = 0, rt = 0, s = 0, rs = 0;
    std::memcpy(&t, rec + f.target, 4);
    std::memcpy(&rt, rec + f.root_target, 4);
    std::memcpy(&s, rec + f.source, 4);
    std::memcpy(&rs, rec + f.root_source, 4);
    return HitEntities{rt ? rt : t, hit_part_id(rec, f), rs, s};
}

// The conclusion's merge group of a hit record: its root target (else its target) and its impact. The conclusion applies
// one hit per group, the one with the largest abs(healthChange) (docs/re/combat.md), and Kiln reports one event per group.
inline uint64_t hit_group(const uint8_t* rec, const HitFields& f) {
    uint32_t t = 0, rt = 0, imp = 0;
    std::memcpy(&t, rec + f.target, 4);
    std::memcpy(&rt, rec + f.root_target, 4);
    std::memcpy(&imp, rec + f.impact, 4);
    return (static_cast<uint64_t>(rt ? rt : t) << 32) | imp;
}

// The conclusion's repeat test (docs/re/combat.md, "The hit pipeline"): a hit with ignoreConsecutive set (the record's
// byte at `ignore_off`: combat_internal.h HitOffsets::ignore_consecutive) whose impact already hit its target or its root
// target is skipped by the game. already_hit(impact, entity) is the game's alreadyHit on the ImpactSystem. A zone spell
// calls applyDamage on each target in it several times a step; only the calls after its timer cleared the impact's hit
// set are no repeats (its ticks).
template <class AlreadyHit>
inline bool consecutive_repeat(const uint8_t* rec, const HitFields& f, int64_t ignore_off, AlreadyHit&& already_hit) {
    if (!rec[ignore_off]) return false;
    uint32_t t = 0, rt = 0, imp = 0;
    std::memcpy(&t, rec + f.target, 4);
    std::memcpy(&rt, rec + f.root_target, 4);
    std::memcpy(&imp, rec + f.impact, 4);
    return already_hit(imp, t) || (rt && already_hit(imp, rt));
}

// The entities one applied hit counts for (docs/re/combat.md "A held hit and the programs' own filter"): what it landed on
// and, while that passes its hits on (CombatFlags.propagateHits), its parent (ImpactHierarchy; without one the root target),
// up to the root target. A weak spot's hit counts for its creature; a piece of armour with health of its own keeps it, and
// the same swing's blow on the body behind is another hit. passes(entity) -> bool, parent(entity) -> id, 0 for none.
struct CountedEntities {
    static constexpr uint32_t kMax = 6;  // as many as the conclusion's loop
    uint32_t id[kMax] = {};
    uint32_t count = 0;
};
template <class Passes, class Parent>
inline CountedEntities counted_entities(const uint8_t* rec, const HitFields& f, Passes&& passes, Parent&& parent) {
    uint32_t at = 0, root = 0;
    std::memcpy(&at, rec + f.target, 4);
    std::memcpy(&root, rec + f.root_target, 4);
    CountedEntities c;
    while (at && c.count < CountedEntities::kMax) {
        c.id[c.count++] = at;
        if (at == root || !passes(at)) break;
        const uint32_t up = parent(at), next = up ? up : root;
        if (next == at) break;
        at = next;
    }
    return c;
}

// The hits kiln.combat still holds or is about to put back (one step late): their impact counts as having hit the entities
// above, as it would have in the game's own step. Without it a zone's next call, made while its tick waits for
// EntityHurtEvent, is no repeat yet; once the held tick lands in the same conclusion it is one, and the game keeps one of
// the two by size (docs/kiln/services/combat.md "Zone ticks").
class PendingImpacts {
public:
    void add(uint32_t impact, uint32_t entity) { keys_.insert(key(impact, entity)); }
    bool contains(uint32_t impact, uint32_t entity) const { return keys_.count(key(impact, entity)) != 0; }
    bool empty() const { return keys_.empty(); }

private:
    static uint64_t key(uint32_t impact, uint32_t entity) { return (static_cast<uint64_t>(impact) << 32) | entity; }
    std::unordered_set<uint64_t> keys_;
};

class HoldFilter {
public:
    static constexpr uint32_t kMax = 4096;

    // count 0: every hit is held (no filter). True when the filter is another one than before.
    bool set(const uint32_t* ids, uint32_t count) {
        std::vector<uint32_t> next(ids, ids + count);
        std::sort(next.begin(), next.end());
        next.erase(std::unique(next.begin(), next.end()), next.end());
        next.erase(std::remove(next.begin(), next.end(), 0u), next.end());
        const bool all = count == 0;
        if (all == all_ && next == ids_) return false;
        ids_ = std::move(next);
        all_ = all;
        return true;
    }

    bool all() const { return all_; }
    size_t size() const { return ids_.size(); }

    // Whether a watched entity is one of the hit's entities (hit_entities: what its event names).
    bool names(const HitEntities& e) const {
        for (const uint32_t id : {e.target, e.part, e.attacker, e.source})
            if (id && std::binary_search(ids_.begin(), ids_.end(), id)) return true;
        return false;
    }

    // A HitCandidate record (its entity fields `f`): held when the filter is off or names one of its entities.
    bool wants(const uint8_t* rec, const HitFields& f) const { return all_ || names(hit_entities(rec, f)); }

    // Which of one step's entity-hit records (the pending list's kind-0 records, in order) to hold: every record of a
    // merge group (hit_group) the filter names in any of its records. Held record by record, a swing on a watched weak
    // spot would be split: its body record (same impact, same root target) applies at once, and the held weak-spot
    // record is then a repeat of an impact that already hit the creature (the conclusion skips it, and so does Kiln's
    // report), so the handler hears nothing and the damage is the body's, not the group's strongest.
    std::vector<bool> hold(const std::vector<const uint8_t*>& recs, const HitFields& f) const {
        std::vector<bool> out(recs.size(), all_);
        if (all_) return out;
        std::unordered_set<uint64_t> named;
        for (const uint8_t* r : recs)
            if (names(hit_entities(r, f))) named.insert(hit_group(r, f));
        for (size_t i = 0; i < recs.size(); ++i) out[i] = named.count(hit_group(recs[i], f)) != 0;
        return out;
    }

private:
    std::vector<uint32_t> ids_;
    bool all_ = true;
};

}  // namespace kc

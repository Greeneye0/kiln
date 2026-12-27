// SPDX-License-Identifier: MIT
// kiln.combat's entity pre-test of held hits (hold_filter.h, since 0.2.0-dev.27), on the host: which hit records a
// filter holds, the entities each shape of hit names (what its event reports: hit_entities), and that the table only
// grew at its end. The shapes are the ones of managed/tests/Kiln.Contract.Tests/CombatHitShapeTests.cs.
#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <vector>

#include "../hold_filter.h"
#include "services/kiln_combat.h"

using namespace kc;

static int g_fail = 0;
#define CHECK(cond)                                                          \
    do {                                                                     \
        if (!(cond)) {                                                       \
            ++g_fail;                                                        \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #cond);      \
        }                                                                    \
    } while (0)

// The entity fields as the build gives them (since 0.2.0-dev.32.16 sigdb's captures, never compiled in). The test's own
// layout, not a game's: the filter reads where the fields say, so any layout inside the record does.
constexpr HitFields kF = [] {
    HitFields f;
    f.target = 0x14, f.part = 0x54, f.root_target = 0x28, f.source = 0x3C, f.root_source = 0x08, f.impact = 0x50;
    return f;
}();

struct Rec {
    uint8_t b[0x200] = {};
    Rec(uint32_t target, uint32_t root_target, uint32_t source, uint32_t root_source, uint32_t impact = 0,
        uint32_t part = 0) {
        std::memcpy(b + kF.target, &target, 4);
        std::memcpy(b + kF.part, &part, 4);
        std::memcpy(b + kF.root_target, &root_target, 4);
        std::memcpy(b + kF.source, &source, 4);
        std::memcpy(b + kF.root_source, &root_source, 4);
        std::memcpy(b + kF.impact, &impact, 4);
    }
};

// The entities of the owner's guided check (event-filter-test/events.filter-hits, 13 Nov 2026): the player, the watched
// Vukah, the other one; and what hits come from.
constexpr uint32_t kPlayer = 1, kDoll = 17887, kOther = 17888, kWeakSpot = 17889, kSwing = 18001, kClaw = 18002,
                   kOtherClaw = 18003, kArrow = 18004, kArea = 18005;

struct Shape {
    const char* name;
    Rec rec;
    HitEntities want;  // what the event reports: Target, Part, Attacker, Source
};

static const Shape kShapes[] = {
    {"the player's swing on the doll", Rec(kDoll, kDoll, kSwing, kPlayer), {kDoll, kDoll, kPlayer, kSwing}},
    {"the player's swing on the doll's weak spot", Rec(kWeakSpot, kDoll, kSwing, kPlayer), {kDoll, kWeakSpot, kPlayer, kSwing}},
    {"the doll's own attack on the player", Rec(kPlayer, kPlayer, kClaw, kDoll), {kPlayer, kPlayer, kDoll, kClaw}},
    {"the player's arrow on the doll", Rec(kDoll, kDoll, kArrow, kPlayer), {kDoll, kDoll, kPlayer, kArrow}},
    {"the player's spell area on the doll", Rec(kDoll, kDoll, kArea, kPlayer), {kDoll, kDoll, kPlayer, kArea}},
    {"a hit on the doll with no root target", Rec(kDoll, 0, kPlayer, kPlayer), {kDoll, kDoll, kPlayer, kPlayer}},
    {"Kiln's Combat.Damage on the doll (AsGameHit)", Rec(kDoll, kDoll, kPlayer, kPlayer), {kDoll, kDoll, kPlayer, kPlayer}},
    {"the player's swing on the other", Rec(kOther, kOther, kSwing, kPlayer), {kOther, kOther, kPlayer, kSwing}},
    {"the other's attack on the player", Rec(kPlayer, kPlayer, kOtherClaw, kOther), {kPlayer, kPlayer, kOther, kOtherClaw}},
    {"the player's hit propagated from a child hit-shape collider (applyDamage overwrote target to root, saved child at part)",
     Rec(kDoll, kDoll, kArea, kPlayer, 0x1234, kWeakSpot), {kDoll, kWeakSpot, kPlayer, kArea}},
};

static bool names(const HitEntities& e, uint32_t id) {
    return id && (e.target == id || e.part == id || e.attacker == id || e.source == id);
}

// The game's repeat rule and the hits kiln.combat holds (kiln#174 zone ticks).
static void repeats() {
    Rec tick(kDoll, 0, kArea, kPlayer, 0xABC), next(kDoll, 0, kArea, kPlayer, 0xABC), other(kOther, 0, kArea, kPlayer, 0xABC),
        weak(kWeakSpot, kOther, kArea, kPlayer, 0xABC), swing(kDoll, 0, kSwing, kPlayer, 0xDEF);
    constexpr int64_t kIgnore = 0x14D;  // HitOffsets::ignore_consecutive
    tick.b[kIgnore] = next.b[kIgnore] = other.b[kIgnore] = weak.b[kIgnore] = 1;
    auto none = [](uint32_t, uint32_t) { return false; };
    CHECK(!consecutive_repeat(next.b, kF, kIgnore, none));
    PendingImpacts held;
    CHECK(held.empty());
    held.add(0xABC, kDoll);  // the zone's tick, held for EntityHurtEvent
    auto pending = [&](uint32_t imp, uint32_t e) { return held.contains(imp, e); };
    CHECK(consecutive_repeat(next.b, kF, kIgnore, pending));    // the zone's next call on the doll: a repeat
    CHECK(!consecutive_repeat(other.b, kF, kIgnore, pending));  // another target of the zone: no repeat
    CHECK(!held.contains(0xDEF, kDoll) && !held.contains(0xABC, kOther));
    std::printf("repeats: done\n");
}

// What one applied hit counts for: the conclusion's walk from the part it landed on up to its creature.
static void counted() {
    constexpr uint32_t kLimb = 4001;
    const auto walk = [](const Rec& r, uint32_t keeps, uint32_t above_weak_spot) {
        return counted_entities(r.b, kF, [&](uint32_t e) { return e != keeps; }, [&](uint32_t e) { return e == kWeakSpot ? above_weak_spot : 0; });
    };
    const Rec whole(kDoll, kDoll, kArea, kPlayer), alone(kDoll, 0, kArea, kPlayer), weak(kWeakSpot, kOther, kArea, kPlayer);
    const CountedEntities a = walk(whole, 0, 0), b = walk(alone, 0, 0), c = walk(weak, 0, 0), d = walk(weak, 0, kLimb);
    CHECK(a.count == 1 && a.id[0] == kDoll);
    CHECK(b.count == 1 && b.id[0] == kDoll);
    CHECK(c.count == 2 && c.id[0] == kWeakSpot && c.id[1] == kOther);  // no hierarchy of its own: the root target is next
    CHECK(d.count == 3 && d.id[0] == kWeakSpot && d.id[1] == kLimb && d.id[2] == kOther);
    CHECK(walk(weak, kWeakSpot, kLimb).count == 1);  // a piece of armour that keeps its hits
    CHECK(walk(weak, kLimb, kLimb).count == 2);
    const CountedEntities loop = counted_entities(weak.b, kF, [](uint32_t) { return true; }, [](uint32_t e) { return e == kWeakSpot ? kLimb : kWeakSpot; });
    CHECK(loop.count == CountedEntities::kMax);  // a broken hierarchy ends where the game's loop does
    const Rec nobody(0, 0, kArea, kPlayer);
    CHECK(walk(nobody, 0, 0).count == 0);
    std::printf("counted: done\n");
}

// The fields are read only once every one of them is inside the record (combat.cpp's resolve(), damage_core.h's land):
// a lost capture leaves them -1, and nothing is read through them (combat.hits stays off with sigdb's reason).
static void fields() {
    const HitFields unset;
    CHECK(!unset.fits(0x150));
    CHECK(kF.fits(0x58) && !kF.fits(0x57));  // the last byte of `part` (0x54..0x57) inside the record, and one past it
    HitFields no_part = kF;
    no_part.part = -1;
    CHECK(no_part.fits(0x54) && !no_part.fits(0x53));  // optional part unset falls back to target
    HitFields lost = kF;
    lost.impact = -1;  // one capture missing is enough
    CHECK(!lost.fits(0x200));
    HitFields far = kF;
    far.source = INT64_MAX;  // no overflow on a wild offset
    CHECK(!far.fits(0x200));
    HitFields far_part = kF;
    far_part.part = INT64_MAX;
    CHECK(!far_part.fits(0x200));
    CHECK(!kF.fits(0) && !kF.fits(-1));

    // read_hit_fields: what combat.hits can't do without, and `part`, which only hit shapes need
    const auto read = [](const char* gone, int64_t part, int64_t size, HitFields* out) {
        return read_hit_fields(*out, size, [&](const char* name, int64_t* v) {
            if (gone && !std::strcmp(gone, name)) return false;
            const struct { const char* name; int64_t at; } all[] = {
                {"combat/hit.target", kF.target}, {"combat/hit.part", part}, {"combat/hit.root_target", kF.root_target},
                {"combat/hit.source", kF.source}, {"combat/hit.root_source", kF.root_source}, {"combat/hit.impact", kF.impact}};
            for (const auto& f : all)
                if (!std::strcmp(f.name, name)) return *v = f.at, true;
            return false;
        });
    };
    HitFields all, without, wild, broken;
    CHECK(read(nullptr, kF.part, 0x150, &all) && all.part == kF.part && all.impact == kF.impact);
    CHECK(read("combat/hit.part", kF.part, 0x150, &without) && without.part == -1);  // hits stay on
    const Rec weak(kDoll, kDoll, kSwing, kPlayer, 0, kWeakSpot);
    CHECK(hit_part_id(weak.b, without) == kDoll && hit_part_id(weak.b, all) == kWeakSpot);
    CHECK(read(nullptr, 0x150, 0x150, &wild) && wild.part == -1);  // outside the record: as if it were missing
    for (const char* need : {"combat/hit.target", "combat/hit.root_target", "combat/hit.source", "combat/hit.root_source", "combat/hit.impact"})
        CHECK(!read(need, kF.part, 0x150, &broken));
    std::printf("fields: done\n");
}

int main() {
    fields();
    repeats();
    counted();
    HoldFilter f;
    const Rec doll(100, 100, 7, 7), weakspot(101, 100, 7, 7), other(200, 200, 7, 7), byDoll(200, 200, 100, 100), nothing(0, 0, 0, 0);
    // off (the default, and count 0): every hit is held
    CHECK(f.all() && f.wants(doll.b, kF) && f.wants(other.b, kF) && f.wants(nothing.b, kF));
    // one watched doll: its hits (also on a weak spot of it, and the hits it deals), nothing else
    const uint32_t one[] = {100};
    CHECK(f.set(one, 1));                 // another filter than before
    CHECK(!f.set(one, 1));                // the same again: nothing changed (it is pushed at every added subscription)
    CHECK(!f.all() && f.size() == 1);
    CHECK(f.wants(doll.b, kF));
    CHECK(f.wants(weakspot.b, kF));
    CHECK(f.wants(byDoll.b, kF));
    CHECK(!f.wants(other.b, kF));
    CHECK(!f.wants(nothing.b, kF));
    // duplicates and 0 are dropped; several entities
    const uint32_t many[] = {300, 0, 200, 300};
    CHECK(f.set(many, 4));
    CHECK(f.size() == 2 && f.wants(other.b, kF) && !f.wants(doll.b, kF));
    const uint32_t same[] = {200, 300};
    CHECK(!f.set(same, 2));               // the same entities in another order, without the duplicates
    // back to every hit
    CHECK(f.set(nullptr, 0));
    CHECK(!f.set(nullptr, 0));
    CHECK(f.all() && f.wants(other.b, kF));

    // Every shape of hit: the entities its event reports, and the hold agrees with them for every watched entity. A hit
    // is about an entity when the entity is its target, the part hit, its attacker or its source; the doll's own attack
    // on the player is about the doll (Target the player, Attacker the doll), which is what the owner's check got.
    const uint32_t watched[] = {kDoll, kPlayer, kOther, kWeakSpot, kSwing, kClaw, kArrow, kArea, 99999};
    for (const Shape& s : kShapes) {
        const HitEntities e = hit_entities(s.rec.b, kF);
        const bool same = e.target == s.want.target && e.part == s.want.part && e.attacker == s.want.attacker &&
                          e.source == s.want.source;
        if (!same) {
            ++g_fail;
            std::printf("FAIL %s: entities %u/%u/%u/%u, want %u/%u/%u/%u\n", s.name, e.target, e.part, e.attacker,
                        e.source, s.want.target, s.want.part, s.want.attacker, s.want.source);
        }
        for (const uint32_t w : watched) {
            HoldFilter one_entity;
            one_entity.set(&w, 1);
            if (one_entity.wants(s.rec.b, kF) != names(s.want, w)) {
                ++g_fail;
                std::printf("FAIL %s: watching %u the hold says %d, the event names it: %d\n", s.name, w,
                            one_entity.wants(s.rec.b, kF), names(s.want, w));
            }
        }
    }
    // the owner's case spelled out: a filter on the doll holds its own attack on the player and both kinds of hit on it,
    // and nothing between the player and the other Vukah
    {
        HoldFilter d;
        d.set(&kDoll, 1);
        CHECK(d.wants(kShapes[0].rec.b, kF) && d.wants(kShapes[1].rec.b, kF) && d.wants(kShapes[2].rec.b, kF));
        CHECK(hit_entities(kShapes[2].rec.b, kF).target == kPlayer && hit_entities(kShapes[2].rec.b, kF).attacker == kDoll);
        CHECK(!d.wants(kShapes[7].rec.b, kF) && !d.wants(kShapes[8].rec.b, kF));
    }

    // One impact's merge group is held whole (Codex review, dev.27): a handler watches only a weak spot W of creature R;
    // the swing makes a record on W (root R, 10 damage) and one on R itself (5 damage), same impact. Held record by
    // record, the body record would apply at once and the held weak-spot record be skipped as a repeat of an impact that
    // already hit R: no event, and 5 damage instead of the group's 10. Held as a group, the conclusion merges it as
    // without a filter.
    {
        constexpr uint32_t kW = 17889, kR = 17887, kSwingImpact = 0x01000002, kOtherImpact = 0x01000003;
        const Rec onW(kW, kR, kSwing, kPlayer, kSwingImpact), onR(kR, kR, kSwing, kPlayer, kSwingImpact),
            again(kR, kR, kSwing, kPlayer, kOtherImpact), elsewhere(kOther, kOther, kSwing, kPlayer, kSwingImpact);
        HoldFilter w;
        w.set(&kW, 1);
        CHECK(w.wants(onW.b, kF) && !w.wants(onR.b, kF));  // the records alone: only the weak spot's names W
        CHECK(hit_group(onW.b, kF) == hit_group(onR.b, kF) && hit_group(onR.b, kF) != hit_group(again.b, kF) &&
              hit_group(onR.b, kF) != hit_group(elsewhere.b, kF));
        const std::vector<const uint8_t*> step = {onR.b, elsewhere.b, onW.b, again.b};
        const std::vector<bool> held = w.hold(step, kF);
        CHECK(held.size() == 4);
        CHECK(held[0] && held[2]);    // the whole group of the swing on R, the body's record too
        CHECK(!held[1] && !held[3]);  // another impact on R and the same impact on another creature apply at once
        HoldFilter off;               // no filter: every record, as before
        const std::vector<bool> all = off.hold(step, kF);
        CHECK(all.size() == 4 && all[0] && all[1] && all[2] && all[3]);
        CHECK(w.hold({}, kF).empty());
    }

    // the table grew at its end only: v2's last function, then hold_filter
    CHECK(offsetof(KilnCombatApi, hold_filter) == offsetof(KilnCombatApi, attribute_add) + sizeof(void*));
    // then dev.32's owner-taking writes (G7) after it, the table's end
    CHECK(offsetof(KilnCombatApi, set_health_by) == offsetof(KilnCombatApi, hold_filter) + sizeof(void*));
    // then 0.2.0-dev.32.11's max health (raise, release, get), the table's end
    CHECK(offsetof(KilnCombatApi, max_health_raise) == offsetof(KilnCombatApi, attribute_add_by) + sizeof(void*));
    CHECK(offsetof(KilnCombatApi, hit_subscribe) == offsetof(KilnCombatApi, max_health_get) + sizeof(void*));
    // then 0.2.0-dev.32.37's drop_claim (kiln#244), the table's end
    CHECK(offsetof(KilnCombatApi, drop_claim) == offsetof(KilnCombatApi, environment_status) + sizeof(void*));
    CHECK(offsetof(KilnCombatApi, shroud_time_available) == offsetof(KilnCombatApi, drop_claim) + sizeof(void*));
    CHECK(sizeof(KilnCombatApi) == offsetof(KilnCombatApi, restore_shroud_time_by) + sizeof(void*));
    std::printf("hold_test: %zu hit shapes, %s\n", sizeof kShapes / sizeof kShapes[0], g_fail ? "FAILED" : "ok");
    return g_fail ? 1 : 0;
}

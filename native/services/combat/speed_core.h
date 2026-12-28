// SPDX-License-Identifier: MIT
// gate: binder creatureState (kiln.combat.speed's decisions: Kiln's own rates applied inside the game's code paths)
// kiln.combat.speed's logic without the game (header-only, so tests/speed_test.cpp checks the same code on the host):
// the rate table (kinds, since 0.2.0-dev.32.9 the game's weapon classes as a second layer, since 0.2.0-dev.32.37 item
// factors as a third), Kiln's routes (which action is Melee, Bow or Tool), the clock, graph and bow arithmetic, the per-run
// action records and graph bindings, and the bodies of the four mid hooks over a register block. action_speed.cpp binds
// them to the game (kiln.hooks links, kiln.world wraps, kiln.items, kiln.client). Evidence: docs/re/action-speed.md.
#pragma once
#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstdio>
#include <cstdint>
#include <cstring>
#include <memory>
#include <mutex>
#include <string>
#include <thread>
#include <utility>
#include <vector>

#include "kiln_api.h"
#include "services/kiln_action_speed.h"
#include "services/kiln_hooks.h"

namespace kc::speed {

// Every action kind the rates hold (melee, bow, tool, and since 0.2.0-dev.32.37 staff and wand). An item's kind is one of
// the first three (kItemKinds): a ranged item's actions are a bow's, a staff's or a wand's by the actor's ranged weapon type.
constexpr int kKinds = KILN_ACTION_KINDS_ALL;
constexpr int kItemKinds = KILN_ACTION_KINDS;
constexpr int kNone = -1;
constexpr uint32_t kPlayerMax = 1023;  // the engine's player entity range is 1..1023 (EntityId.IsPlayer)
inline bool is_player(uint32_t e) { return e >= 1 && e <= kPlayerMax; }

// ---- the runs a hook can be in (marked by kiln.world wrap stages around the game's update) ----
enum Scope : uint8_t { kScopeNone = 0, kAuthority = 1, kPrediction = 2, kPresentation = 3, kScopes = 4 };
enum Program : uint8_t {
    kProgNone = 0, kProgSim = 1, kProgGraph = 2, kProgRanged = 3,
    // the melee sampler's programs (server world only; sampler_bind.h)
    kProgSlots = 4, kProgCollider = 5, kProgImpact = 6,
    // actor_basics: SetActionOportunity store (server and prediction worlds; since 0.2.0-dev.33.42)
    kProgBasics = 7,
};
struct Mark {
    uint8_t scope = kScopeNone;
    uint8_t program = kProgNone;
    uint32_t step = 0;  // the world's step (KilnGameSlice.step), low 32 bits
};

// ---- the game's enums ----
// The keen::actor::ActionSequenceTrigger numbers the routes compare and keen::ranged_weapon::WeaponType's Bow: since
// 0.2.0-dev.32.16 by name from the build's reflection at on_ready (action_speed.cpp), never compiled in. -1: not read yet,
// or the build lacks the name; a trigger (u16) or a weapon type (u8) never equals -1, so that route keeps the game's
// timing. Primary, Primary_Tap, Primary_Hold and Heavy are the attacks; Tool and SpecialAbility a tool's own swings (the
// axe's and the pickaxe's skill swing; a weapon's special is not classified); ExternalAbortAndOverride is how
// server_player_ranged_weapon starts the shot and its recovery with the bow (RangedWeapon.triggerWeaponInstance) as the
// used item (docs/re/actionspeed-audit.md; falls and deaths use it too, without an item).
struct Routes {
    int32_t primary = -1, primary_tap = -1, primary_hold = -1, heavy = -1, tool = -1, special_ability = -1,
            external_override = -1;
    int32_t bow = -1;  // keen::ranged_weapon::WeaponType Bow
    int32_t staff = -1, wand = -1;  // ... Staff and Wand (since 0.2.0-dev.32.37)
    bool complete() const {
        return primary >= 0 && primary_tap >= 0 && primary_hold >= 0 && heavy >= 0 && tool >= 0 && special_ability >= 0 &&
               external_override >= 0 && bow >= 0 && staff >= 0 && wand >= 0;
    }
};

// The action kind of a ranged weapon type (the actor's, as the bow site saw it): Bow, Staff or Wand by the build's numbers,
// kNone for -1 (never seen), a number the build lacks a name for, or a type the routes do not know.
inline int ranged_kind(int ranged_type, const Routes& r) {
    if (ranged_type < 0) return kNone;
    if (ranged_type == r.bow) return KILN_ACTION_BOW;
    if (ranged_type == r.staff) return KILN_ACTION_STAFF;
    if (ranged_type == r.wand) return KILN_ACTION_WAND;
    return kNone;
}
enum EquipSlot : uint8_t { kSlotMelee = 1, kSlotTool = 2, kSlotBuildTool = 3, kSlotMidRange = 4, kSlotRange = 5 };

// keen::ItemFlag bits (KilnItemInfo.item_flags, reflected on 26430625): HasPIDE (an item entity of its own) and
// IsTerraformer (the item digs or shapes terrain)
constexpr uint32_t kFlagHasPide = 1u << 1, kFlagTerraformer = 1u << 7;

// The item part of the routes: an item's equipment slot type and ItemFlag bits to the kind its actions can be (Bow = any
// ranged weapon; the actor's ranged weapon type decides at classification: Bow, Staff or Wand). Pickaxes sit in the BuildTool slot
// (Tool_T1_Pickaxe_Scrap_Grassland, category BuildTools: HasPIDE, IsTerraformer, IsSalvageable), next to the Construction
// Hammer and the blueprint shapes (no item entity) and the water containers (an item entity for their fuel, UsesFuel, but
// no terraformer): a BuildTool item is a tool only when it is gear that digs.
inline int item_kind_of(uint8_t slot, uint32_t item_flags) {
    switch (slot) {
    case kSlotMelee: return KILN_ACTION_MELEE;
    case kSlotTool: return KILN_ACTION_TOOL;
    case kSlotBuildTool:
        return (item_flags & (kFlagHasPide | kFlagTerraformer)) == (kFlagHasPide | kFlagTerraformer) ? KILN_ACTION_TOOL : kNone;
    case kSlotMidRange:
    case kSlotRange: return KILN_ACTION_BOW;
    default: return kNone;
    }
}

// Kiln's routes: the running action's trigger, its used item's kind and the actor's ranged weapon type to an action
// kind, or kNone (the game's timing). Blocks, parries, dodges, interactions and anything without a classified item stay
// out. A ranged item's draw or cast (a Primary trigger) and its shot (the ranged program's override) are the kind of the
// actor's ranged weapon type: Bow, and since 0.2.0-dev.32.37 Staff and Wand.
// ranged_type: the actor's WeaponType as the bow site last saw it, -1 when never (RangedTypes). The numbers are the
// build's (Routes): one the build lacks matches no trigger, and its actions keep the game's timing.
inline int classify(uint16_t trigger, int item_kind, int ranged_type, const Routes& r) {
    const int t = trigger;
    const bool primary = t == r.primary || t == r.primary_tap || t == r.primary_hold;
    const bool attack = primary || t == r.heavy;
    switch (item_kind) {
    case KILN_ACTION_MELEE: return attack ? KILN_ACTION_MELEE : kNone;
    case KILN_ACTION_TOOL: return attack || t == r.tool || t == r.special_ability ? KILN_ACTION_TOOL : kNone;
    case KILN_ACTION_BOW:
        // the draw or cast (a Primary trigger of the weapon's own sequences) and the shot (the ranged program's override)
        return primary || t == r.external_override ? ranged_kind(ranged_type, r) : kNone;
    default: return kNone;
    }
}

// ---- arithmetic ----
inline bool valid_rate(float r) { return std::isfinite(r); }
inline float clamp_rate(float r) { return std::clamp(r, KILN_ACTION_SPEED_MIN, KILN_ACTION_SPEED_MAX); }
constexpr int64_t kTimeLimit = INT64_C(1) << 56;  // larger magnitudes are the game's sentinels (±INT64_MAX): untouched
constexpr float kSamplingAbove = 2.0f;  // Kiln.ActionSpeed.MeleeSamplingAbove: the melee sampler works above this rate

// A step longer than this keeps the game's time: a stall (a save, a hitch) is not multiplied into seconds of an action in
// one step. Combat And Attack Tweaks gates the same way (ScaleStep: 0 < ns <= 250 ms; ScalePoseDelta: 0 < s <= 0.25);
// neither caps the scaled value, so at 10x a 41 ms step becomes 0.41 s.
constexpr int64_t kStepLimitNs = 250'000'000;
constexpr float kDeltaLimitS = 0.25f;

// The step's elapsed sequence time (signed ns) at `rate`. Zero, negative, sentinel values and steps over kStepLimitNs are
// the game's.
inline int64_t scale_elapsed(int64_t ns, float rate) {
    if (rate == 1.0f || ns <= 0 || ns > kStepLimitNs) return ns;
    const double v = std::round(static_cast<double>(ns) * rate);
    return v >= static_cast<double>(kTimeLimit) ? kTimeLimit - 1 : std::max<int64_t>(1, static_cast<int64_t>(v));
}

// A bow duration (charge or fire, ns) at `rate`: divided, at least 1 ns. Non-positive and sentinel values are the game's.
inline int64_t divide_duration(int64_t ns, float rate) {
    if (rate == 1.0f || ns <= 0 || ns >= kTimeLimit) return ns;
    const double v = std::round(static_cast<double>(ns) / rate);
    return v < 1.0 ? 1 : v >= static_cast<double>(kTimeLimit) ? kTimeLimit - 1 : static_cast<int64_t>(v);
}

// The graph evaluator's prepared delta (seconds) at `rate`. Zero, negative, NaN and deltas over kDeltaLimitS are the game's.
inline float scale_delta(float s, float rate) { return rate == 1.0f || !(s > 0.0f) || !(s <= kDeltaLimitS) ? s : s * rate; }

// Combo hand-over time (keen::actor::SetActionOportunity followUpTime -> FollowUp.localExecutionTime, ns) at `factor`.
// No balance floor or cap: 0.0 hands over immediately once SetActionOportunity runs, 1.0 is untouched, >1 delays.
// Non-positive and sentinel values (>= kTimeLimit) keep the game's value; results saturate below kTimeLimit.
inline int64_t scale_follow_up_time(int64_t ns, float factor) {
    if (factor == 1.0f || ns <= 0 || ns >= kTimeLimit || !std::isfinite(factor)) return ns;
    if (factor <= 0.0f) return 0;
    const double v = std::round(static_cast<double>(ns) * static_cast<double>(factor));
    if (!std::isfinite(v) || v >= static_cast<double>(kTimeLimit)) return kTimeLimit - 1;
    return v <= 0.0 ? 0 : static_cast<int64_t>(v);
}

// Single trigger bucket (0..3) for a SetActionOportunity follow-up trigger (since 0.2.0-dev.33.42).
inline uint8_t combo_trigger_bit(uint16_t trigger, const Routes& r) {
    const int t = trigger;
    if (t == r.primary || t == r.primary_tap || t == r.primary_hold) return 0;  // Primary
    if (t == r.heavy) return 1;                                                  // Heavy
    if (t == r.special_ability) return 2;                                        // Special
    return 3;                                                                    // Other
}

inline uint32_t bits(float f) {
    uint32_t u;
    std::memcpy(&u, &f, 4);
    return u;
}
inline float from_bits(uint32_t u) {
    float f;
    std::memcpy(&f, &u, 4);
    return f;
}
constexpr uint32_t kOneBits = 0x3F800000u;

// ---- an item factor table (since 0.2.0-dev.32.37): item -> rate, sorted, fixed storage, read by the hooks on any thread ----
// Writers (the tick thread, serialised by the caller's lock) publish under a sequence lock; a reader retries while a write
// is under way, so it sees the old or the new table, never a mix. Bounded (KILN_ACTION_ITEM_RATES_MAX rows), no allocation.
// Each row holds its item and rate in one word, so a reader never pairs an item with another item's rate. Rows at 1 are
// never stored. Owners (the items registry's writer per item) are kept beside the rows for registry_item_rate.
class ItemRates {
public:
    static constexpr uint32_t kMax = KILN_ACTION_ITEM_RATES_MAX;

    // Replaces every row (validated by the caller: items non-zero and distinct, rates finite). Rows at 1 after clamping
    // are dropped.
    void replace(const KilnActionItemRate* rows, uint32_t count) {
        uint32_t n = 0;
        for (uint32_t i = 0; i < count && n < kMax; ++i) {
            const float r = clamp_rate(rows[i].rate);
            if (r != 1.0f) scratch_[n++] = Row{rows[i].item, r, 0};
        }
        std::sort(scratch_, scratch_ + n, [](const Row& a, const Row& b) { return a.item < b.item; });
        publish(n);
    }

    // One item's rate and owner (1: remove it). false: the table is full (nothing changes).
    bool put(uint32_t item, float rate, KilnOwner owner) {
        const uint32_t n = n_.load(std::memory_order_relaxed);
        uint32_t lo = 0;
        while (lo < n && item_of(rows_[lo].load(std::memory_order_relaxed)) < item) ++lo;
        const bool found = lo < n && item_of(rows_[lo].load(std::memory_order_relaxed)) == item;
        if (rate == 1.0f && !found) return true;
        if (!found && n >= kMax) return false;
        uint32_t m = 0;
        for (uint32_t i = 0; i < n; ++i) {
            if (i == lo) {
                if (rate != 1.0f) scratch_[m++] = Row{item, rate, owner};
                if (found) continue;
            }
            const uint64_t w = rows_[i].load(std::memory_order_relaxed);
            scratch_[m++] = Row{item_of(w), from_bits(static_cast<uint32_t>(w)), owners_[i]};
        }
        if (lo == n && rate != 1.0f) scratch_[m++] = Row{item, rate, owner};
        publish(m);
        return true;
    }

    // The item's rate (1: none). Any thread.
    float get(uint32_t item) const {
        if (!item) return 1.0f;
        for (uint32_t tries = 0;; ++tries) {
            if (tries > 64) std::this_thread::yield();  // a write is under way (a whole table: microseconds)
            const uint32_t s1 = seq_.load(std::memory_order_acquire);
            if (s1 & 1u) continue;
            const uint32_t n = std::min(n_.load(std::memory_order_acquire), kMax);
            uint32_t lo = 0, hi = n;
            uint64_t hit = 0;
            while (lo < hi) {
                const uint32_t mid = lo + (hi - lo) / 2;
                const uint64_t w = rows_[mid].load(std::memory_order_acquire);
                const uint32_t it = item_of(w);
                if (it == item) {
                    hit = w;
                    break;
                }
                if (it < item) lo = mid + 1;
                else hi = mid;
            }
            // the loads above are acquires: one that saw this write's row also sees its odd sequence number here
            if (seq_.load(std::memory_order_relaxed) != s1) continue;
            return hit ? from_bits(static_cast<uint32_t>(hit)) : 1.0f;
        }
    }

    // The item's owner (0: none, or no such row). Writers' thread or under the caller's lock.
    KilnOwner owner(uint32_t item) const {
        const uint32_t n = n_.load(std::memory_order_relaxed);
        for (uint32_t i = 0; i < n; ++i)
            if (item_of(rows_[i].load(std::memory_order_relaxed)) == item) return owners_[i];
        return 0;
    }

    uint32_t size() const { return n_.load(std::memory_order_relaxed); }
    bool empty() const { return size() == 0; }
    uint32_t generation() const { return gen_.load(std::memory_order_relaxed); }

    // Copies up to cap rows in item order (under the caller's lock); returns how many there are.
    uint32_t copy(KilnActionItemRate* out, uint32_t cap) const {
        const uint32_t n = n_.load(std::memory_order_relaxed);
        for (uint32_t i = 0; i < n && i < cap && out; ++i) {
            const uint64_t w = rows_[i].load(std::memory_order_relaxed);
            out[i] = KilnActionItemRate{item_of(w), from_bits(static_cast<uint32_t>(w))};
        }
        return n;
    }

    // Row i (under the caller's lock): item and rate.
    void at(uint32_t i, uint32_t* item, float* rate) const {
        const uint64_t w = rows_[i].load(std::memory_order_relaxed);
        *item = item_of(w), *rate = from_bits(static_cast<uint32_t>(w));
    }

private:
    struct Row {
        uint32_t item;
        float rate;
        KilnOwner owner;
    };
    static uint32_t item_of(uint64_t w) { return static_cast<uint32_t>(w >> 32); }
    void publish(uint32_t n) {
        const uint32_t s = seq_.load(std::memory_order_relaxed);
        seq_.store(s + 1, std::memory_order_relaxed);
        // release stores: none of them moves before the odd sequence number (a seqlock without fences, so TSan follows it)
        for (uint32_t i = 0; i < n; ++i) {
            rows_[i].store((static_cast<uint64_t>(scratch_[i].item) << 32) | bits(scratch_[i].rate), std::memory_order_release);
            owners_[i] = scratch_[i].owner;
        }
        n_.store(n, std::memory_order_release);
        seq_.store(s + 2, std::memory_order_release);
        gen_.fetch_add(1, std::memory_order_relaxed);
    }
    std::atomic<uint32_t> seq_{0}, n_{0}, gen_{0};
    std::atomic<uint64_t> rows_[kMax] = {};
    KilnOwner owners_[kMax] = {};
    Row scratch_[kMax];
};

// ---- the rate table: effective rates (every mod's product, from Kiln.ActionSpeed), read by the hooks on any thread ----
class RateTable {
public:
    static constexpr uint32_t kSlots = 64;  // players with rates of their own (a world holds 16)

    // Replaces the table (set_rates: the first three kinds; staffs and wands at 1). false: a bad argument (nothing
    // changes). *any = a rate other than 1 is set now.
    bool set(const float defaults[KILN_ACTION_KINDS], const KilnActionRate* players, uint32_t count, bool* any) {
        if (!defaults || (count && !players) || count > kSlots) return false;
        KilnEntity e[kSlots] = {};
        float r[kSlots * KILN_ACTION_KINDS] = {};
        for (uint32_t i = 0; i < count; ++i) {
            e[i] = players[i].entity;
            std::memcpy(r + i * KILN_ACTION_KINDS, players[i].rate, sizeof players[i].rate);
        }
        return set_n(KILN_ACTION_KINDS, defaults, e, r, count, any);
    }

    // Replaces the table for `kinds` kinds (KILN_ACTION_KINDS..kKinds; a kind past them is 1): defaults[kinds], and
    // entities[i] with rates[i * kinds + k] (set_rates_n, since 0.2.0-dev.32.37). false: a bad argument (nothing changes).
    bool set_n(uint32_t kinds, const float* defaults, const KilnEntity* entities, const float* rates, uint32_t count, bool* any) {
        if (kinds < KILN_ACTION_KINDS || kinds > static_cast<uint32_t>(kKinds)) return false;
        if (!defaults || (count && (!entities || !rates)) || count > kSlots) return false;
        const int n = static_cast<int>(kinds);
        float d[kKinds];
        for (int k = 0; k < kKinds; ++k) {
            if (k < n && !valid_rate(defaults[k])) return false;
            d[k] = k < n ? clamp_rate(defaults[k]) : 1.0f;
        }
        for (uint32_t i = 0; i < count; ++i) {
            if (!is_player(entities[i])) return false;
            for (uint32_t j = 0; j < i; ++j)
                if (entities[j] == entities[i]) return false;
            for (int k = 0; k < n; ++k)
                if (!valid_rate(rates[i * kinds + k])) return false;
        }
        std::lock_guard lock(mu_);
        bool scaling = false;
        for (int k = 0; k < kKinds; ++k) {
            defaults_[k].store(bits(d[k]), std::memory_order_relaxed);
            scaling |= d[k] != 1.0f;
        }
        // entities that keep a slot keep it (readers see their old or new rates, never another entity's)
        for (auto& s : slots_) {
            const uint32_t e = s.entity.load(std::memory_order_relaxed);
            if (!e) continue;
            if (!find(entities, count, e)) s.entity.store(0, std::memory_order_release);
        }
        for (uint32_t i = 0; i < count; ++i) {
            Slot* s = slot_of(entities[i]);
            if (!s) s = free_slot();
            if (!s) return false;  // cannot happen: count <= kSlots and departures were freed above
            for (int k = 0; k < kKinds; ++k) {
                const float r = k < n ? clamp_rate(rates[i * kinds + k]) : 1.0f;
                s->rate[k].store(bits(r), std::memory_order_relaxed);
                scaling |= r != 1.0f;
            }
            s->entity.store(entities[i], std::memory_order_release);
        }
        players_ = count;
        kinds_scaling_.store(scaling, std::memory_order_release);
        refresh_locked();
        *any = scaling_.load(std::memory_order_relaxed);
        return true;
    }

    // Some player's effective melee rate is above kSamplingAbove (2.0): the melee sampler's links are wanted.
    bool melee_fast() const { return melee_fast_.load(std::memory_order_relaxed); }

    // A rate other than 1 is set somewhere: the hooks' first test.
    bool scaling() const { return scaling_.load(std::memory_order_relaxed); }

    float rate(uint32_t entity, int kind) const {
        if (kind < 0 || kind >= kKinds || !is_player(entity)) return 1.0f;
        for (const auto& s : slots_)
            if (s.entity.load(std::memory_order_acquire) == entity) return from_bits(s.rate[kind].load(std::memory_order_relaxed));
        return from_bits(defaults_[kind].load(std::memory_order_relaxed));
    }
    float default_rate(int kind) const { return from_bits(defaults_[kind].load(std::memory_order_relaxed)); }
    uint32_t players() const { return players_; }

    // ---- the weapon class layer (since 0.2.0-dev.32.9) ----

    // Replaces the class layer (rows: entity 0 = every player, else a player; class 1..kClasses). false: a bad argument
    // (nothing changes). *any = a rate other than 1 is set now (kinds or classes).
    bool set_classes(const KilnActionClassRate* rows, uint32_t count, bool* any) {
        if ((count && !rows) || count > KILN_ACTION_CLASS_RATES_MAX) return false;
        uint32_t players = 0;
        for (uint32_t i = 0; i < count; ++i) {
            const auto& r = rows[i];
            if ((r.entity != 0 && !is_player(r.entity)) || r.weapon_class < 1 || r.weapon_class > kClasses || !valid_rate(r.rate))
                return false;
            for (uint32_t j = 0; j < i; ++j)
                if (rows[j].entity == r.entity && rows[j].weapon_class == r.weapon_class) return false;
            bool seen = r.entity == 0;
            for (uint32_t j = 0; j < i && !seen; ++j) seen = rows[j].entity == r.entity;
            if (!seen) ++players;
        }
        if (players > kSlots) return false;
        std::lock_guard lock(mu_);
        bool scaling = false;
        float cdef[kClasses + 1];
        for (auto& v : cdef) v = 1.0f;
        for (uint32_t i = 0; i < count; ++i)
            if (rows[i].entity == 0) cdef[rows[i].weapon_class] = clamp_rate(rows[i].rate);
        for (uint32_t c = 1; c <= kClasses; ++c) {
            class_defaults_[c].store(bits(cdef[c]), std::memory_order_relaxed);
            scaling |= cdef[c] != 1.0f;
        }
        // entities that keep class rows keep their slot (readers see old or new rates, never another entity's)
        for (auto& cs : class_slots_) {
            const uint32_t e = cs.entity.load(std::memory_order_relaxed);
            if (!e) continue;
            bool keep = false;
            for (uint32_t i = 0; i < count && !keep; ++i) keep = rows[i].entity == e;
            if (!keep) cs.entity.store(0, std::memory_order_release);
        }
        for (uint32_t i = 0; i < count; ++i) {
            const uint32_t e = rows[i].entity;
            if (!e) continue;
            ClassSlot* cs = class_slot_of(e);
            if (!cs) {
                cs = free_class_slot();
                if (!cs) return false;  // cannot happen: at most kSlots entities, departures were freed above
                for (auto& m : cs->own) m.store(0, std::memory_order_relaxed);
            }
            uint32_t mask = 0;
            for (uint32_t j = 0; j < count; ++j)
                if (rows[j].entity == e) {
                    const float r = clamp_rate(rows[j].rate);
                    cs->rate[rows[j].weapon_class].store((static_cast<uint64_t>(e) << 32) | bits(r), std::memory_order_relaxed);
                    mask |= 1u << (rows[j].weapon_class - 1);
                    scaling |= r != 1.0f;
                }
            cs->own[0].store(mask, std::memory_order_relaxed);
            cs->entity.store(e, std::memory_order_release);
        }
        classes_scaling_.store(scaling, std::memory_order_release);
        class_rows_ = count;
        refresh_locked();
        *any = scaling_.load(std::memory_order_relaxed);
        return true;
    }

    // The class layer's rate for an entity: its own row, else the class's default, else 1. Class 0 (none) is 1.
    float class_rate(uint32_t entity, uint32_t klass) const {
        if (klass < 1 || klass > kClasses || !is_player(entity)) return 1.0f;
        for (const auto& cs : class_slots_)
            if (cs.entity.load(std::memory_order_acquire) == entity) {
                if (cs.own[0].load(std::memory_order_relaxed) >> (klass - 1) & 1) {
                    const uint64_t row = cs.rate[klass].load(std::memory_order_relaxed);
                    // A worker may have read the entity just before a departure reused this slot. Read its owner
                    // together with the rate, so that race can never apply a different player's multiplier.
                    if (static_cast<uint32_t>(row >> 32) == entity) return from_bits(static_cast<uint32_t>(row));
                }
                break;
            }
        return from_bits(class_defaults_[klass].load(std::memory_order_relaxed));
    }

    // The rate of a classified step: the kind's rate times the item's class rate, clamped to [MIN, MAX].
    float rate(uint32_t entity, int kind, uint32_t klass) const {
        const float k = rate(entity, kind);
        if (!klass) return k;
        const float c = class_rate(entity, klass);
        return c == 1.0f ? k : clamp_rate(k * c);
    }

    // The rate of a classified step with its used item (since 0.2.0-dev.32.37): kind x class x item factor, clamped.
    float rate(uint32_t entity, int kind, uint32_t klass, uint32_t item) const {
        const float k = rate(entity, kind);
        const float c = klass ? class_rate(entity, klass) : 1.0f;
        const float i = item_rate(item);
        return c == 1.0f && i == 1.0f ? k : clamp_rate(k * c * i);
    }

    // ---- the item layer (since 0.2.0-dev.32.37) ----

    // The item factor: the mods' layer times the items registry's (not on a guest: its mods' layer is the server's
    // effective one), clamped to [MIN, MAX]. 1 for an item without either.
    float item_rate(uint32_t item) const {
        if (!item || !items_scaling_.load(std::memory_order_relaxed)) return 1.0f;
        const float m = mod_items_.get(item);
        const float r = remote_.load(std::memory_order_relaxed) ? 1.0f : registry_items_.get(item);
        return m == 1.0f && r == 1.0f ? 1.0f : clamp_rate(m * r);
    }

    // Replaces the mods' item layer. false: a bad argument (nothing changes). *any = a rate other than 1 is set now.
    bool set_items(const KilnActionItemRate* rows, uint32_t count, bool* any) {
        if ((count && !rows) || count > ItemRates::kMax) return false;
        for (uint32_t i = 0; i < count; ++i) {
            if (!rows[i].item || !valid_rate(rows[i].rate)) return false;
            for (uint32_t j = 0; j < i; ++j)
                if (rows[j].item == rows[i].item) return false;
        }
        std::lock_guard lock(mu_);
        mod_items_.replace(rows, count);
        refresh_items_locked();
        refresh_locked();
        *any = scaling_.load(std::memory_order_relaxed);
        return true;
    }

    // The items registry's factor for one item (1 removes it) and whose it is. false: the table is full.
    bool set_registry_item(uint32_t item, float rate, KilnOwner owner, bool* any) {
        std::lock_guard lock(mu_);
        if (!registry_items_.put(item, rate == 1.0f ? 1.0f : clamp_rate(rate), owner)) return false;
        refresh_items_locked();
        refresh_locked();
        *any = scaling_.load(std::memory_order_relaxed);
        return true;
    }
    float registry_item(uint32_t item, KilnOwner* owner) {
        std::lock_guard lock(mu_);
        if (owner) *owner = registry_items_.owner(item);
        return registry_items_.get(item);
    }
    // The registry's rows (in item order) and its generation.
    uint32_t registry_items(KilnActionItemRate* out, uint32_t cap, uint32_t* generation) {
        std::lock_guard lock(mu_);
        if (generation) *generation = registry_items_.generation();
        return registry_items_.copy(out, cap);
    }
    uint32_t mod_items() const { return mod_items_.size(); }

    // A guest (kiln.client's session REMOTE): the registry's factors here are not applied (the server's effective item
    // factors are the mods' layer then). Returns true when it changed.
    bool set_remote(bool remote) {
        if (remote_.load(std::memory_order_relaxed) == remote) return false;
        std::lock_guard lock(mu_);
        remote_.store(remote, std::memory_order_relaxed);
        refresh_items_locked();
        refresh_locked();
        return true;
    }
    bool remote() const { return remote_.load(std::memory_order_relaxed); }

    // The highest melee rate this player can have now (any class, any item): the melee sampler's per-player gate.
    float melee_max(uint32_t entity) const {
        const float k = rate(entity, KILN_ACTION_MELEE);
        float c = 1.0f;
        if (classes_scaling_.load(std::memory_order_relaxed))
            for (uint32_t kl = 1; kl <= kClasses; ++kl) c = std::max(c, class_rate(entity, kl));
        const float i = items_max_.load(std::memory_order_relaxed);
        return c == 1.0f && i == 1.0f ? k : clamp_rate(k * c * i);
    }
    uint32_t class_rows() const { return class_rows_; }
    static constexpr uint32_t kClasses = KILN_ACTION_CLASSES;

private:
    struct Slot {
        std::atomic<uint32_t> entity{0};
        std::atomic<uint32_t> rate[kKinds] = {kOneBits, kOneBits, kOneBits, kOneBits, kOneBits};
    };
    struct ClassSlot {
        std::atomic<uint32_t> entity{0};
        std::atomic<uint32_t> own[1] = {0};  // bit c-1: the entity has its own row for class c
        std::atomic<uint64_t> rate[kClasses + 1] = {};  // owner in the high word, float bits in the low word
    };
    // the item layer's scaling flag and its highest factor (the mods' and the registry's rows, merged; under mu_)
    void refresh_items_locked() {
        const bool reg = !remote_.load(std::memory_order_relaxed);
        float hi = 1.0f;
        const uint32_t nm = mod_items_.size(), nr = reg ? registry_items_.size() : 0;
        uint32_t a = 0, b = 0;
        while (a < nm || b < nr) {
            uint32_t ia = UINT32_MAX, ib = UINT32_MAX;
            float ra = 1.0f, rb = 1.0f;
            if (a < nm) mod_items_.at(a, &ia, &ra);
            if (b < nr) registry_items_.at(b, &ib, &rb);
            float m = 1.0f, r = 1.0f;
            if (ia <= ib) m = ra, ++a;
            if (ib <= ia) r = rb, ++b;
            hi = std::max(hi, clamp_rate(m * r));
        }
        items_max_.store(hi, std::memory_order_relaxed);
        items_scaling_.store(nm > 0 || nr > 0, std::memory_order_release);
    }
    // scaling and melee_fast from every layer (under mu_)
    void refresh_locked() {
        scaling_.store(kinds_scaling_.load(std::memory_order_relaxed) || classes_scaling_.load(std::memory_order_relaxed) ||
                           items_scaling_.load(std::memory_order_relaxed),
                       std::memory_order_release);
        float cmax_default = 1.0f;
        for (uint32_t c = 1; c <= kClasses; ++c) cmax_default = std::max(cmax_default, from_bits(class_defaults_[c].load(std::memory_order_relaxed)));
        cmax_default *= items_max_.load(std::memory_order_relaxed);
        bool fast = clamp_rate(default_rate(KILN_ACTION_MELEE) * cmax_default) > kSamplingAbove;
        for (const auto& s : slots_) {
            const uint32_t e = s.entity.load(std::memory_order_relaxed);
            if (e && melee_max(e) > kSamplingAbove) fast = true;
        }
        for (const auto& cs : class_slots_) {
            const uint32_t e = cs.entity.load(std::memory_order_relaxed);
            if (e && melee_max(e) > kSamplingAbove) fast = true;
        }
        melee_fast_.store(fast, std::memory_order_release);
    }
    ClassSlot* class_slot_of(uint32_t e) {
        for (auto& s : class_slots_)
            if (s.entity.load(std::memory_order_relaxed) == e) return &s;
        return nullptr;
    }
    ClassSlot* free_class_slot() {
        for (auto& s : class_slots_)
            if (!s.entity.load(std::memory_order_relaxed)) return &s;
        return nullptr;
    }
    static bool find(const KilnEntity* p, uint32_t n, uint32_t e) {
        for (uint32_t i = 0; i < n; ++i)
            if (p[i] == e) return true;
        return false;
    }
    Slot* slot_of(uint32_t e) {
        for (auto& s : slots_)
            if (s.entity.load(std::memory_order_relaxed) == e) return &s;
        return nullptr;
    }
    Slot* free_slot() {
        for (auto& s : slots_)
            if (!s.entity.load(std::memory_order_relaxed)) return &s;
        return nullptr;
    }
    std::mutex mu_;
    std::atomic<uint32_t> defaults_[kKinds] = {kOneBits, kOneBits, kOneBits, kOneBits, kOneBits};
    Slot slots_[kSlots];
    uint32_t players_ = 0;
    std::atomic<bool> scaling_{false};
    std::atomic<bool> kinds_scaling_{false}, classes_scaling_{false};
    std::atomic<bool> melee_fast_{false};
    std::atomic<uint32_t> class_defaults_[kClasses + 1] = {};
    ClassSlot class_slots_[kSlots];
    uint32_t class_rows_ = 0;
    // the item layer (since 0.2.0-dev.32.37): the mods' factors and the items registry's
    ItemRates mod_items_, registry_items_;
    std::atomic<bool> items_scaling_{false}, remote_{false};
    std::atomic<float> items_max_{1.0f};

public:
    RateTable() {
        for (auto& c : class_defaults_) c.store(kOneBits, std::memory_order_relaxed);
    }
};

// kiln.internal.actionspeed v1's set_registry_item_rate (actionspeed_internal.h) without the thread test and the links
// (action_speed.cpp adds them): item 0, NaN, infinity and a rate in (0, MIN) or above MAX are KILN_ERR_INVALID_ARGUMENT;
// 1 or a rate <= 0 removes the item's factor; a full table is KILN_ERR_BUFFER_TOO_SMALL. *any = a rate other than 1 is set.
inline KilnResult set_registry_rate(RateTable& t, uint32_t item, double rate, KilnOwner owner, bool* any) {
    if (!item || !std::isfinite(rate)) return KILN_ERR_INVALID_ARGUMENT;
    if (rate > 0.0 && rate != 1.0 && (rate < KILN_ACTION_SPEED_MIN || rate > KILN_ACTION_SPEED_MAX)) return KILN_ERR_INVALID_ARGUMENT;
    const float r = rate <= 0.0 ? 1.0f : static_cast<float>(rate);
    return t.set_registry_item(item, r, owner, any) ? KILN_OK : KILN_ERR_BUFFER_TOO_SMALL;
}

// ---- per run and entity: the rate of the classified action the sequence hook saw, and when (the graph hook reads it) ----
class ActionRecords {
public:
    void put(uint8_t scope, uint32_t entity, float rate, uint32_t step) {
        if (scope >= kScopes || !is_player(entity)) return;
        rec_[scope][entity].store((static_cast<uint64_t>(bits(rate)) << 32) | step, std::memory_order_relaxed);
    }
    // The rate recorded in this step or the previous one of the same world (the graph update may run before the
    // sequence advance in a step), else 1.
    float recent(uint8_t scope, uint32_t entity, uint32_t step) const {
        if (scope >= kScopes || !is_player(entity)) return 1.0f;
        const uint64_t v = rec_[scope][entity].load(std::memory_order_relaxed);
        if (!v) return 1.0f;
        const uint32_t at = static_cast<uint32_t>(v);
        return step - at <= 1u ? from_bits(static_cast<uint32_t>(v >> 32)) : 1.0f;
    }

private:
    std::atomic<uint64_t> rec_[kScopes][kPlayerMax + 1] = {};
};

// ---- the actor's ranged weapon type (Bow, Staff, Wand), as the bow site last saw it (any run; one value per entity) ----
// -1: never seen (a WeaponType is a byte, so -1 is no game number).
class RangedTypes {
public:
    RangedTypes() {
        for (auto& t : t_) t.store(-1, std::memory_order_relaxed);
    }
    void put(uint32_t e, uint8_t type) {
        if (is_player(e)) t_[e].store(type, std::memory_order_relaxed);
    }
    int get(uint32_t e) const { return is_player(e) ? t_[e].load(std::memory_order_relaxed) : -1; }

private:
    std::atomic<int16_t> t_[kPlayerMax + 1];
};

// ---- graph instance -> rate, written at the binding (a program's slice) and read at the evaluation (a job, later) ----
class Bindings {
public:
    static constexpr uint32_t kSlots = 512;
    static constexpr uint32_t kMaxAgeMs = 250;     // an evaluation never trails its binding by this much
    static constexpr uint32_t kReuseAgeMs = 10000; // a slot this old belongs to a graph that is gone

    // The binding of `instance` for this step. A rate of 1 clears an existing entry (never adds one). false: no room.
    bool put(uintptr_t instance, float rate, uint32_t now_ms) {
        if (!instance) return false;
        const uint32_t h = hash(instance);
        int64_t reuse = -1;
        for (uint32_t i = 0; i < kSlots; ++i) {
            Slot& s = slots_[(h + i) & (kSlots - 1)];
            const uintptr_t k = s.key.load(std::memory_order_acquire);
            if (k == instance) return store(s, rate, now_ms), true;
            if (k == 0) {
                if (rate == 1.0f) return true;  // nothing to clear
                uintptr_t expected = 0;
                if (s.key.compare_exchange_strong(expected, instance, std::memory_order_acq_rel))
                    return store(s, rate, now_ms), true;
                if (expected == instance) return store(s, rate, now_ms), true;
                continue;
            }
            if (reuse < 0 && now_ms - s.stamp.load(std::memory_order_relaxed) > kReuseAgeMs)
                reuse = static_cast<int64_t>((h + i) & (kSlots - 1));
        }
        if (rate == 1.0f) return true;
        if (reuse >= 0) {
            Slot& s = slots_[reuse];
            uintptr_t old = s.key.load(std::memory_order_acquire);
            if (now_ms - s.stamp.load(std::memory_order_relaxed) > kReuseAgeMs &&
                s.key.compare_exchange_strong(old, instance, std::memory_order_acq_rel))
                return store(s, rate, now_ms), true;
        }
        return false;
    }

    float get(uintptr_t instance, uint32_t now_ms) const {
        if (!instance) return 1.0f;
        const uint32_t h = hash(instance);
        for (uint32_t i = 0; i < kSlots; ++i) {
            const Slot& s = slots_[(h + i) & (kSlots - 1)];
            const uintptr_t k = s.key.load(std::memory_order_acquire);
            if (k == 0) return 1.0f;
            if (k == instance) {
                if (now_ms - s.stamp.load(std::memory_order_relaxed) > kMaxAgeMs) return 1.0f;
                return from_bits(s.rate.load(std::memory_order_relaxed));
            }
        }
        return 1.0f;
    }

private:
    struct Slot {
        std::atomic<uintptr_t> key{0};
        std::atomic<uint32_t> rate{kOneBits};
        std::atomic<uint32_t> stamp{0};
    };
    static uint32_t hash(uintptr_t p) { return static_cast<uint32_t>((p >> 4) * 0x9E3779B97F4A7C15ull >> 40); }
    static void store(Slot& s, float rate, uint32_t now_ms) {
        s.rate.store(bits(rate), std::memory_order_relaxed);
        s.stamp.store(now_ms, std::memory_order_relaxed);
    }
    Slot slots_[kSlots];
};

// ---- classified items: an immutable sorted list, swapped whole (old lists are kept until the process ends) ----
class ItemKinds {
public:
    struct Row {
        uint32_t item;
        uint8_t kind, klass;  // KILN_ACTION_*, weapon class id (0 = none)
        bool operator<(const Row& o) const { return item < o.item; }
    };
    using List = std::vector<Row>;
    // false: count over the limit, a bad kind or a bad class (nothing changes)
    bool set(const KilnActionItemKind* items, uint32_t count) {
        if (count > kMax || (count && !items)) return false;
        auto next = std::make_unique<List>();
        next->reserve(count);
        for (uint32_t i = 0; i < count; ++i) {
            if (items[i].kind >= kItemKinds || !items[i].item || items[i].weapon_class > KILN_ACTION_CLASSES) return false;
            next->push_back(Row{items[i].item, items[i].kind, items[i].weapon_class});
        }
        std::stable_sort(next->begin(), next->end());
        next->erase(std::unique(next->begin(), next->end(), [](const Row& a, const Row& b) { return a.item == b.item; }), next->end());
        std::lock_guard lock(mu_);
        cur_.store(next.get(), std::memory_order_release);
        keep_.push_back(std::move(next));
        return true;
    }
    int kind(uint32_t item) const {
        const Row* r = find(item);
        return r ? r->kind : kNone;
    }
    // The item's weapon class id (0 = none or not classified).
    uint8_t klass(uint32_t item) const {
        const Row* r = find(item);
        return r ? r->klass : 0;
    }
    uint32_t size() const {
        const List* l = cur_.load(std::memory_order_acquire);
        return l ? static_cast<uint32_t>(l->size()) : 0;
    }
    bool ready() const { return cur_.load(std::memory_order_acquire) != nullptr; }
    uint32_t copy(KilnActionItemKind* out, uint32_t cap) const {
        const List* l = cur_.load(std::memory_order_acquire);
        if (!l) return 0;
        const uint32_t n = std::min<uint32_t>(cap, static_cast<uint32_t>(l->size()));
        for (uint32_t i = 0; i < n && out; ++i) out[i] = KilnActionItemKind{(*l)[i].item, (*l)[i].kind, (*l)[i].klass, {}};
        return static_cast<uint32_t>(l->size());
    }
    // Items per class id (index 0: no class).
    void per_class(uint32_t out[KILN_ACTION_CLASSES + 1]) const {
        for (uint32_t i = 0; i <= KILN_ACTION_CLASSES; ++i) out[i] = 0;
        if (const List* l = cur_.load(std::memory_order_acquire))
            for (const Row& r : *l) ++out[r.klass <= KILN_ACTION_CLASSES ? r.klass : 0];
    }
    static constexpr uint32_t kMax = 8192;

private:
    const Row* find(uint32_t item) const {
        const List* l = cur_.load(std::memory_order_acquire);
        if (!l || !item) return nullptr;
        auto it = std::lower_bound(l->begin(), l->end(), Row{item, 0, 0});
        return it != l->end() && it->item == item ? &*it : nullptr;
    }
    std::mutex mu_;
    std::atomic<const List*> cur_{nullptr};
    std::vector<std::unique_ptr<List>> keep_;
};

// ---- the game's weapon classes known here (ids 1..32 with the game's names), swapped whole like the item list ----
class WeaponClasses {
public:
    using List = std::vector<KilnActionWeaponClass>;
    // false: too many, an id outside 1..32 or twice, no name (nothing changes)
    bool set(const KilnActionWeaponClass* c, uint32_t count) {
        if (count > KILN_ACTION_CLASSES || (count && !c)) return false;
        auto next = std::make_unique<List>();
        for (uint32_t i = 0; i < count; ++i) {
            if (c[i].id < 1 || c[i].id > KILN_ACTION_CLASSES || !c[i].name[0]) return false;
            for (uint32_t j = 0; j < i; ++j)
                if (c[j].id == c[i].id) return false;
            KilnActionWeaponClass w = c[i];
            w.name[sizeof w.name - 1] = 0;
            std::memset(w.reserved, 0, sizeof w.reserved);
            next->push_back(w);
        }
        std::sort(next->begin(), next->end(), [](const auto& a, const auto& b) { return a.id < b.id; });
        std::lock_guard lock(mu_);
        cur_.store(next.get(), std::memory_order_release);
        keep_.push_back(std::move(next));
        return true;
    }
    bool ready() const { return cur_.load(std::memory_order_acquire) != nullptr; }
    // Copies up to cap (with each class's item count from `items`); returns how many there are.
    uint32_t copy(KilnActionWeaponClass* out, uint32_t cap, const ItemKinds* items) const {
        const List* l = cur_.load(std::memory_order_acquire);
        if (!l) return 0;
        uint32_t per[KILN_ACTION_CLASSES + 1] = {};
        if (items) items->per_class(per);
        const uint32_t n = std::min<uint32_t>(cap, static_cast<uint32_t>(l->size()));
        for (uint32_t i = 0; i < n && out; ++i) {
            out[i] = (*l)[i];
            if (items && items->ready()) out[i].items = per[out[i].id];
        }
        return static_cast<uint32_t>(l->size());
    }

private:
    std::mutex mu_;
    std::atomic<const List*> cur_{nullptr};
    std::vector<std::unique_ptr<List>> keep_;
};

// ---- per entity: the weapon class and item of the ranged weapon (bow, staff or wand) the clock last classified (the bow
// site has no item of its own) ----
class BowClasses {
public:
    void put(uint32_t e, uint8_t klass) {
        if (is_player(e)) c_[e].store(klass, std::memory_order_relaxed);
    }
    // since 0.2.0-dev.32.37: the bow item too (its item factor)
    void put(uint32_t e, uint8_t klass, uint32_t item) {
        if (!is_player(e)) return;
        c_[e].store(klass, std::memory_order_relaxed);
        i_[e].store(item, std::memory_order_relaxed);
    }
    uint8_t get(uint32_t e) const { return is_player(e) ? c_[e].load(std::memory_order_relaxed) : 0; }
    uint32_t item(uint32_t e) const { return is_player(e) ? i_[e].load(std::memory_order_relaxed) : 0; }

private:
    std::atomic<uint8_t> c_[kPlayerMax + 1] = {};
    std::atomic<uint32_t> i_[kPlayerMax + 1] = {};
};

// ---- the hooks' bodies ----
// Game-side layout the service resolved (sigdb constants and the reflected ActionSequence / WeaponParameters).
struct Layout {
    int seq_reg = -1;           // 6 rsi (server exe), 7 rdi (client exe): the ActionSequence at the clock site
    int64_t seq_trigger = -1;   // ActionSequence.triggerContext.triggerType (u16)
    int64_t seq_item = -1;      // ActionSequence.triggerContext.usedItem.itemId (u32)
    int64_t seq_id = 0;         // ActionSequence.triggerContext.sequenceRuntimeId.sequenceId (u32; the sampler)
    int64_t seq_sub = 0x170;    // ActionSequence.playbackContext.subSequenceId (u8; the sampler)
    int64_t seq_time = 0x180;   // ActionSequence.playbackContext.currentTime (sint64; the clock site's own displacement)
    int64_t server_actor = 0;   // rbp-relative entity slot of server_update_animation_graph_2 (signed)
    int64_t client_actor = 0;   // the same in client_update_animation_graph_2
    int64_t bow_params = -1;    // rbp-relative WeaponParameters at the bow site (bows, staffs and wands)
    int64_t bow_type = 0, bow_charge = 8, bow_fire = 0x10;  // WeaponParameters fields
    int64_t fu_actor = 0;       // rbp-relative Actor* slot in actor_basics (signed disp8, -0x58)
    int64_t fu_ctx = 0;         // rbp-relative ProgramContext* slot in actor_basics (+0x340)
    bool fu_ready = false;      // speed/FollowUpTime and its frame slots resolved
    Routes routes;              // the trigger and weapon type numbers the routes compare (since 0.2.0-dev.32.16)
};

// What a hook needs from the process (action_speed.cpp: world/CurrentEntityId, kiln.client, the wrap marks).
struct Env {
    const RateTable* rates = nullptr;
    ActionRecords* records = nullptr;
    RangedTypes* ranged = nullptr;
    Bindings* bindings = nullptr;
    const ItemKinds* items = nullptr;
    BowClasses* bow_classes = nullptr;                     // optional (since 0.2.0-dev.32.9)
    uint32_t (*entity_of)(uintptr_t accessor) = nullptr;  // the row's entity (0 when unknown)
    uint32_t local_player = 0;                             // 0 on a dedicated server or without one
    Mark mark{};
    uint32_t now_ms = 0;
};

// The game's ActionSequenceTrigger names by number, for kiln.log: since 0.2.0-dev.32.16 the build's own (action_speed.cpp
// fills them from kiln.types at on_ready, before the game runs; read-only after). A number without a name: "trigger N".
inline std::vector<std::string>& trigger_names() {
    static std::vector<std::string> names;
    return names;
}
inline std::string trigger_name(uint16_t t) {
    const auto& n = trigger_names();
    return t < n.size() && !n[t].empty() ? n[t] : "trigger " + std::to_string(t);
}

struct Counters {
    std::atomic<uint64_t> seq{0}, graph{0}, bow{0}, unmarked{0};
    std::atomic<uint64_t> cast{0};  // staff and wand parameter blocks divided (since 0.2.0-dev.32.37)

    // The census kiln.log reports (the first question of a player's report: was the action scaled?): per action kind
    // the sequence steps scaled; per trigger and used-item class the player steps the routes left at the game's timing
    // while a rate was set, and the last such unclassified item per trigger. Relaxed counters: a summary, not a census
    // to the step.
    enum ItemClass : int { kNoItem = 0, kOtherItem = 1, kMeleeItem = 2, kBowItem = 3, kToolItem = 4, kClasses = 5 };
    // kiln-game-value: not a game value: Kiln's census buckets (trigger numbers 0..62, and 63 for any other)
    static constexpr int kTriggers = 64;
    std::atomic<uint64_t> scaled[kKinds] = {};

    void note_kept(uint16_t trigger, int item_kind, uint32_t item) {
        const int t = trigger < kTriggers - 1 ? trigger : kTriggers - 1;
        const int cls = !item ? kNoItem : item_kind >= 0 && item_kind < kItemKinds ? kMeleeItem + item_kind : kOtherItem;
        kept_[t][cls].fetch_add(1, std::memory_order_relaxed);
        if (cls == kOtherItem) last_[t].store(item, std::memory_order_relaxed);
    }
    uint64_t kept(int trigger, int cls) const {
        return trigger >= 0 && trigger < kTriggers && cls >= 0 && cls < kClasses ? kept_[trigger][cls].load(std::memory_order_relaxed) : 0;
    }
    uint32_t last_item(int trigger) const {
        return trigger >= 0 && trigger < kTriggers ? last_[trigger].load(std::memory_order_relaxed) : 0;
    }
    // Every counted step (kiln.log writes a line only when this moved).
    uint64_t total() const {
        uint64_t n = graph.load(std::memory_order_relaxed) + bow.load(std::memory_order_relaxed) +
                     cast.load(std::memory_order_relaxed) + unmarked.load(std::memory_order_relaxed);
        for (const auto& k : scaled) n += k.load(std::memory_order_relaxed);
        for (const auto& row : kept_)
            for (const auto& v : row) n += v.load(std::memory_order_relaxed);
        return n;
    }
    // One line ("" before anything was counted): the steps scaled per kind, the graph and bow counts, then the kept
    // (trigger, item class) pairs with the most steps first (at most `top`; steps without an item are not listed: idle,
    // falls, deaths, unarmed).
    std::string summary(size_t top = 6) const {
        if (!total()) return {};
        char buf[256];
        std::snprintf(buf, sizeof buf,
                      "sequence steps scaled: %llu melee, %llu bow, %llu tool, %llu staff, %llu wand; graph evaluations "
                      "scaled: %llu; bow parameter blocks divided: %llu; staff and wand parameter blocks divided: %llu; "
                      "runs outside a wrap: %llu",
                      static_cast<unsigned long long>(scaled[KILN_ACTION_MELEE].load()),
                      static_cast<unsigned long long>(scaled[KILN_ACTION_BOW].load()),
                      static_cast<unsigned long long>(scaled[KILN_ACTION_TOOL].load()),
                      static_cast<unsigned long long>(scaled[KILN_ACTION_STAFF].load()),
                      static_cast<unsigned long long>(scaled[KILN_ACTION_WAND].load()),
                      static_cast<unsigned long long>(graph.load()), static_cast<unsigned long long>(bow.load()),
                      static_cast<unsigned long long>(cast.load()), static_cast<unsigned long long>(unmarked.load()));
        std::string out = buf;
        struct Row { uint64_t n; int t, cls; };
        std::vector<Row> rows;
        for (int t = 0; t < kTriggers; ++t)
            for (int cls = kOtherItem; cls < kClasses; ++cls)
                if (const uint64_t n = kept(t, cls)) rows.push_back({n, t, cls});
        std::stable_sort(rows.begin(), rows.end(), [](const Row& a, const Row& b) { return a.n > b.n; });
        if (rows.size() > top) rows.resize(top);
        out += rows.empty() ? "; every player step with an item that a rate covers was scaled"
                            : "; kept the game's timing while a rate was set:";
        static const char* const what[] = {"", "an item Kiln does not classify", "a melee weapon", "a ranged weapon", "a tool"};
        for (size_t i = 0; i < rows.size(); ++i) {
            const Row& r = rows[i];
            char last[32] = "";
            if (r.cls == kOtherItem) std::snprintf(last, sizeof last, " (last 0x%08x)", last_item(r.t));
            const std::string name = r.t == kTriggers - 1 ? "another trigger" : trigger_name(static_cast<uint16_t>(r.t));
            std::snprintf(buf, sizeof buf, "%s %s with %s%s x%llu", i ? "," : "", name.c_str(), what[r.cls], last,
                          static_cast<unsigned long long>(r.n));
            out += buf;
        }
        return out;
    }

private:
    std::atomic<uint64_t> kept_[kTriggers][kClasses] = {};
    std::atomic<uint32_t> last_[kTriggers] = {};
};

// kiln.log's census line: at most one a minute (by the clock: a client world steps once a frame, and a host has two
// worlds calling), and only when a counter moved since the last line.
struct CensusClock {
    static constexpr uint64_t kEveryMs = 60'000;
    std::atomic<uint64_t> last_ms{0}, last_total{0};
    bool due(uint64_t now_ms, uint64_t total) {
        uint64_t was = last_ms.load(std::memory_order_relaxed);
        if (was && now_ms - was < kEveryMs) return false;
        if (!last_ms.compare_exchange_strong(was, now_ms, std::memory_order_relaxed)) return false;  // the other world
        return last_total.exchange(total, std::memory_order_relaxed) != total;
    }
};

inline uintptr_t reg_by_index(const KilnRegisters& r, int i) { return i == 6 ? r.rsi : i == 7 ? r.rdi : 0; }

// Whether the run may scale this entity: authority scales every player; prediction and presentation only the local one.
inline bool run_allows(uint8_t scope, uint32_t entity, uint32_t local) {
    if (!is_player(entity)) return false;
    if (scope == kAuthority) return true;
    return (scope == kPrediction || scope == kPresentation) && local != 0 && entity == local;
}

// What the clock saw of a classified action in one step (the melee sampler records the authority's melee steps).
struct SeqSeen {
    uint32_t entity = 0;
    int kind = kNone;            // KILN_ACTION_*, kNone: not classified (nothing else is set)
    float rate = 1.0f;
    int64_t before = 0, after = 0;  // the sequence time before and after this step's advance (after the rate)
    uint32_t seq = 0, sub = 0;   // the sequence id and sub-sequence index
};

// Sites 01/02: rax -> the step's elapsed ns; rbx = the row accessor; seq_reg = the ActionSequence. `seen` (optional):
// what was classified, for the sampler.
inline void seq_clock(KilnRegisters& r, const Layout& L, const Env& env, Counters& c, SeqSeen* seen = nullptr,
                      uint32_t known_player = 0) {
    if (!env.rates->scaling()) return;
    if (env.mark.program != kProgSim || env.mark.scope == kScopeNone) {
        c.unmarked.fetch_add(1, std::memory_order_relaxed);
        return;
    }
    const uint32_t entity = known_player ? known_player : env.entity_of(r.rbx);
    if (!run_allows(env.mark.scope, entity, env.local_player)) return;
    const auto* seq = reinterpret_cast<const uint8_t*>(reg_by_index(r, L.seq_reg));
    auto* elapsed = reinterpret_cast<int64_t*>(r.rax);
    if (!seq || !elapsed || L.seq_trigger < 0 || L.seq_item < 0) return;
    uint16_t trigger = 0;
    uint32_t item = 0;
    std::memcpy(&trigger, seq + L.seq_trigger, 2);
    std::memcpy(&item, seq + L.seq_item, 4);
    const int item_kind = env.items->kind(item);
    const int kind = classify(trigger, item_kind, env.ranged->get(entity), L.routes);
    if (kind == kNone) c.note_kept(trigger, item_kind, item);
    // the item's weapon class multiplies the kind's rate (a class layer, since 0.2.0-dev.32.9), and the item's own factor
    // (since 0.2.0-dev.32.37)
    const uint8_t klass = kind == kNone ? 0 : env.items->klass(item);
    if ((kind == KILN_ACTION_BOW || kind == KILN_ACTION_STAFF || kind == KILN_ACTION_WAND) && env.bow_classes)
        env.bow_classes->put(entity, klass, item);
    const float rate = kind == kNone ? 1.0f : env.rates->rate(entity, kind, klass, item);
    env.records->put(env.mark.scope, entity, rate, env.mark.step);
    if (rate == 1.0f) return;
    const int64_t before_elapsed = *elapsed;
    *elapsed = scale_elapsed(*elapsed, rate);
    if (*elapsed == before_elapsed) return;  // a stall (or a 1 ns step at a slow rate): the game's time
    c.seq.fetch_add(1, std::memory_order_relaxed);
    c.scaled[kind].fetch_add(1, std::memory_order_relaxed);
    if (seen && kind == KILN_ACTION_MELEE && L.seq_time >= 0 && L.seq_sub >= 0 && L.seq_id >= 0) {
        int64_t now = 0;
        uint32_t id = 0;
        uint8_t sub = 0;
        std::memcpy(&now, seq + L.seq_time, 8);
        std::memcpy(&id, seq + L.seq_id, 4);
        std::memcpy(&sub, seq + L.seq_sub, 1);
        if (now >= 0 && now < kTimeLimit && before_elapsed > 0 && before_elapsed < kTimeLimit) {
            seen->entity = entity, seen->kind = kind, seen->rate = rate, seen->before = now, seen->after = now + *elapsed;
            seen->seq = id, seen->sub = sub;
        }
    }
}

// Site 06: rax = the graph instance being bound; the caller's rbp frame holds the actor.
inline void graph_bind(KilnRegisters& r, const Layout& L, const Env& env) {
    if (!env.rates->scaling() || env.mark.program != kProgGraph || env.mark.scope == kScopeNone || !r.rax) return;
    const int64_t slot = env.mark.scope == kPresentation ? L.client_actor : L.server_actor;
    if (!slot || !r.rbp) return;
    uint32_t actor = 0;
    std::memcpy(&actor, reinterpret_cast<const uint8_t*>(r.rbp) + slot, 4);
    const float rate = run_allows(env.mark.scope, actor, env.local_player) ? env.records->recent(env.mark.scope, actor, env.mark.step) : 1.0f;
    env.bindings->put(r.rax, rate, env.now_ms);
}

// Site 09 (the evaluator's entry): rcx = the instance, r8b = the pass (0 = first), xmm3's low float = elapsed seconds.
inline void graph_eval(KilnRegisters& r, const Env& env, Counters& c) {
    if (!env.rates->scaling() || (r.r8 & 0xFF) != 0) return;
    const float rate = env.bindings->get(r.rcx, env.now_ms);
    if (rate == 1.0f) return;
    float s;
    std::memcpy(&s, r.xmm3.bytes, 4);
    const float t = scale_delta(s, rate);
    if (bits(t) == bits(s)) return;  // no delta, or a stall's: the game's
    std::memcpy(r.xmm3.bytes, &t, 4);
    c.graph.fetch_add(1, std::memory_order_relaxed);
}

// Site 10: rax = rbp + bow_params = the fresh WeaponParameters; r12 = the row accessor. The site builds them for every
// ranged weapon type: a bow's divide at the Bow rate, and since 0.2.0-dev.32.37 a staff's at Staff and a wand's at Wand.
// The builder (C 0x47cab0 / S 0x212ae0) has already taken the game's own values: a bow's and a staff's
// max(weapon, ammunition) x RangedCombat_{Arrow,Spell}_{Charge,Fire}DurationMod, a wand's own charge and fire time (no
// attribute), the hold attack's fire time (config 0x1e8302eb, charge 0) and the special ability's (0xef8da388, charge 0).
inline void bow_timing(KilnRegisters& r, const Layout& L, const Env& env, Counters& c) {
    if (!env.rates->scaling() || env.mark.program != kProgRanged ||
        (env.mark.scope != kAuthority && env.mark.scope != kPrediction))
        return;
    if (L.bow_params < 0 || !r.rbp || r.rax != r.rbp + static_cast<uintptr_t>(L.bow_params)) return;
    const uint32_t entity = env.entity_of(r.r12);
    if (!run_allows(env.mark.scope, entity, env.local_player)) return;
    auto* p = reinterpret_cast<uint8_t*>(r.rax);
    const uint8_t type = p[L.bow_type];
    env.ranged->put(entity, type);
    const int kind = ranged_kind(type, L.routes);  // the build's Bow, Staff, Wand (Routes); unknown: the game's timing
    if (kind == kNone) return;
    const float rate = env.bow_classes ? env.rates->rate(entity, kind, env.bow_classes->get(entity), env.bow_classes->item(entity))
                                       : env.rates->rate(entity, kind, 0u);
    if (rate == 1.0f) return;
    int64_t charge = 0, fire = 0;
    std::memcpy(&charge, p + L.bow_charge, 8);
    std::memcpy(&fire, p + L.bow_fire, 8);
    charge = divide_duration(charge, rate);
    fire = divide_duration(fire, rate);
    std::memcpy(p + L.bow_charge, &charge, 8);
    std::memcpy(p + L.bow_fire, &fire, 8);
    (kind == KILN_ACTION_BOW ? c.bow : c.cast).fetch_add(1, std::memory_order_relaxed);
}

// ---- combo hand-over table (since 0.2.0-dev.33.42): seqlock-protected sorted key -> float bits, lock-free reads on hooks ----
// Each expanded entry maps one (rule_kind, trig_bit 0..3, entity 0..1023, weapon_class 0..32, item) to its effective
// factor (>= 0.0, finite; no balance floor or cap). Per-player entries at 1.0 are kept while a table is active so they
// override a non-1.0 default for that player. When every entry is 1.0 (or count == 0), the table clears to empty.
class ComboHandoverTable {
public:
    static constexpr uint32_t kMax = KILN_COMBO_HANDOVER_RULES_MAX;

    static uint64_t make_key(uint8_t kind, uint8_t trig, uint32_t entity, uint8_t klass, uint32_t item) {
        return (static_cast<uint64_t>(kind & 3u) << 60) | (static_cast<uint64_t>(trig & 3u) << 56) |
               (static_cast<uint64_t>(entity & 0x3FFu) << 40) | (static_cast<uint64_t>(klass & 0x3Fu) << 32) |
               static_cast<uint64_t>(item);
    }

    bool replace(const KilnComboHandoverRule* rules, uint32_t count, bool* any) {
        if ((count && !rules) || count > kMax) return false;
        std::vector<Entry> expanded;
        expanded.reserve(count);
        bool any_non_one = false;
        for (uint32_t i = 0; i < count; ++i) {
            const auto& r = rules[i];
            if (!std::isfinite(r.factor) || r.factor < 0.0f) return false;
            if (!r.trigger_mask || (r.trigger_mask & ~KILN_COMBO_TRIGGER_ALL) || r.reserved != 0) return false;
            switch (r.rule_kind) {
            case KILN_COMBO_RULE_PLAYER:
                if ((r.entity != 0 && !is_player(r.entity)) || r.weapon_class != 0 || r.item != 0) return false;
                break;
            case KILN_COMBO_RULE_CLASS:
                if ((r.entity != 0 && !is_player(r.entity)) || r.weapon_class < 1 || r.weapon_class > KILN_ACTION_CLASSES || r.item != 0)
                    return false;
                break;
            case KILN_COMBO_RULE_ITEM:
                if (r.entity != 0 || r.weapon_class != 0 || r.item == 0) return false;
                break;
            default: return false;
            }
            for (uint8_t t = 0; t < 4; ++t) {
                if (!(r.trigger_mask & (1u << t))) continue;
                if (expanded.size() >= kMax) return false;
                const uint64_t key = make_key(r.rule_kind, t, r.entity, r.weapon_class, r.item);
                expanded.push_back(Entry{key, r.factor});
                if (r.factor != 1.0f) any_non_one = true;
            }
        }
        std::sort(expanded.begin(), expanded.end(), [](const Entry& a, const Entry& b) { return a.key < b.key; });
        for (size_t i = 1; i < expanded.size(); ++i)
            if (expanded[i].key == expanded[i - 1].key) return false;  // duplicate (kind, entity, class, item, trigger)
        if (!any_non_one) expanded.clear();

        std::lock_guard lock(mu_);
        const uint32_t n = static_cast<uint32_t>(expanded.size());
        const uint32_t s = seq_.load(std::memory_order_relaxed);
        seq_.store(s + 1, std::memory_order_release);
        for (uint32_t i = 0; i < n; ++i) {
            keys_[i].store(expanded[i].key, std::memory_order_release);
            vals_[i].store(bits(expanded[i].factor), std::memory_order_release);
        }
        n_.store(n, std::memory_order_release);
        scaling_.store(any_non_one, std::memory_order_release);
        seq_.store(s + 2, std::memory_order_release);
        if (any) *any = any_non_one;
        return true;
    }

    bool scaling() const { return scaling_.load(std::memory_order_acquire); }
    uint32_t size() const { return n_.load(std::memory_order_acquire); }

    // Effective factor for a player's follow-up opportunity: player-or-default x class-or-default x item. Any thread.
    float factor(uint32_t entity, uint8_t klass, uint32_t item, uint8_t trig) const {
        if (!is_player(entity) || trig >= 4 || !scaling_.load(std::memory_order_acquire)) return 1.0f;
        for (uint32_t tries = 0;; ++tries) {
            if (tries > 64) std::this_thread::yield();
            const uint32_t s1 = seq_.load(std::memory_order_acquire);
            if (s1 & 1u) continue;
            const uint32_t n = std::min(n_.load(std::memory_order_acquire), kMax);
            float fp = 1.0f, fc = 1.0f, fi = 1.0f;
            if (!lookup(n, make_key(KILN_COMBO_RULE_PLAYER, trig, entity, 0, 0), &fp))
                lookup(n, make_key(KILN_COMBO_RULE_PLAYER, trig, 0, 0, 0), &fp);
            if (klass >= 1 && klass <= KILN_ACTION_CLASSES) {
                if (!lookup(n, make_key(KILN_COMBO_RULE_CLASS, trig, entity, klass, 0), &fc))
                    lookup(n, make_key(KILN_COMBO_RULE_CLASS, trig, 0, klass, 0), &fc);
            }
            if (item != 0) lookup(n, make_key(KILN_COMBO_RULE_ITEM, trig, 0, 0, item), &fi);
            if (seq_.load(std::memory_order_relaxed) != s1) continue;
            if (fp == 1.0f && fc == 1.0f && fi == 1.0f) return 1.0f;
            const double prod = static_cast<double>(fp) * static_cast<double>(fc) * static_cast<double>(fi);
            if (prod <= 0.0) return 0.0f;
            if (!std::isfinite(prod) || prod >= static_cast<double>(std::numeric_limits<float>::max()))
                return std::numeric_limits<float>::max();
            return static_cast<float>(prod);
        }
    }

private:
    struct Entry {
        uint64_t key;
        float factor;
    };
    bool lookup(uint32_t n, uint64_t key, float* out) const {
        uint32_t lo = 0, hi = n;
        while (lo < hi) {
            const uint32_t mid = lo + (hi - lo) / 2;
            const uint64_t k = keys_[mid].load(std::memory_order_acquire);
            if (k == key) {
                *out = from_bits(vals_[mid].load(std::memory_order_acquire));
                return true;
            }
            if (k < key) lo = mid + 1;
            else hi = mid;
        }
        return false;
    }
    std::mutex mu_;
    std::atomic<uint32_t> seq_{0}, n_{0};
    std::atomic<bool> scaling_{false};
    std::atomic<uint64_t> keys_[kMax] = {};
    std::atomic<uint32_t> vals_[kMax] = {};
};

struct ComboEnv {
    const ComboHandoverTable* table = nullptr;
    const ItemKinds* items = nullptr;
    uint32_t (*entity_of)(uintptr_t accessor) = nullptr;
    uint32_t local_player = 0;
    Mark mark{};
};

struct ComboCounters {
    std::atomic<uint64_t> scaled{0}, unmarked{0};
};

// actor_basics SetActionOportunity store (speed/FollowUpTime, since 0.2.0-dev.33.42):
// rax = followUpTime (keen::Time, ns), rbx = FollowUp* (+seq_trigger u16, +seq_item u32),
// [rbp + L.fu_actor] = Actor*, [rbp + L.fu_ctx] = ProgramContext*.
inline void follow_up_time(KilnRegisters& r, const Layout& L, const ComboEnv& env, ComboCounters& c) {
    if (!env.table || !env.table->scaling()) return;
    if (env.mark.program != kProgBasics || (env.mark.scope != kAuthority && env.mark.scope != kPrediction)) {
        c.unmarked.fetch_add(1, std::memory_order_relaxed);
        return;
    }
    if (!L.fu_ready || !r.rbp || !r.rbx || L.seq_trigger < 0 || L.seq_item < 0) return;
    uintptr_t ctx = 0;
    std::memcpy(&ctx, reinterpret_cast<const uint8_t*>(r.rbp) + L.fu_ctx, sizeof ctx);
    const uint32_t entity = env.entity_of ? env.entity_of(ctx) : 0;
    if (!run_allows(env.mark.scope, entity, env.local_player)) return;
    const auto* fu = reinterpret_cast<const uint8_t*>(r.rbx);
    uint16_t trigger = 0;
    uint32_t item = 0;
    std::memcpy(&trigger, fu + L.seq_trigger, 2);
    std::memcpy(&item, fu + L.seq_item, 4);
    if (!item) {
        uintptr_t actor = 0;
        std::memcpy(&actor, reinterpret_cast<const uint8_t*>(r.rbp) + L.fu_actor, sizeof actor);
        if (actor) std::memcpy(&item, reinterpret_cast<const uint8_t*>(actor) + L.seq_item, 4);
    }
    const uint8_t trig = combo_trigger_bit(trigger, L.routes);
    const uint8_t klass = env.items ? env.items->klass(item) : 0;
    const float factor = env.table->factor(entity, klass, item, trig);
    if (factor == 1.0f) return;
    const int64_t before = static_cast<int64_t>(r.rax);
    const int64_t after = scale_follow_up_time(before, factor);
    if (after == before) return;
    r.rax = static_cast<uint64_t>(after);
    c.scaled.fetch_add(1, std::memory_order_relaxed);
}

}  // namespace kc::speed

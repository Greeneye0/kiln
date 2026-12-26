// SPDX-License-Identifier: MIT
// kiln.items loot: what a loot pass decides that needs no game memory, so a host test runs it (loot_core_test.cpp):
// which filters hold for a player, what they say about one thing, and what a player was left with and why. loot.cpp
// reads the game; this decides.
//
// The methods of the per-player reach, the instant pickup and the leaving of single things are Greeneye0's Auto Loot's
// (MIT, Copyright (c) 2026 Greeneye0).
#pragma once
#include <algorithm>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <memory>
#include <vector>

#include "services/kiln_hooks.h"

namespace kitems::loot {

// KILN_LOOT_* (kiln_items.h)
constexpr uint32_t kGround = 1, kCorpse = 2, kChest = 4, kPlant = 8, kAllSources = 15;
constexpr uint32_t kCountedAny = 0, kCountedOnly = 1, kCountedNever = 2;
constexpr uint32_t kNoLimit = 0xffffffffu;

// Why a thing was left (KILN_LOOT_LEFT_*).
enum class Why : uint32_t { None = 0, Filter = 1, Limit = 2, Counted = 3 };

// One rule: everything it names must match (an empty list or a 0 mask matches all), one of each list is enough.
struct Rule {
    uint32_t sources = 0;      // mask of kGround..kPlant; 0: all
    uint32_t categories = 0;   // bit n: ItemCategory n; 0: any
    uint32_t rarities = 0;     // bit n: rarity n; 0: any
    uint32_t counted = kCountedAny;
    uint32_t take_up_to = 0;   // 0: leave it; else: take it while the player carries fewer than this
    uint32_t below_level = 0;  // only gear of a lower level than this; 0: any thing
    std::vector<uint32_t> items;  // sorted; empty: any
    std::vector<uint32_t> except; // sorted; never these
    std::vector<uint32_t> nodes;  // loot node ids, sorted; empty: any
};

struct Filter {
    uint64_t handle = 0;
    uint64_t owner = 0;
    uint32_t player = 0;  // 0: every player
    std::vector<Rule> rules;
};

// One thing a pass or a container offers.
struct Thing {
    uint32_t item = 0;  // 0: unknown (never matched by a rule that names items, categories or rarities)
    uint32_t node = 0;  // loot node id, 0: none
    uint8_t category = 0xff;  // 0xff: unknown
    uint8_t rarity = 0xff;    // 0xff: unknown
    uint8_t level = 0;        // a gear piece's own level; 0: no gear, or unknown
    uint32_t source = kGround;
    bool counted = false;  // taking it counts for a quest or a collection
};

struct Verdict {
    bool take = true;
    Why why = Why::None;
    uint64_t filter = 0;  // the handle of the filter that said no
    uint32_t rule = 0;    // its rule's index
    uint32_t limit = kNoLimit;
};

inline bool has(const std::vector<uint32_t>& sorted, uint32_t v) {
    return std::binary_search(sorted.begin(), sorted.end(), v);
}

// What of the thing a rule needs to be judged: the counted flag and the loot node cost a read in the game, so a pass
// asks for them only when a rule in force names them.
struct Needs {
    bool counted = false;
    bool node = false;
    bool have = false;  // some rule takes up to an amount
};

inline bool rule_matches(const Rule& r, const Thing& t) {
    if (r.sources && !(r.sources & t.source)) return false;
    if (!r.items.empty() && (!t.item || !has(r.items, t.item))) return false;
    if (!r.except.empty() && (!t.item || has(r.except, t.item))) return false;
    if (r.below_level && (!t.level || t.level >= r.below_level)) return false;
    if (r.categories && (t.category >= 32 || !(r.categories & (1u << t.category)))) return false;
    if (r.rarities && (t.rarity >= 32 || !(r.rarities & (1u << t.rarity)))) return false;
    if (!r.nodes.empty() && (!t.node || !has(r.nodes, t.node))) return false;
    if (r.counted == kCountedOnly && !t.counted) return false;
    if (r.counted == kCountedNever && t.counted) return false;
    return true;
}

// The filters that hold for one player, ready for a pass: cheap to build once per pass, nothing is copied.
struct Judge {
    std::vector<const Filter*> filters;
    Needs needs;

    bool empty() const { return filters.empty(); }

    // Several filters: "leave" wins over a limit, the smallest limit wins. `have` is how many of the item the player
    // carries (only read when needs.have).
    Verdict judge(const Thing& t, uint64_t have) const {
        Verdict v;
        for (const Filter* f : filters) {
            for (size_t i = 0; i < f->rules.size(); ++i) {
                const Rule& r = f->rules[i];
                if (!rule_matches(r, t)) continue;
                if (r.take_up_to == 0) {
                    v.take = false;
                    v.why = r.counted == kCountedOnly ? Why::Counted : Why::Filter;
                    v.filter = f->handle;
                    v.rule = static_cast<uint32_t>(i);
                    v.limit = 0;
                    return v;
                }
                if (r.take_up_to < v.limit) {
                    v.limit = r.take_up_to;
                    v.filter = f->handle;
                    v.rule = static_cast<uint32_t>(i);
                }
            }
        }
        if (v.limit != kNoLimit && t.item && have >= v.limit) {
            v.take = false;
            v.why = Why::Limit;
        } else if (v.take) {
            v.filter = 0;
            v.rule = 0;
        }
        return v;
    }
};

// Every filter in force, replaced as a whole when one is added or ended (the passes read a snapshot).
struct Filters {
    std::vector<Filter> all;

    Judge for_player(uint32_t player) const {
        Judge j;
        for (const Filter& f : all) {
            if (f.player && f.player != player) continue;
            j.filters.push_back(&f);
            for (const Rule& r : f.rules) {
                j.needs.counted = j.needs.counted || r.counted != kCountedAny;
                j.needs.node = j.needs.node || !r.nodes.empty();
                j.needs.have = j.needs.have || r.take_up_to != 0;
            }
        }
        return j;
    }
};

// What one player was last left with, newest last; one entry per (item, source, why).
struct Left {
    uint32_t item = 0;
    uint32_t source = 0;
    Why why = Why::None;
    uint64_t filter = 0;
    uint32_t rule = 0;
    uint64_t step = 0;
};

constexpr size_t kLeftKept = 32;

struct LeftLog {
    std::vector<Left> entries;

    void note(const Left& l) {
        for (auto it = entries.begin(); it != entries.end(); ++it) {
            if (it->item == l.item && it->source == l.source && it->why == l.why) {
                entries.erase(it);
                break;
            }
        }
        if (entries.size() >= kLeftKept) entries.erase(entries.begin());
        entries.push_back(l);
    }
};

// ---- the loot system's hook sites ----
// The game loads one search box and one pair of pickup radii for every player, and runs the players' passes on several job
// workers. Each worker runs one player's pass at a time, so the numbers live in the registers of that pass: no lock, and two
// players in one step each get their own.
struct SiteValues {
    float reach = 0;  // metres; 0: the game's
    bool instant = false;
};
inline thread_local SiteValues t_site;

inline float xmm_f32(const KilnXmm& x) {
    float v;
    std::memcpy(&v, x.bytes, sizeof v);
    return v;
}
inline void set_xmm_f32(KilnXmm& x, float v) { std::memcpy(x.bytes, &v, sizeof v); }

// items/AreaLootBoxSite: xmm5 = the search box's half extent. A smaller reach leaves the box, the radius test below does it.
inline void at_box(KilnRegisters& r) {
    if (t_site.reach > xmm_f32(r.xmm5)) set_xmm_f32(r.xmm5, t_site.reach);
}
// items/AreaLootRadiusSite: xmm13 = the usual pickup radius, xmm14 = the smaller one. Returns the game's usual radius.
inline float at_radius(KilnRegisters& r) {
    const float game = xmm_f32(r.xmm13);
    if (t_site.reach > 0) {
        set_xmm_f32(r.xmm13, t_site.reach);
        set_xmm_f32(r.xmm14, t_site.reach);
    }
    return game;
}
// items/AreaLootPullSite: the jbe after comiss that makes a drop fly to the player; with CF and ZF clear it is not taken
// and the game picks the drop up at once.
// kiln-game-value: not a game value: the x86 RFLAGS carry and zero bits
constexpr uintptr_t kCarryFlag = 0x1, kZeroFlag = 0x40;  // x86 RFLAGS
inline void at_pull(KilnRegisters& r) {
    if (t_site.instant) r.rflags &= ~(kCarryFlag | kZeroFlag);
}

}  // namespace kitems::loot

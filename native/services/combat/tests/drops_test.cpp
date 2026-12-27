// SPDX-License-Identifier: MIT
// kiln.combat's death drops (drops_core.h) on the host: the corpse scan's baseline, second-sighting reports, and (kiln#244,
// since 0.2.0-dev.32.37) the claim of a drop a player opens before any scan reported it.
#include <algorithm>
#include <cstdio>
#include <map>
#include <string_view>
#include <unordered_set>
#include <utility>
#include <vector>

#include "../../world/entity_changes.h"
#include "../../world/tests/placement_origins_fixture.h"
#include "../drops_core.h"

using namespace kc::drops;

static int g_fail = 0;
#define CHECK(cond)                                                          \
    do {                                                                     \
        if (!(cond)) {                                                       \
            ++g_fail;                                                        \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #cond);      \
        }                                                                    \
    } while (0)

constexpr uint32_t kCorpse = 2542, kBag = 2558, kChest = 2600, kGrave = 2601, kOther = 2700;
static const std::unordered_set<uint32_t> kLoot = {kBag, kChest, kOther};
static bool is_loot(uint32_t e) { return kLoot.count(e) != 0; }

static uint32_t mine_of(uint32_t) { return kCorpse; }  // one watched corpse: every container is its own

static Corpse fresh() {
    Corpse c;  // as combat.cpp's watch_corpse makes it: the baseline is still to take
    c.at = {10, 0, 10};
    c.killer = 7;
    return c;
}

static void baseline_and_second_sighting() {
    Corpse c = fresh();
    CHECK(c.baseline);
    std::vector<uint32_t> report;
    // at death a chest of a LootContainer template and a grave already lie near the corpse: never reported
    scan(kCorpse, c, {kChest, kGrave}, is_loot, mine_of, report);
    CHECK(!c.baseline && report.empty() && c.before.count(kChest) && c.before.count(kGrave));
    // the bag appears: seen once, reported on the next scan; the chest never
    scan(kCorpse, c, {kChest, kGrave, kBag}, is_loot, mine_of, report);
    CHECK(report.empty() && c.sighted.count(kBag));
    scan(kCorpse, c, {kChest, kGrave, kBag}, is_loot, mine_of, report);
    CHECK(report.size() == 1 && report[0] == kBag);
    report.clear();
    scan(kCorpse, c, {kChest, kGrave, kBag}, is_loot, mine_of, report);
    CHECK(report.empty());  // once
}

static void corpse_with_an_inventory_at_death_still_counts() {
    // the corpse itself is never part of the baseline: it counts once it has an Inventory, whenever it got one
    Corpse c = fresh();
    std::vector<uint32_t> report;
    scan(kCorpse, c, {kCorpse}, is_loot, mine_of, report);
    CHECK(!c.before.count(kCorpse));
    scan(kCorpse, c, {kCorpse}, is_loot, mine_of, report);
    scan(kCorpse, c, {kCorpse}, is_loot, mine_of, report);
    CHECK(report.size() == 1 && report[0] == kCorpse);
}

static void claim_before_the_first_report() {
    Corpses cs;
    cs[kCorpse] = fresh();
    const KilnVec3 at{11, 0, 11}, far{30, 0, 30};
    const auto no_inv = [](uint32_t) { return false; };
    // no baseline yet: nothing is claimed (what was there before cannot be told apart)
    CHECK(claim(cs, kBag, &at, is_loot, no_inv) == 0);
    std::vector<uint32_t> report;
    scan(kCorpse, cs[kCorpse], {kChest}, is_loot, mine_of, report);
    // the bag appeared after the last scan: a player opens it, it is claimed once, and no scan reports it
    CHECK(claim(cs, kBag, &at, is_loot, no_inv) == kCorpse);
    CHECK(claim(cs, kBag, &at, is_loot, no_inv) == 0);
    scan(kCorpse, cs[kCorpse], {kChest, kBag}, is_loot, mine_of, report);
    scan(kCorpse, cs[kCorpse], {kChest, kBag}, is_loot, mine_of, report);
    CHECK(report.empty());
    // the chest that was there before, a grave (not of a loot template), a bag 4 m off, an unknown position: never
    CHECK(claim(cs, kChest, &at, is_loot, no_inv) == 0);
    CHECK(claim(cs, kGrave, &at, is_loot, no_inv) == 0);
    CHECK(claim(cs, kOther, &far, is_loot, no_inv) == 0);
    CHECK(claim(cs, kOther, nullptr, is_loot, no_inv) == 0);
    CHECK(claim(cs, 0, &at, is_loot, no_inv) == 0);
}

static void claim_of_sighted_reported_and_the_corpse() {
    Corpses cs;
    cs[kCorpse] = fresh();
    std::vector<uint32_t> report;
    const KilnVec3 at{11, 0, 11};
    scan(kCorpse, cs[kCorpse], {}, is_loot, mine_of, report);
    scan(kCorpse, cs[kCorpse], {kBag}, is_loot, mine_of, report);  // sighted once
    // sighted: claimed even where its position is unknown
    CHECK(claim(cs, kBag, nullptr, is_loot, [](uint32_t) { return false; }) == kCorpse);
    // reported by a scan: not claimed again
    scan(kCorpse, cs[kCorpse], {kOther}, is_loot, mine_of, report);
    scan(kCorpse, cs[kCorpse], {kOther}, is_loot, mine_of, report);
    CHECK(report.size() == 1 && report[0] == kOther);
    CHECK(claim(cs, kOther, &at, is_loot, [](uint32_t) { return false; }) == 0);
    // the corpse turned into loot: claimed once it has an Inventory
    CHECK(claim(cs, kCorpse, &at, is_loot, [](uint32_t) { return false; }) == 0);
    CHECK(claim(cs, kCorpse, &at, is_loot, [](uint32_t e) { return e == kCorpse; }) == kCorpse);
    CHECK(claim(cs, kCorpse, &at, is_loot, [](uint32_t e) { return e == kCorpse; }) == 0);
}

static void one_container_belongs_to_one_corpse() {
    // kiln#244 lab: an enemy killed where another died moments before; its bag is the nearest corpse's, the newest on a tie
    Corpses cs;
    cs[kCorpse] = fresh();
    Corpse b = fresh();
    b.at_ms = 10;  // died later, at the same spot
    cs[3000] = b;
    Corpse far = fresh();
    far.at = {13, 0, 10};
    far.at_ms = 20;
    cs[3001] = far;
    std::vector<uint32_t> report;
    for (auto id : {kCorpse, 3000u, 3001u}) scan(id, cs[id], {}, is_loot, mine_of, report);
    const KilnVec3 at{10, 0, 10};
    CHECK(owner(cs, kBag, at) == 3000);                         // the same distance: the later death
    CHECK(owner(cs, kBag, KilnVec3{12.5, 0, 10}) == 3001);     // nearer the third one
    CHECK(owner(cs, kBag, KilnVec3{30, 0, 10}) == 0);
    const auto owner_of = [&](uint32_t e) { return owner(cs, e, at); };
    for (int i = 0; i < 2; ++i)
        for (auto id : {kCorpse, 3000u, 3001u}) scan(id, cs[id], {kBag}, is_loot, owner_of, report);
    CHECK(report.size() == 1 && report[0] == kBag && cs[3000].reported.count(kBag));  // reported once, to its owner
    CHECK(owner(cs, kBag, at) == 0);                            // taken
    CHECK(claim(cs, kBag, &at, is_loot, [](uint32_t) { return false; }) == 0);
    // claimed before any scan: the owner gets it, and no scan reports it again
    CHECK(claim(cs, kOther, &at, is_loot, [](uint32_t) { return false; }) == 3000);
    report.clear();
    for (int i = 0; i < 2; ++i)
        for (auto id : {kCorpse, 3000u, 3001u}) scan(id, cs[id], {kOther}, is_loot, owner_of, report);
    CHECK(report.empty());
}

// Full-pipeline simulator comparing incremental LootTracker + scan() + claim() against an unmodified full-scan
// oracle across 8,000 far props, moving bags, reused IDs, two corpses, early container opens, world changes,
// feed overflow, and feed-unavailable fallback.
struct SimWorld {
    struct Ent {
        KilnVec3 pos{};
        bool destroy_on_loot = false;
        bool loot_container = false;
        bool placed = true;
        bool has_inventory = false;
    };

    kw::entity_changes::Log feed;
    std::map<uint32_t, Ent> ents;  // slot order selected by reverse_map

    // Per-scan call counters for the tracker under test
    bool reverse_map = false;
    bool fail_batch = false, mismatch = false;
    uint32_t batches = 0, batch_rows = 0;
    uint32_t find_calls = 0;
    uint32_t comp_calls = 0;
    uint32_t pos_calls = 0;
    uint32_t read_calls = 0;

    void reset_counters() { batches = batch_rows = find_calls = comp_calls = pos_calls = read_calls = 0; }

    void start_feed() { feed.start(); }
    void stop_feed() { feed.stop(); }
    void invalidate_feed() { feed.invalidate(); }

    void spawn(uint32_t id, KilnVec3 pos, bool dol, bool loot_tpl, bool placed = true, bool record = true) {
        ents[id] = Ent{pos, dol, loot_tpl, placed, false};
        if (record) feed.record(id, KILN_WORLD_CHANGE_BORN);
    }
    void retire(uint32_t id, bool record = true) {
        ents.erase(id);
        if (record) feed.record(id, KILN_WORLD_CHANGE_RETIRED);
    }
    void add_destroy_on_loot(uint32_t id, bool loot_tpl) {
        auto it = ents.find(id);
        if (it == ents.end()) return;
        it->second.destroy_on_loot = true;
        it->second.loot_container = loot_tpl;
        feed.record(id, KILN_WORLD_CHANGE_COMPONENT_ADDED);
    }
    void strip_destroy_on_loot(uint32_t id) {
        auto it = ents.find(id);
        if (it != ents.end()) it->second.destroy_on_loot = false;
    }

    int32_t read_changes(uint64_t* epoch, uint64_t* cursor, KilnWorldEntityChange* out, uint32_t cap, uint32_t* n) {
        ++read_calls;
        return feed.read(epoch, cursor, out, cap, n);
    }
    bool find_all(std::vector<uint32_t>& out) {
        ++find_calls;
        out.clear();
        for (const auto& [id, e] : ents)
            if (e.destroy_on_loot) out.push_back(id);
        if (reverse_map) std::reverse(out.begin(), out.end());
        return true;
    }
    static KilnVec3 stored(KilnVec3 p) {
        auto fixed = [](double x) { return static_cast<int64_t>(x * 4294967296.0) / 4294967296.0; };
        return {fixed(p.x), fixed(p.y), fixed(p.z)};
    }
    // Drive the production column walker with a real bitmap, records, component bits and transform rows.
    KilnResult positions(KilnWorldOriginRow* rows, uint32_t capacity, uint32_t* count) {
        ++batches;
        using namespace origin_fixture;
        BigWorld map(static_cast<uint32_t>(ents.size()));
        constexpr uint32_t required = 89;
        auto no_loot = map.with;
        put<uint64_t>(map.with.data(), 8, uint64_t{1} << (required - 64));
        put<uint64_t>(map.without.data(), 8, uint64_t{1} << (required - 64));
        uint32_t next = 0;
        for (const auto& [id, e] : ents) {
            const uint32_t i = reverse_map ? map.count - 1 - next : next;
            ++next;
            map.keys[map.slot_of(i)] = id;
            auto* rec = map.records.data() + size_t{i} * BigWorld::kRecord;
            put<uint32_t>(rec, map.layout.entity_id, id);
            put<uintptr_t>(rec, map.layout.entity_layout,
                address_of(!e.destroy_on_loot ? no_loot : e.placed ? map.with : map.without));
            map.position(i, e.pos.x, e.pos.y, e.pos.z);
        }
        using namespace kw::placement;
        FilteredRows filter{required, rows, capacity};
        auto a = kw::placement::scan<Timer, true>(map.world(), map.layout, {}, {}, Timer::time_point::max(), &filter);
        batch_rows += a.rows;
        *count = a.rows;
        if (mismatch && a.rows) rows[0].entity = 42;
        if (fail_batch) return kWorldRowsDeadline;
        return a.status == KILN_WORLD_ORIGIN_CLEAR ? KILN_OK : KILN_ERR_UNAVAILABLE;
    }
    bool has_destroy_on_loot(uint32_t id) {
        ++comp_calls;
        auto it = ents.find(id);
        return it != ents.end() && it->second.destroy_on_loot;
    }
    bool position_of(uint32_t id, KilnVec3* out) {
        ++pos_calls;
        auto it = ents.find(id);
        if (it == ents.end() || !it->second.placed) return false;
        *out = stored(it->second.pos);
        return true;
    }
    bool is_loot(uint32_t id) const {
        auto it = ents.find(id);
        return it != ents.end() && it->second.loot_container;
    }
    bool has_inv(uint32_t id) const {
        auto it = ents.find(id);
        return it != ents.end() && it->second.has_inventory;
    }

    // Unmodified full-scan oracle (iterates all DestroyOnLoot entities and reads every position live).
    void oracle_nearby(const std::vector<std::pair<uint32_t, KilnVec3>>& watched,
                       std::vector<std::pair<uint32_t, KilnVec3>>& out,
                       uint32_t* oracle_finds = nullptr, uint32_t* oracle_pos = nullptr) const {
        out.clear();
        if (oracle_finds) *oracle_finds = 1;
        uint32_t reads = 0;
        for (const auto& [id, e] : ents) {
            if (!e.destroy_on_loot) continue;
            ++reads;
            if (!e.placed) continue;
            for (const auto& [corpse, at] : watched)
                if (within_4m(stored(e.pos), at)) {
                    out.emplace_back(id, stored(e.pos));
                    break;
                }
        }
        if (reverse_map) std::reverse(out.begin(), out.end());
        if (oracle_pos) *oracle_pos = reads;
    }
};

using DropEvent = std::pair<uint32_t, uint32_t>;  // (corpse_id, container_id)

static bool same_near(const std::vector<std::pair<uint32_t, KilnVec3>>& a,
                      const std::vector<std::pair<uint32_t, KilnVec3>>& b) {
    if (a.size() != b.size()) return false;
    for (size_t i = 0; i < a.size(); ++i)
        if (a[i].first != b[i].first || !LootTracker::same_pos(a[i].second, b[i].second)) return false;
    return true;
}

// Runs one scan_corpses step on `corpses` in deterministic corpse-id order given `loot`, appending (corpse, drop) events.
static std::vector<DropEvent> run_corpse_scan(const SimWorld& w, Corpses& corpses,
                                              const std::vector<uint32_t>& corpse_order,
                                              const std::vector<std::pair<uint32_t, KilnVec3>>& loot) {
    std::vector<DropEvent> events;
    std::vector<uint32_t> nearby, report;
    for (uint32_t cid : corpse_order) {
        auto it = corpses.find(cid);
        if (it == corpses.end()) continue;
        Corpse& c = it->second;
        nearby.clear();
        report.clear();
        for (const auto& [e, p] : loot)
            if (within_4m(p, c.at)) nearby.push_back(e);
        if (w.has_inv(cid)) nearby.push_back(cid);
        scan(cid, c, nearby, [&](uint32_t e) { return w.is_loot(e); },
             [&](uint32_t e) {
                 for (const auto& [le, lp] : loot)
                     if (le == e) return owner(corpses, e, lp);
                 return uint32_t{0};
             },
             report);
        for (uint32_t e : report) events.emplace_back(cid, e);
    }
    return events;
}

static void populate_8000_far_props(SimWorld& w, bool record) {
    for (uint32_t i = 0; i < 8000; ++i) {
        const uint32_t id = 10000u + i;
        w.spawn(id, KilnVec3{200.0 + static_cast<double>(i % 100) * 5.0, 0.0,
                             200.0 + static_cast<double>(i / 100) * 5.0},
                /*dol=*/true, /*loot_tpl=*/true, /*placed=*/true, record);
    }
}

static void tracker_matches_full_scan_and_skips_far_props() {
    SimWorld w;
    w.start_feed();
    populate_8000_far_props(w, /*record=*/false);
    // Pre-existing chest near corpse 1
    w.spawn(kChest, KilnVec3{11.0, 0.0, 10.0}, /*dol=*/true, /*loot_tpl=*/true, /*placed=*/true, /*record=*/false);

    LootTracker tracker;
    Corpses tr_corpses, or_corpses;
    std::vector<uint32_t> corpse_order;

    auto add_corpse = [&](uint32_t id, KilnVec3 at, uint64_t at_ms) {
        Corpse c;
        c.at = at;
        c.at_ms = at_ms;
        c.killer = 7;
        tr_corpses[id] = c;
        or_corpses[id] = c;
        corpse_order.push_back(id);
    };

    auto step_and_compare = [&](std::vector<DropEvent>* out_events = nullptr,
                                uint32_t* oracle_finds = nullptr, uint32_t* oracle_pos = nullptr) {
        std::vector<std::pair<uint32_t, KilnVec3>> watched;
        for (uint32_t cid : corpse_order)
            if (auto it = tr_corpses.find(cid); it != tr_corpses.end()) watched.emplace_back(cid, it->second.at);
        w.reset_counters();
        std::vector<std::pair<uint32_t, KilnVec3>> tr_near, or_near;
        CHECK(tracker.collect_nearby(watched, w, tr_near));
        w.oracle_nearby(watched, or_near, oracle_finds, oracle_pos);
        CHECK(same_near(tr_near, or_near));
        const auto tr_ev = run_corpse_scan(w, tr_corpses, corpse_order, tr_near);
        const auto or_ev = run_corpse_scan(w, or_corpses, corpse_order, or_near);
        CHECK(tr_ev == or_ev);
        if (out_events) *out_events = tr_ev;
    };

    add_corpse(kCorpse, KilnVec3{10, 0, 10}, 100);

    // Scan 1 (baseline / initial sync): 1 find, 8,001 pos reads; baseline records kChest
    std::vector<DropEvent> ev;
    uint32_t or_finds = 0, or_pos = 0;
    step_and_compare(&ev, &or_finds, &or_pos);
    CHECK(w.find_calls == 1 && w.pos_calls == 8001 && w.comp_calls == 0 && ev.empty());

    // Scan 2: one bounded live pass in slot order. No per-prop lookup even on this first follow-up.
    step_and_compare(&ev, &or_finds, &or_pos);
    CHECK(w.find_calls == 0 && w.pos_calls == 1 && w.batches == 1 && w.batch_rows == 8001 && tracker.is_synced() && ev.empty());

    // Scan 3 (steady state): 0 find, 1 pos read (only kChest!), 1 comp check vs oracle's 1 find + 8,001 pos reads
    step_and_compare(&ev, &or_finds, &or_pos);
    CHECK(w.find_calls == 0 && w.pos_calls == 1 && w.comp_calls == 1 && ev.empty());
    std::printf("drops_test steady-8000: before(full) find=%u pos=%u | after find=%u pos=%u comp=%u batches=%u live_rows=%u\n",
                or_finds, or_pos, w.find_calls, w.pos_calls, w.comp_calls, w.batches, w.batch_rows);

    // --- Moving bags & deterministic order ---
    // Two bags spawn in reverse ID order (2805 born before 2800): one at (0,0,0) (unsettled, teleports next scan),
    // one rolling 10 m away at (20,0,10), plus an unplaced bag that gets placed on the next scan.
    constexpr uint32_t kTeleportBag = 2805, kRollingBag = 2800, kDelayedBag = 2802;
    w.spawn(kTeleportBag, KilnVec3{0.0, 0.0, 0.0}, true, true);
    w.spawn(kRollingBag, KilnVec3{20.0, 0.0, 10.0}, true, true);
    w.spawn(kDelayedBag, KilnVec3{10.3, 0.0, 10.0}, true, true, /*placed=*/false);
    step_and_compare(&ev);
    CHECK(w.find_calls == 0 && w.pos_calls == 1 && w.batch_rows == 8003 && ev.empty());  // only kChest is near

    // Move kTeleportBag from (0,0,0) to corpse, roll kRollingBag to 2 m, and place kDelayedBag next to corpse
    w.ents[kTeleportBag].pos = KilnVec3{10.5, 0.0, 10.0};
    w.ents[kRollingBag].pos = KilnVec3{12.0, 0.0, 10.0};
    w.ents[kDelayedBag].placed = true;
    step_and_compare(&ev);  // first sighting of all 3
    CHECK(w.find_calls == 0 && w.pos_calls == 4 && ev.empty());
    step_and_compare(&ev);  // second sighting: reported in exact ascending ID order matching oracle!
    CHECK(w.find_calls == 0 && ev.size() == 3 &&
          ev[0] == DropEvent(kCorpse, kRollingBag) &&
          ev[1] == DropEvent(kCorpse, kDelayedBag) &&
          ev[2] == DropEvent(kCorpse, kTeleportBag));

    // A rolling bag leaves the radius, but stays in the live column pass.
    w.ents[kRollingBag].pos = KilnVec3{500.0, 0.0, 500.0};
    step_and_compare(&ev);
    step_and_compare(&ev);
    step_and_compare(&ev);  // no per-entity lookup of the far bag
    CHECK(w.find_calls == 0 && w.pos_calls == 3 && w.batch_rows == 8004);  // kChest, kDelayedBag, kTeleportBag

    // --- Reused IDs & chronological feed handling ---
    // Far prop 10042 retired and ID reused in the same scan window right next to corpse
    w.retire(10042);
    w.spawn(10042, KilnVec3{10.2, 0.0, 10.2}, true, true);
    // Far prop 10043 retired and reused as a non-DestroyOnLoot entity
    w.retire(10043);
    w.spawn(10043, KilnVec3{10.4, 0.0, 10.2}, false, false);
    // Transient entity born and retired in the same scan window
    w.spawn(99999, KilnVec3{10.1, 0.0, 10.1}, true, true);
    w.retire(99999);
    // Emplace overwrite (BORN without prior RETIRED) on far settled prop 10044 moved next to corpse
    w.spawn(10044, KilnVec3{10.6, 0.0, 10.2}, true, true);
    // Existing non-DestroyOnLoot entity gains DestroyOnLoot via COMPONENT_ADDED
    constexpr uint32_t kAddedBag = 2810;
    w.spawn(kAddedBag, KilnVec3{10.8, 0.0, 10.0}, false, false);
    w.add_destroy_on_loot(kAddedBag, true);
    step_and_compare(&ev);  // first sighting of 2810, 10042, 10044
    CHECK(w.find_calls == 0 && ev.empty());
    step_and_compare(&ev);  // second sighting: all 3 reported in exact order matching oracle
    CHECK(w.find_calls == 0 && ev.size() == 3 &&
          ev[0] == DropEvent(kCorpse, kAddedBag) &&
          ev[1] == DropEvent(kCorpse, 10042u) &&
          ev[2] == DropEvent(kCorpse, 10044u));

    // Dynamic component strip without retirement: stripped entity is pruned live and never falsely reported
    constexpr uint32_t kStripped = 2811;
    w.spawn(kStripped, KilnVec3{10.9, 0.0, 10.0}, true, true);
    step_and_compare(&ev);  // sighted once
    w.strip_destroy_on_loot(kStripped);
    step_and_compare(&ev);  // stripped before second sighting -> never reported
    CHECK(w.find_calls == 0 && ev.empty());

    // --- Container opened before the second look (claim) ---
    constexpr uint32_t kEarlyOpen1 = 2820, kEarlyOpen2 = 2821;
    w.spawn(kEarlyOpen1, KilnVec3{10.5, 0.0, 10.5}, true, true);
    step_and_compare(&ev);  // sighted once
    {
        const KilnVec3 p = w.ents[kEarlyOpen1].pos;
        const uint32_t tr_c = claim(tr_corpses, kEarlyOpen1, &p, [&](uint32_t e) { return w.is_loot(e); },
                                    [&](uint32_t e) { return w.has_inv(e); });
        const uint32_t or_c = claim(or_corpses, kEarlyOpen1, &p, [&](uint32_t e) { return w.is_loot(e); },
                                    [&](uint32_t e) { return w.has_inv(e); });
        CHECK(tr_c == kCorpse && or_c == kCorpse);
    }
    // Second container opened even before its first scan sighting
    w.spawn(kEarlyOpen2, KilnVec3{10.5, 0.0, 9.5}, true, true);
    {
        const KilnVec3 p = w.ents[kEarlyOpen2].pos;
        const uint32_t tr_c = claim(tr_corpses, kEarlyOpen2, &p, [&](uint32_t e) { return w.is_loot(e); },
                                    [&](uint32_t e) { return w.has_inv(e); });
        const uint32_t or_c = claim(or_corpses, kEarlyOpen2, &p, [&](uint32_t e) { return w.is_loot(e); },
                                    [&](uint32_t e) { return w.has_inv(e); });
        CHECK(tr_c == kCorpse && or_c == kCorpse);
    }
    step_and_compare(&ev);
    CHECK(w.find_calls == 0 && ev.empty());  // neither early-opened bag is reported twice
    step_and_compare(&ev);
    CHECK(w.find_calls == 0 && ev.empty());

    // --- Two corpses: far settled prop pickup + tie-break ownership + corpse Inventory ---
    const KilnVec3 c2_at = w.ents[10500].pos;  // (200, 0, 225), previously settled far prop
    constexpr uint32_t kCorpse2 = 3002, kCorpse3 = 3003;
    add_corpse(kCorpse2, c2_at, 200);
    step_and_compare(&ev);  // baseline for corpse 2 picks up settled 10500 without a full find
    CHECK(w.find_calls == 0 && w.pos_calls < 60 && ev.empty());
    CHECK(tr_corpses[kCorpse2].before.count(10500) && or_corpses[kCorpse2].before.count(10500));

    // Third corpse dies right next to corpse 2 (newer death at same spot -> wins ties)
    add_corpse(kCorpse3, c2_at, 300);
    step_and_compare(&ev);  // baseline for corpse 3
    constexpr uint32_t kSharedBag = 2830;
    w.spawn(kSharedBag, c2_at, true, true);
    w.ents[kCorpse2] = SimWorld::Ent{c2_at, false, false, true, /*has_inventory=*/true};
    step_and_compare(&ev);  // first sighting of kSharedBag (owned by kCorpse3) and kCorpse2 itself
    CHECK(w.find_calls == 0 && ev.empty());
    step_and_compare(&ev);  // second sighting: both reported once to their respective owners
    CHECK(w.find_calls == 0 && ev.size() == 2 &&
          ev[0] == DropEvent(kCorpse2, kCorpse2) &&
          ev[1] == DropEvent(kCorpse3, kSharedBag));

    // --- Idle drain between deaths (keeps ring buffer from overflowing, 0 find on next corpse) ---
    tr_corpses.clear();
    or_corpses.clear();
    corpse_order.clear();
    for (uint32_t i = 0; i < 4000; ++i) {
        w.spawn(50000u + i, KilnVec3{900.0, 0.0, 900.0}, false, false);
        w.retire(50000u + i);
        if ((i + 1) % 1000 == 0) tracker.drain_idle(w);
    }
    CHECK(tracker.is_synced());
    constexpr uint32_t kCorpse4 = 3004;
    add_corpse(kCorpse4, KilnVec3{10, 0, 10}, 400);
    step_and_compare(&ev);
    CHECK(w.find_calls == 0 && w.pos_calls < 20 && ev.empty());

    // --- Feed overflow (> 8,192 changes between scans -> RESYNC fallback, then back to 0 find) ---
    constexpr uint32_t kPostOverflowBag = 2840;
    for (uint32_t i = 0; i < 4500; ++i) {
        w.spawn(60000u + i, KilnVec3{800.0, 0.0, 800.0}, false, false);
        w.retire(60000u + i);
    }
    w.spawn(kPostOverflowBag, KilnVec3{10.5, 0.0, 10.0}, true, true);
    step_and_compare(&ev);  // RESYNC -> full find (1 call), catches kPostOverflowBag!
    CHECK(w.find_calls == 1 && ev.empty());
    step_and_compare(&ev);  // second sighting reports kPostOverflowBag!
    CHECK(w.find_calls == 0 && ev.size() == 1 && ev[0] == DropEvent(kCorpse4, kPostOverflowBag));
    step_and_compare(&ev);  // back to steady state (0 find, tiny pos reads)
    CHECK(w.find_calls == 0 && w.pos_calls < 20 && ev.empty());

    // --- World change (feed invalidation + reused IDs in new world) ---
    w.invalidate_feed();
    w.ents.clear();
    tr_corpses.clear();
    or_corpses.clear();
    corpse_order.clear();
    populate_8000_far_props(w, /*record=*/false);
    // In the new world, ID 10000 sits at (10.5, 0, 10) right next to the new corpse
    w.ents[10000].pos = KilnVec3{10.5, 0.0, 10.0};
    constexpr uint32_t kNewWorldCorpse = 4001;
    add_corpse(kNewWorldCorpse, KilnVec3{10, 0, 10}, 500);
    step_and_compare(&ev);  // epoch changed -> full resync, 10000 recorded in baseline
    CHECK(w.find_calls == 1 && tr_corpses[kNewWorldCorpse].before.count(10000));
    // Explicit world reset (without feed invalidation, as reset_world on new server world without stop event)
    tracker.clear();
    step_and_compare(&ev);
    CHECK(w.find_calls == 1 && ev.empty());
    step_and_compare(&ev);  // verified batch
    CHECK(w.find_calls == 0 && ev.empty());
    step_and_compare(&ev);  // steady
    CHECK(w.find_calls == 0 && w.pos_calls == 1 && ev.empty());

    // --- Feed unavailable / suspended (INACTIVE -> old full-scan fallback, no stale cache) ---
    w.stop_feed();
    constexpr uint32_t kFallbackBag = 2850;
    w.spawn(kFallbackBag, KilnVec3{10.2, 0.0, 10.0}, true, true);
    step_and_compare(&ev);  // first sighting via full scan
    CHECK(w.find_calls == 1 && !tracker.is_synced() && ev.empty());
    step_and_compare(&ev);  // second sighting via full scan
    CHECK(w.find_calls == 1 && !tracker.is_synced() && ev.size() == 1 &&
          ev[0] == DropEvent(kNewWorldCorpse, kFallbackBag));
}

static void silent_add_and_late_movement() {
    SimWorld w;
    w.start_feed();
    w.spawn(5000, {-36, 0, -16}, true, true);
    w.spawn(5001, {0, 0, 0}, true, true, false);
    w.spawn(5002, {-12, 0, -16}, false, true);
    w.spawn(5003, {-32, 0, -16}, true, true);
    w.spawn(5004, {1000000016, 0, -16}, true, true);
    LootTracker t;
    const std::vector<std::pair<uint32_t, KilnVec3>> watched{{kCorpse, {-16, 0, -16}}, {kOther, {1000000000, 0, -16}}};
    std::vector<std::pair<uint32_t, KilnVec3>> got, expected;
    auto scan_now = [&] {
        CHECK(t.collect_nearby(watched, w, got));
        w.oracle_nearby(watched, expected);
        CHECK(same_near(got, expected));
    };
    scan_now();
    scan_now();
    scan_now();
    w.ents[5000].pos = {-20, 0, -16};  // rested outside 16 m, crosses into exactly 4 m
    w.ents[5001].pos = {-16, -4, -16};
    w.ents[5001].placed = true;  // no transform for three scans
    w.ents[5002].destroy_on_loot = true;  // vanilla add, no queue hint
    w.ents[5003].pos = {-16, 0, -20};
    w.ents[5004].pos = {1000000004, 0, -16};
    scan_now();
    CHECK(got.size() == 5);
    scan_now();
    w.ents[5000].pos.x = -20.0001;
    w.ents[5001].pos.y = -4.0001;
    w.strip_destroy_on_loot(5002);
    scan_now();
    CHECK(got.size() == 2);
    w.feed.record(5002, KILN_WORLD_CHANGE_COMPONENT_ADDED);
    scan_now(); // queued, still absent
    w.ents[5002].destroy_on_loot = true;
    scan_now();
    CHECK(got.size() == 3);
    w.reverse_map = true; // world::find walks occupied map slots, not sorted IDs
    w.stop_feed();
    scan_now();
    CHECK(got.size() == 3 && got.front().first == 5004);
    w.start_feed();
    scan_now();
    scan_now();
    CHECK(got.size() == 3 && got.front().first == 5004);
    w.fail_batch = true;
    w.reset_counters();
    scan_now();
    CHECK(w.find_calls == 1 && w.batches == 1 && !t.is_synced());
    w.fail_batch = false;
    w.reset_counters();
    scan_now();  // one full-only scan before another comparison
    CHECK(!t.is_synced() && w.batches == 0);
    w.mismatch = true;
    scan_now();
    CHECK(w.batches == 1 && !t.is_synced()); // the full scan won, no unverified row can be used next time
    w.mismatch = false;
    scan_now();
    scan_now();
    CHECK(w.batches == 1 && !t.is_synced());
    scan_now();
    CHECK(w.batches == 2 && t.is_synced());
    w.mismatch = true;
    scan_now();
    CHECK(!t.is_synced()); // malformed near row, including after a successful initial check
}

// Match the full scan across a long run of refusals and both transitions. Even an unusable
// reader can return a complete-looking prefix. Never spend a second traversal on every scan.
static void rejected_batches_back_off(bool disagree, bool steady) {
    SimWorld w;
    w.start_feed();
    w.reverse_map = true;
    LootTracker t;
    const LootTracker::Locations watched{{kCorpse, {0, 0, 0}}, {kOther, {2, 0, 0}}};
    const std::vector<uint32_t> order{kCorpse, kOther};
    Corpses actual, expected;
    for (const auto& [id, at] : watched) {
        actual[id].at = at;
        actual[id].at_ms = id == kOther ? 2 : 1;
    }
    expected = actual;
    LootTracker::Locations got, want;
    auto check = [&] {
        w.reset_counters();
        CHECK(t.collect_nearby(watched, w, got));
        w.oracle_nearby(watched, want);
        CHECK(same_near(got, want));
        const auto events = run_corpse_scan(w, actual, order, got);
        CHECK(events == run_corpse_scan(w, expected, order, want));
        return events;
    };
    w.spawn(6000, {1, 0, 0}, true, true);
    if (steady) {
        check();
        CHECK(t.is_synced());
    }
    w.fail_batch = !disagree;
    w.mismatch = disagree;
    unsigned attempts = 0;
    for (uint32_t i = 0; i < 108; ++i) {
        if (i == 1) w.spawn(6001, {1, 0, 0}, true, true);
        if (i == 2) w.spawn(6002, {-1, 0, 0}, true, true);
        if (i == 4) w.spawn(6003, {100, 0, 0}, true, true);
        if (i == 5) w.ents[6003].pos.x = -4;
        auto events = check();
        CHECK(!t.is_synced() && w.find_calls == 1);
        if (!disagree) CHECK(t.reason() && std::string_view(t.reason()).find("deadline") != std::string_view::npos);
        else CHECK(t.reason() && std::string_view(t.reason()).find("disagree") != std::string_view::npos);
        attempts += w.batches;
        if (i == 2) {
            CHECK(events == std::vector<DropEvent>({{kOther, 6001}}));
            for (Corpses* c : {&actual, &expected})
                CHECK(claim(*c, 6002, nullptr, [](uint32_t) { return true; }, [](uint32_t) { return false; }) == kCorpse);
        } else if (i == 6) {
            CHECK(events == std::vector<DropEvent>({{kCorpse, 6003}}));
        } else CHECK(events.empty());
    }
    std::printf("rejected batches: mismatch=%d steady=%d attempts=%u/108\n", disagree, steady, attempts);
    CHECK(attempts >= 2 && attempts <= 10);
    w.fail_batch = w.mismatch = false;
    for (int i = 0; i < 33 && !t.is_synced(); ++i) check();
    CHECK(t.is_synced() && w.find_calls == 1 && w.batches == 1);
    w.spawn(6004, {1, 0, 0}, true, true);
    CHECK(check().empty() && w.find_calls == 0 && w.batches == 1);
    w.fail_batch = true;
    CHECK(check() == std::vector<DropEvent>({{kOther, 6004}}));
    w.fail_batch = false;
    t.clear();  // a different world must not inherit a delay
    CHECK(check().empty() && t.is_synced() && w.batches == 1);
}

// A busy server may lose the feed every time, or only be fast enough after find warmed
// the map. Neither case may alternate verification and fallback indefinitely.
static void no_fast_pass_between_comparisons(bool lose_feed) {
    SimWorld w;
    w.start_feed();
    w.spawn(6100, {1, 0, 0}, true, true);
    LootTracker t;
    const LootTracker::Locations watched{{kCorpse, {0, 0, 0}}};
    LootTracker::Locations got, want;
    for (int i = 0; i < 108; ++i) {
        if (lose_feed) w.invalidate_feed();
        else w.fail_batch = t.is_synced();
        w.ents[6100].pos.x = i % 2 ? 0 : 100;
        CHECK(t.collect_nearby(watched, w, got));
        w.oracle_nearby(watched, want);
        CHECK(same_near(got, want));
    }
    std::printf("no fast pass: feed loss=%d attempts=%u/108\n", lose_feed, w.batches);
    CHECK(w.find_calls == 108 && w.batches <= 18);
    w.fail_batch = false;
    w.reset_counters();
    for (int i = 0; i < 34; ++i) CHECK(t.collect_nearby(watched, w, got));
    CHECK(t.is_synced() && w.find_calls < 34);
}

int main() {
    no_fast_pass_between_comparisons(false);
    no_fast_pass_between_comparisons(true);
    for (bool disagree : {false, true})
        for (bool steady : {false, true}) rejected_batches_back_off(disagree, steady);
    silent_add_and_late_movement();
    baseline_and_second_sighting();
    corpse_with_an_inventory_at_death_still_counts();
    claim_before_the_first_report();
    claim_of_sighted_reported_and_the_corpse();
    one_container_belongs_to_one_corpse();
    tracker_matches_full_scan_and_skips_far_props();
    std::printf("drops_test: %s\n", g_fail ? "FAILED" : "ok");
    return g_fail ? 1 : 0;
}

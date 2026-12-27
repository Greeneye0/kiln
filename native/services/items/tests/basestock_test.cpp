// SPDX-License-Identifier: MIT
// kiln.stations' live crafting-stock overlay (0.2.0-dev.32.3, cstock-live step 1) on the host, no game, no Wine: the
// table's values, the overlay entries (a value that differs from the world's own component, "unchanged = no entry"), list
// A's compaction, the pass after the game's rebuild against a fake bases system and a fake AddToBaseStock (added after the
// game's entries, no duplicate, stale and outside entities skipped, a full list stops it, Kiln's 4096 limit), the area
// deposit guard's count cut, the stand-down decision, the cache's cadence and kiln.internal.basestock's table checks.
//   g++ -std=c++20 -Wall -Wextra -I native/core/abi native/services/items/tests/basestock_test.cpp
#include "../basestock_internal.h"
#include "../basestock_logic.h"

#include <cstdio>
#include <cstring>
#include <string>
#include <utility>
#include <vector>

#include "services/kiln_hooks.h"

using namespace kitems::basestock;

namespace {
int pass = 0, fail = 0;
#define CHECK(x) do { if (x) ++pass; else { ++fail; std::printf("FAIL %d %s\n", __LINE__, #x); } } while (0)

Guid guid(uint8_t n) {
    Guid g{};
    for (int i = 0; i < 16; ++i) g.b[i] = static_cast<uint8_t>(n + i);
    return g;
}

// Template infos of a fake world: their address, whether the template holds InventoryCraftingStock.
constexpr uintptr_t kMagic = 0x1000, kChest = 0x2000, kBarrel = 0x3000, kMagic2 = 0x4000;

// ---- the table's values ----
void values_table() {
    Values v;
    CHECK(v.size() == 0 && v.version() == 0);
    CHECK(v.set(guid(1), 1) == KILN_OK && v.size() == 1 && v.version() == 1);
    CHECK(v.set(guid(1), 1) == KILN_OK && v.version() == 1);  // the same value: nothing changed
    CHECK(v.set(guid(1), 0) == KILN_OK && v.version() == 2);
    CHECK(v.set(guid(2), 1) == KILN_OK && v.size() == 2);
    CHECK(v.set(Guid{}, 1) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(v.set(guid(3), 2) == KILN_ERR_INVALID_ARGUMENT && v.set(guid(3), -2) == KILN_ERR_INVALID_ARGUMENT);
    const uint64_t before = v.version();
    CHECK(v.set(guid(9), -1) == KILN_OK && v.version() == before);  // dropping a value it does not hold changes nothing
    CHECK(v.set(guid(1), -1) == KILN_OK && v.size() == 1 && v.version() == before + 1);
    const auto l = v.list();
    CHECK(l.size() == 1 && l[0].first == guid(2) && l[0].second == 1);
    v.clear();
    CHECK(v.size() == 0 && v.version() == before + 2);
    v.clear();
    CHECK(v.version() == before + 2);  // already empty
    for (uint32_t i = 0; i < kMaxValues; ++i) {
        Guid g{};
        std::memcpy(g.b, &i, 4);
        g.b[15] = 1;
        CHECK(v.set(g, 1) == KILN_OK);
    }
    CHECK(v.set(guid(200), 1) == KILN_ERR_BUFFER_TOO_SMALL && v.size() == kMaxValues);
    CHECK(v.set(guid(200), -1) == KILN_OK);
}

// ---- the overlay entries: only a value that differs from the world's own component ----
Facts facts_of(const Guid& g) {
    if (g == guid(1)) return {true, kMagic, true};    // a Magic chest: holds the component
    if (g == guid(2)) return {true, kChest, false};   // an ordinary chest
    if (g == guid(3)) return {true, kBarrel, false};  // a barrel
    if (g == guid(4)) return {true, kMagic2, true};   // another Magic chest
    return {};                                        // not a template of this world
}
void plan_entries() {
    // the Magic chest out, the ordinary chest in; the barrel stays out and the second Magic chest stays in (unchanged: no
    // entry); a template this world does not have makes none either
    std::vector<std::pair<Guid, int8_t>> values = {{guid(1), 0}, {guid(2), 1}, {guid(3), 0}, {guid(4), 1}, {guid(7), 1}};
    const Sets s = plan(values, facts_of);
    CHECK(s.remove.size() == 1 && s.remove[0] == kMagic);
    CHECK(s.add.size() == 1 && s.add[0] == kChest);
    CHECK(s.unknown == 1 && s.unchanged == 2 && !s.empty());
    CHECK(s.removes(kMagic) && !s.removes(kChest) && s.adds(kChest) && !s.adds(kMagic) && !s.adds(kBarrel) && !s.adds(0));
    // every value equals the world's own component: nothing to do (no hooks go in for it)
    const Sets none = plan({{guid(1), 1}, {guid(2), 0}, {guid(4), 1}}, facts_of);
    CHECK(none.empty() && none.add.empty() && none.remove.empty() && none.unchanged == 3);
    CHECK(plan({}, facts_of).empty());
    // a resolved template info of 0 is no template
    const Sets zero = plan({{guid(5), 1}}, [](const Guid&) { return Facts{true, 0, false}; });
    CHECK(zero.empty() && zero.unknown == 1);
    // the sets are sorted (binary search) and unique, whatever the order of the values
    const Sets both = plan({{guid(3), 1}, {guid(2), 1}, {guid(2), 1}}, facts_of);
    CHECK(both.add.size() == 2 && both.add[0] == kChest && both.add[1] == kBarrel);
}

// ---- a fake bases system: per base list A {ptr, count, capacity}; AddToBaseStock by position ----
struct FakeBases {
    struct Base {
        std::vector<uint32_t> ids;
        uint64_t count = 0;
        int32_t lo = 0, hi = 0;  // the zone on x
        uint64_t capacity = 64;
    };
    std::vector<Base> b;
    std::vector<std::pair<uint32_t, uintptr_t>> templates;  // entity -> template info (absent: gone)
    std::vector<std::pair<uint32_t, int32_t>> positions;    // entity -> x
    int adds = 0, writes = 0;
    uintptr_t template_of(uint32_t id) const {
        for (auto& [e, t] : templates)
            if (e == id) return t;
        return 0;
    }
    void base(std::vector<uint32_t> ids, int32_t lo, int32_t hi, uint64_t capacity = 64) {
        Base x;
        x.capacity = capacity;
        x.ids.assign(capacity, 0);
        for (size_t i = 0; i < ids.size(); ++i) x.ids[i] = ids[i];
        x.count = ids.size();
        x.lo = lo, x.hi = hi;
        b.push_back(x);
    }
    std::vector<uint32_t> list(uint32_t i) const { return {b[i].ids.begin(), b[i].ids.begin() + static_cast<long>(b[i].count)}; }
};
struct FakeEnv {
    explicit FakeEnv(FakeBases* x) : f(x) {}
    FakeBases* f;
    uint32_t bases() { return static_cast<uint32_t>(f->b.size()); }
    bool list(uint32_t i, uint32_t** ids, uint64_t* n) {
        *ids = f->b[i].ids.data();
        *n = f->b[i].count;
        return true;
    }
    void set_count(uint32_t i, uint64_t n) {
        ++f->writes;
        f->b[i].count = n;
    }
    std::vector<std::pair<uint32_t, uint64_t>> games;
    void game_count(uint32_t i, uint64_t n) { games.push_back({i, n}); }
    uintptr_t template_of(uint32_t id) { return f->template_of(id); }
    bool record(uint32_t id, uint8_t* rec) {
        for (auto& [e, x] : f->positions)
            if (e == id) {
                std::memset(rec, 0, kRecordSize);
                std::memcpy(rec, &id, 4);
                const int64_t pos = static_cast<int64_t>(x) << 32;  // 32.32 fixed point, as CurrentTransform
                std::memcpy(rec + 8, &pos, 8);
                return true;
            }
        return false;
    }
    uint8_t add(const uint8_t* rec) {  // the game's AddToBaseStock: the first base whose zone holds it, no duplicate check
        ++f->adds;
        uint32_t id = 0;
        int64_t pos = 0;
        std::memcpy(&id, rec, 4);
        std::memcpy(&pos, rec + 8, 8);
        const int32_t x = static_cast<int32_t>(pos >> 32);
        for (auto& b : f->b)
            if (x >= b.lo && x < b.hi) {
                if (b.count >= b.capacity) return kListFull;
                b.ids[b.count++] = id;
                return kAdded;
            }
        return kNoBase;
    }
};

void compaction() {
    Sets s = plan({{guid(1), 0}}, facts_of);  // the Magic chest out
    std::vector<uint32_t> ids = {10, 11, 12, 13, 14};
    const auto tpl = [](uint32_t id) -> uintptr_t { return id == 10 || id == 12 ? kMagic : id == 14 ? 0 : kMagic2; };
    const uint64_t n = compact(ids.data(), ids.size(), s, tpl);
    CHECK(n == 3 && ids[0] == 11 && ids[1] == 13 && ids[2] == 14);  // order kept; one it cannot name stays
    Sets empty;
    std::vector<uint32_t> same = {1, 2, 3};
    CHECK(compact(same.data(), same.size(), empty, tpl) == 3 && same[0] == 1 && same[2] == 3);
}

void pass_after_rebuild() {
    FakeBases f;
    f.base({100, 101}, 0, 10);  // a Magic chest (100) and a chest of the template taken out (101)
    f.base({200}, 10, 20);
    f.templates = {{100, kMagic2}, {101, kMagic}, {200, kMagic2}, {300, kChest}, {301, kChest}, {302, kChest}, {303, kChest},
                   {304, kBarrel}};
    f.positions = {{300, 5}, {301, 15}, {302, 50}, {303, 3}, {304, 4}};
    // 303 is an ordinary chest the game already lists (its archetype holds the component: a spawn added it): no duplicate
    f.b[0].ids[f.b[0].count++] = 303;
    const Sets s = plan({{guid(1), 0}, {guid(2), 1}}, facts_of);
    std::vector<uint32_t> cache = {300, 301, 302, 303, 304, 300, 999};  // 304: no longer an added template; 999: gone
    Mark marks[kMaxBases];
    uint32_t n = 0;
    FakeEnv env{&f};
    const Pass p = run(env, s, cache, marks, &n);
    CHECK(f.list(0) == (std::vector<uint32_t>{100, 303, 300}));  // removed 101; 300 appended after the game's entries
    CHECK(f.list(1) == (std::vector<uint32_t>{200, 301}));
    CHECK(p.removed == 1 && p.added == 2 && p.duplicates == 2 && p.stale == 2 && p.outside == 1 && !p.full && p.limited == 0);
    CHECK(n == 2 && env.games == (std::vector<std::pair<uint32_t, uint64_t>>{{0, 2}, {1, 1}}));
    CHECK(marks[0].list == reinterpret_cast<uint64_t>(f.b[0].ids.data()) && marks[0].game == 2 && marks[0].total == 3);
    CHECK(marks[1].list == reinterpret_cast<uint64_t>(f.b[1].ids.data()) && marks[1].game == 1 && marks[1].total == 2);
    // the guard: the area deposit's view of base 0 sees the game's two entries only
    CHECK(guard_count(marks[0].list, 3, marks, n) == 2 && guard_count(marks[1].list, 2, marks, n) == 1);
    // AddToBaseStock does not dedupe: a second pass over the same lists (no rebuild in between) adds nothing again
    const int adds = f.adds;
    const Pass again = run(env, s, cache, marks, &n);
    CHECK(f.list(0) == (std::vector<uint32_t>{100, 303, 300}) && f.list(1) == (std::vector<uint32_t>{200, 301}));
    CHECK(again.added == 0 && again.removed == 0 && f.adds == adds + 1);  // only 302 (outside every base) was asked again
    // nothing to do: no compaction write, no add, the marks name no cut
    FakeBases g;
    g.base({1, 2}, 0, 10);
    g.templates = {{1, kMagic}, {2, kMagic2}};
    FakeEnv genv{&g};
    const Pass idle = run(genv, Sets{}, {}, marks, &n);
    CHECK(idle.added == 0 && idle.removed == 0 && g.adds == 0 && g.writes == 0 && n == 1 && marks[0].game == 2 && marks[0].total == 2);
    CHECK(guard_count(marks[0].list, 2, marks, n) == 2);
    // a list that cannot grow: the game's 0x27 stops the pass (as its own rebuild stops)
    FakeBases h;
    h.base({1}, 0, 10, 2);
    h.templates = {{1, kMagic2}, {5, kChest}, {6, kChest}, {7, kChest}};
    h.positions = {{5, 1}, {6, 2}, {7, 3}};
    FakeEnv henv{&h};
    const Pass full = run(henv, s, {5, 6, 7}, marks, &n);
    CHECK(full.full && full.added == 1 && h.list(0) == (std::vector<uint32_t>{1, 5}) && h.adds == 2);
}

void guard_cut() {
    Mark m[3] = {{0x5000, 4, 6}, {0x6000, 3, 3}, {0x7000, 0, 2}};
    CHECK(guard_count(0x5000, 6, m, 3) == 4);   // the overlay's two entries cut off
    CHECK(guard_count(0x5000, 4, m, 3) == 4);   // already the game's
    CHECK(guard_count(0x5000, 2, m, 3) == 2);   // never raised
    CHECK(guard_count(0x6000, 3, m, 3) == 3);   // no entry added to this base
    CHECK(guard_count(0x7000, 2, m, 3) == 0);   // only overlay entries: the deposit sees none
    CHECK(guard_count(0x8000, 9, m, 3) == 9);   // not a list the overlay touched (another module's view): unchanged
    CHECK(guard_count(0, 0, m, 3) == 0);        // the game's refusal (no base, no right): an empty view
    CHECK(guard_count(0x5000, 6, m, 0) == 6);   // no marks: the overlay is idle
}

void list_limit() {
    CHECK(within_limit(kMaxList) && !within_limit(kMaxList + 1) && kMaxList == 4096);
    // a base the game lists 4,095 containers in: one more fits, the next two are taken back
    FakeBases f;
    std::vector<uint32_t> game;
    for (uint32_t i = 0; i < 4095; ++i) game.push_back(10000 + i);
    f.base(game, 0, 10, 5000);
    f.templates = {{1, kChest}, {2, kChest}, {3, kChest}};
    for (uint32_t i = 0; i < 4095; ++i) f.templates.push_back({10000 + i, kMagic2});
    f.positions = {{1, 1}, {2, 2}, {3, 3}};
    const Sets s = plan({{guid(2), 1}}, facts_of);
    Mark marks[kMaxBases];
    uint32_t n = 0;
    FakeEnv env{&f};
    const Pass p = run(env, s, {1, 2, 3}, marks, &n);
    CHECK(p.added == 1 && p.limited == 2 && f.b[0].count == kMaxList && f.b[0].ids[4095] == 1);
    CHECK(marks[0].game == 4095 && marks[0].total == kMaxList);
    // the game's own list already longer than the limit: its entries are never cut, nothing is added to it
    FakeBases g;
    std::vector<uint32_t> big;
    for (uint32_t i = 0; i < 4097; ++i) big.push_back(20000 + i);
    g.base(big, 0, 10, 5000);
    g.templates = {{1, kChest}};
    g.positions = {{1, 1}};
    FakeEnv genv{&g};
    const Pass q = run(genv, s, {1}, marks, &n);
    CHECK(q.added == 0 && q.limited == 1 && q.long_list && g.b[0].count == 4097 && marks[0].game == 4097);
}

void stand_down() {
    Dep ok[4] = {{"RebuildBaseStock", KILN_CODE_ORIGINAL, KILN_OK}, {"AddToBaseStock", KILN_CODE_MANAGED, KILN_OK},
                 {"BaseStockForPlayer", KILN_CODE_ORIGINAL, KILN_OK}, {"the area deposit's base-stock call", KILN_CODE_ORIGINAL, KILN_OK}};
    CHECK(first_refused(ok, 4) == -1);
    Dep utl[4] = {ok[0], ok[1], {"BaseStockForPlayer", KILN_CODE_FOREIGN, KILN_OK}, ok[3]};  // Unified Tweaks Live's hook inside it
    CHECK(first_refused(utl, 4) == 2);
    Dep cbs[4] = {{"RebuildBaseStock", KILN_CODE_FOREIGN, KILN_OK}, ok[1], ok[2], ok[3]};  // a rewrite of list A's rebuild
    CHECK(first_refused(cbs, 4) == 0);
    Dep unknown[4] = {ok[0], ok[1], ok[2], {"the area deposit's base-stock call", KILN_CODE_UNKNOWN, KILN_OK}};
    CHECK(first_refused(unknown, 4) == 3);
    Dep unread[4] = {ok[0], {"AddToBaseStock", KILN_CODE_ORIGINAL, KILN_ERR_UNAVAILABLE}, ok[2], ok[3]};
    CHECK(first_refused(unread, 4) == 1);
}

// ---- follow-up B: a foreign guard site keeps removals working ----
void guard_split() {
    // the area deposit's guard: BaseStockForPlayer and the deposit's call; the core: RebuildBaseStock and AddToBaseStock
    const Dep core_ok[2] = {{"RebuildBaseStock", KILN_CODE_MANAGED, KILN_OK, false}, {"AddToBaseStock", KILN_CODE_ORIGINAL, KILN_OK, false}};
    const Dep guard_ok[2] = {{"BaseStockForPlayer", KILN_CODE_ORIGINAL, KILN_OK, true},
                             {"the area deposit's base-stock call", KILN_CODE_MANAGED, KILN_OK, true}};
    Dep d[4] = {core_ok[0], core_ok[1], guard_ok[0], guard_ok[1]};
    CodeVerdict v = code_verdict(d, 4);
    CHECK(v.verdict == Verdict::Ok && v.first == -1);
    d[2].state = KILN_CODE_FOREIGN;  // Unified Tweaks Live inside BaseStockForPlayer: adds refused, removals kept
    v = code_verdict(d, 4);
    CHECK(v.verdict == Verdict::RemovalsOnly && v.first == 2);
    d[3].rc = KILN_ERR_UNAVAILABLE;  // and the deposit's call unreadable: still the guard alone
    v = code_verdict(d, 4);
    CHECK(v.verdict == Verdict::RemovalsOnly && v.first == 2);
    d[1].state = KILN_CODE_FOREIGN;  // AddToBaseStock patched: everything stands down, whatever came before
    v = code_verdict(d, 4);
    CHECK(v.verdict == Verdict::StandDown && v.first == 1);
    Dep r[4] = {core_ok[0], core_ok[1], guard_ok[0], guard_ok[1]};
    r[0].state = KILN_CODE_UNKNOWN;  // RebuildBaseStock unknown: stand down
    v = code_verdict(r, 4);
    CHECK(v.verdict == Verdict::StandDown && v.first == 0);
    // the plan without the guard: a template made crafting stock is refused (counted), one taken out still applies
    const std::vector<std::pair<Guid, int8_t>> values = {{guid(1), 0}, {guid(2), 1}, {guid(3), 1}, {guid(4), 1}};
    const Sets with = plan(values, facts_of, true);
    CHECK(with.add.size() == 2 && with.remove.size() == 1 && with.refused == 0);
    const Sets without = plan(values, facts_of, false);
    CHECK(without.add.empty() && without.remove.size() == 1 && without.remove[0] == kMagic && without.refused == 2 &&
          without.unchanged == 1 && !without.empty());
    // the pass without the guard hooked: removals happen, no add even from an add set (planned before the guard went off)
    FakeBases f;
    f.base({100, 101}, 0, 10);
    f.templates = {{100, kMagic2}, {101, kMagic}, {300, kChest}};
    f.positions = {{300, 5}};
    Mark marks[kMaxBases];
    uint32_t n = 0;
    FakeEnv env{&f};
    const Pass p = run(env, with, {300}, marks, &n, false);
    CHECK(f.list(0) == (std::vector<uint32_t>{100}) && p.removed == 1 && p.added == 0 && f.adds == 0);
    CHECK(n == 1 && marks[0].game == 1 && marks[0].total == 1 && guard_count(marks[0].list, 1, marks, n) == 1);
    // what kiln.internal.basestock's set takes in each state: nothing but drops while off; every value with removals only
    CHECK(set_accepts(KILN_BASESTOCK_READY, 1) && set_accepts(KILN_BASESTOCK_ACTIVE, 0) && set_accepts(KILN_BASESTOCK_REMOVALS_ONLY, 1) &&
          set_accepts(KILN_BASESTOCK_REMOVALS_ONLY, 0));
    CHECK(!set_accepts(KILN_BASESTOCK_UNAVAILABLE, 0) && !set_accepts(KILN_BASESTOCK_STOOD_DOWN, 1) && set_accepts(KILN_BASESTOCK_STOOD_DOWN, -1) &&
          set_accepts(KILN_BASESTOCK_UNAVAILABLE, -1));
    // a template made crafting stock applies only where the guard is in (the binder refuses such an entry per entry otherwise)
    CHECK(adds_apply(KILN_BASESTOCK_READY) && adds_apply(KILN_BASESTOCK_ACTIVE) && !adds_apply(KILN_BASESTOCK_REMOVALS_ONLY) &&
          !adds_apply(KILN_BASESTOCK_STOOD_DOWN) && !adds_apply(KILN_BASESTOCK_UNAVAILABLE));
    CHECK(removals_apply(KILN_BASESTOCK_REMOVALS_ONLY) && removals_apply(KILN_BASESTOCK_READY) && !removals_apply(KILN_BASESTOCK_STOOD_DOWN));
}

// ---- step 3: a Kiln client's own overlay from the server's lists (kiln:craftstock) ----
// The server sends the templates its world's overlay adds and takes out (Sets::add_guids / remove_guids, by GUID); a joined
// Kiln client turns them into values (remote_values: add 1, remove 0) and plans them against its own world's templates, then
// runs the same pass on its own client bases system after its own rebuild: no entry twice where its template already holds
// the component, the guard's marks for its own area deposit.
void client_lists() {
    // the server world: the Magic chest out, the ordinary chest in; its lists by GUID
    const Sets server = plan({{guid(1), 0}, {guid(2), 1}, {guid(4), 1}, {guid(7), 1}}, facts_of);
    CHECK(server.add_guids == std::vector<Guid>{guid(2)} && server.remove_guids == std::vector<Guid>{guid(1)});
    // the client: its own values from the lists; a GUID in both lists is dropped (the message is refused that one)
    uint32_t dropped = 0;
    const auto values = remote_values(server.add_guids, server.remove_guids, &dropped);
    CHECK(values.size() == 2 && dropped == 0 && values[0].first == guid(1) && values[0].second == 0 && values[1].first == guid(2) &&
          values[1].second == 1);
    const auto both = remote_values({guid(2), guid(3), guid(2)}, {guid(3)}, &dropped);
    CHECK(both.size() == 1 && both[0].first == guid(2) && both[0].second == 1 && dropped == 1);
    CHECK(remote_values({}, {}, &dropped).empty() && dropped == 0);
    // the client world's own templates: other addresses, and its chest's template already holds the component (a start's
    // edit on this side too): the add makes no entry there, the removal does
    constexpr uintptr_t cMagic = 0x91000, cChest = 0x92000;
    const auto client_facts = [&](const Guid& g) -> Facts {
        if (g == guid(1)) return {true, cMagic, true};
        if (g == guid(2)) return {true, cChest, true};
        return {};
    };
    const Sets client = plan(values, client_facts);
    CHECK(client.add.empty() && client.remove == std::vector<uintptr_t>{cMagic} && client.unchanged == 1);
    // and where its chest's template lacks it, the client lists the chest too; its own rebuild, its own pass and marks
    const auto client_facts2 = [&](const Guid& g) -> Facts {
        if (g == guid(1)) return {true, cMagic, true};
        if (g == guid(2)) return {true, cChest, false};
        return {};
    };
    const Sets client2 = plan(values, client_facts2);
    FakeBases f;
    f.base({500, 501}, 0, 10);  // the client's view of a base: the Magic chest 501, another Magic chest 500
    f.templates = {{500, 0x93000}, {501, cMagic}, {600, cChest}};
    f.positions = {{600, 4}};
    Mark marks[kMaxBases];
    uint32_t n = 0;
    FakeEnv env{&f};
    const Pass p = run(env, client2, {600}, marks, &n);
    CHECK(f.list(0) == (std::vector<uint32_t>{500, 600}) && p.removed == 1 && p.added == 1);
    CHECK(guard_count(marks[0].list, 2, marks, n) == 1);  // its own area deposit sees the game's one entry
    // the lists the server's message carries are bounded
    CHECK(kMaxListGuids == kMaxValues);
}

// ---- one placed container (since 1.0) ----
void placed_values() {
    PlacedValues v(2);
    CHECK(v.set(0, 1, -1) == KILN_ERR_INVALID_ARGUMENT && v.set(5, 2, -1) == KILN_ERR_INVALID_ARGUMENT &&
          v.set(5, 1, 2) == KILN_ERR_INVALID_ARGUMENT && v.version() == 0);
    CHECK(v.set(5, 1, -1) == KILN_OK && v.version() == 1 && v.deposit(5) == -1);
    CHECK(v.set(5, 1, -1) == KILN_OK && v.version() == 1);
    CHECK(v.set(5, 1, 1) == KILN_OK && v.version() == 2 && v.deposit(5) == 1);
    CHECK(v.set(6, -1, 0) == KILN_OK && v.deposit(6) == 0 && v.deposit(7) == -1);
    CHECK(v.set(7, 1, 1) == KILN_ERR_BUFFER_TOO_SMALL && v.set(7, -1, -1) == KILN_OK && v.all().size() == 2);
    CHECK(v.set(5, -1, -1) == KILN_OK && v.all().size() == 1 && v.deposit(5) == -1);
    const uint64_t before = v.version();
    v.clear();
    CHECK(v.all().empty() && v.version() == before + 1);
    v.clear();
    CHECK(v.version() == before + 1);
}

void placed_pass() {
    PlacedValues v;
    v.set(300, 1, 1);    // ordinary chests: 300 with area deposits, 301 without, 302 its neighbour without a value
    v.set(301, 1, -1);
    v.set(101, 0, 1);    // a Magic chest taken out: no deposits either
    v.set(102, -1, 0);   // a Magic chest that only takes no deposits: it stays in the list
    v.set(303, 1, 1);    // outside every base
    v.set(999, 1, 1);    // gone
    Sets s;
    plan_placed(v.all(), true, &s);
    CHECK(s.add_entities == (std::vector<uint32_t>{300, 301, 303, 999}) && s.remove_entities == std::vector<uint32_t>{101});
    CHECK(s.deposit_entities == (std::vector<uint32_t>{300, 303, 999}) && !s.empty() && s.add.empty());
    const auto bases = [](FakeBases& f) {
        f.base({100, 101, 102}, 0, 10);
        f.templates = {{100, kMagic}, {101, kMagic}, {102, kMagic}, {299, kChest}, {300, kChest}, {301, kChest}, {302, kChest}, {303, kChest}};
        f.positions = {{299, 2}, {300, 5}, {301, 6}, {302, 7}, {303, 50}};
    };
    FakeBases f;
    bases(f);
    Mark marks[kMaxBases];
    uint32_t n = 0;
    FakeEnv env{&f};
    const std::vector<uint32_t> cache = s.add_entities;
    const Pass p = run(env, s, cache, marks, &n, true, true);
    // the neighbour 302 is not touched; the one with deposits stands right after the game's and is all the deposit sees more
    CHECK(f.list(0) == (std::vector<uint32_t>{100, 102, 300, 301}) && p.removed == 1 && p.added == 2 && p.outside == 1 && p.stale == 1);
    CHECK(marks[0].game == 3 && marks[0].total == 4 && guard_count(marks[0].list, 4, marks, n) == 3);
    // the deposit's reads are not answered on this build: the deposit sees the game's entries only
    FakeBases g;
    bases(g);
    FakeEnv genv{&g};
    run(genv, s, cache, marks, &n, true, false);
    CHECK(g.list(0) == (std::vector<uint32_t>{100, 102, 300, 301}) && marks[0].game == 2 && guard_count(marks[0].list, 4, marks, n) == 2);
    // the guard is off: nothing is brought in, what is taken out still is
    FakeBases h;
    bases(h);
    FakeEnv henv{&h};
    run(henv, s, cache, marks, &n, false, false);
    CHECK(h.list(0) == (std::vector<uint32_t>{100, 102}));
    Sets off;
    plan_placed(v.all(), false, &off);
    CHECK(off.add_entities.empty() && off.deposit_entities.empty() && off.refused == 4 && off.remove_entities.size() == 1);

    // over its template's value, both ways: every chest is crafting stock but 301, every Magic chest is out but 102; 299 took
    // deposits without being switched itself (its template is stock)
    PlacedValues w;
    w.set(301, 0, -1);
    w.set(102, 1, -1);
    w.set(302, -1, 1);
    Sets both = plan({{guid(1), 0}, {guid(2), 1}}, facts_of);
    plan_placed(w.all(), true, &both);
    FakeBases k;
    bases(k);
    FakeEnv kenv{&k};
    const Pass q = run(kenv, both, {102, 299, 300, 301, 302}, marks, &n, true, true);
    CHECK(k.list(0) == (std::vector<uint32_t>{102, 302, 299, 300}) && q.removed == 2 && q.duplicates == 1 && q.stale == 1);
    CHECK(marks[0].game == 2 && marks[0].total == 4);
}

void cadence() {
    CHECK(cache_due(100, 0, false));    // never built
    CHECK(cache_due(100, 99, true));    // a set changed
    CHECK(!cache_due(100, 99, false));
    CHECK(!cache_due(128, 99, false));
    CHECK(cache_due(129, 99, false));   // 30 steps (~0.5 s)
    CHECK(cache_due(5, 99, false));     // the step counter went back (a new world)
    CHECK(kCacheEvery == 30);
}

// ---- the checked code ranges from the image's own .pdata (follow-up A) ----
// A fake loaded image: a RUNTIME_FUNCTION table (sorted by begin) and the unwind infos it names.
struct FakeImage {
    std::vector<uint8_t> bytes = std::vector<uint8_t>(0x10000, 0);
    std::vector<RuntimeFunction> table;
    bool fail_reads = false;
    uint32_t next_unwind = 0x9000;
    // an unwind info: version 1, `codes` unwind codes, chained to `parent` when it is not null
    uint32_t unwind(uint8_t codes, const RuntimeFunction* parent) {
        const uint32_t at = next_unwind;
        bytes[at] = static_cast<uint8_t>(1 | ((parent ? kUnwChainInfo : 0) << 3));
        bytes[at + 2] = codes;
        uint32_t end = at + 4 + ((codes + 1u) & ~1u) * 2;
        if (parent) {
            std::memcpy(&bytes[end], parent, sizeof *parent);
            end += sizeof *parent;
        }
        next_unwind = (end + 3) & ~3u;
        return at;
    }
    void fn(uint32_t begin, uint32_t end, const RuntimeFunction* parent = nullptr, uint8_t codes = 3) {
        table.push_back(RuntimeFunction{begin, end, unwind(codes, parent)});
    }
    uint32_t count() const { return static_cast<uint32_t>(table.size()); }
    bool entry(uint32_t i, RuntimeFunction* out) const {
        if (fail_reads || i >= table.size()) return false;
        *out = table[i];
        return true;
    }
    bool read(uint32_t rva, void* out, size_t n) const {
        if (fail_reads || rva + n > bytes.size()) return false;
        std::memcpy(out, &bytes[rva], n);
        return true;
    }
};
void image_ranges() {
    FakeImage img;
    img.fn(0x1000, 0x118b);  // RebuildBaseStock's shape: one fragment
    img.fn(0x2000, 0x2100, nullptr, 0);
    const RuntimeFunction root = img.table.back();
    img.fn(0x2100, 0x2180, &root, 1);  // two chained fragments: one function of 0x1c0 bytes
    img.fn(0x2180, 0x21c0, &root, 2);
    img.fn(0x3000, 0x3010);
    img.fn(0x4000, 0x4100);
    img.fn(0x4100, 0x4200);  // the next function, right after: not part of 0x4000
    const RuntimeFunction other = img.table.back();
    img.fn(0x4200, 0x4240, &other);  // chained to 0x4100, not to 0x4000
    // an indirect entry (RUNTIME_FUNCTION_INDIRECT): its unwind field names 0x4100's entry, stored at 0x8000
    std::memcpy(&img.bytes[0x8000], &other, sizeof other);
    img.table.push_back(RuntimeFunction{0x4240, 0x4280, 0x8001});
    Extent e = function_extent(img, 0x1000, 0xde);
    CHECK(e.ok && e.size == 0x18b && e.why == nullptr);
    e = function_extent(img, 0x2000, 0x150);
    CHECK(e.ok && e.size == 0x1c0);  // the chained fragments count
    e = function_extent(img, 0x4000, 0x80);
    CHECK(e.ok && e.size == 0x100);  // the next function does not
    e = function_extent(img, 0x4100, 0x80);
    CHECK(e.ok && e.size == 0x180);  // its chained fragment and the indirect one
    e = function_extent(img, 0x3000, 0x40);  // shorter than its patterns reach: disagrees with the pattern
    CHECK(!e.ok && e.size == 0x10 && e.why && std::string(e.why).find("pattern") != std::string::npos);
    e = function_extent(img, 0x1004, 0x10);  // no entry starts there
    CHECK(!e.ok && e.why && std::string(e.why).find("no .pdata entry") != std::string::npos);
    e = function_extent(img, 0x2100, 0x10);  // a chained fragment is not a function's start
    CHECK(!e.ok && e.why);
    e = function_extent(img, 0x5000, 0x10);
    CHECK(!e.ok && e.why);
    CHECK(range_in_function(img, 0x2050, 0x2150) && range_in_function(img, 0x1000, 0x118b) && range_in_function(img, 0x2170, 0x21c0));
    CHECK(!range_in_function(img, 0x40f0, 0x4110));  // into the next function
    CHECK(!range_in_function(img, 0x1100, 0x1200));  // past the function's end, into no entry
    CHECK(!range_in_function(img, 0x6000, 0x6010) && !range_in_function(img, 0x1100, 0x1100));
    CHECK(range_in_function(img, 0x4180, 0x4240));  // 0x4100's fragments
    img.fail_reads = true;  // an unreadable table: a missing entry
    e = function_extent(img, 0x1000, 0xde);
    CHECK(!e.ok && e.why);
    CHECK(!range_in_function(img, 0x1000, 0x1010));
    FakeImage empty;
    CHECK(!function_extent(empty, 0x1000, 1).ok && !range_in_function(empty, 0x1000, 0x1001));
    // since 0.2.0-dev.32.16 the patterns' reach and the deposit range are sigdb symbols of the build
    // (stations/*Reach, stations/AreaDepositStockCall .. stations/AreaDepositStockEnd; basestock_sigdb_test.py)
    uint32_t reach = 0;
    CHECK(pattern_reach(0x141000, 0x1410de, &reach) && reach == 0xde);
    CHECK(!pattern_reach(0x141000, 0x141000, &reach) && !pattern_reach(0x141000, 0x140ff0, &reach));  // not past the start
    CHECK(!pattern_reach(0, 0x10de, &reach) && !pattern_reach(0x141000, 0, &reach));                   // unresolved
    CHECK(!pattern_reach(0x141000, 0x141000 + KILN_HOOKS_CODE_RANGE_MAX + 1, &reach));              // over the check's limit
    CHECK(pattern_reach(0x141000, 0x141000 + KILN_HOOKS_CODE_RANGE_MAX, &reach) && reach == KILN_HOOKS_CODE_RANGE_MAX);
    // the deposit range: the call's start, the hooked return inside it, the end after it
    CallRange r{};
    CHECK(deposit_range(0x1b2e1e, 0x1b2e7e, 0x1b2ebb, &r) && r.at == 0x1b2e1e && r.size == 0x9d);
    CHECK(!deposit_range(0x1b2e7e, 0x1b2e7e, 0x1b2ebb, &r));  // the return must lie after the start
    CHECK(!deposit_range(0x1b2e1e, 0x1b2ebb, 0x1b2ebb, &r));  // and before the end
    CHECK(!deposit_range(0x1b2ebb, 0x1b2e7e, 0x1b2e1e, &r) && !deposit_range(0, 0x1b2e7e, 0x1b2ebb, &r));
    CHECK(!deposit_range(0x1000, 0x1010, 0x1000 + KILN_HOOKS_CODE_RANGE_MAX + 1, &r));
}

// ---- kiln.internal.basestock v1: the consumer's table checks ----
KilnResult KILN_CALL t_set(const uint8_t*, int32_t) { return KILN_OK; }
void KILN_CALL t_clear() {}
uint32_t KILN_CALL t_status(char*, uint32_t) { return KILN_BASESTOCK_READY; }
KilnBaseStockInternalApi g_table = {{sizeof(KilnBaseStockInternalApi), KILN_BASESTOCK_INTERNAL_VERSION}, &t_set, &t_clear, &t_status};
const void* KILN_CALL service(KilnStr name, uint32_t version) {
    if (std::string(name.ptr, name.len) != KILN_BASESTOCK_INTERNAL_SERVICE) return nullptr;
    return version == KILN_BASESTOCK_INTERNAL_VERSION ? &g_table : nullptr;
}
void internal_table() {
    KilnApi api{};
    api.service = &service;
    CHECK(table(&api) == &g_table);
    g_table.header.version++;
    CHECK(table(&api) == nullptr);
    g_table.header.version--;
    g_table.header.size = sizeof(KilnServiceHeader) + 8;
    CHECK(table(&api) == nullptr);
    g_table.header.size = sizeof(KilnBaseStockInternalApi);
    g_table.status = nullptr;
    CHECK(table(&api) == nullptr);
    g_table.status = &t_status;
    CHECK(table(&api) == &g_table && table(nullptr) == nullptr);
    KilnApi none{};
    CHECK(table(&none) == nullptr);
}
}  // namespace

int main() {
    const std::pair<const char*, void (*)()> tests[] = {
        {"values_table", values_table}, {"plan_entries", plan_entries}, {"compaction", compaction},
        {"pass_after_rebuild", pass_after_rebuild}, {"guard_cut", guard_cut}, {"list_limit", list_limit},
        {"stand_down", stand_down}, {"guard_split", guard_split}, {"client_lists", client_lists}, {"placed_values", placed_values}, {"placed_pass", placed_pass}, {"cadence", cadence}, {"image_ranges", image_ranges}, {"internal_table", internal_table},
    };
    for (const auto& [name, fn] : tests) {
        const int before = fail;
        fn();
        std::printf("%s %s\n", fail == before ? "PASS" : "FAIL", name);
    }
    std::printf("basestock_test: %d checks passed, %d failed\n", pass, fail);
    return fail ? 1 : 0;
}

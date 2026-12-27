// SPDX-License-Identifier: MIT
// kiln.items loot's pure part (loot_core.h) on the host, no game: what the filters in force say about one thing, and
// what is kept of what a player was left with.
//   g++ -std=c++20 -pthread -I native/core/abi native/services/items/tests/loot_core_test.cpp && ./a.out
#include <barrier>
#include <cstdio>
#include <thread>

#include "../loot_core.h"

static int g_checks = 0, g_failed = 0;
#define CHECK(c)                                                              \
    do {                                                                      \
        ++g_checks;                                                           \
        if (!(c)) {                                                           \
            ++g_failed;                                                       \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #c);          \
        }                                                                     \
    } while (0)

using namespace kitems::loot;

static Thing thing(uint32_t item, uint32_t source = kGround) {
    Thing t;
    t.item = item;
    t.source = source;
    return t;
}

static Rule leave_items(std::vector<uint32_t> items) {
    Rule r;
    r.items = std::move(items);
    return r;
}

static Rule up_to(uint32_t item, uint32_t n) {
    Rule r;
    r.items = {item};
    r.take_up_to = n;
    return r;
}

// Two players with different reach in the same step, on two job workers whose sites run interleaved: each pass sees only
// its own numbers, and a thread with no pass of ours keeps the game's.
static void two_players_one_step() {
    std::barrier step(2);
    float box[2], usual[2], small[2], game[2];
    bool flies[2];
    auto pass = [&](int who, float reach, bool instant) {
        t_site = {reach, instant};
        KilnRegisters r{};
        set_xmm_f32(r.xmm5, 40.0f);
        step.arrive_and_wait();
        at_box(r);
        set_xmm_f32(r.xmm13, 3.5f);
        set_xmm_f32(r.xmm14, 2.0f);
        step.arrive_and_wait();
        game[who] = at_radius(r);
        r.rflags = kCarryFlag | kZeroFlag | 0x2;
        step.arrive_and_wait();
        at_pull(r);
        box[who] = xmm_f32(r.xmm5);
        usual[who] = xmm_f32(r.xmm13);
        small[who] = xmm_f32(r.xmm14);
        flies[who] = (r.rflags & (kCarryFlag | kZeroFlag)) != 0;
        t_site = {};
    };
    std::thread a(pass, 0, 60.0f, true);
    std::thread b(pass, 1, 1.0f, false);
    a.join();
    b.join();
    CHECK(box[0] == 60.0f && box[1] == 40.0f);  // a longer reach widens the box, a shorter one leaves it
    CHECK(usual[0] == 60.0f && usual[1] == 1.0f);
    CHECK(small[0] == 60.0f && small[1] == 1.0f);
    CHECK(game[0] == 3.5f && game[1] == 3.5f);
    CHECK(!flies[0] && flies[1]);

    // a thread without a pass of ours: the game's own numbers
    t_site = {};
    KilnRegisters r{};
    set_xmm_f32(r.xmm5, 40.0f);
    set_xmm_f32(r.xmm13, 3.5f);
    r.rflags = kCarryFlag;
    at_box(r);
    at_radius(r);
    at_pull(r);
    CHECK(xmm_f32(r.xmm5) == 40.0f && xmm_f32(r.xmm13) == 3.5f && r.rflags == kCarryFlag);
}

int main() {
    two_players_one_step();

    // nothing filtered: everything is taken and no read is asked for
    Filters none;
    Judge j = none.for_player(7);
    CHECK(j.empty());
    CHECK(!j.needs.counted && !j.needs.node && !j.needs.have);
    CHECK(j.judge(thing(10), 0).take);

    // "leave" for the named items only, in every source unless the rule names some
    Filters f;
    f.all.push_back({1, 100, 0, {leave_items({10, 20})}});
    j = f.for_player(7);
    CHECK(!j.judge(thing(10), 0).take);
    CHECK(j.judge(thing(10), 0).why == Why::Filter && j.judge(thing(10), 0).filter == 1);
    CHECK(!j.judge(thing(20, kChest), 0).take);
    CHECK(j.judge(thing(30), 0).take && j.judge(thing(30), 0).filter == 0);
    CHECK(j.judge(thing(0), 0).take);  // an item the pass could not name is never left by an item rule

    Filters corpses;
    Rule only_corpses = leave_items({10});
    only_corpses.sources = kCorpse | kPlant;
    corpses.all.push_back({2, 100, 0, {only_corpses}});
    j = corpses.for_player(7);
    CHECK(j.judge(thing(10, kGround), 0).take);
    CHECK(!j.judge(thing(10, kCorpse), 0).take);
    CHECK(!j.judge(thing(10, kPlant), 0).take);
    CHECK(j.judge(thing(10, kChest), 0).take);

    // categories and rarities: masks; an unknown one is not matched
    Filters masks;
    Rule by_kind;
    by_kind.categories = 1u << 3;
    by_kind.rarities = (1u << 0) | (1u << 1);
    masks.all.push_back({3, 100, 0, {by_kind}});
    j = masks.for_player(7);
    Thing t = thing(5);
    t.category = 3;
    t.rarity = 1;
    CHECK(!j.judge(t, 0).take);
    t.rarity = 2;
    CHECK(j.judge(t, 0).take);
    t.rarity = 0;
    t.category = 4;
    CHECK(j.judge(t, 0).take);
    t.category = 0xff;
    CHECK(j.judge(t, 0).take);

    // everything but some items; a thing the pass could not name is not left by it
    Filters only;
    Rule all_but;
    all_but.except = {10, 20};
    only.all.push_back({12, 100, 0, {all_but, up_to(10, 50)}});
    j = only.for_player(7);
    CHECK(j.judge(thing(20), 0).take);
    CHECK(j.judge(thing(10), 49).take && !j.judge(thing(10), 50).take);
    CHECK(!j.judge(thing(30), 0).take && j.judge(thing(30), 0).rule == 0);
    CHECK(j.judge(thing(0), 0).take);

    // gear below a level: a thing without a level is not matched
    Filters low;
    Rule weak;
    weak.below_level = 20;
    low.all.push_back({13, 100, 0, {weak}});
    j = low.for_player(7);
    t = thing(5);
    CHECK(j.judge(t, 0).take);
    t.level = 19;
    CHECK(!j.judge(t, 0).take);
    t.level = 20;
    CHECK(j.judge(t, 0).take);

    // counted for a quest or a collection, and the loot node: asked for only when a rule names them
    Filters counted;
    Rule only_counted;
    only_counted.counted = kCountedOnly;
    counted.all.push_back({4, 100, 0, {only_counted}});
    j = counted.for_player(7);
    CHECK(j.needs.counted && !j.needs.node);
    t = thing(5);
    CHECK(j.judge(t, 0).take);
    t.counted = true;
    CHECK(!j.judge(t, 0).take && j.judge(t, 0).why == Why::Counted);

    Filters never;
    Rule not_counted = leave_items({5});
    not_counted.counted = kCountedNever;
    never.all.push_back({5, 100, 0, {not_counted}});
    j = never.for_player(7);
    t = thing(5);
    CHECK(!j.judge(t, 0).take);
    t.counted = true;
    CHECK(j.judge(t, 0).take);

    Filters nodes;
    Rule by_node;
    by_node.nodes = {900};
    nodes.all.push_back({6, 100, 0, {by_node}});
    j = nodes.for_player(7);
    CHECK(j.needs.node && !j.needs.counted);
    t = thing(5, kChest);
    CHECK(j.judge(t, 0).take);
    t.node = 900;
    CHECK(!j.judge(t, 0).take);

    // up to an amount: by what the player carries
    Filters limit;
    limit.all.push_back({7, 100, 0, {up_to(10, 50)}});
    j = limit.for_player(7);
    CHECK(j.needs.have);
    CHECK(j.judge(thing(10), 0).take && j.judge(thing(10), 0).limit == 50);
    CHECK(j.judge(thing(10), 49).take);
    CHECK(!j.judge(thing(10), 50).take && j.judge(thing(10), 50).why == Why::Limit);
    CHECK(j.judge(thing(10), 50).filter == 7);
    CHECK(j.judge(thing(11), 500).take && j.judge(thing(11), 500).limit == kNoLimit);

    // several mods: the smallest amount wins, "leave" wins over any amount, whatever the order
    Filters two;
    two.all.push_back({8, 100, 0, {up_to(10, 50)}});
    two.all.push_back({9, 200, 0, {up_to(10, 20)}});
    j = two.for_player(7);
    CHECK(!j.judge(thing(10), 20).take && j.judge(thing(10), 20).filter == 9);
    CHECK(j.judge(thing(10), 19).take);
    two.all.push_back({10, 300, 0, {leave_items({10})}});
    j = two.for_player(7);
    CHECK(!j.judge(thing(10), 0).take && j.judge(thing(10), 0).why == Why::Filter && j.judge(thing(10), 0).filter == 10);

    // a filter for one player binds nobody else
    Filters mine;
    mine.all.push_back({11, 100, 7, {leave_items({10})}});
    CHECK(!mine.for_player(7).judge(thing(10), 0).take);
    CHECK(mine.for_player(8).empty());
    CHECK(mine.for_player(8).judge(thing(10), 0).take);

    // what was left: one entry per (item, source, why), the newest last, the oldest dropped
    LeftLog log;
    log.note({10, kGround, Why::Filter, 1, 0, 1});
    log.note({11, kGround, Why::Filter, 1, 0, 2});
    log.note({10, kGround, Why::Filter, 1, 0, 3});
    CHECK(log.entries.size() == 2 && log.entries.back().item == 10 && log.entries.back().step == 3);
    log.note({10, kChest, Why::Filter, 1, 0, 4});
    log.note({10, kChest, Why::Limit, 1, 0, 5});
    CHECK(log.entries.size() == 4);
    for (uint32_t i = 0; i < 100; ++i) log.note({1000 + i, kGround, Why::Filter, 1, 0, 10 + i});
    CHECK(log.entries.size() == kLeftKept);
    CHECK(log.entries.back().item == 1099 && log.entries.front().item == 1099 - (kLeftKept - 1));

    std::printf("loot_core_test: %d checks, %d failed\n", g_checks, g_failed);
    return g_failed ? 1 : 0;
}

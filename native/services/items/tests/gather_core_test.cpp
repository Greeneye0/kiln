// SPDX-License-Identifier: MIT
// kiln.gather's portable core (gather_core.h) and the marks (gather_mark.h): the game's weighted pick, stacks, the lines on
// their way through several listeners, listeners that come and go while rewards run. Host, ASan/UBSan and TSan; no game.
#include <cstdio>
#include <string>
#include <thread>

#include "../gather_core.h"
#include "../gather_mark.h"

using namespace kitems::gather;

namespace {
int failures = 0;
void check(bool ok, const char* why) {
    std::printf("%s %s\n", ok ? "PASS" : "FAIL", why);
    failures += !ok;
}

constexpr uint32_t kWood = 1, kResin = 2, kUnknown = 99;
uint32_t stack_of(uint32_t item) { return item == kWood ? 100 : item == kResin ? 10 : 0; }

Line game_line(uint32_t item, uint32_t amount, int32_t origin) {
    Line l{};
    l.item = item, l.amount = amount, l.origin = origin;
    return l;
}
Line change(uint32_t kind, uint32_t item, uint32_t amount, int32_t origin) {
    Line l = game_line(item, amount, origin);
    l.change = kind;
    return l;
}
bool call(const Listener& l, KilnGatherReward* r) {
    try {
        l.fn(r, l.user);
        return true;
    } catch (...) {
        return false;
    }
}
KilnResult fine(KilnOwner) { return KILN_OK; }
uint64_t total(const Plan& p, uint32_t item) {
    uint64_t n = 0;
    for (const auto& q : p.pieces)
        if (q.item == item) n += q.amount;
    return n;
}

void the_pick() {
    std::printf("-- the game's pick\n");
    Random r{12345, 67890};
    const float w[] = {1, 0, 3};
    int seen[3] = {};
    for (int i = 0; i < 40000; ++i) {
        const int32_t k = pick(3, &r, [&](uint32_t j) { return w[j]; });
        if (k < 0) check(false, "one of the entries is always taken");
        else ++seen[k];
    }
    check(seen[1] == 0 && seen[0] > 9000 && seen[0] < 11000 && seen[2] > 29000 && seen[2] < 31000, "by weight: one in four, never, three in four");
    // one step by hand: b = lo(b) * 36969 + hi(b), a = lo(a) * 18000 + hi(a), n = a + (b << 16), n / 2^32
    Random one{1, 1};
    const float f = random_between(&one, 0, 1);
    check(one.a == 18000 && one.b == 36969 && f == static_cast<float>(18000u + (36969u << 16)) * 0x1p-32f, "one step of the state, by hand");
    Random still{5, 6};
    check(random_between(&still, 2, 2) == 2 && still.a == 5 && still.b == 6, "an empty range takes no step");
    check(pick(0, &still, [](uint32_t) { return 1.0f; }) == -1, "no entries, no pick");
}

void stacks() {
    std::printf("-- stacks\n");
    const std::vector<Line> game = {game_line(kWood, 5, 0), game_line(kResin, 2, 1)};
    Plan p;
    make_plan({game[0], change(KILN_GATHER_AMOUNT, kResin, 25, 1), change(KILN_GATHER_ITEM, kWood, 250, -1)}, game, 0xFFFF, stack_of, &p);
    check(p.pieces.size() == 7 && p.pieces[0].change == KILN_GATHER_KEEP && p.pieces[0].amount == 5, "an untouched line stays one piece");
    check(total(p, kResin) == 25 && p.pieces[3].amount == 5 && total(p, kWood) == 255 && !p.grown && !p.left_out, "25 resin: 10, 10 and 5; 250 wood: three stacks");
    make_plan({change(KILN_GATHER_AMOUNT, kWood, 1000, 0)}, game, 0xFF, stack_of, &p);
    check(p.pieces.size() == 10 && total(p, kWood) == 1000, "a loose item carries at most a byte: a stack of 100 fits");
    make_plan({change(KILN_GATHER_AMOUNT, kResin, 100000, 1), game[0]}, game, 0x7FFFFFFF, stack_of, &p);
    check(p.pieces.size() <= kPieces && total(p, kResin) == 100000 && total(p, kWood) == 5 && p.grown && !p.left_out,
          "a hundred thousand: no more than 256 pieces, bigger ones, none lost, and the next line still has its place");
    make_plan({change(KILN_GATHER_AMOUNT, kResin, 4000000000u, 1)}, game, 0xFF, stack_of, &p);
    check(total(p, kResin) + p.left_out == 4000000000ull && p.left_out > 0, "what cannot be carried is counted, not wrapped");
    make_plan({change(KILN_GATHER_ITEM, kUnknown, 3, 0), change(KILN_GATHER_ITEM, kUnknown, 3, -1)}, game, 0xFF, stack_of, &p);
    check(p.unknown == kUnknown && p.pieces.size() == 1 && p.pieces[0].item == kWood && p.pieces[0].amount == 5,
          "an unknown item: the game's own line goes out, an added one is left out");
    make_plan({}, game, 0xFF, stack_of, &p);
    check(p.pieces.empty(), "nothing left: nothing");
    std::vector<Line> many(300, change(KILN_GATHER_ITEM, kWood, 1, -1));
    make_plan(many, game, 0xFFFF, stack_of, &p);
    check(total(p, kWood) == many.size() && !p.left_out, "the stack growth threshold cannot erase separate added lines");
    make_plan({change(KILN_GATHER_AMOUNT, kWood, 65535, 0), change(KILN_GATHER_AMOUNT, kResin, 65536, 1)}, game, 0xFFFF, stack_of, &p);
    check(total(p, kWood) == 65535 && total(p, kResin) == 65536 && p.left_out == 0, "both sides of the u16 boundary fit");
    make_plan({change(KILN_GATHER_AMOUNT, kWood, 65535, 0), change(KILN_GATHER_AMOUNT, kResin, 65536, 1)}, game, 0xFF, stack_of, &p);
    check(total(p, kWood) == 65535 && total(p, kResin) == 65536 && p.left_out == 0, "a byte per broken piece still carries two large lines");
    const std::vector<Line> wide = {game_line(kWood, 700, 0)};
    make_plan({wide[0], change(KILN_GATHER_ITEM, kResin, 3, -1)}, wide, 0xFF, stack_of, &p);
    check(total(p, kWood) == 700 && total(p, kResin) == 3 && std::all_of(p.pieces.begin(), p.pieces.end(), [](const Piece& q) { return q.amount <= 0xFF; }),
          "an untouched line of the game wider than one loose item: split, not cut off, when a mod adds something beside it");
}

void through_listeners() {
    std::printf("-- several listeners\n");
    Listeners all;
    KilnHandle a = 0, b = 0, c = 0;
    static std::string order;
    order.clear();
    all.listen(1, 0, [](KilnGatherReward* r, void*) {
        order += 'a';
        std::vector<Line> l(r->lines, r->lines + r->count);
        l[0].change = KILN_GATHER_AMOUNT;
        l[0].amount *= 2;
        r->set(r, l.data(), r->count);
        r->causer = 77;  // reaches nobody
    }, nullptr, &a, fine);
    all.listen(2, 5, [](KilnGatherReward* r, void*) {
        order += 'b';
        std::vector<Line> l(r->lines, r->lines + r->count);
        l.push_back(change(KILN_GATHER_ITEM, kResin, 1, -1));
        r->set(r, l.data(), static_cast<uint32_t>(l.size()));
    }, nullptr, &b, fine);
    all.listen(3, 0, [](KilnGatherReward* r, void*) {
        order += 'c';
        order += r->count == 2 && r->lines[0].amount == 10 && r->causer == 7 && r->game_count == 1 && r->game[0].amount == 5 ? '+' : '-';
        r->set(r, nullptr, 0);
        throw 1;
    }, nullptr, &c, fine);
    KilnGatherReward head{};
    head.size = sizeof head;
    head.causer = 7;
    const std::vector<Line> game = {game_line(kWood, 5, 0)};
    std::vector<Line> out;
    std::atomic<uint64_t> faults{0};
    const bool changed = run(head, game, *all.read(), call, &out, &faults);
    check(order == "bac+", "higher priority first, then in the order they came; each sees the lines before it and the game's own, nobody else's scribbles");
    check(changed && out.size() == 2 && out[0].amount == 10 && out[1].item == kResin && faults == 1, "one that faults leaves the others' work as it was");
    all.unlisten(a), all.unlisten(b), all.unlisten(c);
    check(all.empty() && all.unlisten(a) == KILN_ERR_NOT_FOUND, "gone is gone");

    // two mods that each double: times four, once each
    for (int i = 0; i < 2; ++i)
        all.listen(4, 0, [](KilnGatherReward* r, void*) {
            Line l = r->lines[0];
            l.change = KILN_GATHER_AMOUNT;
            l.amount *= 2;
            r->set(r, &l, 1);
        }, nullptr, &a, fine);
    run(head, game, *all.read(), call, &out, &faults);
    check(out.size() == 1 && out[0].amount == 20, "two mods that double: four times as much, not more");
    all.remove_owner(4);
    check(all.empty(), "an owner that goes takes its listeners along");
    check(all.listen(5, 0, [](KilnGatherReward*, void*) {}, nullptr, &a, [](KilnOwner) { return KILN_ERR_REVOKED; }) == KILN_ERR_REVOKED && all.empty(),
          "a revoked owner cannot come back");
}

void what_set_takes() {
    std::printf("-- set()\n");
    const std::vector<Line> game = {game_line(kWood, 5, 0), Line{}};  // the second: a template's line, no item yet
    const auto with = [&](std::vector<Line> l, std::vector<Line>* out, KilnResult* rc) {
        struct Ask {
            std::vector<Line>* l;
            KilnResult* rc;
        } ask{&l, rc};
        Listeners one;
        KilnHandle h = 0;
        one.listen(1, 0, [](KilnGatherReward* r, void* u) {
            auto* a = static_cast<Ask*>(u);
            *a->rc = r->set(r, a->l->data(), static_cast<uint32_t>(a->l->size()));
        }, &ask, &h, fine);
        std::atomic<uint64_t> faults{0};
        return run(KilnGatherReward{}, game, *one.read(), call, out, &faults);
    };
    std::vector<Line> out;
    KilnResult rc = KILN_OK;
    check(!with(game, &out, &rc) && rc == KILN_OK && out.size() == 2, "the same lines again: unchanged");
    check(!with({change(KILN_GATHER_AMOUNT, 0, 5, 0), game[1]}, &out, &rc) && rc == KILN_OK, "the game's own amount again: unchanged");
    check(with({change(KILN_GATHER_AMOUNT, kResin, 0, 0), game[1]}, &out, &rc) && out.size() == 1, "amount 0: the line is left out");
    check(!with({change(7, kWood, 5, 0)}, &out, &rc) && rc == KILN_ERR_INVALID_ARGUMENT, "an unknown change is refused");
    check(!with({change(KILN_GATHER_KEEP, kWood, 5, 9)}, &out, &rc) && rc == KILN_ERR_INVALID_ARGUMENT, "a line the game never gave is refused");
    check(!with({game[0], change(KILN_GATHER_AMOUNT, 0, 5, 1)}, &out, &rc) && rc == KILN_ERR_INVALID_ARGUMENT, "a template's amount needs its item");
    check(with({game[0], change(KILN_GATHER_AMOUNT, kResin, 5, 1)}, &out, &rc) && out[1].item == kResin && out[1].amount == 5, "with it: taken");
    check(with({change(KILN_GATHER_AMOUNT, kResin, 6, 0)}, &out, &rc) && out[0].item == kWood, "another amount never changes the item");
    check(with({change(KILN_GATHER_KEEP, kResin, 900, 0)}, &out, &rc) && out[0].item == kWood && out[0].amount == 5, "a kept line is the game's, whatever else it says");
    Call own;
    own.game = &game;
    check(set_lines(&own.view, nullptr, 0) == KILN_ERR_INVALID_ARGUMENT, "set() outside the call does nothing");
}

void at_once() {
    std::printf("-- listeners come and go while rewards run\n");
    Listeners all;
    std::atomic<bool> stop{false};
    std::atomic<uint64_t> bad{0};
    const auto work = [&] {
        const std::vector<Line> game = {game_line(kWood, 5, 0)};
        std::vector<Line> out;
        std::atomic<uint64_t> faults{0};
        while (!stop.load()) {
            if (all.empty()) continue;
            run(KilnGatherReward{}, game, *all.read(), call, &out, &faults);
            if (out.size() != 1 || (out[0].amount != 5 && out[0].amount != 10)) ++bad;
        }
    };
    std::thread t1(work), t2(work);
    for (int i = 0; i < 3000; ++i) {
        KilnHandle h = 0;
        all.listen(1, 0, [](KilnGatherReward* r, void*) {
            Line l = r->lines[0];
            l.change = KILN_GATHER_AMOUNT;
            l.amount = 10;
            r->set(r, &l, 1);
        }, nullptr, &h, fine);
        if (i & 1) all.unlisten(h);
        else all.remove_owner(1);
    }
    stop = true;
    t1.join(), t2.join();
    check(bad == 0 && all.empty(), "each reward is whole, with or without the change");
}

void marks() {
    std::printf("-- the marks\n");
    int tx = 0, other = 0;
    note_tx(&tx, 50, 9, 3, KILN_GATHER_PLANT);
    check(take_tx(&other, 50, 9).reward == 0, "another transaction: no mark");
    const Mark m = take_tx(&tx, 50, 9);
    check(m.reward == 3 && m.source == KILN_GATHER_PLANT && !m.ground, "the noted one");
    check(take_tx(&tx, 50, 9).reward == 0, "taken once: a second commit at the same address has none");
    note_tx(&tx, 50, 9, 3, KILN_GATHER_PLANT);
    check(take_tx(&tx, 51, 9).reward == 0 && take_tx(&tx, 50, 9).reward == 0, "the same address with another source: no mark, and the old note is gone");
    note_tx(&tx, 50, 9, 3, KILN_GATHER_PLANT);
    check(take_tx(&tx, 50, 10).reward == 0, "a note from an earlier step is worth nothing");
    note_tx(&tx, kAnySource, 9, 4, KILN_GATHER_FISHING);
    check(take_tx(&tx, 123, 9).reward == 4, "a place without a source entity");
    Ground g;
    g.add(700, 5, KILN_GATHER_NODE);
    check(g.find(700).reward == 5 && g.find(700).ground && g.find(701).reward == 0 && g.find(0).reward == 0, "a loose item is found by its id");
    for (uint32_t i = 0; i < Ground::kRoom; ++i) g.add(1000 + i, 6, KILN_GATHER_NODE);
    check(g.size() == Ground::kRoom && g.find(700).reward == 0 && g.find(1000).reward == 6, "the oldest go first");
    g.add(1000, 8, KILN_GATHER_NODE);
    g.add(9999999, 9, KILN_GATHER_NODE);
    check(g.find(1000).reward == 8 && g.find(9999999).reward == 9 && g.size() <= Ground::kRoom, "an id noted again counts once, by the newest");
    g.clear();
    check(g.size() == 0 && g.find(1000).reward == 0, "cleared with the world");
    for (uint32_t i = 1; i <= 10000; ++i) g.add(i, i, KILN_GATHER_NODE);
    for (uint32_t i = 10001; i < 50000; ++i) {
        g.add(i, i, KILN_GATHER_NODE);
        if (g.take(i).reward != i || g.take(i).reward) check(false, "picked up exactly once");
    }
    check(g.size() == 10000 && g.take(1).reward == 1, "ten thousand loose drops survive later pickups");
}
}  // namespace

int main() {
    the_pick();
    stacks();
    through_listeners();
    what_set_takes();
    at_once();
    marks();
    std::printf("%d failure(s)\n", failures);
    return failures ? 1 : 0;
}

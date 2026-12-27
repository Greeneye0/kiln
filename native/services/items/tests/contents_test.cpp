// SPDX-License-Identifier: MIT
// Host test of kiln.items.received's listen_contents (contents_logic.h, 1.0.0): fake committed transactions of one step as the
// commit hook reads them, and the rows per holder they make. No game, no Wine:
//   g++ -std=c++20 -Wall -Wextra -I native/core/abi native/services/items/tests/contents_test.cpp && ./a.out
#include <cstdio>
#include <vector>

#include "../contents_logic.h"

using namespace kitems::contents;
using kitems::received::Tx;

namespace {

int failures = 0, passes = 0;
void check(bool ok, const char* text) {
    std::printf("%s %s\n", ok ? "PASS" : "FAIL", text);
    (ok ? passes : failures)++;
}

constexpr uint32_t P = 3, P2 = 4;
constexpr uint32_t C = 1500, C2 = 1501;
constexpr uint32_t WOOD = 0x2b0cf1d5, IRON = 0x1111, SWORD = 0x43108313;

Op op(OpKind k, uint32_t holder, uint32_t item, uint32_t n, uint32_t pide = 0) {
    Op o;
    o.kind = k;
    o.holder = holder;
    o.player = holder == P || holder == P2;
    o.item = item;
    o.amount = n;
    o.pide = pide;
    o.slot = static_cast<uint64_t>(holder);
    return o;
}
Tx game(uint64_t step = 7) {
    Tx t;
    t.step = step;
    return t;
}
Tx mod(KilnOwner owner) {
    Tx t = game();
    t.kiln = true;
    t.owner = owner;
    return t;
}
void add(Step& s, std::vector<Op> ops, const Tx& tx = game(), uint32_t operator_player = 0, bool cut = false) {
    s.add(ops.data(), static_cast<uint32_t>(ops.size()), tx, operator_player, cut);
}
std::vector<KilnItemsContents> rows(Step& s) {
    std::vector<KilnItemsContents> v;
    s.take(&v);
    return v;
}
bool is(const std::vector<KilnItemsContents>& v, size_t i, uint32_t c, uint32_t item, uint32_t came, uint32_t went) {
    return i < v.size() && v[i].container == c && v[i].item == item && v[i].came == came && v[i].went == went;
}

}  // namespace

int main() {
    Step s;
    {
        add(s, {op(OpKind::PutMoved, C, WOOD, 1)}, game(7), P);
        add(s, {op(OpKind::TakeMoved, C, WOOD, 1)}, game(8), P2);
        const auto v = rows(s);
        check(v.size() == 2 && v[0].step == 7 && v[0].player == P && v[1].step == 8 && v[1].player == P2,
              "two steps queued together never cancel each other's changes or mix their players");
        add(s, {op(OpKind::PutNew, C, WOOD, 1), op(OpKind::Destroy, C, WOOD, 0)});
        const auto incomplete = rows(s);
        check(incomplete.size() == 1 && (incomplete[0].flags & KILN_CONTENTS_INCOMPLETE) &&
                  !incomplete[0].came && !incomplete[0].went,
              "an uncertain total that nets to zero still tells the listener to read the container");
    }
    {
        add(s, {op(OpKind::TakeMoved, P, WOOD, 12), op(OpKind::PutMoved, C, WOOD, 12)});
        const auto v = rows(s);
        check(v.size() == 1 && is(v, 0, C, WOOD, 12, 0) && v[0].player == P && v[0].flags == 0 && v[0].step == 7,
              "a player puts 12 wood into a chest: one row, 12 came, the player, the step; no row for the player");
        check(s.empty() && rows(s).empty(), "the step is empty after its rows were taken");
    }
    {
        for (uint32_t i = 0; i < 20; ++i) add(s, {op(OpKind::TakeMoved, P, i & 1 ? WOOD : IRON, 5), op(OpKind::PutMoved, C, i & 1 ? WOOD : IRON, 5)});
        const auto v = rows(s);
        check(v.size() == 2 && is(v, 0, C, IRON, 50, 0) && is(v, 1, C, WOOD, 50, 0), "twenty stacks in twenty transactions of one step: one row per item");
    }
    {
        add(s, {op(OpKind::TakeMoved, C, WOOD, 40), op(OpKind::PutMoved, C, WOOD, 40), op(OpKind::TakeMoved, C, SWORD, 1, 900), op(OpKind::PutMoved, C, SWORD, 1, 900)});
        check(rows(s).empty(), "a sort: nothing came and nothing went");
        add(s, {op(OpKind::TakeMoved, C, WOOD, 3), op(OpKind::PutMoved, P, WOOD, 3)});
        add(s, {op(OpKind::TakeMoved, P, WOOD, 3), op(OpKind::PutMoved, C, WOOD, 3)});
        add(s, {op(OpKind::TakeMoved, C, SWORD, 1, 900), op(OpKind::PutMoved, P, SWORD, 1, 900)});
        add(s, {op(OpKind::TakeMoved, P, SWORD, 1, 900), op(OpKind::PutMoved, C, SWORD, 1, 900)});
        check(rows(s).empty(), "taken and put back in the same step, a stack and a piece of gear: no change");
    }
    {
        add(s, {op(OpKind::TakeMoved, C, SWORD, 1, 900), op(OpKind::PutMoved, P, SWORD, 1, 900), op(OpKind::TakeMoved, P, SWORD, 1, 901), op(OpKind::PutMoved, C, SWORD, 1, 901)});
        const auto v = rows(s);
        check(v.size() == 1 && is(v, 0, C, SWORD, 1, 1), "one sword swapped for another: came 1 and went 1");
    }
    {
        add(s, {op(OpKind::TakeMoved, C, WOOD, 9), op(OpKind::PutMoved, C2, WOOD, 9)}, game(), P);
        const auto v = rows(s);
        check(v.size() == 2 && is(v, 0, C, WOOD, 0, 9) && is(v, 1, C2, WOOD, 9, 0) && v[0].player == P && v[1].player == P,
              "chest to chest by a player: both chests, the operator is who did it");
        add(s, {op(OpKind::TakeMoved, C, WOOD, 9), op(OpKind::PutMoved, C2, WOOD, 9)});
        const auto w = rows(s);
        check(w.size() == 2 && w[0].player == 0 && !(w[0].flags & KILN_CONTENTS_MANY_PLAYERS), "chest to chest with nobody named: no player");
    }
    {
        add(s, {op(OpKind::Take, C, WOOD, 4), op(OpKind::Take, C2, WOOD, 6), op(OpKind::PutNew, P, IRON, 1)});
        const auto v = rows(s);
        check(v.size() == 2 && is(v, 0, C, WOOD, 0, 4) && is(v, 1, C2, WOOD, 0, 6) && v[0].player == P, "crafting that takes from two chests: 4 and 6 went");
    }
    {
        add(s, {op(OpKind::PutNew, C, WOOD, 7), op(OpKind::PutNew, C, SWORD, 1, 950)});
        add(s, {op(OpKind::Take, C, SWORD, 1, 950)});
        const auto v = rows(s);
        check(v.size() == 1 && is(v, 0, C, WOOD, 7, 0) && v[0].player == 0, "loot made in a chest; a piece made and removed in the same step is nothing");
    }
    {
        add(s, {op(OpKind::Destroy, C, WOOD, 33)}, game(), P);
        auto v = rows(s);
        check(v.size() == 1 && is(v, 0, C, WOOD, 0, 33) && v[0].flags == 0 && v[0].player == P, "a stack thrown away: the count read before the call");
        add(s, {op(OpKind::Destroy, C, WOOD, 0)});
        v = rows(s);
        check(v.size() == 1 && is(v, 0, C, WOOD, 0, 1) && (v[0].flags & KILN_CONTENTS_INCOMPLETE), "its count not read: at least 1 went, INCOMPLETE");
        add(s, {op(OpKind::Destroy, C, SWORD, 0, 900)});
        v = rows(s);
        check(v.size() == 1 && is(v, 0, C, SWORD, 0, 1) && v[0].flags == 0, "a piece of gear thrown away is 1, whatever the count said");
    }
    {
        add(s, {op(OpKind::PutNew, C, WOOD, 1)}, mod(42));
        add(s, {op(OpKind::PutNew, C, IRON, 1)}, mod(42));
        auto v = rows(s);
        check(v.size() == 2 && v[0].flags == KILN_CONTENTS_BY_KILN && v[0].owner == 42, "one mod's two requests: BY_KILN with its owner");
        add(s, {op(OpKind::PutNew, C, WOOD, 1)}, mod(42));
        add(s, {op(OpKind::PutNew, C, IRON, 1)}, mod(43));
        v = rows(s);
        check(v.size() == 2 && v[0].flags == 0 && v[0].owner == 0, "two mods in one step: no single owner");
        add(s, {op(OpKind::PutNew, C, WOOD, 1)}, mod(42));
        add(s, {op(OpKind::TakeMoved, P, IRON, 1), op(OpKind::PutMoved, C, IRON, 1)});
        v = rows(s);
        check(v.size() == 2 && v[0].flags == 0 && v[0].player == P, "a mod and a player: the player, not BY_KILN");
        add(s, {op(OpKind::PutNew, C, WOOD, 1)});
        add(s, {op(OpKind::PutNew, C, WOOD, 1)}, mod(0));
        v = rows(s);
        check(v.size() == 1 && is(v, 0, C, WOOD, 2, 0) && v[0].flags == 0, "the game first, then Kiln's own work: not BY_KILN");
    }
    {
        add(s, {op(OpKind::TakeMoved, P, WOOD, 1), op(OpKind::PutMoved, C, WOOD, 1)});
        add(s, {op(OpKind::TakeMoved, P2, WOOD, 1), op(OpKind::PutMoved, C, WOOD, 1)});
        const auto v = rows(s);
        check(v.size() == 1 && is(v, 0, C, WOOD, 2, 0) && v[0].player == 0 && (v[0].flags & KILN_CONTENTS_MANY_PLAYERS), "two players in one step: MANY_PLAYERS, none named");
    }
    {
        add(s, {op(OpKind::TakeMoved, P, WOOD, 1), op(OpKind::PutMoved, P2, WOOD, 1), op(OpKind::Other, C, WOOD, 1), op(OpKind::PutMoved, 0, WOOD, 1), op(OpKind::PutNew, C, 0, 1)});
        check(s.empty(), "players only, water, a slot without a holder, no item: nothing is kept");
        add(s, {op(OpKind::PutNew, C, WOOD, 1)}, game(), 0, true);
        const auto v = rows(s);
        check(v.size() == 1 && (v[0].flags & KILN_CONTENTS_INCOMPLETE), "a transaction longer than what was read: INCOMPLETE");
    }
    {
        for (uint32_t i = 0; i < kMaxLines + 5; ++i) add(s, {op(OpKind::PutNew, C, 1000 + i, 1)});
        const auto v = rows(s);
        check(v.size() == kMaxLines && (v[0].flags & KILN_CONTENTS_INCOMPLETE), "more kinds of item than kept: cut, INCOMPLETE");
        uint32_t dropped = 0;
        for (uint32_t i = 0; i < kMaxChanges + 3; ++i) {
            const Op o = op(OpKind::PutNew, 10000 + i, WOOD, 1);
            dropped += s.add(&o, 1, game(), 0, false);
        }
        check(dropped == 3 && rows(s).size() == kMaxChanges, "more holders than kept: the rest is counted as dropped");
    }
    std::printf("contents_test: %d passed, %d failed\n", passes, failures);
    return failures ? 1 : 0;
}

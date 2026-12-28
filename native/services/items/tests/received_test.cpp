// SPDX-License-Identifier: MIT
// Host test of kiln.items.received's pure part (received_logic.h): fake committed transactions as the commit hook reads
// them (op list, holders, pickup bit, operator, source) and the rows they make. No game, no Wine:
//   g++ -std=c++20 -Wall -Wextra -I native/core/abi native/services/items/tests/received_test.cpp && ./a.out
#include <cstddef>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <initializer_list>
#include <string>
#include <vector>

#include "../received_logic.h"

using namespace kitems::received;

namespace {

int failures = 0, passes = 0;
void check(bool ok, const char* text) {
    std::printf("%s %s\n", ok ? "PASS" : "FAIL", text);
    (ok ? passes : failures)++;
}

constexpr uint32_t P = 3, P2 = 4;          // two players
constexpr uint32_t C = 1500, C2 = 1501;    // two chests
constexpr uint32_t WOOD = 0x2b0cf1d5, IRON = 0x1111, PLANK = 0x2222, SWORD = 0x43108313;
constexpr uint64_t slot(uint32_t inv, uint32_t k) { return static_cast<uint64_t>(inv) | (static_cast<uint64_t>(k) << 32); }

Op put_new(uint32_t holder, uint64_t s, uint32_t item, uint32_t n, bool player = true) {
    Op o;
    o.slot = s;
    o.item = item;
    o.amount = n;
    o.kind = OpKind::PutNew;
    o.holder = holder;
    o.player = player;
    return o;
}
Op put_moved(uint32_t holder, uint64_t s, uint32_t item, uint32_t n, uint32_t pide = 0, bool player = true) {
    Op o = put_new(holder, s, item, n, player);
    o.kind = OpKind::PutMoved;
    o.pide = pide;
    return o;
}
Op take_moved(uint32_t holder, uint64_t s, uint32_t item, uint32_t n, uint32_t pide = 0, bool player = false) {
    Op o = put_new(holder, s, item, n, player);
    o.kind = OpKind::TakeMoved;
    o.pide = pide;
    return o;
}
Op take(uint32_t holder, uint64_t s, uint32_t item, uint32_t n, uint32_t pide = 0, bool player = true) {
    Op o = take_moved(holder, s, item, n, pide, player);
    o.kind = OpKind::Take;
    return o;
}
Op other(uint32_t holder, uint64_t s) {
    Op o = put_new(holder, s, 0, 0);
    o.kind = OpKind::Other;
    return o;
}

struct Run {
    std::vector<Row> rows;
    bool truncated = false;
};
// classify, then what the hook does after the commit (pides[k]: the item entity op k's slot holds), then finish
Run run(std::vector<Op> ops, const Tx& tx, uint32_t cap = 64, std::vector<uint32_t> pides = {}) {
    std::vector<Row> rows(cap);
    bool used[512];
    const Result r = classify(ops.data(), static_cast<uint32_t>(ops.size()), tx, rows.data(), cap, used);
    for (uint32_t i = 0; i < r.rows; ++i)
        if (rows[i].read_after && rows[i].op < pides.size()) rows[i].r.pide = pides[rows[i].op];
    const uint32_t n = finish(rows.data(), r.rows);
    rows.resize(n);
    return {rows, r.truncated};
}

// row i, or an empty one when there are fewer rows (a failed check, never a crash)
const KilnItemsReceived& at(const Run& r, size_t i) {
    static const KilnItemsReceived none{};
    return i < r.rows.size() ? r.rows[i].r : none;
}

Tx game_tx(uint32_t op = 0, uint32_t source = 0, bool pickup = false) {
    Tx t;
    t.operator_entity = op;
    t.source = source;
    t.pickup = pickup;
    t.step = 4711;
    return t;
}
Tx kiln_tx(KilnOwner owner, uint64_t ticket) {
    Tx t = game_tx();
    t.kiln = true;
    t.owner = owner;
    t.ticket = ticket;
    return t;
}

}  // namespace

int main() {
    // 1. the game's pickup of a loose item: created, the drop named as the source, the pickup notice sent
    {
        auto r = run({put_new(P, slot(P, 2), WOOD, 5)}, game_tx(P, 900, true));
        check(r.rows.size() == 1 && at(r, 0).player == P && at(r, 0).item == WOOD && at(r, 0).count == 5 &&
                  at(r, 0).slot == slot(P, 2),
              "world pickup: one row, the player, the item, 5, the slot");
        check(at(r, 0).kind == KILN_RECEIVED_WORLD && at(r, 0).source == 900 && at(r, 0).flags == KILN_RECEIVED_PICKUP &&
                  at(r, 0).step == 4711 && at(r, 0).rarity == 0xFF,
              "world pickup: kind World, source = the drop, the game's pickup notice, the step, no rarity");
    }
    // 2. a Kiln give that tops up one stack and fills another slot: one row for the player, the first slot
    {
        auto r = run({put_new(P, slot(P, 0), WOOD, 3), put_new(P, slot(P, 5), WOOD, 2)}, kiln_tx(77, 12));
        check(r.rows.size() == 1 && at(r, 0).count == 5 && at(r, 0).slot == slot(P, 0) &&
                  at(r, 0).kind == KILN_RECEIVED_CREATED && at(r, 0).source == 0,
              "Kiln give over two slots: one row of 5 at the first slot, Created, no source");
        check(at(r, 0).flags == KILN_RECEIVED_BY_KILN && at(r, 0).owner == 77 && at(r, 0).ticket == 12,
              "Kiln give: BY_KILN with the request's owner and ticket, no pickup notice (no Notify)");
    }
    // 3. Items.Move from a chest into a player (the take half from the chest, the put half into two player slots)
    {
        auto r = run({take_moved(C, slot(C, 1), WOOD, 10), put_moved(P, slot(P, 3), WOOD, 6), put_moved(P, slot(P, 4), WOOD, 4)},
                     kiln_tx(77, 13));
        check(r.rows.size() == 1 && at(r, 0).count == 10 && at(r, 0).kind == KILN_RECEIVED_INVENTORY &&
                  at(r, 0).source == C && at(r, 0).slot == slot(P, 3),
              "Kiln move from a chest: one row of 10, Inventory, source = the chest");
        check(!(at(r, 0).flags & KILN_RECEIVED_PICKUP), "a plain Kiln move sends no pickup notice (operator 0, flags 0)");
    }
    // 4. the same move like a pickup (armed at the commit: pickup bit, operator = the player, source = the chest)
    {
        Tx t = kiln_tx(77, 14);
        t.pickup = true;
        t.operator_entity = P;
        t.source = C;
        auto r = run({take_moved(C, slot(C, 1), WOOD, 10), put_moved(P, slot(P, 3), WOOD, 10)}, t);
        check(r.rows.size() == 1 && at(r, 0).flags == (KILN_RECEIVED_PICKUP | KILN_RECEIVED_BY_KILN) &&
                  at(r, 0).source == C && at(r, 0).kind == KILN_RECEIVED_INVENTORY,
              "move like a pickup: PICKUP and BY_KILN, from the chest");
    }
    // 5. gear from a chest keeps its item entity; the game's own drag (no Kiln tag)
    {
        auto r = run({take_moved(C, slot(C, 0), SWORD, 1, 555), put_moved(P, slot(P, 6), SWORD, 1, 555)}, game_tx(P));
        check(r.rows.size() == 1 && at(r, 0).pide == 555 && at(r, 0).count == 1 && at(r, 0).source == C &&
                  at(r, 0).flags == KILN_RECEIVED_GEAR,
              "gear from a chest by the player's drag: its item entity, GEAR, from the chest, not Kiln's");
    }
    // 6.-9. inside one player's inventories: nothing is received
    {
        auto split = run({take_moved(P, slot(P, 0), WOOD, 5, 0, true), put_moved(P, slot(P, 7), WOOD, 5)}, game_tx(P));
        check(split.rows.empty(), "a split (half a stack to another slot of the same player): no row");
        auto merge = run({take_moved(P, slot(P, 1), WOOD, 40, 0, true), put_moved(P, slot(P, 0), WOOD, 40)}, game_tx(P));
        check(merge.rows.empty(), "a merge of two stacks of the same player: no row");
        auto sort = run({take_moved(P, slot(P, 0), WOOD, 100, 0, true), take_moved(P, slot(P, 1), IRON, 7, 0, true),
                         take_moved(P, slot(P, 2), WOOD, 50, 0, true), put_moved(P, slot(P, 0), IRON, 7),
                         put_moved(P, slot(P, 1), WOOD, 150)},
                        game_tx(P));
        check(sort.rows.empty(), "the game's sort of a player's inventory: no row");
        auto equip = run({other(P, slot(P2, 0)), take_moved(P, slot(P, 4), SWORD, 1, 9, true), put_moved(P, slot(100, 0), SWORD, 1, 9),
                          take_moved(P, slot(100, 1), SWORD, 1, 8, true), put_moved(P, slot(P, 4), SWORD, 1, 8)},
                         game_tx(P));
        check(equip.rows.empty(), "equip with a swap (two item entities moved inside, selection ops): no row");
        auto replace = run({take(P, slot(P, 3), SWORD, 1, 9), put_new(P, slot(P, 3), SWORD, 1)}, kiln_tx(5, 1), 64, {0, 10});
        check(replace.rows.empty(), "Kiln's REPLACE (the old item entity taken, a new one created in place): no row");
    }
    // 10. crafting into the player: inputs taken, the output created
    {
        auto r = run({take(P, slot(P, 0), WOOD, 4), put_new(P, slot(P, 2), PLANK, 1)}, game_tx(P, 0, true));
        check(r.rows.size() == 1 && at(r, 0).item == PLANK && at(r, 0).kind == KILN_RECEIVED_CREATED &&
                  (at(r, 0).flags & KILN_RECEIVED_PICKUP),
              "crafting output: the plank only, Created, with the game's pickup notice");
    }
    // 11. a gift from one player to another
    {
        auto r = run({take_moved(P, slot(P, 0), IRON, 7, 0, true), put_moved(P2, slot(P2, 1), IRON, 7)}, game_tx(P));
        check(r.rows.size() == 1 && at(r, 0).player == P2 && at(r, 0).source == P && at(r, 0).kind == KILN_RECEIVED_INVENTORY &&
                  !(at(r, 0).flags & KILN_RECEIVED_PICKUP),
              "a gift: the receiving player only, from the giver; no pickup notice (the giver is the operator)");
    }
    // 12. into a chest, a villager or a player storage holder: not a player
    {
        auto r = run({take_moved(P, slot(P, 0), WOOD, 5, 0, true), put_moved(C, slot(C, 0), WOOD, 5, 0, false),
                      put_new(C2, slot(C2, 0), IRON, 3, false)},
                     game_tx());
        check(r.rows.empty(), "items into chests (from a player, or created): no row");
    }
    // 13. a partial move: only what moved is in the ops
    {
        auto r = run({take_moved(C, slot(C, 0), WOOD, 6), put_moved(P, slot(P, 0), WOOD, 6)}, kiln_tx(77, 20));
        check(r.rows.size() == 1 && at(r, 0).count == 6, "a partial move (6 of 10 fit): a row of 6");
    }
    // 14. nothing arrives (a take, a destroy, water)
    {
        auto r = run({take(P, slot(P, 0), WOOD, 5), other(P, slot(P, 1))}, game_tx(P, 0, true));
        check(r.rows.empty(), "takes and other ops only: no row");
    }
    // 15. more rows than the capacity
    {
        auto r = run({take_moved(C, slot(C, 0), SWORD, 1, 1), take_moved(C, slot(C, 1), SWORD, 1, 2),
                      take_moved(C, slot(C, 2), SWORD, 1, 3), put_moved(P, slot(P, 0), SWORD, 1, 1),
                      put_moved(P, slot(P, 1), SWORD, 1, 2), put_moved(P, slot(P, 2), SWORD, 1, 3)},
                     game_tx(), 2);
        check(r.truncated && r.rows.size() == 2 && at(r, 0).pide == 1 && at(r, 1).pide == 2,
              "three pieces of gear and room for two rows: the first two, truncated");
    }
    // 16. created gear: the item entity is read after the commit; each piece its own row, plain items merge
    {
        auto r = run({put_new(P, slot(P, 0), SWORD, 1), put_new(P, slot(P, 1), SWORD, 1), put_new(P, slot(P, 2), WOOD, 2),
                      put_new(P, slot(P, 3), WOOD, 3)},
                     kiln_tx(9, 30), 64, {4242, 4243, 0, 0});
        check(r.rows.size() == 3 && at(r, 0).pide == 4242 && at(r, 1).pide == 4243 &&
                  (at(r, 0).flags & KILN_RECEIVED_GEAR) && at(r, 2).item == WOOD && at(r, 2).count == 5 &&
                  !(at(r, 2).flags & KILN_RECEIVED_GEAR),
              "two created swords (item entities read after the commit) and 5 wood over two slots: three rows");
    }
    // 17. the game's loot-all of a container: several items, one row each, the container as the source
    {
        Tx t = game_tx(P, C, true);
        auto r = run({take_moved(C, slot(C, 0), WOOD, 20), put_moved(P, slot(P, 0), WOOD, 20), take_moved(C, slot(C, 1), IRON, 4),
                      put_moved(P, slot(P, 1), IRON, 4), take_moved(C, slot(C, 2), SWORD, 1, 77), put_moved(P, slot(P, 2), SWORD, 1, 77)},
                     t);
        check(r.rows.size() == 3 && at(r, 0).item == WOOD && at(r, 1).item == IRON && at(r, 2).pide == 77,
              "loot-all: wood, iron and the sword, in the transaction's order");
        bool all = true;
        for (auto& row : r.rows) all = all && row.r.source == C && row.r.kind == KILN_RECEIVED_INVENTORY && (row.r.flags & KILN_RECEIVED_PICKUP);
        check(all, "loot-all: each from the container, with the game's pickup notice");
    }
    // 18. a put with no take anywhere in the transaction: Unknown, the transaction's source when it has one
    {
        auto r = run({put_moved(P, slot(P, 0), IRON, 2)}, game_tx(0, 1234));
        check(r.rows.size() == 1 && at(r, 0).kind == KILN_RECEIVED_UNKNOWN && at(r, 0).source == 1234,
              "a moved stack with no take: Unknown, the transaction's source");
    }
    // 19. the net: 3 wood out of the player and 5 in from a chest in one transaction
    {
        auto r = run({take_moved(P, slot(P, 0), WOOD, 3, 0, true), put_moved(C2, slot(C2, 0), WOOD, 3, 0, false),
                      take_moved(C, slot(C, 0), WOOD, 5), put_moved(P, slot(P, 1), WOOD, 5)},
                     game_tx());
        check(r.rows.size() == 1 && at(r, 0).count == 2 && at(r, 0).source == C, "3 out and 5 in: a row of 2 from the chest");
    }
    // 20. an arrival whose holder was not found is skipped (never a guess)
    {
        Op o = put_new(0, slot(77, 0), WOOD, 5);
        o.player = true;
        auto r = run({o}, game_tx());
        check(r.rows.empty(), "an arrival with no holder found: no row");
    }
    // 21. (review-items-received) GiveEquip of the item the player already wears: the old piece moves to the backpack (an
    // item entity moved inside), the new one is created in the equipment slot. The new piece is received.
    {
        auto r = run({other(P, slot(100, 3)), take_moved(P, slot(100, 3), SWORD, 1, 9, true), put_moved(P, slot(P, 5), SWORD, 1, 9),
                      put_new(P, slot(100, 3), SWORD, 1), other(P, slot(100, 3))},
                     kiln_tx(42, 7), 64, {0, 0, 0, 4300, 0});
        check(r.rows.size() == 1 && at(r, 0).pide == 4300 && at(r, 0).kind == KILN_RECEIVED_CREATED && at(r, 0).owner == 42 &&
                  (at(r, 0).flags & KILN_RECEIVED_GEAR),
              "GiveEquip over a worn piece of the same item: the new piece is received (the old one only moved inside)");
    }
    // 22. (review-items-received) a swap of two pieces of gear of the same item between a chest and the player: the
    // player's piece goes in, the chest's comes out. The chest's piece (its own item entity) is received.
    {
        auto r = run({take_moved(P, slot(P, 0), SWORD, 1, 9, true), take_moved(C, slot(C, 0), SWORD, 1, 8),
                      put_moved(P, slot(P, 0), SWORD, 1, 8), put_moved(C, slot(C, 0), SWORD, 1, 9, false)},
                     game_tx(P));
        check(r.rows.size() == 1 && at(r, 0).pide == 8 && at(r, 0).count == 1 && at(r, 0).source == C &&
                  at(r, 0).kind == KILN_RECEIVED_INVENTORY,
              "a same-item gear swap with a chest: the chest's piece is received, by its item entity");
    }
    // 23. (review-items-received) a loot-all of 70 one-item stacks of wood into the player, room for 64 rows: the stacks
    // of one item from one holder are one row, nothing truncated
    {
        std::vector<Op> ops;
        for (uint32_t k = 0; k < 70; ++k) {
            ops.push_back(take_moved(C, slot(C, k), WOOD, 1));
            ops.push_back(put_moved(P, slot(P, k), WOOD, 1));
        }
        auto r = run(ops, game_tx(P, C, true));
        check(!r.truncated && r.rows.size() == 1 && at(r, 0).count == 70 && at(r, 0).slot == slot(P, 0),
              "70 stacks of wood from one chest in one transaction: one row of 70, not truncated");
    }
    // 24. (merge-slot-move) what Items.MoveWithin (KILN_ITEMS_MOVE_WITHIN) commits in a player: the game's slot transfer
    // between two slots of the one owner, Kiln's tag on the transaction, never the pickup bit (AS_PICKUP is refused for it).
    // Every take and put has the same holder, so nothing is received
    {
        std::vector<Op> one_by_one;  // part of a stack into an empty slot: one item per call of the slot transfer
        for (int k = 0; k < 3; ++k) {
            one_by_one.push_back(take_moved(P, slot(P, 1), WOOD, 1, 0, true));
            one_by_one.push_back(put_moved(P, slot(P, 0), WOOD, 1));
        }
        check(run(one_by_one, kiln_tx(77, 30)).rows.empty(), "MoveWithin: 3 of 10 wood to an empty slot, one at a time: no row");
        auto swap = run({take_moved(P, slot(P, 0), WOOD, 10, 0, true), take_moved(P, slot(P, 3), IRON, 5, 0, true),
                         put_moved(P, slot(P, 3), WOOD, 10), put_moved(P, slot(P, 0), IRON, 5)},
                        kiln_tx(77, 31));
        check(swap.rows.empty(), "MoveWithin: a whole stack onto another item swaps the two: no row");
        auto merge = run({take_moved(P, slot(P, 0), WOOD, 5, 0, true), put_moved(P, slot(P, 2), WOOD, 5)}, kiln_tx(77, 32));
        check(merge.rows.empty(), "MoveWithin: a merge onto a stack of the same item: no row");
        constexpr uint32_t BAR = 101;  // the action bar (MoveOptions.ActionBar): another page of the same player
        auto gear = run({take_moved(P, slot(P, 4), SWORD, 1, 3077, true), take_moved(P, slot(BAR, 0), SWORD, 1, 3078, true),
                         put_moved(P, slot(BAR, 0), SWORD, 1, 3077), put_moved(P, slot(P, 4), SWORD, 1, 3078)},
                        kiln_tx(77, 33));
        check(gear.rows.empty(), "MoveWithin: two swords swap between the backpack and the action bar, each its item entity: no row");
    }
    // 25.-31. (items-replaces, 0.2.0-dev.32.11) a replacement kiln.items declared (KILN_ITEMS_REPLACE_LINKED): the row of
    // the new item names the old one only when the op list itself shows the old item entity taken (a take, kind 1) out of
    // the declared slot of the same player the new item arrived in
    constexpr uint32_t SWORD2 = 0x43108314;  // the next tier of the sword
    auto declared = [](uint32_t holder, uint32_t pide, uint64_t s, uint32_t item, uint32_t new_item, uint32_t stamp = 4242) {
        Tx t = kiln_tx(66, 40);
        t.replace.holder = holder;
        t.replace.pide = pide;
        t.replace.stamp = stamp;
        t.replace.item = item;
        t.replace.slot = s;
        t.replace.new_item = new_item;
        return t;
    };
    auto linked_to = [](const KilnItemsReceived& r, const Row& row, uint32_t pide, uint32_t stamp, uint32_t item, uint64_t s) {
        return (r.flags & KILN_RECEIVED_REPLACES) && row.replaces.pide == pide && row.replaces.stamp == stamp &&
               row.replaces.item == item && row.replaces.slot == s;
    };
    auto unlinked = [](const Run& r) {
        bool none = true;
        for (const auto& row : r.rows) none = none && !(row.r.flags & KILN_RECEIVED_REPLACES) && row.replaces.pide == 0;
        return none;
    };
    // 25. the next tier in place of a looted sword: one row, the new sword, Created by the mod, with the link
    {
        auto r = run({take(P, slot(P, 3), SWORD, 1, 9), put_new(P, slot(P, 3), SWORD2, 1)},
                     declared(P, 9, slot(P, 3), SWORD, SWORD2), 64, {0, 950});
        check(r.rows.size() == 1 && at(r, 0).item == SWORD2 && at(r, 0).pide == 950 && at(r, 0).kind == KILN_RECEIVED_CREATED &&
                  at(r, 0).owner == 66 && (at(r, 0).flags & KILN_RECEIVED_GEAR) && (at(r, 0).flags & KILN_RECEIVED_BY_KILN),
              "replace with another item: one row of the new piece, Created, the mod's");
        check(r.rows.size() == 1 && linked_to(at(r, 0), r.rows[0], 9, 4242, SWORD, slot(P, 3)),
              "replace with another item: the row names the old item entity, its stamp, item and slot (REPLACES)");
    }
    // 26. a levelled copy of the same item: the old piece is paired off with the declaration, so the new one is a row now
    {
        auto r = run({take(P, slot(P, 3), SWORD, 1, 9), put_new(P, slot(P, 3), SWORD, 1)},
                     declared(P, 9, slot(P, 3), SWORD, SWORD), 64, {0, 951});
        check(r.rows.size() == 1 && at(r, 0).item == SWORD && at(r, 0).pide == 951 && at(r, 0).count == 1 &&
                  r.rows.size() == 1 && linked_to(at(r, 0), r.rows[0], 9, 4242, SWORD, slot(P, 3)),
              "replace with the same item (a levelled copy): a row of the new piece with the link");
    }
    // 27. a plain give, and Kiln's own REPLACE (no declaration): no link; REPLACE is still no row at all
    {
        auto give = run({put_new(P, slot(P, 2), SWORD2, 1)}, kiln_tx(66, 41), 64, {952});
        check(give.rows.size() == 1 && unlinked(give), "a plain give: a row without a link");
        auto own = run({take(P, slot(P, 3), SWORD, 1, 9), put_new(P, slot(P, 3), SWORD, 1)}, kiln_tx(5, 1), 64, {0, 953});
        check(own.rows.empty(), "Kiln's own REPLACE (no declaration): still no row");
        auto two = run({take(P, slot(P, 0), WOOD, 4), put_new(P, slot(P, 2), PLANK, 1)}, game_tx(P, 0, true));
        check(two.rows.size() == 1 && unlinked(two), "the game's crafting (a take and a created item): no link");
    }
    // 28. refused: the declared original was not removed by this transaction
    {
        auto r = run({put_new(P, slot(P, 3), SWORD2, 1)}, declared(P, 9, slot(P, 3), SWORD, SWORD2), 64, {954});
        check(r.rows.size() == 1 && at(r, 0).item == SWORD2 && unlinked(r), "declared, but no take of the original: no link");
    }
    // 29. refused: the take is another player's (its slot's holder is not the player the new item arrived in)
    {
        auto r = run({take(P2, slot(P2, 3), SWORD, 1, 9), put_new(P, slot(P, 3), SWORD2, 1)},
                     declared(P, 9, slot(P2, 3), SWORD, SWORD2), 64, {0, 955});
        check(r.rows.size() == 1 && at(r, 0).player == P && unlinked(r), "declared, the take is another player's: no link");
        auto there = run({take(P2, slot(P2, 3), SWORD, 1, 9), put_new(P2, slot(P2, 3), SWORD2, 1)},
                         declared(P, 9, slot(P2, 3), SWORD, SWORD2), 64, {0, 956});
        check(there.rows.size() == 1 && at(there, 0).player == P2 && unlinked(there),
              "declared for one player, taken from and given to another: no link");
        auto chest = run({take(C, slot(C, 3), SWORD, 1, 9, false), put_new(C, slot(C, 3), SWORD2, 1, false)},
                         declared(C, 9, slot(C, 3), SWORD, SWORD2), 64, {0, 957});
        check(chest.rows.empty(), "a replacement inside a chest: no player, no row");
    }
    // 30. refused: the op list does not show exactly the declared removal
    {
        auto other_entity = run({take(P, slot(P, 3), SWORD, 1, 8), put_new(P, slot(P, 3), SWORD2, 1)},
                                declared(P, 9, slot(P, 3), SWORD, SWORD2), 64, {0, 958});
        check(other_entity.rows.size() == 1 && unlinked(other_entity), "a take of another item entity: no link");
        auto moved = run({take_moved(P, slot(P, 3), SWORD, 1, 9, true), put_moved(C, slot(C, 0), SWORD, 1, 9, false),
                          put_new(P, slot(P, 3), SWORD2, 1)},
                         declared(P, 9, slot(P, 3), SWORD, SWORD2), 64, {0, 0, 959});
        check(moved.rows.size() == 1 && at(moved, 0).item == SWORD2 && unlinked(moved),
              "the original moved out (a take-for-move, not a removal): no link");
        auto other_slot = run({take(P, slot(P, 4), SWORD, 1, 9), put_new(P, slot(P, 3), SWORD2, 1)},
                              declared(P, 9, slot(P, 3), SWORD, SWORD2), 64, {0, 960});
        check(other_slot.rows.size() == 1 && unlinked(other_slot), "the take is from another slot than the declared one: no link");
        auto other_item = run({take(P, slot(P, 3), IRON, 1, 9), put_new(P, slot(P, 3), SWORD2, 1)},
                              declared(P, 9, slot(P, 3), SWORD, SWORD2), 64, {0, 961});
        check(other_item.rows.size() == 1 && unlinked(other_item), "the take is of another item than the declared one: no link");
        auto twice = run({take(P, slot(P, 3), SWORD, 1, 9), take(P, slot(P, 3), SWORD, 1, 9), put_new(P, slot(P, 3), SWORD2, 1)},
                         declared(P, 9, slot(P, 3), SWORD, SWORD2), 64, {0, 0, 962});
        check(twice.rows.size() == 1 && unlinked(twice), "two takes that both match: not exact, no link");
        auto two_items = run({take(P, slot(P, 3), SWORD, 2, 9), put_new(P, slot(P, 3), SWORD2, 1)},
                             declared(P, 9, slot(P, 3), SWORD, SWORD2), 64, {0, 963});
        check(two_items.rows.size() == 1 && unlinked(two_items), "a take of more than the one item: no link");
        auto elsewhere = run({take(P, slot(P, 3), SWORD, 1, 9), put_new(P2, slot(P2, 0), SWORD2, 1)},
                             declared(P, 9, slot(P, 3), SWORD, SWORD2), 64, {0, 964});
        check(elsewhere.rows.size() == 1 && at(elsewhere, 0).player == P2 && unlinked(elsewhere),
              "the new item arrived in another player than the one it was taken from: no link");
        auto not_new = run({take(P, slot(P, 3), SWORD, 1, 9), put_new(P, slot(P, 3), IRON, 1)},
                           declared(P, 9, slot(P, 3), SWORD, SWORD2), 64, {0, 0});
        check(not_new.rows.size() == 1 && at(not_new, 0).item == IRON && unlinked(not_new),
              "an arrival of an item the declaration does not name: no link");
    }
    // 31. a plain new item in place of the gear, spread over two slots: one row of the whole count, with the link; rows
    // with different links never merge
    {
        auto r = run({take(P, slot(P, 3), SWORD, 1, 9), put_new(P, slot(P, 3), WOOD, 250), put_new(P, slot(P, 5), WOOD, 50)},
                     declared(P, 9, slot(P, 3), SWORD, WOOD), 64, {0, 0, 0});
        check(r.rows.size() == 1 && at(r, 0).item == WOOD && at(r, 0).count == 300 && at(r, 0).slot == slot(P, 3) &&
                  linked_to(at(r, 0), r.rows[0], 9, 4242, SWORD, slot(P, 3)),
              "300 wood in place of the sword over two slots: one row of 300 with the link");
        Row a{}, b{};
        a.r.player = b.r.player = P;
        a.r.item = b.r.item = WOOD;
        a.r.count = 2;
        b.r.count = 3;
        a.r.kind = b.r.kind = KILN_RECEIVED_CREATED;
        a.r.flags = b.r.flags = KILN_RECEIVED_REPLACES;
        a.replaces = Link{9, 1, SWORD, slot(P, 3)};
        b.replaces = Link{10, 2, SWORD, slot(P, 4)};
        Row two[2] = {a, b};
        check(finish(two, 2) == 2 && two[0].r.count == 2 && two[1].r.count == 3, "rows with different links do not merge");
    }
    check(sizeof(KilnItemsReceivedV2) == 96, "the v2 row is 96 bytes");
    // 32. the source's origin (v3, 0.2.0-dev.32.12): kiln.spawn's answer for the WORLD rows' source, on those rows only
    {
        KilnSpawnOrigin spawned{};
        spawned.size = sizeof spawned;
        spawned.state = KILN_SPAWN_ORIGIN_SPAWNED;
        spawned.owner = 91;
        spawned.stamp = (3ull << 60) | 1000000000123ull;
        spawned.flags = KILN_SPAWN_NO_TRACK;
        std::snprintf(spawned.mod, sizeof spawned.mod, "emf:big_loot");
        const Origin mod = origin_from(KILN_OK, spawned);
        check(mod.code == KILN_RECEIVED_ORIGIN_MOD && mod.owner == 91 && mod.stamp == spawned.stamp &&
                  std::string(mod.mod) == "emf:big_loot",
              "origin: a checked Kiln spawn (KILN_OK, SPAWNED) is MOD with its owner, stamp and mod");
        bool never_mod = true;
        const uint32_t states[] = {KILN_SPAWN_ORIGIN_NONE, KILN_SPAWN_ORIGIN_GONE, KILN_SPAWN_ORIGIN_UNCHECKED, 7u};
        for (uint32_t state : states) {
            KilnSpawnOrigin o = spawned;
            o.state = state;
            for (KilnResult rc : {KILN_OK, KILN_ERR_NOT_FOUND, KILN_ERR_UNAVAILABLE}) {
                const Origin x = origin_from(rc, o);
                never_mod = never_mod && x == Origin{} && x.code == KILN_RECEIVED_ORIGIN_UNKNOWN;
            }
        }
        for (KilnResult rc : {KILN_ERR_NOT_FOUND, KILN_ERR_UNAVAILABLE, KILN_ERR_INTERNAL}) never_mod = never_mod && origin_from(rc, spawned) == Origin{};
        check(never_mod, "origin: NONE, GONE, UNCHECKED, an unknown state or any error: UNKNOWN with nothing else set (never GAME)");
        KilnSpawnOrigin unterminated = spawned;
        std::memset(unterminated.mod, 'x', sizeof unterminated.mod);
        const Origin clipped = origin_from(KILN_OK, unterminated);
        check(std::strlen(clipped.mod) == sizeof clipped.mod - 1, "origin: a mod id without its NUL is cut, never read past");

        // a pickup of a Kiln-spawned loose item and, in the same transaction, a take out of a chest (the same id as the
        // source would not matter: only WORLD rows of that source get it)
        auto r = run({put_new(P, slot(P, 2), WOOD, 5), take_moved(C, slot(C, 0), IRON, 2), put_moved(P, slot(P, 3), IRON, 2)},
                     game_tx(P, 900, true));
        check(r.rows.size() == 2 && at(r, 0).kind == KILN_RECEIVED_WORLD && at(r, 1).kind == KILN_RECEIVED_INVENTORY,
              "origin: a World row and an Inventory row");
        check(world_source(r.rows.data(), 2) == 900, "origin: the source to ask about is the World rows' (the drop)");
        apply_origin(r.rows.data(), 2, 900, mod);
        check(r.rows[0].origin == mod && r.rows[1].origin == Origin{}, "origin: the World row gets it, the Inventory row stays UNKNOWN");
        apply_origin(r.rows.data(), 2, 901, Origin{});
        check(r.rows[0].origin == mod, "origin: another source's answer does not touch the row");
        auto chest = run({take_moved(C, slot(C, 0), IRON, 2), put_moved(P, slot(P, 3), IRON, 2)}, game_tx(P, C, true));
        check(world_source(chest.rows.data(), static_cast<uint32_t>(chest.rows.size())) == 0,
              "origin: no World row (a chest take whose source is the chest): nothing to ask");
        apply_origin(chest.rows.data(), static_cast<uint32_t>(chest.rows.size()), C, mod);
        check(chest.rows.size() == 1 && chest.rows[0].origin == Origin{}, "origin: an Inventory row with that source stays UNKNOWN");
        auto crafted = run({put_new(P, slot(P, 1), PLANK, 4)}, game_tx());
        check(world_source(crafted.rows.data(), 1) == 0 && crafted.rows[0].origin == Origin{}, "origin: a Created row: nothing to ask, UNKNOWN");

        // the v3 record
        const KilnItemsReceivedV3 v = to_v3(r.rows[0]);
        check(v.source_origin == KILN_RECEIVED_ORIGIN_MOD && v.source_owner == 91 && v.source_stamp == spawned.stamp &&
                  std::string(v.source_mod) == "emf:big_loot" && v.reserved == 0 && v.v2.row.kind == KILN_RECEIVED_WORLD &&
                  v.v2.row.source == 900 && v.v2.row.count == 5,
              "v3: the World row's record carries the v2 row and its origin");
        const KilnItemsReceivedV3 u = to_v3(r.rows[1]);
        check(u.source_origin == KILN_RECEIVED_ORIGIN_UNKNOWN && u.source_owner == 0 && u.source_stamp == 0 && u.source_mod[0] == 0,
              "v3: the Inventory row's record says UNKNOWN, nothing else");
        Row forged = r.rows[1];
        forged.r.kind = KILN_RECEIVED_INVENTORY;
        forged.origin = mod;  // never set by apply_origin; to_v3 still writes only what a World row may carry
        check(to_v3(forged).source_origin == KILN_RECEIVED_ORIGIN_UNKNOWN && to_v3(forged).source_mod[0] == 0,
              "v3: a row that is not World never carries an origin");
        check(sizeof(KilnItemsReceivedV3) == 184 && offsetof(KilnItemsReceivedV3, source_origin) == 96 &&
                  offsetof(KilnItemsReceivedV3, source_mod) == 120 && sizeof(KilnItemsReceivedApi) == 64 &&
                  offsetof(KilnItemsReceivedApi, listen_v3) == 40 && offsetof(KilnItemsReceivedApi, listen_contents) == 48,
              "v3: the row is 184 bytes (origin at 96, mod at 120); listen_v3 at 40, v4's listen_contents at 48, v5's listen_v5 last, the table 64");

        // v5 (1.0.0): the fresh reward a commit delivers
        auto mixed = r.rows;  // [0] World out of 900, [1] out of another inventory
        apply_reward(mixed.data(), static_cast<uint32_t>(mixed.size()), 41, 2, false);
        check(mixed[0].reward == 41 && mixed[0].reward_source == 2 && mixed[0].reward_flags == 0 && mixed[1].reward == 0,
              "v5: a reward straight from its source marks what was made new, never what another inventory held");
        const KilnItemsReceivedV5 w = to_v5(mixed[0]);
        check(w.reward == 41 && w.reward_source == 2 && std::memcmp(&w.v3, &v, sizeof v) == 0, "v5: the record is the v3 record and the reward");
        auto made_new = crafted.rows;
        apply_reward(made_new.data(), 1, 0, 2, false);
        check(made_new[0].reward == 0, "v5: no note, no reward");
        apply_reward(made_new.data(), 1, 42, 1, true);
        check(made_new[0].reward == 0, "v5: the mark of a loose item is only for a World row");
        apply_reward(made_new.data(), 1, 42, 3, false);
        check(made_new[0].reward == 42 && made_new[0].reward_source == 3, "v5: dug ground is Created and marked");
        auto lay = r.rows;
        apply_reward(lay.data(), static_cast<uint32_t>(lay.size()), 43, 4, true);
        check(lay[0].reward == 43 && lay[0].reward_flags == KILN_RECEIVED_REWARD_GROUND && lay[1].reward == 0, "v5: picked up from the ground says so");

        // finish() keeps rows of different origins apart
        Row a{}, b{};
        a.r.player = b.r.player = P;
        a.r.item = b.r.item = WOOD;
        a.r.kind = b.r.kind = KILN_RECEIVED_WORLD;
        a.r.source = b.r.source = 900;
        a.r.count = 2;
        b.r.count = 3;
        a.origin = mod;
        Row two[2] = {a, b};
        check(finish(two, 2) == 2 && two[0].origin == mod && two[1].origin == Origin{}, "finish: rows of different origins do not merge");
        b.origin = mod;
        Row same[2] = {a, b};
        check(finish(same, 2) == 1 && same[0].r.count == 5 && same[0].origin == mod, "finish: rows of the same origin merge");
    }
    std::printf("received logic: %d passed, %d failed\n", passes, failures);
    return failures ? EXIT_FAILURE : EXIT_SUCCESS;
}

// SPDX-License-Identifier: MIT
// What a removed mod's list changes leave behind (gate_players.cpp, gate_ledger.h): playerState's nodes and knowledge on the
// real Gate core over a fake game. A removal gives back what the mod took and takes back what it gave, never what the player
// earned or what another mod's list holds; one that cannot says why on the Gate's row. One test per case, then random
// sequences against a model: the character replayed without the removed mods.
//   gate_players_putback_test [first seed] [seeds]      (default: a few, the same every time)
#include "gate_players_fixture.h"
#include "../gate_ledger.h"
#include "../kiln_players_gate_internal.h"

#include <cstdlib>

namespace {

struct Lists : Fixture {
    KilnEntity e = 1;
    uint32_t count(uint32_t id) { return game.known(game.players.at(e), id); }
    uint32_t level(uint32_t node) {
        Player& p = game.players.at(e);
        return !p.nodes.count(node) ? 0 : game.node_max.count(node) ? p.levels[node] : 1;
    }
    uint64_t list(KilnOwner o, const char* field, const std::string& json) { return put(o, ref(field), KilnContentValue{}, json.c_str()); }
    uint64_t add(KilnOwner o, const char* field, uint32_t id) { return list(o, field, "{\"add\":[" + std::to_string(id) + "]}"); }
    uint64_t take(KilnOwner o, const char* field, uint32_t id) { return list(o, field, "{\"remove\":[" + std::to_string(id) + "]}"); }
    void ticks(int n) {
        for (int i = 0; i < n; ++i) tick();
    }
    void remove(KilnOwner o) {
        core.revoke(o);
        ticks(6);
    }
    // the outcome of a mod's last row of the field in the Gate's report ("": none)
    std::string row(const char* mod, const char* field) {
        const std::string rep = report(*g), open = std::string(R"({"mod":")") + mod + R"(","ref":")" + ref(field) + '"', key = R"("outcome":")";
        const size_t at = rep.rfind(open);
        if (at == std::string::npos) return {};
        const size_t from = rep.find(key, at) + key.size();
        return rep.substr(from, rep.find('"', from) - from);
    }
    void counters() {
        game.know_counters = {710, 711}, game.know_flag_ids = {730, 731}, game.node_max = {{40, 5}, {41, 5}};
    }
};
std::string num(uint64_t v) { return std::to_string(v); }

// An entry a mod's list gave that the game raised since: the removal takes the mod's part only
void test_raised_since() {
    Lists f;
    f.counters();
    const KilnOwner a = f.mod("a");
    f.list(a, "knowledge", R"({"add":[710,730]})");
    f.add(a, "nodes", 40);
    f.tick();
    f.game.grants = {{1, 710, 5}, {1, 730, 3}};  // the game counts 5 more and sets flag 3
    f.game.players[1].levels[40] = 3;             // the player buys two more levels
    gp::nodes_changed(1);
    f.tick();
    f.remove(a);
    check(f.count(710) == 5, "a Counter a mod's list gave and the game raised by 5: 5 stay, was " + num(f.count(710)));
    check(f.count(730) == 8, "a Flags entry: the game's own flag 3 stays, bits " + num(f.count(730)));
    check(f.level(40) == 2, "a node with levels: the player's two levels stay, at " + num(f.level(40)));
}

// What a mod's list took comes back with what the game added meanwhile
void test_taken_then_raised() {
    Lists f;
    f.counters();
    const KilnOwner a = f.mod("a");
    f.game.players[1].knowledge = {710, 730}, f.game.players[1].counts[710] = 57, f.game.players[1].flag_bits[730] = 6;
    f.list(a, "knowledge", R"({"remove":[710,730]})");
    f.tick();
    f.game.grants = {{1, 710, 3}, {1, 730, 4}};
    f.tick();
    check(f.count(710) == 3 && f.count(730) == 16, "a takes both, the game counts 3 and sets flag 4 after");
    f.remove(a);
    check(f.count(710) == 60 && f.count(730) == 22, "a's removal: 57 and 3, flags 1, 2 and 4: " + num(f.count(710)) + ", bits " + num(f.count(730)));
}

// Two mods' lists say the same entry: the first one's removal leaves it, the last one's takes it
void test_two_holders() {
    for (const bool first : {true, false}) {
        Lists f;
        const KilnOwner a = f.mod("a"), b = f.mod("b");
        f.list(a, "knowledge", R"({"add":[700]})");
        f.add(a, "nodes", 11);
        f.tick();
        f.list(b, "knowledge", "[700]");
        f.list(b, "nodes", "[11]");
        f.tick();
        f.remove(first ? a : b);
        check(f.count(700) == 1 && f.level(11) == 1, std::string("the other mod's list still holds both after ") + (first ? "a's" : "b's") + " removal");
        f.remove(first ? b : a);
        check(f.count(700) == 0 && f.level(11) == 0, "and neither stays after the last one's");
    }
}

// Two mods' lists say the opposite of one entry: whatever goes first, the character ends with what it had
void test_opposite_lists() {
    for (const bool had : {false, true})
        for (const bool first : {true, false}) {
            Lists f;
            f.counters();
            const KilnOwner a = f.mod("a"), b = f.mod("b");
            Player& p = f.game.players[1];
            if (had) p.knowledge = {700, 710}, p.counts[710] = 7, p.nodes = {11, 40}, p.levels[40] = 2;
            const auto say = [&](KilnOwner o, bool add) {
                f.list(o, "knowledge", add ? R"({"add":[700,710]})" : R"({"remove":[700,710]})");
                f.list(o, "nodes", add ? R"({"add":[11,40]})" : R"({"remove":[11,40]})");
                f.tick();
            };
            say(a, !had), say(b, had), say(a, !had);
            f.remove(first ? a : b);
            f.remove(first ? b : a);
            check(f.count(700) == had && f.count(710) == (had ? 7u : 0u) && f.level(11) == had && f.level(40) == (had ? 2u : 0u),
                  std::string(had ? "had" : "had not") + ", " + (first ? "a" : "b") + " goes first: " + num(f.count(700)) + " " + num(f.count(710)) +
                      " " + num(f.level(11)) + " " + num(f.level(40)));
        }
}

// The character lost what a mod's list gave and got it again by itself: it is the character's
void test_earned_again() {
    for (const int how : {0, 1, 2}) {
        Lists f;
        const KilnOwner a = f.mod("a"), c = f.mod("c");
        f.game.players[1].nodes = {5};
        f.add(a, "nodes", 11), f.add(a, "knowledge", 700);
        f.tick();
        const char* name = how == 0 ? "the game's own reset" : how == 1 ? "another mod's Progression.Respec" : "a respec action";
        if (how == 0) f.game.players[1].nodes.clear(), gp::nodes_changed(1), f.tick(), f.game.players[1].nodes = {11}, gp::nodes_changed(1);
        if (how == 1) f.game.direct(c, 1, KILN_PROG_OP_RESPEC, 0), f.game.direct(0, 1, KILN_PROG_OP_UNLOCK, 11);
        if (how == 2) f.act(c, ref("respec"), "{}"), f.act(c, ref("unlock"), R"({"node":11})");
        f.game.direct_know(how ? c : 0, 1, KILN_KNOW_OP_REVOKE, 700, KILN_KNOW_ALL);
        f.game.direct_know(how ? c : 0, 1, KILN_KNOW_OP_GRANT, 700, 1);
        f.ticks(2);
        check(f.level(11) == 1 && f.count(700) == 1, std::string(name) + ", then both again");
        f.remove(a);
        check(f.level(11) == 1 && f.count(700) == 1, std::string(name) + ": a's removal takes neither (" + num(f.level(11)) + ", " + num(f.count(700)) + ")");
    }
    // a node a list locked stays locked after the character's reset
    Lists f;
    const KilnOwner a = f.mod("a");
    f.game.players[1].nodes = {5, 6};
    f.take(a, "nodes", 5);
    f.tick();
    f.game.players[1].nodes.clear();
    gp::nodes_changed(1);
    f.tick();
    f.remove(a);
    check(f.json_of(ref("nodes")) == "[]", "a reset character gets no node back: " + f.json_of(ref("nodes")));
}
// but a list that itself took every node is no reset
void test_list_takes_every_node() {
    Lists f;
    const KilnOwner a = f.mod("a");
    f.game.players[1].nodes = {5, 6, 7};
    f.list(a, "nodes", "[]");
    f.ticks(2);
    check(f.json_of(ref("nodes")) == "[]", "a's list takes every node");
    gp::nodes_changed(1);
    f.tick();
    f.remove(a);
    check(f.json_of(ref("nodes")) == "[5,6,7]", "its removal gives all of them back: " + f.json_of(ref("nodes")));
}

// An entry a mod's list gave that the character gets by itself too (known already: nothing changes): it is the character's
void test_given_again() {
    for (const int how : {0, 1, 2}) {
        Lists f;
        const KilnOwner a = f.mod("a"), c = f.mod("c");
        f.add(a, "knowledge", 700);
        f.tick();
        if (how == 0) f.game.grants = {{1, 700, 1}};
        if (how == 1) f.game.direct_know(c, 1, KILN_KNOW_OP_GRANT, 700, 1);
        if (how == 2) f.act(c, ref("grantKnowledge"), R"({"id":700})");
        f.tick();
        f.remove(a);
        check(f.count(700) == 1, std::string(how == 0 ? "the game's own grant" : how == 1 ? "another mod's Knowledge.Grant" : "a grantKnowledge") +
                                     " of an entry a list gave: the list's removal leaves it");
        // in one step, after the list's grant: the order the game made them in counts
        const KilnOwner b = f.mod("b");
        f.add(b, "knowledge", 701);
        f.turn();
        if (how == 1) f.game.direct_know(c, 1, KILN_KNOW_OP_GRANT, 701, 1);
        f.game.run();
        gp::pump();
        f.remove(b);
        check(f.count(701) == (how == 1 ? 1u : 0u), "and in the same step");
    }
}

// A catch-up sees to it that the character has at least a value. What a list had given of it is the character's too then
void test_caught_up() {
    Lists f;
    f.counters();
    const KilnOwner a = f.mod("a"), c = f.mod("c");
    f.list(a, "knowledge", R"({"add":[700,710,730]})");  // known, 1, flag 1
    f.tick();
    const auto reached = [&](uint32_t id, uint32_t value) { gp::knowledge_done(0, 1, id, value, KILN_PLAYERS_GATE_KNOW_AT_LEAST, true, {}); };
    f.game.direct_know(c, 1, KILN_KNOW_OP_GRANT, 710, 4), f.game.direct_know(c, 1, KILN_KNOW_OP_GRANT, 730, 2);
    f.tick();
    reached(700, 1), reached(710, 5), reached(730, 6);
    f.remove(a);
    check(f.count(700) == 1 && f.count(710) == 5 && f.count(730) == 6,
          "a catch-up to 1, 5 and flags 1 and 2 over a list's: its removal leaves all of it (" + num(f.count(700)) + ", " + num(f.count(710)) + ", " + num(f.count(730)) + ")");
    const KilnOwner b = f.mod("b");
    f.add(b, "knowledge", 711);
    f.tick();
    f.game.direct_know(c, 1, KILN_KNOW_OP_GRANT, 711, 6);
    f.tick();
    reached(711, 3);  // less than it has by itself
    f.remove(b);
    check(f.count(711) == 6, "a catch-up to less than the character has by itself: the list's part goes (" + num(f.count(711)) + ")");
}

// A mod's list takes an entry and another mod's gives it in one step: the later one counts
void test_one_step() {
    Lists f;
    f.game.players[1].knowledge = {700}, f.game.players[1].nodes = {11};
    const KilnOwner a = f.mod("a"), b = f.mod("b");
    const uint64_t ta = f.take(a, "knowledge", 700), tb = f.add(b, "knowledge", 700);
    const uint64_t na = f.take(a, "nodes", 11), nb = f.add(b, "nodes", 11);
    f.add(b, "knowledge", 701);
    const uint64_t tc = f.take(a, "knowledge", 701);
    f.ticks(3);
    check(f.out(ta).outcome == KILN_GATE_APPLIED && f.out(tb).outcome == KILN_GATE_APPLIED && f.out(na).outcome == KILN_GATE_APPLIED &&
              f.out(nb).outcome == KILN_GATE_APPLIED && f.out(tc).outcome == KILN_GATE_APPLIED,
          "every write APPLIED");
    check(f.count(700) == 1 && f.level(11) == 1 && f.count(701) == 0, "take, then give: there; give, then take: not (" + num(f.count(700)) + " " +
                                                                          num(f.level(11)) + " " + num(f.count(701)) + ")");
}

// The same mod back while its old list is still on its way back: what it asks now stays
void test_back_meanwhile() {
    Lists f;
    KilnOwner a = f.mod("a");
    f.game.hold_results = true;
    f.add(a, "nodes", 11);
    f.turn();
    f.game.run();  // unlocked, the answer is not here yet
    f.core.revoke(a);
    f.turn(), f.turn(), f.turn();
    a = f.mod("a");
    const uint64_t t = f.add(a, "nodes", 11);
    f.turn();
    f.game.hold_results = false;
    f.game.finish();
    gp::pump();
    f.ticks(4);
    check(f.out(t).outcome == KILN_GATE_APPLIED && f.level(11) == 1, "its new unlock is APPLIED and stays (" + num(f.level(11)) + ")");
    f.remove(a);
    check(f.level(11) == 0, "its own removal takes it");
}

// Nodes hang on each other: a mod's own chain goes from its end, two removed mods' chains too, and what the player built on
// stays, with the game's reason on the row
void test_chains() {
    {
        Lists f;
        f.game.parent = {{12, 11}, {13, 12}};
        const KilnOwner a = f.mod("a");
        f.list(a, "nodes", R"({"add":[11,12,13]})");
        f.tick();
        check(f.json_of(ref("nodes")) == "[11,12,13]", "a's chain");
        f.remove(a);
        check(f.json_of(ref("nodes")) == "[]" && f.row("a", "nodes") == "reverted", "all of it goes: " + f.json_of(ref("nodes")) + ", " + f.row("a", "nodes"));
    }
    {
        Lists f;
        f.game.parent = {{12, 11}};
        const KilnOwner a = f.mod("a"), b = f.mod("b");
        f.add(a, "nodes", 11);
        f.tick();
        f.add(b, "nodes", 12);
        f.tick();
        f.core.revoke(a), f.core.revoke(b);
        f.ticks(8);
        check(f.json_of(ref("nodes")) == "[]" && f.row("a", "nodes") == "reverted" && f.row("b", "nodes") == "reverted",
              "two mods' chain, removed at once: " + f.json_of(ref("nodes")) + ", " + f.row("a", "nodes"));
    }
    {
        Lists f;
        f.game.parent = {{12, 11}};
        const KilnOwner a = f.mod("a");
        f.add(a, "nodes", 11);
        f.tick();
        f.game.direct(0, 1, KILN_PROG_OP_UNLOCK, 12);
        f.tick();
        f.remove(a);
        const std::string row = f.row("a", "nodes");
        check(f.json_of(ref("nodes")) == "[11,12]" && has(row, "kept: ") && has(row, "depend on it"), "the player built on it: it stays, and the row says why: " + row);
    }
    {
        Lists f;
        f.game.parent = {{5, 4}};
        f.game.players[1].nodes = {4, 5};
        const KilnOwner a = f.mod("a"), b = f.mod("b");
        f.take(a, "nodes", 5);
        f.tick();
        f.take(b, "nodes", 4);
        f.tick();
        f.remove(a);
        check(f.json_of(ref("nodes")) == "[]" && has(f.row("a", "nodes"), "not linked"), "5 hangs on 4, which b took: " + f.row("a", "nodes"));
        f.remove(b);
        f.ticks(4);
        check(f.json_of(ref("nodes")) == "[4,5]", "both are back once b is gone too: " + f.json_of(ref("nodes")));
    }
}

// What is on its way back, or stays because the game refused it, and another mod's list says it is right as it is: the list
// holds it from then on
void test_said_while_on_its_way() {
    {
        Lists f;
        const KilnOwner a = f.mod("a"), b = f.mod("b");
        f.game.players[1].knowledge = {700};
        f.take(a, "knowledge", 700);
        f.tick();
        f.core.revoke(a);
        f.turn(), f.turn();
        const Player was = f.game.players[1];
        f.game.players.erase(1);  // it leaves before the game gave it back
        f.game.run();
        gp::pump();
        f.tick();
        f.e = 4, f.game.players[4] = was;
        f.take(b, "knowledge", 700);  // back: 700 is not there, and that is what b asks for
        f.ticks(6);
        check(f.count(700) == 0, "b's list says 700 is gone while it is on its way back: it stays gone (" + num(f.count(700)) + ")");
        f.remove(b);
        check(f.count(700) == 1, "without b the character has it again (" + num(f.count(700)) + ")");
    }
    {
        Lists f;
        f.game.parent = {{12, 11}};
        const KilnOwner a = f.mod("a"), b = f.mod("b"), c = f.mod("c");
        f.add(a, "nodes", 11);
        f.tick();
        f.game.direct(0, 1, KILN_PROG_OP_UNLOCK, 12);
        f.tick();
        f.remove(a);  // 11 stays: 12 hangs on it
        f.add(b, "nodes", 11);
        f.tick();
        f.take(c, "nodes", 12);  // now 11 could go
        f.ticks(4);
        check(f.level(11) == 1, "b's list says 11 is there: it stays when nothing hangs on it any more (" + num(f.level(11)) + ")");
        f.remove(c);
        f.remove(b);
        check(f.json_of(ref("nodes")) == "[11,12]", "12 is back, and 11 under it: " + f.json_of(ref("nodes")));
    }
}

// The player's node on one that a mod's list gave, and the list took the player's: what comes back goes first
void test_taken_from_its_chain() {
    for (const bool other : {false, true}) {
        Lists f;
        f.game.parent = {{12, 11}, {13, 12}};
        f.game.players[1].nodes = {11};
        const KilnOwner a = f.mod("a"), c = other ? f.mod("c") : a;
        f.add(a, "nodes", 12);
        f.tick();
        f.game.direct(0, 1, KILN_PROG_OP_UNLOCK, 13);
        f.tick();
        f.take(c, "nodes", 13);
        f.tick();
        f.add(a, "nodes", 12);  // said again: a's last word
        f.tick();
        f.remove(a);
        if (!other) {
            f.ticks(4);  // 12 is asked again while other nodes move
            check(f.json_of(ref("nodes")) == "[11,12,13]" && has(f.row("a", "nodes"), "depend on it"),
                  "the player's 13 is back, and 12 stays under it: " + f.json_of(ref("nodes")) + ", " + f.row("a", "nodes"));
            continue;
        }
        // 12 went with a: 13 has nothing to hang on then, and c's row says so
        f.remove(c);
        check(f.json_of(ref("nodes")) == "[11]" && has(f.row("c", "nodes"), "kept: ") && has(f.row("c", "nodes"), "not linked"),
              "12 went with its mod before: 13 cannot come back, and the row says why: " + f.json_of(ref("nodes")) + ", " + f.row("c", "nodes"));
    }
}

// A node the game would not put back (the one it hangs on was gone) goes back when the player buys that one again: the player's
// own change moves the nodes as a list's does (random seeds 11044 and 12422 of review 2)
void test_bought_again_under_it() {
    Lists f;
    f.game.parent = {{12, 11}, {13, 12}};
    f.game.players[1].nodes = {11, 12, 13};
    const KilnOwner b = f.mod("b"), c = f.mod("c");
    f.take(c, "nodes", 13);
    f.tick();
    f.take(b, "nodes", 12);
    f.tick();
    f.remove(c);
    f.ticks(4);
    check(f.json_of(ref("nodes")) == "[11]" && has(f.row("c", "nodes"), "not linked"),
          "c removed while b holds 12 taken: 13 cannot come back yet, and c's row says why: " + f.json_of(ref("nodes")) + ", " + f.row("c", "nodes"));
    f.game.players[1].nodes.insert(12);  // the player buys 12 again in the menu
    gp::nodes_changed(1);
    f.ticks(4);
    check(f.json_of(ref("nodes")) == "[11,12,13]", "the player buys 12 again: the 13 c took goes back now: " + f.json_of(ref("nodes")));
}

// The Gate's row says what became of a removed mod's list: pending until the game did it, why when it did not
void test_row() {
    Lists f;
    const KilnOwner a = f.mod("a");
    f.game.players[1].knowledge = {600};
    f.list(a, "knowledge", R"({"add":[700,701],"remove":[600]})");
    f.tick();
    f.game.know_refused = {700};
    f.core.revoke(a);
    f.turn(), f.turn();
    check(f.row("a", "knowledge") == "pending", "asked of the game: pending, not reverted (\"" + f.row("a", "knowledge") + "\")");
    f.game.run();
    gp::pump();
    f.ticks(2);
    const std::string row = f.row("a", "knowledge");
    check(f.count(700) == 1 && f.count(701) == 0 && f.count(600) == 1 && has(row, "kept: ") && has(row, "refused it") && has(row, "1 of 3"),
          "the game refused one of three: " + row);
    const KilnOwner b = f.mod("b");
    f.add(b, "nodes", 11);
    f.tick();
    f.game.progression_off = true;
    f.remove(b);
    check(f.level(11) == 1 && has(f.row("b", "nodes"), "kept: gate:unmapped"), "a service that is off: " + f.row("b", "nodes"));
}

// A build where the game's own grants cannot be seen: a removed mod's knowledge stays, and its row says why
void test_unseen_grants() {
    Lists f;
    f.game.tell_off = true;
    const KilnOwner a = f.mod("a");
    f.game.players[1].knowledge = {600};
    f.list(a, "knowledge", R"({"add":[700],"remove":[600]})"), f.add(a, "nodes", 11);
    f.tick();
    f.game.grants = {{1, 700, 1}};  // the player earns it as well, and nobody sees that
    f.tick();
    f.remove(a);
    const std::string row = f.row("a", "knowledge");
    check(f.count(700) == 1 && f.count(600) == 0 && has(row, "kept: gate:unmapped") && has(row, "2 of 2"), "what cannot be told apart is kept: " + row);
    check(f.level(11) == 0 && f.row("a", "nodes") == "reverted", "its nodes go back: " + f.row("a", "nodes"));
}

// No ticket of a removal stays open: a leave, the world's end and a full queue answer it
void test_every_ticket() {
    {
        Lists f;
        const KilnOwner a = f.mod("a");
        f.add(a, "knowledge", 700), f.list(a, "nodes", R"({"add":[11,12]})");
        f.tick();
        f.game.queue_room = 1;
        f.core.revoke(a);
        f.turn(), f.turn();
        Player was = f.game.players[1];
        f.game.players.erase(1);  // it leaves before the game did any of it
        f.game.run();
        gp::pump();
        f.tick();
        check(f.row("a", "nodes") == "dropped" && f.row("a", "knowledge") == "dropped", "a leave: " + f.row("a", "nodes") + ", " + f.row("a", "knowledge"));
        // and the character gets it when it is back: not before its record is there (until then its lists are empty)
        f.e = 4;
        Player join = was;
        join.loaded = false, join.nodes.clear(), join.knowledge.clear();
        f.game.players[4] = join;
        f.ticks(4);
        f.game.players[4] = was;
        f.ticks(6);
        check(f.count(700) == 0 && f.level(11) == 0 && f.level(12) == 0, "back, once its record arrived: all of it is put back (" + num(f.count(700)) + " " +
                                                                             num(f.level(11)) + " " + num(f.level(12)) + ")");
    }
    for (const bool made : {false, true}) {
        Lists f;
        const KilnOwner a = f.mod("a");
        f.add(a, "knowledge", 700), f.add(a, "nodes", 11);
        f.tick();
        f.game.hold_results = true;
        f.core.revoke(a);
        f.turn(), f.turn();
        if (made) f.game.run();
        f.game.close();
        gp::session_end();
        const std::string want = made ? "reverted" : "dropped";
        check(f.row("a", "nodes") == want && f.row("a", "knowledge") == want,
              "the world's end, " + std::string(made ? "after the game did it" : "before") + ": " + f.row("a", "nodes") + ", " + f.row("a", "knowledge"));
    }
    {
        // a list the game made one change of, the other still waiting for an earlier change of its entry
        Lists f;
        const KilnOwner a = f.mod("a"), b = f.mod("b");
        f.add(b, "knowledge", 700);
        const uint64_t t = f.list(a, "knowledge", R"({"add":[701],"remove":[700]})");
        f.turn();
        f.game.run();
        f.game.close();
        gp::session_end();
        check(f.out(t).outcome == KILN_GATE_DROPPED && has(why_of(f, t), "(1 of 2 list changes went through)"),
              "the world's end within a list: DROPPED, with what went through (" + why_of(f, t) + ")");
    }
}

// A joining character starts with empty lists until its record arrives: a list write waits for the record
void test_write_before_the_record() {
    Lists f;
    const KilnOwner a = f.mod("a");
    f.game.players[1].loaded = false;
    const uint64_t t = f.add(a, "knowledge", 700), tn = f.list(a, "nodes", "[11]");
    f.ticks(3);
    check(f.out(t).outcome == KILN_GATE_PENDING && f.out(tn).outcome == KILN_GATE_PENDING && f.count(700) == 0, "before the record: PENDING, nothing asked");
    Player& p = f.game.players[1];
    p.knowledge = {700}, p.nodes = {5}, p.loaded = true;  // the character knows 700 itself
    f.ticks(3);
    check(f.out(t).outcome == KILN_GATE_APPLIED && f.out(tn).outcome == KILN_GATE_APPLIED && f.json_of(ref("nodes")) == "[11]", "the record is there: APPLIED on its own lists");
    f.remove(a);
    check(f.count(700) == 1 && f.json_of(ref("nodes")) == "[5]", "the removal gives back what the character had: " + f.json_of(ref("nodes")));
    // it leaves, or its mod goes, or the world ends, before
    const KilnOwner b = f.mod("b"), c = f.mod("c");
    p.loaded = false;
    const uint64_t tb = f.add(b, "knowledge", 701);
    f.tick();
    f.core.revoke(b);
    f.ticks(3);
    check(f.out(tb).outcome == KILN_GATE_DROPPED || f.out(tb).outcome == KILN_GATE_REFUSED, "the mod is removed first: answered (" + why_of(f, tb) + ")");
    const uint64_t tc = f.add(c, "knowledge", 702);
    f.tick();
    const Player was = p;
    f.game.players.erase(1);
    f.tick();
    check(f.out(tc).outcome == KILN_GATE_REFUSED && has(why_of(f, tc), "gate:no_key"), "the character leaves first: " + why_of(f, tc));
    f.game.players[1] = was;
    const uint64_t td = f.add(c, "knowledge", 703);
    f.tick();
    gp::session_end();
    check(f.out(td).outcome == KILN_GATE_DROPPED, "the world ends first: DROPPED");
}

// A mod's list write said before the character's record arrived goes first: a later one, said once the record is there but
// before the binder's step asked the first, waits behind it. The mod's last word stays (random seed 11380 of review 3)
void test_early_goes_first() {
    for (const bool same : {true, false}) {
        Lists f;
        const KilnOwner a = f.mod("a"), b = f.mod("b");
        f.game.players[1].loaded = false;
        const uint64_t t1 = f.add(a, "nodes", 12);
        f.tick();                             // before the record: it waits
        f.game.players[1].loaded = true;      // the record arrives, after the binder's step
        const uint64_t t2 = f.take(same ? a : b, "nodes", 12);
        f.ticks(6);
        const std::string who = same ? " (the same mod)" : " (another mod)";
        check(f.out(t1).outcome == KILN_GATE_APPLIED && f.out(t2).outcome == KILN_GATE_APPLIED && f.level(12) == 0,
              "said in that order: the add, then the take, so 12 is not there" + who + ": " + f.json_of(ref("nodes")) + ", " + why_of(f, t1) + ", " + why_of(f, t2));
    }
}

// A removal in one step with the game's own change: the put-back never overwrites it
void test_raised_in_the_step() {
    Lists f;
    f.counters();
    const KilnOwner a = f.mod("a"), b = f.mod("b");
    f.game.players[1].knowledge = {711}, f.game.players[1].counts[711] = 9;
    f.add(a, "knowledge", 710), f.take(a, "knowledge", 711);
    f.tick();
    f.core.revoke(a);
    f.turn(), f.turn();                             // the put-back is asked with what was read then
    f.game.grants = {{1, 710, 4}, {1, 711, 2}};     // the game raises both before it
    f.game.run();
    gp::pump();
    f.ticks(3);
    check(f.count(710) == 4 && f.count(711) == 11, "the game's 4 and 2 stay: " + num(f.count(710)) + ", " + num(f.count(711)));
    check(f.row("a", "knowledge") == "reverted", "and the row: " + f.row("a", "knowledge"));
    (void)b;
}

// Another mod's respec is answered two steps after its program made it. The player bought node 40 again in that step, and a mod's
// list took it before the answer came: the removal gives the player's level back
void test_respec_answered_late() {
    Lists f;
    f.counters();
    const KilnOwner a = f.mod("a"), other = f.mod("other");
    Player& p = f.game.players[1];
    p.nodes = {40}, p.levels[40] = 2;
    f.ticks(2);
    f.game.hold_results = true;
    f.game.direct(other, f.e, KILN_PROG_OP_RESPEC, 0);
    f.tick();  // the program respecs; its answer waits
    p.nodes.insert(40), p.levels[40] = 1;  // the player buys it in the same step, after the program ran
    gp::nodes_changed(f.e);
    f.take(a, "nodes", 40);
    f.tick();  // the list reads level 1 and takes it; the program locks it, its answer waits too
    f.game.finish();  // the respec's answer, then the lock's
    f.game.hold_results = false;
    f.ticks(2);
    check(f.level(40) == 0, "a's list took node 40: level " + num(f.level(40)));
    f.remove(a);
    check(f.level(40) == 1 && f.row("a", "nodes") == "reverted",
          "a removed: the level the player bought after the respec is back (" + num(f.level(40)) + ", " + f.row("a", "nodes") + ")");
}

// Another mod's respec answered after the character left: its lists learn of it all the same. The node a mod's list gave went
// with it; bought again after the character is back, it is the player's, and the mod's removal leaves it
void test_respec_answered_after_leaving() {
    Lists f;
    const KilnOwner a = f.mod("a"), other = f.mod("other");
    f.add(a, "nodes", 11);
    f.ticks(3);
    check(f.level(11) == 1, "a's list gave node 11");
    f.game.hold_results = true;
    f.game.direct(other, f.e, KILN_PROG_OP_RESPEC, 0);
    f.tick();  // the program respecs; its answer waits
    const Player away = f.game.players.at(f.e);
    f.game.players.erase(f.e);  // the character leaves
    f.game.finish();            // the answer: the character is gone
    f.game.hold_results = false;
    f.ticks(2);
    f.e = 2, f.game.players[f.e] = away;  // back, on another entity
    f.ticks(3);
    f.game.players[f.e].nodes.insert(11);  // the player buys node 11
    gp::nodes_changed(f.e);
    f.ticks(2);
    f.remove(a);
    check(f.level(11) == 1 && f.row("a", "nodes") == "reverted",
          "a removed: node 11 the player bought is still there (" + num(f.level(11)) + ", " + f.row("a", "nodes") + ")");
}

// Held entries cost nothing while nothing changes: no read of the game, however many characters and entries
void test_idle_cost() {
    Lists f;
    Player one = f.game.players[1];
    std::string ids;
    for (uint32_t i = 0; i < 300; ++i) ids += (i ? "," : "") + num(1000 + i);
    std::vector<KilnOwner> mods;
    for (int m = 0; m < 4; ++m) mods.push_back(f.mod("m" + num(m)));
    for (KilnEntity e = 1; e <= 16; ++e) {
        one.a = 100 + e, one.b = 0, one.account = one.a;
        f.game.players[e] = one;
        for (const KilnOwner o : mods) {
            const std::string at = "playerState[c:" + std::string([&] { char t[20]; std::snprintf(t, sizeof t, "%016llx", static_cast<unsigned long long>(one.a)); return std::string(t); }()) + ".account].knowledge";
            f.put(o, at, KilnContentValue{}, ("{\"add\":[" + ids + "]}").c_str());
        }
        f.tick();  // kiln.knowledge's queue takes 4096 requests
    }
    f.ticks(3);
    check(f.game.players[16].knowledge.size() == 300, "16 characters, four mods' lists of 300 entries each");
    const int reads = f.game.reads;
    for (int i = 0; i < 100; ++i) gp::pump();
    check(f.game.reads == reads, "100 idle steps read nothing: " + num(static_cast<uint64_t>(f.game.reads - reads)));
    f.remove(mods[0]);
    check(f.game.players[16].knowledge.size() == 300, "one mod's removal leaves the other three's");
    for (size_t i = 1; i < mods.size(); ++i) f.core.revoke(mods[i]);
    f.ticks(8);
    check(f.game.players[1].knowledge.empty() && f.game.players[16].knowledge.empty(), "the last ones' takes all 4800, over the steps it needs");
}

// The ledger alone against the same changes kept in full and replayed, mods dropped in any order, up to four on one entry
void test_ledger() {
    namespace ledger = kiln::gate_players::ledger;
    uint64_t state = 1, seq = 0;
    const auto roll = [&](uint32_t n) {
        state ^= state << 13, state ^= state >> 7, state ^= state << 17;
        return static_cast<uint32_t>(state >> 33) % n;
    };
    size_t longest = 0;
    for (int run = 0; run < 4000; ++run) {
        ledger::Entry e;
        const uint32_t kind = roll(4);  // a Bool, a node with 5 levels, a Counter, a Flags entry
        e.flags = kind == 3, e.most = kind == 0 ? 1 : kind == 1 ? 5 : ledger::kMost;
        const uint32_t start = kind == 3 ? roll(8) : roll(kind ? 6 : 2);
        e.base = e.value = start;
        std::vector<std::pair<uint64_t, ledger::Change>> all;
        std::string log = "kind " + num(kind) + " from " + num(start) + ":";
        const int steps = 1 + static_cast<int>(roll(40));
        for (int i = 0; i < steps; ++i) {
            const uint64_t who = roll(5);
            ledger::Change c;
            if (!who) {
                c = roll(3) == 0 ? ledger::exactly(0) : kind == 3 ? ledger::bits(1u << roll(3)) : ledger::raise(kind == 2 ? 1 + roll(4) : 1, e.most);
                e.own(c), all.emplace_back(0, c), log += " own" + num(c.of(0, e.flags));
            } else if (roll(8) == 0) {
                e.drop(who), e.value = e.due();  // the game takes back what the mod changed
                std::erase_if(all, [&](const auto& x) { return x.first == who; });
                log += " drop" + num(who);
            } else {
                const bool adds = roll(2);
                c = adds ? ledger::give(kind == 3 ? 2 : 1) : kind < 2 ? ledger::lower(1, e.most) : ledger::exactly(0);
                e.by(who, ++seq, c), e.value = e.due(), all.emplace_back(who, c), log += (adds ? " +" : " -") + num(who);
            }
            longest = std::max(longest, e.ops.size());
            for (uint32_t out = 0; out < 16; ++out) {
                ledger::Entry less = e;
                uint32_t v = start;
                for (uint64_t m = 1; m < 5; ++m)
                    if (out >> (m - 1) & 1) less.drop(m);
                for (const auto& [m, x] : all)
                    if (!m || !(out >> (m - 1) & 1)) v = x.of(v, e.flags);
                if (less.due() != v) return check(false, log + ": without " + num(out) + " it is " + num(less.due()) + ", not " + num(v));
            }
        }
    }
    check(longest < 24, "4000 entries, four mods, every set of them removed: as replayed in full, with at most " + num(longest) + " changes kept of 40");
}

// ---- random sequences against a model ----
// The model keeps every change the game made or a mod's list said, in order, and replays them without the removed mods.
struct Model {
    struct Event {
        std::string mod;  // "": the character's own
        // '+' add (a list's), '-' remove (a list's), 'g' raised by n (a Flags entry: flag n set), '0' forgotten. A list's add
        // asks the game's +1 (Knowledge.Grant) when it reads nothing: over what another call or the game gave in the same step
        // first it is that +1 ('g' 1), and the mod's removal takes it back
        char what;
        uint32_t n = 1;
        bool gone = false;
    };
    uint32_t start = 0;
    std::vector<Event> events;
};

struct Random {
    Lists f;
    uint64_t state;
    bool chains;
    std::map<std::pair<bool, uint32_t>, Model> model;  // (node, id)
    std::map<std::string, KilnOwner> live;
    struct Open {
        uint64_t ticket;
        std::pair<bool, uint32_t> id;
        Model::Event event;
    };
    std::vector<std::pair<std::pair<bool, uint32_t>, Model::Event>> calls;
    std::vector<Open> open;           // a list change whose answer is not here
    std::set<std::pair<bool, uint32_t>> late;  // an entry with a change that may wait: nothing else touches it until it is answered
    std::map<std::string, int> resting;  // a removed mod: steps until it may come back
    std::set<std::string> again;          // a mod reloaded in this step that reloads again in the next
    std::set<uint32_t> crossed;           // knowledge a list's +1 was made over a value given in the same step first
    int steps_run = 0;
    Player away;
    int away_for = 0, record_in = 0, stays = 0;
    KilnEntity next_entity = 2;
    std::string log;

    Random(uint64_t seed, bool with_chains) : state(seed * 0x9e3779b97f4a7c15ull + 1), chains(with_chains) {
        f.counters();
        f.game.hold_results = roll(2);
        if (chains) f.game.parent = {{12, 11}, {13, 12}, {14, 11}, {16, 15}};
        Player& p = f.game.players[1];
        for (const auto& id : ids()) {
            if (roll(2)) continue;
            if (id.first && f.game.parent.count(id.second) && !p.nodes.count(f.game.parent[id.second])) continue;
            const uint32_t v = !id.first ? (f.game.know_counters.count(id.second) ? 1 + roll(9) : f.game.know_flag_ids.count(id.second) ? 1 + roll(15) : 1)
                                         : f.game.node_max.count(id.second) ? 1 + roll(4) : 1;
            if (!id.first) f.game.know(p, id.second, v);
            else if (p.nodes.insert(id.second); f.game.node_max.count(id.second)) p.levels[id.second] = v;
            model[id].start = v;
        }
        for (const char* m : {"a", "b", "c"}) live[m] = f.mod(m);
        f.game.on_know = [this](const Game::KReq& k) {
            if (!k.direct && k.op == KILN_KNOW_OP_GRANT && k.before) crossed.insert(k.knowledge);
        };
    }
    uint32_t roll(uint32_t n) {
        state ^= state << 13, state ^= state >> 7, state ^= state << 17;
        return static_cast<uint32_t>(state >> 33) % n;
    }
    std::vector<std::pair<bool, uint32_t>> ids() const {
        if (chains) return {{true, 11}, {true, 12}, {true, 13}, {true, 14}, {true, 15}, {true, 16}};
        return {{true, 11}, {true, 12}, {true, 40}, {true, 41}, {false, 700}, {false, 701}, {false, 710}, {false, 711}, {false, 730}, {false, 731}};
    }
    uint32_t now(const std::pair<bool, uint32_t>& id) { return id.first ? f.level(id.second) : f.count(id.second); }
    // what the entry holds without the removed mods (own_only: without any mod)
    uint32_t due(const std::pair<bool, uint32_t>& id, bool own_only = false) {
        const bool flags = !id.first && f.game.know_flag_ids.count(id.second);
        const uint32_t most = id.first ? (f.game.node_max.count(id.second) ? 5 : 1) : f.game.know_counters.count(id.second) || flags ? UINT32_MAX : 1;
        uint32_t v = model[id].start;
        for (const auto& e : model[id].events) {
            if (e.gone || (own_only && !e.mod.empty())) continue;
            switch (e.what) {
                case '+': v = v ? v : flags ? 2 : 1; break;
                case '-': v = !id.first ? 0 : v ? v - 1 : 0; break;
                case 'g': v = flags ? v | 1u << e.n : v + std::min(e.n, most - v); break;
                default: v = 0;
            }
        }
        return v;
    }
    bool held(const std::pair<bool, uint32_t>& id) {
        return std::any_of(model[id].events.begin(), model[id].events.end(), [](const auto& e) { return !e.gone && !e.mod.empty(); });
    }
    void say(const std::string& s) { log += s + "; "; }
    static std::string text(const std::pair<bool, uint32_t>& id) { return (id.first ? "node " : "know ") + num(id.second); }
    bool here() const { return !away_for && !record_in; }
    bool flying(const std::pair<bool, uint32_t>& id) {
        if (id.first) {
            for (const auto& q : f.game.queue)
                if (q.rq.node == id.second) return true;
            for (const auto& q : f.game.applied)
                if (q.first.rq.node == id.second) return true;
            return false;
        }
        return std::any_of(f.game.kreqs.begin(), f.game.kreqs.end(), [&](const auto& k) { return !k.told && k.knowledge == id.second; });
    }
    void own(const std::pair<bool, uint32_t>& id, char what, uint32_t n) { model[id].events.push_back({"", what, n}); }
    // a call asked before the turn, which the game makes in its step: after what the turn's lists found, before what they ask
    void asked(const std::pair<bool, uint32_t>& id, char what, uint32_t n) { calls.push_back({id, {"", what, n}}); }

    void step() {
        ++steps_run;
        // the game's own raises of this step come first, and other mods' one-shot calls asked before the turn
        if (here() && roll(3) == 0) {
            const auto id = ids()[roll(static_cast<uint32_t>(ids().size()))];
            if (!late.count(id)) {
                if (!id.first) {
                    const uint32_t n = f.game.know_counters.count(id.second) ? 1 + roll(5) : f.game.know_flag_ids.count(id.second) ? roll(6) : 1;
                    const uint32_t how = roll(4);
                    if (how == 0) {  // forgotten by another mod's call
                        f.game.direct_know(0, f.e, KILN_KNOW_OP_REVOKE, id.second, KILN_KNOW_ALL), asked(id, '0', 0), say("own forget " + text(id));
                    } else if (how == 1) {
                        f.game.direct_know(0, f.e, KILN_KNOW_OP_GRANT, id.second, n), asked(id, 'g', n), say("own call grant " + text(id) + " " + num(n));
                    } else {
                        f.game.grants.push_back({f.e, id.second, n}), asked(id, 'g', n), say("game grant " + text(id) + " " + num(n));
                    }
                } else if (!flying(id)) {
                    Player& p = f.game.players[f.e];
                    const uint32_t most = f.game.node_max.count(id.second) ? 5 : 1;
                    if (roll(8) == 0) {
                        const bool any = !late_node();
                        if (any) {
                            f.game.direct(0, f.e, KILN_PROG_OP_RESPEC, 0), say("respec");
                            for (const auto& x : ids())
                                if (x.first) asked(x, '0', 0);
                        }
                    } else if (f.level(id.second) < most && (!f.game.parent.count(id.second) || p.nodes.count(f.game.parent[id.second]))) {
                        p.nodes.insert(id.second);  // the player buys it in the menu
                        if (most > 1) ++p.levels[id.second];
                        gp::nodes_changed(f.e), own(id, 'g', 1), say("buy " + text(id));
                    }
                }
            }
        }
        // the mods' lists
        for (auto& [m, o] : live) {
            if (!o || roll(3)) continue;
            const auto id = ids()[roll(static_cast<uint32_t>(ids().size()))];
            const bool adds = roll(2);
            if (away_for) continue;
            const bool waits = flying(id) || late.count(id) || record_in || std::any_of(open.begin(), open.end(), [&](const Open& x) { return x.id == id; });
            const uint64_t t = adds ? f.add(o, id.first ? "nodes" : "knowledge", id.second) : f.take(o, id.first ? "nodes" : "knowledge", id.second);
            if (!t) continue;
            open.push_back({t, id, {m, adds ? '+' : '-', 1}});
            if (waits) late.insert(id);
            say(m + (adds ? " adds " : " takes ") + text(id) + (waits ? " (waits)" : ""));
        }
        f.turn();
        settle();  // what the binder answered at once
        // what was asked in this turn is made in this step, in this order
        const uint32_t r = roll(12);
        if (stays) --stays;
        if (r == 0 && here() && !stays) {  // it leaves before the game's step: every request of it is refused
            away = f.game.players[f.e];
            f.game.players.erase(f.e);
            calls.clear(), f.game.grants.clear();
            away_for = 1 + static_cast<int>(roll(4));
            say("leaves");
        }
        for (auto& [id, event] : std::exchange(calls, {})) model[id].events.push_back(event);
        // the answers of what the game applied two steps ago come first, as kiln.progression's Pre gives them: a respec's comes
        // before the character's next session is read (seed 11838 of review 2 held it past that, which the game never does)
        f.game.finish_due();
        f.game.run();
        if (f.game.hold_results && roll(2)) f.game.finish();
        gp::pump();
        settle();
        if (away_for && --away_for == 0) {
            f.e = next_entity++;
            record_in = 1 + static_cast<int>(roll(3));
            Player p = away;
            p.loaded = false, p.nodes.clear(), p.levels.clear(), p.knowledge.clear(), p.counts.clear(), p.flag_bits.clear();
            f.game.players[f.e] = p;
            say("joins");
        } else if (record_in && --record_in == 0) {
            f.game.players[f.e] = away;
            say("its record arrives");
        }
        for (auto& [m, o] : live) {
            // a reload comes again in the next step now and then, before the last one's grace turn passed: what that one left
            // is the next instance's too (the Gate core keeps it through a reload that begins meanwhile)
            const bool twice = again.erase(m) && o && here();
            if (o && (twice || roll(25) == 0)) {  // removed, or reloaded
                const bool reload = twice || (here() && roll(3) == 0);
                say(reload ? "reload " + m : "remove " + m);
                if (reload) {
                    if (roll(4) == 0) again.insert(m);
                    f.g->mod_reload(ks(m), KILN_GATE_RELOAD_BEGIN);
                    f.core.revoke(o);
                    f.turn();
                    o = f.mod(m);
                    f.g->mod_reload(ks(m), KILN_GATE_RELOAD_END);
                    f.game.run(), f.game.finish(), gp::pump(), settle();
                } else {
                    remove(m);
                }
            } else if (!o && --resting[m] == 0) {
                o = f.mod(m);
                say("back " + m);
            }
        }
    }
    bool late_node() {
        const auto all = ids();
        return std::any_of(late.begin(), late.end(), [](const auto& x) { return x.first; }) ||
               std::any_of(all.begin(), all.end(), [&](const auto& x) { return x.first && flying(x); });
    }
    void remove(const std::string& m) {
        f.core.revoke(live[m]);
        // The Gate puts a character's rows back one turn after the removal, an away character's once it is back (looked at every
        // 32 turns). Until then the same mod back would own them again, which is the Gate's own rule and not the binder's
        live[m] = 0, resting[m] = here() ? 4 + static_cast<int>(roll(6)) : 1000;
        if (here()) stays = 3;
        for (auto& [id, e] : model)
            for (auto& x : e.events) x.gone |= x.mod == m;
        for (auto& x : open) x.event.gone |= x.event.mod == m;
    }
    // a list change the game made, or that was so already, joins the model in the game's order; a refused one never happened
    void settle() {
        for (size_t i = 0; i < open.size();) {
            const uint32_t got = f.out(open[i].ticket).outcome;
            if (got == KILN_GATE_PENDING || got == 0) {
                ++i;
                continue;
            }
            const auto id = open[i].id;
            if (got == KILN_GATE_APPLIED) {
                // its place: the step it was asked in, before what came since (nothing touches an entry whose change waits)
                Model::Event ev = open[i].event;
                if (!id.first && ev.what == '+' && crossed.count(id.second)) ev.what = 'g', ev.n = 1;
                model[id].events.push_back(ev);
            }
            if (!id.first) crossed.erase(id.second);
            open.erase(open.begin() + static_cast<ptrdiff_t>(i));
            if (std::none_of(open.begin(), open.end(), [&](const Open& x) { return x.id == id; })) late.erase(id);
        }
    }
    // A node of the character's own that hangs on one it does not have: one only a mod had given, or one a mod's list keeps from
    // it. It cannot come back then (the row says "not linked": test_taken_from_its_chain)
    bool unlinked(uint32_t node) {
        const auto up = f.game.parent.find(node);
        return up != f.game.parent.end() && !f.level(up->second) &&
               (!due({true, up->second}, true) || held({true, up->second}) || unlinked(up->second));
    }
    std::string summary() {
        std::string s;
        for (const auto& id : ids()) s += "\n    " + text(id) + ": holds " + num(now(id)) + ", due " + num(due(id)) + ", its own " + num(due(id, true)) + (held(id) ? ", held" : "");
        for (const char* m : {"a", "b", "c"}) s += std::string("\n    ") + m + ": nodes " + f.row(m, "nodes") + ", knowledge " + f.row(m, "knowledge");
        return s;
    }
    std::string wrong(const char* when) {
        for (const auto& id : ids()) {
            const uint32_t is = now(id), want = due(id), own = due(id, true);
            if (chains ? is < want && !held(id) && !unlinked(id.second) : is != want)
                return std::string(when) + ": " + text(id) + " holds " + num(is) + ", not " + num(want) + " (its own " + num(own) + ")";
        }
        return {};
    }
    void rest(int n) {
        f.game.hold_results = false;
        f.game.finish();
        if (away_for) away_for = 0, record_in = 1, f.e = next_entity++, f.game.players[f.e] = away;
        if (record_in) record_in = 0, f.game.players[f.e] = away;
        for (int i = 0; i < n; ++i) f.tick(), settle();
    }
    std::string run() {
        const int steps = 20 + static_cast<int>(roll(60));
        for (int i = 0; i < steps; ++i) step();
        rest(44);
        if (!open.empty()) return "a list write is never answered (" + why_of(f, open[0].ticket) + ")";
        if (std::string w = wrong("at rest"); !w.empty()) return w;
        for (const char* m : {"b", "a", "c"}) {
            if (!live[m]) continue;
            remove(m), say(std::string("remove ") + m);
            rest(44);
            if (std::string w = wrong((std::string("without ") + m).c_str()); !w.empty()) return w;
        }
        if (has(report(*f.g), R"("outcome":"pending")")) return "a removal's row stays pending";
        if (chains)
            for (const auto& id : ids()) {  // what stays over the character's own: something of its own hangs on it
                const std::function<bool(uint32_t)> needed = [&](uint32_t n) {
                    for (const auto& [child, parent] : f.game.parent)
                        if (parent == n && (due({true, child}, true) || needed(child)) && f.level(child)) return true;
                    return false;
                };
                if (f.level(id.second) > due(id, true) && !needed(id.second)) return text(id) + " stays and nothing hangs on it";
            }
        return {};
    }
};

int random_sequences(uint64_t first, uint64_t count) {
    int bad = 0;
    for (uint64_t seed = first; seed < first + count && bad < 3; ++seed)
        for (const bool chains : {false, true}) {
            auto r = std::make_unique<Random>(seed, chains);
            const std::string w = r->run();
            if (w.empty()) continue;
            ++bad;
            check(false, "seed " + num(seed) + (chains ? " (chains): " : ": ") + w + "\n    " + r->log + r->summary());
        }
    check(bad == 0, num(count) + " random sequences from seed " + num(first) + ": every removal leaves the character as the model has it");
    return bad;
}

}  // namespace

int main(int argc, char** argv) {
    if (argc > 2) {
        random_sequences(std::strtoull(argv[1], nullptr, 10), std::strtoull(argv[2], nullptr, 10));
        return finish("gate_players_putback_test");
    }
    test_raised_since();
    test_taken_then_raised();
    test_two_holders();
    test_opposite_lists();
    test_earned_again();
    test_list_takes_every_node();
    test_given_again();
    test_caught_up();
    test_one_step();
    test_back_meanwhile();
    test_chains();
    test_said_while_on_its_way();
    test_taken_from_its_chain();
    test_bought_again_under_it();
    test_row();
    test_unseen_grants();
    test_every_ticket();
    test_write_before_the_record();
    test_early_goes_first();
    test_raised_in_the_step();
    test_respec_answered_late();
    test_respec_answered_after_leaving();
    test_idle_cost();
    test_ledger();
    random_sequences(1, 60);
    return finish("gate_players_putback_test");
}

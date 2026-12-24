// SPDX-License-Identifier: MIT
// Host test of the playerState binder (gate_players.cpp, lane G8) on the real Gate core (core/src/services/gate_core.cpp)
// and G10's action store, over a fake game (the Backend): DESIGN 10.4's "binder fakes per registry" (write, read, hold,
// the game's change journaled, release, revert, stale key), plus the character key's text forms, list fields with each
// owner's own layer put back at its removal, Kiln's rules, actions with receipts, the old APIs' notes and the creature
// aliases. Run by native/services/players/tests/test-gate-players.sh (ASan/UBSan).
#include "gate_players_fixture.h"
#include <cmath>
#include <limits>

namespace {

void test_keys() {
    check(gp::guid_n(kId1) == "0302010005040706" "08090a0b0c0d0e0f", "a GUID's text is .NET's Guid N (Data1-3 little endian)");
    gp::CharKey k;
    check(gp::parse_char(std::string(kText1).substr(2), &k) && k.account == 0x0110000100abcdefull, "Kiln.Saves' CharacterKey text parses");
    uint64_t a = 0, b = 0;
    gp::words_of(kId1, &a, &b);
    check(k.a == a && k.b == b, "the key words are the GUID's two little-endian halves (G1b)");
    check(gp::format_char(k.a, k.b, k.account) == kText1, "and format back to the same text");
    check(gp::parse_char("00000000deadbeef.account", &k) && k.a == 0xdeadbeefull && k.b == 0, "an account-only key: (account, 0)");
    check(gp::format_char(0xdeadbeefull, 0, 0) == "c:00000000deadbeef.account", "an account-only key's text");
    check(gp::parse_char("0000000000000007.42", &k) && k.a == 7 && k.b == 42, "Kiln.Gate's GateKey.Character(a, b) text: the words as they are");
    check(!gp::parse_char("zz.account", &k) && !gp::parse_char("0000000000000000.account", &k) && !gp::parse_char("nodot", &k) &&
              !gp::parse_char("1.0123456789abcdef0123456789abcdeg", &k),
          "malformed keys are refused");
    uint8_t back[16];
    gp::id_of(a, b, back);
    check(std::memcmp(back, kId1, 16) == 0, "words and bytes round trip");
    std::vector<uint32_t> add, rem;
    std::string why;
    check(gp::list_op("[1,2,3]", {2, 9}, {}, &add, &rem, &why) && add == std::vector<uint32_t>{1, 3} && rem == std::vector<uint32_t>{9},
          "a list write is the list it must be: add 1, 3; remove 9");
    check(gp::list_op(R"({"add":[4,2],"remove":[9,7]})", {2, 9}, {}, &add, &rem, &why) && add == std::vector<uint32_t>{4} &&
              rem == std::vector<uint32_t>{9},
          "add / remove ops: only what changes");
    check(!gp::list_op(R"({"put":[1]})", {}, {}, &add, &rem, &why) && has(why, "gate:range"), "an unknown list op: gate:range");
    check(!gp::list_op("[0]", {}, {}, &add, &rem, &why), "id 0 is refused");
}

void test_values() {
    Fixture f;
    const KilnOwner m = f.mod("m");
    KilnGateField fd{};
    fd.size = sizeof fd;
    KilnGateKey key{};
    check(f.g->resolve(ks(ref("level")), &fd, &key) == KILN_OK && key.kind == KILN_GATE_KEY_CHARACTER && key.a == f.game.players[1].a,
          "playerState[c:<account>.<guid>].level resolves to the character's key");
    check(has(journal(*f.g, ref("level")), std::string("\"ref\":\"") + ref("level") + "\""), "the journal's ref is the key's own text (c:<account>.<guid>)");
    KilnContentValue v{};
    check(f.g->read(m, fd.id, &key, &v) == KILN_OK && v.i == 5, "a read on the world thread: the character's level (5)");
    // a once write: kiln.progression's request, PENDING, then the game's step answers it
    const uint64_t t = f.put(m, ref("level"), vi(20));
    f.turn();
    check(res(*f.g, t).outcome == KILN_GATE_PENDING && f.game.submits == 1, "a level write is a kiln.progression request: PENDING");
    f.game.run();
    const KilnGateResult r = res(*f.g, t);
    check(r.outcome == KILN_GATE_APPLIED && r.after.i == 20 && f.game.players[1].level == 20, "the game's step ran it: APPLIED, level 20");
    // a min hold: the game lowers it, the turn puts it back once (a request in flight is not sent again)
    KilnGateHold h = hd(0, KilnGateKey{}, KILN_GATE_MIN, vi(15));
    const std::string lr = ref("level");
    h.ref = ks(lr);
    KilnHandle hh = 0;
    check(f.g->hold(m, &h, &hh, nullptr) == KILN_OK && hh, "a min hold of the level");
    f.tick();
    f.game.players[1].level = 3;  // the game (an admin command) lowers it
    const int before = f.game.submits;
    f.turn();
    f.turn();  // the request is still on its way: not sent again
    check(f.game.submits == before + 1, "the hold sends one request while it is on its way (" + std::to_string(f.game.submits - before) + ")");
    f.game.run();
    check(f.game.players[1].level == 15, "the min hold put the level back (15)");
    check(has(journal(*f.g, ref("level")), "\"game\""), "the game's own change is in the journal (coalesced)");
    // a key whose character is not in game
    f.game.players.erase(1);
    const uint64_t ta = f.put(m, ref("level"), vi(30));
    f.turn();
    const KilnGateResult ra = res(*f.g, ta);
    check((ra.outcome == KILN_GATE_DROPPED || ra.outcome == KILN_GATE_REFUSED) && (has(ra.reason, "gate:stale_key") || has(ra.reason, "gate:no_key")),
          std::string("a character not in game: not written (") + ra.reason + ")");
}

void test_lists_and_revert() {
    Fixture f;
    const KilnOwner a = f.mod("a"), b = f.mod("b");
    f.game.players[1].nodes = {5};
    const uint64_t ta = f.put(a, ref("nodes"), KilnContentValue{}, R"({"add":[11,12]})");
    const uint64_t tb = f.put(b, ref("nodes"), KilnContentValue{}, R"({"add":[13]})");
    f.tick();
    check(res(*f.g, ta).outcome == KILN_GATE_APPLIED && res(*f.g, tb).outcome == KILN_GATE_APPLIED, "two owners' unlocks: APPLIED when the game ran them");
    check(f.json_of(ref("nodes")) == "[5,11,12,13]", "the nodes list reads [5,11,12,13]: " + f.json_of(ref("nodes")));
    // a refused unlock refuses the ticket with the game's reason
    f.game.refuse_node = 99;
    const uint64_t tr = f.put(a, ref("nodes"), KilnContentValue{}, R"({"add":[99]})");
    f.tick();
    const KilnGateResult rr = res(*f.g, tr);
    check(rr.outcome == KILN_GATE_REFUSED && has(rr.reason, "not linked"), std::string("the game's refusal reaches the ticket: ") + rr.reason);
    // mod a goes: its own unlocks are put back, b's and the game's stay
    f.core.revoke(a);
    f.tick();
    f.tick();
    f.tick();
    check(f.json_of(ref("nodes")) == "[5,13]", "a's removal locks a's own nodes only: " + f.json_of(ref("nodes")));
    // knowledge: grant through kiln.knowledge, polled until done
    const uint64_t tk = f.put(b, ref("knowledge"), KilnContentValue{}, R"({"add":[700]})");
    f.turn();
    check(res(*f.g, tk).outcome == KILN_GATE_PENDING, "a knowledge grant is PENDING until kiln.knowledge ran it");
    f.game.run();
    gp::pump();
    check(res(*f.g, tk).outcome == KILN_GATE_APPLIED && f.json_of(ref("knowledge")) == "[700]", "then APPLIED: [700]");
    const KilnGateResult rk = res(*f.g, f.put(b, ref("knowledge"), KilnContentValue{}, R"({"add":[900001]})"));
    (void)rk;
}

void test_rules_and_actions() {
    Fixture f;
    const KilnOwner m = f.mod("m"), old = f.mod("old");
    const uint64_t t = f.put(m, ref("rules.flight"), vb(true));
    f.turn();
    check(res(*f.g, t).outcome == KILN_GATE_APPLIED && (f.game.players[1].rules.flags & KILN_RULES_CHARACTER_FLIGHT), "a rule is set at once (flight)");
    // a pin: another writer (Kiln.Rules' own recompute) clears it, the next turn sets it again
    KilnGateHold h = hd(0, KilnGateKey{}, KILN_GATE_PIN, vb(true));
    const std::string r = ref("rules.flight");
    h.ref = ks(r);
    KilnHandle hh = 0;
    f.g->hold(m, &h, &hh, nullptr);
    f.turn();
    f.game.rules_store.set_gate_layer(1, nullptr, f.game.rules_hooks);
    f.game.sync_player_rules(1);
    f.turn();
    check((f.game.players[1].rules.flags & KILN_RULES_CHARACTER_FLIGHT) != 0, "the pinned rule is set again after another writer cleared it");
    // the old kiln.rules set of a mod: note()d per changed rule
    KilnRulesPlayer b4 = f.game.players[1].rules, aft = b4;
    aft.build_cost = 0;
    gp::rules_set(old, 1, b4, aft);
    f.turn();
    check(has(journal(*f.g, ref("rules.buildCost")), "\"who\":\"old\""), "an old rules set is in the journal under its mod");
    // EMBER #12 (0.2.0-dev.32.2): the five more build-cursor waivers are playerState fields too, noted the same way
    {
        KilnRulesPlayer more = aft;
        more.flags |= KILN_RULES_IGNORE_TOO_FAR | KILN_RULES_IGNORE_OCCUPIED | KILN_RULES_IGNORE_SURFACE_ANGLE |
                      KILN_RULES_IGNORE_TERRAIN_MATERIAL | KILN_RULES_IGNORE_WATER;
        gp::rules_set(old, 1, aft, more);
        f.turn();
        for (const char* n : {"rules.ignoreTooFar", "rules.ignoreOccupied", "rules.ignoreSurfaceAngle", "rules.ignoreTerrainMaterial",
                              "rules.ignoreWater"})
            check(has(journal(*f.g, ref(n)), "\"who\":\"old\""), std::string("an old rules set's ") + n + " is in the journal under its mod");
        f.game.players[1].rules = aft;
    }
    // 0.2.0-dev.32.12: NoGlider is a playerState field too, noted the same way
    {
        KilnRulesPlayer ng = aft;
        ng.flags |= KILN_RULES_NO_GLIDER;
        gp::rules_set(old, 1, aft, ng);
        f.turn();
        check(has(journal(*f.g, ref("rules.noGlider")), "\"who\":\"old\""), "an old rules set's rules.noGlider is in the journal under its mod");
        f.game.players[1].rules = aft;
    }
    gp::rules_set(f.svc, 1, b4, aft);  // the binder's own (kiln-players') writes are not noted again
    // actions: addExperience PENDING then the receipt
    const uint64_t ta = f.act(m, ref("addExperience"), R"({"amount":40})");
    f.tick();
    check(res(*f.g, ta).outcome == KILN_GATE_APPLIED && f.game.players[1].experience == 50, "addExperience: APPLIED when the game ran it (10 + 40)");
    check(has(f.receipt(ta), "\"experience\":50"), "its receipt says what the game did: " + f.receipt(ta));
    const uint64_t t0 = f.act(m, ref("addExperience"), R"({"amount":0})");
    f.turn();
    check(res(*f.g, t0).outcome == KILN_GATE_REFUSED, "an argument out of range: refused (gate:range)");
    // the old API: kiln.progression's request of a mod built before the Gate, noted
    KilnProgressionRequest rq{};
    rq.size = sizeof rq, rq.op = KILN_PROG_OP_UNLOCK, rq.entity = 1, rq.node = 77;
    KilnProgressionResult pr{};
    pr.size = sizeof pr, pr.status = KILN_OK;
    gp::progression_done(old, rq, pr, 0);
    check(has(f.records(), "\"action\":\"playerState.unlock\",\"who\":\"old\"") && has(f.records(), "\"noted\":1"),
          "an old Progression.Unlock is a noted action under its mod");
    rq.op = KILN_PROG_OP_SET_LEVEL, rq.value = 9;
    pr.before.level = 5, pr.after.level = 9;
    f.game.players[1].level = 9;
    gp::progression_done(old, rq, pr, 0);
    f.turn();
    check(has(journal(*f.g, ref("level")), "\"who\":\"old\""), "an old Progression.SetLevel is a journaled ONCE of its mod");
    // its removal reverts the level (compare-before-write: still 9) through a request
    f.core.revoke(old);
    f.tick();
    f.tick();
    f.tick();
    check(f.game.players[1].level == 5, "the old mod's removal put the level back (5): " + std::to_string(f.game.players[1].level));
}

void test_claim() {
    Fixture f;
    const KilnOwner a = f.mod("a"), b = f.mod("b");
    f.g->set_mod_order(ks(R"([{"mod":"a","gate":1},{"mod":"b","gate":1}])"));
    f.g->set_mapping(gp::field("health"), KILN_REGISTRY_MAPPED, ks(""));
    KilnGateHold h = hd(0, KilnGateKey{}, KILN_GATE_PIN, vi(400));
    const std::string r = ref("health");
    h.ref = ks(r);
    KilnHandle hh = 0;
    check(f.g->hold(a, &h, &hh, nullptr) == KILN_OK && hh, "a pin of playerState[c:..].health");
    KilnGateHold h2 = hd(0, KilnGateKey{}, KILN_GATE_MIN, vi(450));
    h2.ref = ks("creatureState[e:1.1].health");
    KilnHandle h2h = 0;
    f.g->hold(b, &h2, &h2h, nullptr);
    f.turn();
    check(f.cr.get(1).health == 450, "creatureState of the character's entity is the character's cell: one stack, pin 400 then min 450");
    check(journal(*f.g, "creatureState[e:1.1].health") == journal(*f.g, r) && has(journal(*f.g, r), "\"who\":\"b\""),
          "both refs' journal is the character cell's");
    f.g->release(b, h2h, 0);
    f.turn();
    check(f.cr.get(1).health == 400, "b released: a's pin stays (400)");
    // the character leaves: its key is AWAY (G1b d292de09): the hold is kept, unchecked, and saved
    Player was = f.game.players[1];
    f.game.players.erase(1);
    f.turn();
    f.turn();
    bool kept = false;
    f.g->for_each_record(KILN_WORLD_SERVER, true, [&](const kiln::gate::Record& rec) {
        kept |= rec.registry == "playerState" && rec.field_name == "health" && rec.hold;
    });
    check(kept, "a character that left: its pin is kept (AWAY) and in the saved records");
    // it rejoins on a new entity id: the hold applies there
    f.cr.spawn(4);
    f.cr.set_health(4, 90);
    f.game.players[4] = was;
    f.turn();
    check(f.cr.get(4).health == 400, "after a rejoin on entity 4 the character's pin applies there (400)");
    bool ply = false, cre = false;
    f.g->for_each_record(KILN_WORLD_SERVER, false, [&](const kiln::gate::Record& rec) {
        ply |= rec.registry == "playerState" && rec.field_name == "health";
        cre |= rec.registry == "creatureState";
    });
    check(ply && !cre, "the hold is saved by character (playerState), not by the old entity");
    // a creature that is no player keeps creatureState's own cell
    f.cr.spawn(3);
    const uint64_t t = f.put(a, "creatureState[e:3.1].health", vi(77));
    f.turn();
    check(res(*f.g, t).outcome == KILN_GATE_APPLIED && f.cr.get(3).health == 77, "a creature that is no player: creatureState's own cell (77)");
    f.game.players.clear();
    const uint64_t t2 = f.put(a, ref("health"), vi(1));
    f.turn();
    const KilnGateResult r2 = res(*f.g, t2);
    check(r2.outcome != KILN_GATE_APPLIED, std::string("a character not in game: not written (") + r2.reason + ")");
}

// review of G8: playerState's creature values are creatureState's of the character's entity (the claim), so they answer as
// creatureState's binder does: a value the game keeps within its bounds is CLAMPED with the kept value (kiln.combat keeps
// health within 0..max), and a hold never revives a dead character (Q3: gate:dead; a mod's ONCE write may)
void test_creature_values_like_creature_state() {
    Fixture f;
    const KilnOwner a = f.mod("a");
    f.g->set_mapping(gp::field("health"), KILN_REGISTRY_MAPPED, ks(""));
    const KilnGateKey key{sizeof(KilnGateKey), KILN_GATE_KEY_CHARACTER, f.game.players[1].a, f.game.players[1].b};
    KilnGateBindWrite bw{};
    bw.size = sizeof bw, bw.bind = KILN_GATE_BIND_ONCE, bw.field = gp::field("health") - g_players_first, bw.op = KILN_GATE_OP_SET;
    bw.value = bw.hi = vi(900);
    KilnGateResult out{};
    out.size = sizeof out;
    g_players.write(g_players.user, &key, &bw, &out);
    check(out.outcome == KILN_GATE_CLAMPED && out.after.i == 500 && f.cr.get(1).health == 500,
          "health 900 past its maximum (500): CLAMPED with the kept value 500 (outcome " + std::to_string(out.outcome) + ", after " +
              std::to_string(out.after.i) + ")");
    KilnGateHold h = hd(0, KilnGateKey{}, KILN_GATE_MIN, vi(400));
    const std::string r = ref("health");
    h.ref = ks(r);
    KilnHandle hh = 0;
    f.g->hold(a, &h, &hh, nullptr);
    f.cr.set_health(1, 100);
    f.turn();
    check(f.cr.get(1).health == 400, "a min hold of the character's health (400)");
    f.cr.set_health(1, 0);  // the character died
    f.turn();
    f.turn();
    check(f.cr.get(1).health == 0, "Q3: the min hold does not revive the dead character (health " + std::to_string(f.cr.get(1).health) + ")");
    const uint64_t t = f.put(a, r, vi(300));
    f.turn();
    check(res(*f.g, t).outcome != KILN_GATE_REFUSED && f.cr.get(1).health == 400, "a mod's ONCE write may revive it (300, held at min 400)");
    f.g->release(a, hh, 0);
}

// review of G8: a creatureState ref of a player's entity with a generation is the character's only while that generation is
// the entity alive now; a ref of an earlier one (the slot's player before, a stale EntityRef) is creatureState's own stale key,
// never the character playing that entity id now
void test_claim_generation() {
    Fixture f;
    const KilnOwner a = f.mod("a");
    f.g->set_mapping(gp::field("health"), KILN_REGISTRY_MAPPED, ks(""));
    f.cr.set_health(1, 100);
    const uint64_t t = f.put(a, "creatureState[e:1.2].health", vi(300));  // entity 1 is generation 1 now
    f.turn();
    const KilnGateResult r = res(*f.g, t);
    check(f.cr.get(1).health == 100 && r.outcome != KILN_GATE_APPLIED,
          std::string("a stale generation's ref is not the character playing entity 1 now (") + r.reason + ")");
    const uint64_t t2 = f.put(a, "creatureState[e:1.1].health", vi(300));
    f.turn();
    check(res(*f.g, t2).outcome == KILN_GATE_APPLIED && f.cr.get(1).health == 300 && has(journal(*f.g, "creatureState[e:1.1].health"), "playerState[c:"),
          "the ref of the generation alive now is the character's cell (300)");
}

// fix-entityref-key (INT3b): GateKey.Of(EntityRef) of a player's entity sends the session's Kiln identity stamp (Kiln.Players
// StampOf, core/src/entity_stamp.h) in the key's b, not a kiln.world generation. The claim takes it while that session plays
// the entity (the character's cell: one stack with playerState); once the slot's next session plays it (the same entity id
// and generation), the old ref stays creatureState's own key, stale, never the new player's character
void test_claim_entity_ref() {
    namespace es = kiln::entitystamp;
    Fixture f;
    const KilnOwner a = f.mod("a");
    f.g->set_mapping(gp::field("health"), KILN_REGISTRY_MAPPED, ks(""));
    f.cr.set_health(1, 100);
    f.game.players[1].stamp = es::player(0x40, 120);  // slot 0, handle generation 1, joined at step 120
    const uint64_t s1 = f.game.players[1].stamp;
    const std::string old_ref = "creatureState[e:1." + std::to_string(s1) + "].health";
    KilnGateHold h = hd(0, KilnGateKey{}, KILN_GATE_MIN, vi(300));
    h.ref = ks(old_ref);
    KilnHandle hh = 0;
    check(f.g->hold(a, &h, &hh, nullptr) == KILN_OK && hh, "a min hold through the player's EntityRef (e:1.<session stamp>)");
    f.turn();
    check(f.cr.get(1).health == 300 && has(journal(*f.g, old_ref), "playerState[c:"),
          "the player's EntityRef is the character's cell: the hold applies (health " + std::to_string(f.cr.get(1).health) + ")");
    KilnGateWrite w = wr(f.cr.first, KilnGateKey{sizeof(KilnGateKey), KILN_GATE_KEY_ENTITY, 1, s1}, vi(350));  // the binary key
    uint64_t t = 0;
    f.g->write(a, &w, &t);
    f.turn();
    check(f.out(t).outcome == KILN_GATE_APPLIED && f.cr.get(1).health == 350,
          std::string("a write by handle through the same key applies there too (350, ") + f.out(t).reason + ")");
    // the player left; another connection plays slot 0 now (entity 1, generation 1 again) with another character
    static const uint8_t kId2[16] = {0x10, 0x11, 0x12, 0x13, 0x14, 0x15, 0x16, 0x17, 0x18, 0x19, 0x1a, 0x1b, 0x1c, 0x1d, 0x1e, 0x1f};
    Player p2;
    gp::words_of(kId2, &p2.a, &p2.b);
    p2.account = 0x0110000100abcd00ull;
    p2.rules = f.game.players[1].rules;
    p2.stamp = es::player(0x80, 900);
    f.game.players[1] = p2;
    f.cr.set_health(1, 100);
    const uint64_t t2 = f.put(a, old_ref, vi(450));
    f.turn();
    const KilnGateResult r2 = res(*f.g, t2);
    check(r2.outcome == KILN_GATE_DROPPED && has(r2.reason, "gate:stale_key") && f.cr.get(1).health == 100,
          std::string("a reused slot's old ref is creatureState's own stale key: DROPPED, the new player untouched (") + r2.reason +
              ", health " + std::to_string(f.cr.get(1).health) + ")");
    const uint64_t t3 = f.put(a, "creatureState[e:1." + std::to_string(p2.stamp) + "].health", vi(260));
    f.turn();
    check(res(*f.g, t3).outcome == KILN_GATE_APPLIED && f.cr.get(1).health == 260 &&
              has(journal(*f.g, "creatureState[e:1." + std::to_string(p2.stamp) + "].health"), "playerState[c:"),
          "the new session's ref is the new character's cell (260)");
    // a stamp of another place (kiln.spawn's) on a player's entity is never the character's
    const uint64_t t4 = f.put(a, "creatureState[e:1." + std::to_string(es::spawn(true, 77, 0)) + "].health", vi(5));
    f.turn();
    check(res(*f.g, t4).outcome != KILN_GATE_APPLIED && f.cr.get(1).health == 260, "a kiln.spawn stamp on a player's entity is not claimed");
    f.g->release(a, hh, 0);
}

// review of G8: a request the game ran with another value than the one asked (SET_LEVEL keeps the level within the cap)
// completes CLAMPED with the kept value, not APPLIED
void test_completion_kept_value() {
    Fixture f;
    const KilnOwner m = f.mod("m");
    f.game.level_cap = 45;
    const uint64_t t = f.put(m, ref("level"), vi(60));
    f.turn();
    f.game.run();
    const KilnGateResult r = res(*f.g, t);
    check(r.outcome == KILN_GATE_CLAMPED && r.after.i == 45 && f.game.players[1].level == 45,
          "level 60 past the cap (45): CLAMPED with the kept level 45 (outcome " + std::to_string(r.outcome) + ")");
}

// a change the game made whose values after it nobody could read: APPLIED, with no value the binder does not know
void test_completion_unread_values() {
    Fixture f;
    const KilnOwner m = f.mod("m");
    f.game.after_unread = true;
    for (const char* field : {"level", "experience"}) {
        const uint64_t t = f.put(m, ref(field), vi(20));
        f.turn();
        f.game.run();
        const KilnGateResult r = res(*f.g, t);
        check(r.outcome == KILN_GATE_APPLIED && r.after.type == KILN_CV_NONE && !r.reason[0],
              std::string(field) + " 20, not read back: APPLIED without a value (outcome " + std::to_string(r.outcome) + ", " + r.reason + ")");
    }
    const uint64_t t = f.act(m, ref("addExperience"), R"({"amount":40})");
    f.turn();
    f.game.run();
    char buf[256] = {};
    size_t len = 0;
    const bool got = f.store->receipt_json(t, buf, sizeof buf, &len) == KILN_OK;
    check(res(*f.g, t).outcome == KILN_GATE_APPLIED && got && !has(std::string(buf, len), "\"level\"") &&
              !has(std::string(buf, len), "\"experience\""),
          "addExperience, not read back: APPLIED, its receipt names no level or experience: " + std::string(buf, len));
    // the level read, the skill tree not: no nodes, and no skill points (what is left needs the points spent)
    f.game.after_unread = false;
    f.game.after_flags = KILN_PROG_HAS_LEVEL | KILN_PROG_HAS_POINTS;
    const uint64_t t2 = f.act(m, ref("addExperience"), R"({"amount":40})");
    f.turn();
    f.game.run();
    len = 0;
    const bool got2 = f.store->receipt_json(t2, buf, sizeof buf, &len) == KILN_OK;
    const std::string rc2(buf, got2 ? len : 0);
    check(res(*f.g, t2).outcome == KILN_GATE_APPLIED && got2 && has(rc2, "\"experience\"") && !has(rc2, "\"nodes\"") &&
              !has(rc2, "\"skillPoints\""),
          "addExperience, skill tree not read: its receipt names no nodes or skill points: " + rc2);
}

// review of G8: a held level above the game's cap is not sent again while the game keeps the capped level: every SET_LEVEL
// request zeroes the experience into the level, so each re-send (the hold check sees 45, not 60) took the player's earned
// experience away, every step or two; the binder answers CLAMPED with the kept value instead
void test_hold_over_cap() {
    Fixture f;
    const KilnOwner m = f.mod("m");
    f.game.level_cap = 45;
    KilnGateHold h = hd(0, KilnGateKey{}, KILN_GATE_PIN, vi(60));
    const std::string r = ref("level");
    h.ref = ks(r);
    KilnHandle hh = 0;
    f.g->hold(m, &h, &hh, nullptr);
    f.tick();
    check(f.game.players[1].level == 45, "a pin of level 60: the game keeps its cap (45)");
    f.game.players[1].experience = 30;  // the player earns experience
    const int before = f.game.submits;
    f.tick();
    f.tick();
    f.tick();
    check(f.game.submits == before && f.game.players[1].experience == 30,
          "the pin is not sent again while the game keeps 45 (" + std::to_string(f.game.submits - before) + " sent, experience " +
              std::to_string(f.game.players[1].experience) + ")");
    f.game.players[1].level = 40;  // the game (an admin command) lowers it: the pin applies again
    f.tick();
    check(f.game.players[1].level == 45, "a game change below the kept value is held again (45)");
    f.g->release(m, hh, 0);
}

// ---- v1-gate-players: the six actions and the two list fields, through the Gate and the binder ----

// the action store's count row of (playerState.<action>, who) as it is now
bool count_row(const std::string& recs, const char* action, const char* who, int calls, int noted, int refused, int pending) {
    return has(recs, std::string("{\"action\":\"playerState.") + action + "\",\"who\":\"" + who + "\",\"calls\":" + std::to_string(calls) +
                         ",\"noted\":" + std::to_string(noted) + ",\"refused\":" + std::to_string(refused) +
                         ",\"pending\":" + std::to_string(pending) + ",");
}
size_t count_of(const std::string& hay, const std::string& needle) {
    size_t n = 0;
    for (size_t at = hay.find(needle); at != std::string::npos; at = hay.find(needle, at + 1)) ++n;
    return n;
}
// a separate read of an int field of the character (playerState's own read, not the action's answer)
int64_t read_int(Fixture& f, const char* field) {
    KilnGateField fd{};
    fd.size = sizeof fd;
    KilnGateKey key{};
    const std::string r = ref(field);
    if (f.g->resolve(ks(r), &fd, &key) != KILN_OK) return INT64_MIN;
    KilnContentValue v{};
    return f.g->read(f.svc, fd.id, &key, &v) == KILN_OK ? v.i : INT64_MIN;
}

// Each action a true success: PENDING at the Gate's turn with one request to the game's own service and nothing applied yet,
// APPLIED when the game's step ran it, its receipt what the game did, the effect seen by a separate read, one record per
// request under the asking mod (never noted again as an old API call)
void test_actions_true_success() {
    Fixture f;
    const KilnOwner m = f.mod("m");
    f.game.players[1].level = 10, f.game.players[1].nodes = {5};
    const int64_t points0 = read_int(f, "skillPoints"), total0 = read_int(f, "skillPointsTotal");
    check(points0 == 8 && total0 == 9, "the character's points before: 8 of 9 (" + std::to_string(points0) + ")");

    int sub = f.game.submits;
    const uint64_t tg = f.act(m, ref("giveSkillPoints"), R"({"points":3})");
    f.turn();
    check(f.out(tg).outcome == KILN_GATE_PENDING && f.game.submits == sub + 1 && f.game.points_given == 0,
          "giveSkillPoints: PENDING at the turn, one kiln.progression request, nothing given yet");
    f.game.run();
    check(f.out(tg).outcome == KILN_GATE_APPLIED && f.game.points_given == 3 && has(f.receipt(tg), "\"given\":3"),
          "giveSkillPoints: APPLIED when the game ran it, receipt given 3: " + f.receipt(tg));
    check(read_int(f, "skillPoints") == points0 + 3 && read_int(f, "skillPointsTotal") == total0 + 3,
          "a separate read: 3 more skill points (" + std::to_string(read_int(f, "skillPoints")) + ")");

    sub = f.game.submits;
    const uint64_t tu = f.act(m, ref("unlock"), R"({"node":21})");
    f.turn();
    check(f.out(tu).outcome == KILN_GATE_PENDING && f.game.submits == sub + 1 && f.json_of(ref("nodes")) == "[5]",
          "unlock: PENDING, one request, the node not unlocked yet");
    f.game.run();
    check(f.out(tu).outcome == KILN_GATE_APPLIED && has(f.receipt(tu), "\"nodes\":2") && f.json_of(ref("nodes")) == "[5,21]",
          "unlock: APPLIED, receipt nodes 2, nodes read [5,21]: " + f.receipt(tu));

    const uint64_t tl = f.act(m, ref("lock"), R"({"node":21})");
    f.tick();
    check(f.out(tl).outcome == KILN_GATE_APPLIED && has(f.receipt(tl), "\"nodes\":1") && f.json_of(ref("nodes")) == "[5]",
          "lock: APPLIED, receipt nodes 1, nodes read [5]: " + f.receipt(tl));

    const uint64_t tr = f.act(m, ref("respec"), "{}");
    f.tick();
    check(f.out(tr).outcome == KILN_GATE_APPLIED && has(f.receipt(tr), "\"nodes\":0") && f.json_of(ref("nodes")) == "[]" &&
              read_int(f, "skillPoints") == read_int(f, "skillPointsTotal"),
          "respec: APPLIED, receipt nodes 0, nothing unlocked, every point back: " + f.receipt(tr));

    const size_t kq = f.game.kreqs.size();
    const uint64_t tk = f.act(m, ref("grantKnowledge"), R"({"id":700})");
    f.turn();
    f.game.run();
    check(f.out(tk).outcome == KILN_GATE_PENDING && f.game.kreqs.size() == kq + 1,
          "grantKnowledge: one kiln.knowledge request, PENDING until the binder saw it finish");
    gp::pump();
    check(f.out(tk).outcome == KILN_GATE_APPLIED && has(f.receipt(tk), "\"status\":\"done\"") && f.json_of(ref("knowledge")) == "[700]" &&
              !f.game.kreqs.back().revoke && f.game.kreqs.back().value == 1,
          "grantKnowledge: APPLIED, receipt done, knowledge read [700] (value 1 when left out)");

    const uint64_t tv = f.act(m, ref("revokeKnowledge"), R"({"id":700})");
    f.tick();
    check(f.out(tv).outcome == KILN_GATE_APPLIED && f.json_of(ref("knowledge")) == "[]" && f.game.kreqs.back().revoke,
          "revokeKnowledge: APPLIED, knowledge read []");

    const std::string recs = f.records();
    for (const char* a : {"giveSkillPoints", "unlock", "lock", "respec", "grantKnowledge", "revokeKnowledge"})
        check(count_row(recs, a, "m", 1, 0, 0, 0), std::string("one record of ") + a + " under m, answered, none noted again");
}

// Failures: the game's own refusals reach the ticket with their reason and change nothing; arguments the schema refuses never
// reach the game; kiln.knowledge's submit refusals name their cause; a partial skill-point give says what the game gave
void test_actions_refused() {
    Fixture f;
    const KilnOwner m = f.mod("m");
    f.game.players[1].level = 10, f.game.players[1].nodes = {5};
    f.game.refuse_node = 99;
    const uint64_t tu = f.act(m, ref("unlock"), R"({"node":99})");
    f.tick();
    check(f.out(tu).outcome == KILN_GATE_REFUSED && has(why_of(f, tu), "gate:refused: not linked") && f.json_of(ref("nodes")) == "[5]" &&
              f.receipt(tu) == "<none>",
          "unlock the game refuses: REFUSED with its reason, nodes unchanged, no receipt (" + why_of(f, tu) + ")");
    const uint64_t tl = f.act(m, ref("lock"), R"({"node":42})");
    f.tick();
    check(f.out(tl).outcome == KILN_GATE_REFUSED && has(why_of(f, tl), "not unlocked") && f.json_of(ref("nodes")) == "[5]",
          "lock of a node the character does not have: REFUSED (" + why_of(f, tl) + ")");

    // the game had 2 of the 5 points asked: APPLIED with what it gave (the receipt said 1, the request count, before)
    const int64_t points0 = read_int(f, "skillPoints");
    f.game.points_left = 2;
    const uint64_t tp = f.act(m, ref("giveSkillPoints"), R"({"points":5})");
    f.tick();
    check(f.out(tp).outcome == KILN_GATE_APPLIED && has(f.receipt(tp), "\"given\":2") && read_int(f, "skillPoints") == points0 + 2,
          "giveSkillPoints 5 with 2 left: APPLIED, receipt given 2, 2 more points read: " + f.receipt(tp));
    const uint64_t tn = f.act(m, ref("giveSkillPoints"), R"({"points":1})");
    f.tick();
    check(f.out(tn).outcome == KILN_GATE_REFUSED && has(why_of(f, tn), "no unowned skill-point reward") && f.game.points_given == 2,
          "giveSkillPoints with none left: REFUSED, nothing given (" + why_of(f, tn) + ")");

    const int sub = f.game.submits;
    const size_t kq = f.game.kreqs.size();
    const std::pair<const char*, const char*> bad[] = {{"giveSkillPoints", R"({"points":0})"}, {"giveSkillPoints", R"({"points":1001})"},
                                                       {"unlock", R"({"node":0})"},           {"lock", "{}"},
                                                       {"respec", R"({"node":1})"},           {"grantKnowledge", R"({"value":1})"},
                                                       {"revokeKnowledge", R"({"id":1,"value":1})"}};
    for (const auto& [a, args] : bad) {
        const uint64_t t = f.act(m, ref(a), args);
        f.turn();
        check(f.out(t).outcome == KILN_GATE_REFUSED && has(why_of(f, t), "gate:range"),
              std::string(a) + " " + args + ": refused by the schema (" + why_of(f, t) + ")");
    }
    check(f.game.submits == sub && f.game.kreqs.size() == kq, "refused arguments never reached the game");

    f.game.know_counters = {710};
    const uint64_t k1 = f.act(m, ref("grantKnowledge"), R"({"id":900001})");
    const uint64_t k2 = f.act(m, ref("grantKnowledge"), R"({"id":710,"value":0})");
    f.turn();
    check(f.out(k1).outcome == KILN_GATE_REFUSED && has(why_of(f, k1), "gate:range: no knowledge entry 900001"),
          "grantKnowledge of no such entry: gate:range (" + why_of(f, k1) + ")");
    check(f.out(k2).outcome == KILN_GATE_REFUSED && has(why_of(f, k2), "gate:range: kiln.knowledge refused the value"),
          "grantKnowledge 0 of a Counter: kiln.knowledge's INVALID_ARGUMENT is gate:range, not gate:unmapped (" + why_of(f, k2) + ")");
    f.game.knowledge_off = true;
    const uint64_t k3 = f.act(m, ref("grantKnowledge"), R"({"id":711})");
    f.turn();
    f.game.knowledge_off = false;
    check(f.out(k3).outcome == KILN_GATE_REFUSED && has(why_of(f, k3), "gate:unmapped"), "kiln.knowledge unavailable: gate:unmapped");
    f.game.progression_off = true;
    const uint64_t k4 = f.act(m, ref("respec"), "{}");
    f.turn();
    f.game.progression_off = false;
    check(f.out(k4).outcome == KILN_GATE_REFUSED && has(why_of(f, k4), "gate:unmapped"), "kiln.progression's changes off: gate:unmapped");
    check(f.game.kreqs.size() == kq && f.game.submits == sub, "submit refusals sent nothing");

    f.game.know_refused = {720};
    const uint64_t k5 = f.act(m, ref("grantKnowledge"), R"({"id":720})");
    f.tick();
    check(f.out(k5).outcome == KILN_GATE_REFUSED && has(why_of(f, k5), "gate:refused: the game's apply refused it") &&
              f.json_of(ref("knowledge")) == "[]",
          "grantKnowledge the game's apply refuses: REFUSED with its reason, nothing known (" + why_of(f, k5) + ")");
    check(!has(f.records(), "\"pending\":1"), "no record stays pending");
}

// grantKnowledge passes its value as asked (left out: 1), as Knowledge.Grant(id, value) does (a Flags entry's flag 0 is flag
// 0; the live backend made an explicit 0 into 1 before). revokeKnowledge and a knowledge list's remove take the whole entry
// (KILN_KNOW_ALL), as Knowledge.Revoke(id) does (the live backend revoked flag 0 only before: a Flags entry stayed known)
void test_knowledge_values() {
    Fixture f;
    const KilnOwner m = f.mod("m");
    f.game.know_flag_ids = {730};
    const uint64_t t0 = f.act(m, ref("grantKnowledge"), R"({"id":730,"value":0})");
    f.tick();
    check(f.out(t0).outcome == KILN_GATE_APPLIED && f.game.kreqs.back().value == 0 && f.game.players[1].flag_bits[730] == 1u,
          "grantKnowledge value 0 of a Flags entry: kiln.knowledge gets 0 (flag 0)");
    const uint64_t t3 = f.act(m, ref("grantKnowledge"), R"({"id":730,"value":3})");
    f.tick();
    check(f.out(t3).outcome == KILN_GATE_APPLIED && f.game.players[1].flag_bits[730] == 9u && f.json_of(ref("knowledge")) == "[730]",
          "and value 3: flag 3 too");
    const uint64_t tr = f.act(m, ref("revokeKnowledge"), R"({"id":730})");
    f.tick();
    check(f.out(tr).outcome == KILN_GATE_APPLIED && f.game.kreqs.back().value == KILN_KNOW_ALL && f.game.players[1].flag_bits[730] == 0u &&
              f.json_of(ref("knowledge")) == "[]",
          "revokeKnowledge: the whole entry (KILN_KNOW_ALL), no flag left, not known");
    f.game.players[1].flag_bits[730] = 6u;
    f.game.players[1].knowledge.insert(730);
    const uint64_t tl = f.put(m, ref("knowledge"), KilnContentValue{}, R"({"remove":[730]})");
    f.tick();
    check(f.out(tl).outcome == KILN_GATE_APPLIED && f.game.kreqs.back().revoke && f.game.kreqs.back().value == KILN_KNOW_ALL &&
              f.json_of(ref("knowledge")) == "[]",
          "a knowledge list's remove: the whole entry too");
    const uint64_t ta = f.put(m, ref("knowledge"), KilnContentValue{}, R"({"add":[731]})");
    f.tick();
    check(f.out(ta).outcome == KILN_GATE_APPLIED && !f.game.kreqs.back().revoke && f.game.kreqs.back().value == 1 &&
              f.json_of(ref("knowledge")) == "[731]",
          "a knowledge list's add: a grant of 1 (Knowledge.Grant(id))");
}

// An owner's list layer holds only what the game applied for it. A refused unlock or grant was its layer before, so the
// owner's removal later locked or revoked the same id after the player had unlocked or learnt it themselves
void test_list_layer_only_applied() {
    Fixture f;
    const KilnOwner a = f.mod("a"), b = f.mod("b");
    f.game.players[1].nodes = {5};
    f.game.refuse_node = 99;
    const uint64_t t = f.put(a, ref("nodes"), KilnContentValue{}, R"({"add":[99]})");
    f.game.know_refused = {800};
    const uint64_t tk = f.put(a, ref("knowledge"), KilnContentValue{}, R"({"add":[800]})");
    f.tick();
    check(f.out(t).outcome == KILN_GATE_REFUSED && f.out(tk).outcome == KILN_GATE_REFUSED, "a's unlock of 99 and grant of 800: refused by the game");
    f.game.refuse_node = 0, f.game.know_refused.clear();
    f.game.players[1].nodes.insert(99);        // the player unlocks 99 themselves later
    f.game.players[1].knowledge.insert(800);   // and learns 800
    const uint64_t tb = f.put(b, ref("nodes"), KilnContentValue{}, "[11,99]");  // lock the player's 5, unlock 11
    f.tick();
    check(f.out(tb).outcome == KILN_GATE_APPLIED && f.json_of(ref("nodes")) == "[11,99]", "b's list [11,99]: 5 locked, 11 unlocked");
    f.core.revoke(a);
    f.tick();
    f.tick();
    f.tick();
    check(f.json_of(ref("nodes")) == "[11,99]" && f.json_of(ref("knowledge")) == "[800]",
          "a's removal takes nothing: none of its changes applied (99 and 800 stay the player's): " + f.json_of(ref("nodes")) + " " +
              f.json_of(ref("knowledge")));
    f.core.revoke(b);
    f.tick();
    f.tick();
    f.tick();
    check(f.json_of(ref("nodes")) == "[5,99]", "b's removal puts back both its applied changes (11 locked, 5 unlocked): " + f.json_of(ref("nodes")));
}

// Stale and teardown: a character that leaves before the game's step gets nothing applied (its requests finish refused with
// the services' reasons) and its key re-targets after a rejoin; the session's end answers every ticket once (kiln.progression
// its own, the binder its knowledge polls), the actions' records too, and forgets the session's layers
void test_stale_and_teardown() {
    {
        Fixture f;
        const KilnOwner m = f.mod("m");
        const Player was = f.game.players[1];
        const uint64_t tu = f.act(m, ref("unlock"), R"({"node":21})");
        const uint64_t tg = f.act(m, ref("grantKnowledge"), R"({"id":700})");
        f.turn();
        check(f.out(tu).outcome == KILN_GATE_PENDING && f.out(tg).outcome == KILN_GATE_PENDING, "unlock and grantKnowledge PENDING");
        f.game.players.erase(1);  // the character leaves before the game's step
        f.game.run();
        gp::pump();
        check(f.out(tu).outcome == KILN_GATE_REFUSED && has(why_of(f, tu), "the player left before the change") && f.receipt(tu) == "<none>",
              "a request whose character left: REFUSED (" + why_of(f, tu) + ")");
        check(f.out(tg).outcome == KILN_GATE_REFUSED && has(why_of(f, tg), "player 1 left"), "and its knowledge request (" + why_of(f, tg) + ")");
        f.game.players[4] = was;  // it rejoins on entity 4
        check(f.game.players[4].nodes.empty() && f.game.players[4].knowledge.empty(), "nothing of the stale requests applied anywhere");
        const uint64_t t2 = f.act(m, ref("unlock"), R"({"node":21})");
        f.tick();
        check(f.out(t2).outcome == KILN_GATE_APPLIED && f.game.players[4].nodes == std::set<uint32_t>{21},
              "after the rejoin the same key's unlock applies on entity 4");
        check(!has(f.records(), "\"pending\":1"), "no record stays pending");
    }
    {
        Fixture f;
        const KilnOwner m = f.mod("m");
        const uint64_t tu = f.act(m, ref("unlock"), R"({"node":21})");
        const uint64_t tg = f.act(m, ref("grantKnowledge"), R"({"id":700})");
        const uint64_t tn = f.put(m, ref("nodes"), KilnContentValue{}, R"({"add":[22]})");
        const uint64_t tk = f.put(m, ref("knowledge"), KilnContentValue{}, R"({"add":[701,702]})");
        f.turn();
        check(f.out(tu).outcome == KILN_GATE_PENDING && f.out(tg).outcome == KILN_GATE_PENDING && f.out(tn).outcome == KILN_GATE_PENDING &&
                  f.out(tk).outcome == KILN_GATE_PENDING,
              "four requests in flight");
        f.game.close();     // kiln.progression's session_end (players.cpp runs it before the binder's)
        gp::session_end();
        check(f.out(tu).outcome == KILN_GATE_REFUSED && has(why_of(f, tu), "the world closed") && f.out(tn).outcome == KILN_GATE_REFUSED,
              "kiln.progression's requests: REFUSED, the world closed (" + why_of(f, tu) + ")");
        check(f.out(tg).outcome == KILN_GATE_DROPPED && has(why_of(f, tg), "gate:stale_key") && f.out(tk).outcome == KILN_GATE_DROPPED,
              "the knowledge requests: DROPPED gate:stale_key (" + why_of(f, tg) + ")");
        const std::string recs = f.records(), rep = report(*f.g);
        check(count_row(recs, "grantKnowledge", "m", 1, 0, 1, 0) && count_row(recs, "unlock", "m", 1, 0, 1, 0) && !has(recs, "\"pending\":1"),
              "the actions' records are answered (grantKnowledge's stayed pending in kiln.gate.actions before)");
        for (auto& k : f.game.kreqs) k.state = 1;  // the game's answers arrive after the session ended
        f.game.run();
        gp::pump();
        check(f.records() == recs && report(*f.g) == rep, "nothing answers them again later: no record or Gate count changes");
        const int sub = f.game.submits;
        const size_t kq = f.game.kreqs.size();
        f.core.revoke(m);
        f.tick();
        f.tick();
        check(f.game.submits == sub && f.game.kreqs.size() == kq, "the session's layers are forgotten: m's removal sends nothing");
    }
}

// A member the schema still ships unproven (rules.buildCost): the Gate refuses its write with the schema's reason before the
// binder, so nothing reaches the game, while a read still answers. The old APIs stay independent of the Gate's requests: each
// is one noted record under its mod (GiveSkillPoints' receipt the points the game gave), the binder's own never
void test_unproven_and_old_apis() {
    Fixture f(true, false);
    const KilnOwner m = f.mod("m"), old = f.mod("old");
    const uint64_t rule = f.put(m, ref("rules.buildCost"), vf(0));
    f.turn();
    check(f.out(rule).outcome == KILN_GATE_REFUSED && has(why_of(f, rule), "gate:unproven: use Rules.Apply"),
          "rules.buildCost while unproven: refused with the schema's reason (" + why_of(f, rule) + ")");
    check(f.game.players[1].rules.build_cost == 1 && f.game.submits == 0 && f.game.kreqs.empty(), "nothing reached the game");
    check(f.json_of(ref("rules.buildCost")) == "1", "a read answers while unproven (" + f.json_of(ref("rules.buildCost")) + ")");

    KilnProgressionRequest rq{};
    rq.size = sizeof rq, rq.op = KILN_PROG_OP_GIVE_POINTS, rq.entity = 1, rq.value = 5;
    KilnProgressionResult pr{};
    pr.size = sizeof pr, pr.status = KILN_OK, pr.applied = 2, pr.after.nodes = 1;
    gp::progression_done(old, rq, pr, 0);
    rq.op = KILN_PROG_OP_RESPEC, rq.value = 0;
    gp::progression_done(old, rq, pr, 0);
    gp::progression_done(f.svc, rq, pr, 0);  // the binder's own request: never noted
    gp::knowledge_done(old, 1, 700, 1, KILN_KNOW_OP_GRANT, true, "");
    gp::knowledge_done(old, 1, 701, 0, KILN_KNOW_OP_REVOKE, false, "not known");
    gp::knowledge_done(f.svc, 1, 702, 1, KILN_KNOW_OP_GRANT, true, "");  // the binder's own: never noted
    const std::string recs = f.records();
    check(count_row(recs, "giveSkillPoints", "old", 1, 1, 0, 0) && has(recs, "\"given\":2"),
          "an old Progression.GiveSkillPoints: one noted record under its mod, given what the game gave");
    check(count_row(recs, "respec", "old", 1, 1, 0, 0), "an old Progression.Respec: one noted record under its mod");
    check(count_row(recs, "grantKnowledge", "old", 1, 1, 0, 0) && count_row(recs, "revokeKnowledge", "old", 1, 1, 1, 0),
          "old Knowledge.Grant / Revoke: noted under their mod (a refused one counted refused)");
    check(count_of(recs, "{\"action\":\"playerState.respec\",\"who\":\"old\"") == 1 &&
              count_of(recs, "{\"action\":\"playerState.grantKnowledge\",\"who\":\"old\"") == 1 && !has(recs, "kiln-players"),
          "the binder's own requests are never noted: " + recs.substr(0, 400));
}

// A process without the server world (a client): playerState is the server's; a mod's action is a request for the server
// (gate:server_owned here, without a request channel), never run against this process's game
void test_wrong_side() {
    Fixture f;
    const KilnOwner m = f.mod("m");
    f.core.side = KILN_SIDE_CLIENT;
    f.core.worlds[KILN_WORLD_SERVER] = false;
    const uint64_t t = f.act(m, ref("unlock"), R"({"node":21})");
    const uint64_t tk = f.put(m, ref("knowledge"), KilnContentValue{}, R"({"add":[700]})");
    f.turn();
    check(t && f.out(t).outcome == KILN_GATE_REFUSED && has(why_of(f, t), "gate:server_owned"),
          "an action on the client: gate:server_owned (" + why_of(f, t) + ")");
    check(tk && f.out(tk).outcome == KILN_GATE_REFUSED && has(why_of(f, tk), "gate:server_owned"),
          "a list write on the client: gate:server_owned (" + why_of(f, tk) + ")");
    check(f.game.submits == 0 && f.game.kreqs.empty(), "nothing ran against the game");
}

// ---- review 1 of v1-gate-players ----

// A mod removed while its own list change is on its way: the change is put back once the game finished it. The layer takes a
// change only when the game applied it, so at the removal it was empty and the change stayed with nobody's name on it
void test_removed_while_in_flight() {
    for (const bool applied_first : {false, true}) {
        Fixture f;
        const KilnOwner a = f.mod("a");
        const std::string when = applied_first ? " (applied, not finished yet)" : " (not applied yet)";
        f.game.players[1].nodes = {5};
        f.game.players[1].knowledge = {600};
        f.game.hold_results = true;
        f.put(a, ref("nodes"), KilnContentValue{}, R"({"add":[11],"remove":[5]})");
        f.put(a, ref("knowledge"), KilnContentValue{}, R"({"add":[700],"remove":[600]})");
        f.turn();
        if (applied_first) f.game.run();
        f.core.revoke(a);
        f.turn();
        f.turn();  // the Gate asks the binder to put a's list changes back
        if (!applied_first) f.game.run();
        f.game.hold_results = false;
        f.game.finish();
        gp::pump();
        f.tick();
        f.tick();
        check(f.json_of(ref("nodes")) == "[5]", "a removed mod's nodes change in flight is put back" + when + ": " + f.json_of(ref("nodes")));
        check(f.json_of(ref("knowledge")) == "[600]", "and its knowledge change" + when + ": " + f.json_of(ref("knowledge")));
        const int sub = f.game.submits;
        const size_t kq = f.game.kreqs.size();
        f.tick();
        f.tick();
        check(f.game.submits == sub && f.game.kreqs.size() == kq, "once" + when);
    }
    // it left before the put-back: its changes go back when it plays again (the Gate's own rows of an away key wait too)
    Fixture f;
    const KilnOwner a = f.mod("a");
    f.game.hold_results = true;
    f.put(a, ref("nodes"), KilnContentValue{}, R"({"add":[11]})");
    f.turn();
    f.game.run();
    f.core.revoke(a);
    f.turn();
    f.turn();
    const Player was = f.game.players[1];
    f.game.players.erase(1);
    f.game.hold_results = false;
    f.game.finish();
    gp::pump();
    f.tick();
    check(f.game.queue.empty(), "nothing is asked for a character that is not in game");
    f.game.players[4] = was;
    f.tick();
    f.tick();
    check(f.game.players[4].nodes.empty(), "back on entity 4: the removed mod's unlock is put back there");
}

// A mod's list layer is its mod's, as the Gate's own row is: a reload gives the mod a new owner, and that owner's later real
// removal puts back what the mod changed before the reload too
void test_layer_over_a_reload() {
    Fixture f;
    const KilnOwner a = f.mod("a");
    f.put(a, ref("nodes"), KilnContentValue{}, R"({"add":[11]})");
    f.tick();
    check(f.json_of(ref("nodes")) == "[11]", "a unlocks 11");
    f.g->mod_reload(ks("a"), KILN_GATE_RELOAD_BEGIN);
    f.core.revoke(a);
    f.tick();
    const KilnOwner a2 = f.mod("a");
    f.put(a2, ref("nodes"), KilnContentValue{}, R"({"add":[12]})");
    f.g->mod_reload(ks("a"), KILN_GATE_RELOAD_END);
    f.tick();
    f.tick();
    f.tick();
    check(f.json_of(ref("nodes")) == "[11,12]", "a reload keeps its changes: " + f.json_of(ref("nodes")));
    f.core.revoke(a2);
    for (int i = 0; i < 4; ++i) f.tick();
    check(f.json_of(ref("nodes")) == "[]", "its removal puts back both, the one from before the reload too: " + f.json_of(ref("nodes")));
}

// A grant that changed nothing (another mod's grant of the same entry ran first in the step) is no change of this owner's
void test_unchanged_is_no_layer() {
    Fixture f;
    const KilnOwner a = f.mod("a"), b = f.mod("b");
    const uint64_t ta = f.put(a, ref("knowledge"), KilnContentValue{}, R"({"add":[700]})");
    const uint64_t tb = f.put(b, ref("knowledge"), KilnContentValue{}, R"({"add":[700]})");
    f.tick();
    check(f.out(ta).outcome == KILN_GATE_APPLIED && f.out(tb).outcome == KILN_GATE_APPLIED && f.json_of(ref("knowledge")) == "[700]",
          "a and b grant 700 in one turn: APPLIED, known once");
    f.core.revoke(b);
    for (int i = 0; i < 4; ++i) f.tick();
    check(f.json_of(ref("knowledge")) == "[700]", "b's removal leaves a's grant: " + f.json_of(ref("knowledge")));
    f.core.revoke(a);
    for (int i = 0; i < 4; ++i) f.tick();
    check(f.json_of(ref("knowledge")) == "[]", "a's removal takes it back: " + f.json_of(ref("knowledge")));
}

// What a mod's remove took comes back as it was: a Counter's count, a Flags entry's flags, each level of a node with levels
void test_put_back_as_it_was() {
    Fixture f;
    const KilnOwner a = f.mod("a");
    f.game.know_counters = {710};
    f.game.know_flag_ids = {730};
    Player& p = f.game.players[1];
    p.knowledge = {710, 730}, p.counts[710] = 57, p.flag_bits[730] = 6;
    f.game.node_max = {{40, 5}, {41, 5}};
    p.nodes = {40, 41}, p.levels = {{40, 3}, {41, 1}};
    const uint64_t tk = f.put(a, ref("knowledge"), KilnContentValue{}, R"({"remove":[710,730]})");
    f.put(a, ref("nodes"), KilnContentValue{}, R"({"remove":[40,41]})");
    f.tick();
    f.put(a, ref("nodes"), KilnContentValue{}, R"({"remove":[40]})");
    f.tick();
    check(f.out(tk).outcome == KILN_GATE_APPLIED && f.json_of(ref("knowledge")) == "[]" && p.counts[710] == 0 && p.flag_bits[730] == 0,
          "a takes the Counter and the Flags entry");
    check(f.json_of(ref("nodes")) == "[40]" && p.levels[40] == 1, "and two levels of node 40, the one of 41");
    f.core.revoke(a);
    for (int i = 0; i < 4; ++i) f.tick();
    check(p.counts[710] == 57 && p.flag_bits[730] == 6, "a's removal puts the values back: count " + std::to_string(p.counts[710]) +
                                                          ", flags " + std::to_string(p.flag_bits[730]));
    check(f.json_of(ref("nodes")) == "[40,41]" && p.levels[40] == 3 && p.levels[41] == 1,
          "and every level: node 40 at " + std::to_string(p.levels[40]) + ", 41 at " + std::to_string(p.levels[41]));
}

// A mod's removal with more to put back than the services' queues take in one step (256 unlocks and locks in all): the rest goes
// in the steps after, none of it is lost
void test_put_back_over_a_full_queue() {
    Fixture f;
    const KilnOwner a = f.mod("a");
    f.game.node_max = {{40, 5}};
    f.game.players[1].nodes = {3, 40}, f.game.players[1].levels = {{40, 4}};
    f.put(a, ref("nodes"), KilnContentValue{}, R"({"add":[11,12,13,14,15],"remove":[3]})");
    f.put(a, ref("knowledge"), KilnContentValue{}, R"({"add":[700,701,702]})");
    f.tick();
    for (int i = 0; i < 3; ++i) f.put(a, ref("nodes"), KilnContentValue{}, R"({"remove":[40]})"), f.tick();
    check(f.json_of(ref("nodes")) == "[11,12,13,14,15,40]" && f.game.players[1].levels[40] == 1 && f.json_of(ref("knowledge")) == "[700,701,702]",
          "a's changes are in the game: " + f.json_of(ref("nodes")));
    f.game.queue_room = 2, f.game.know_room = 1;
    f.core.revoke(a);
    for (int i = 0; i < 10; ++i) f.tick();
    check(f.json_of(ref("nodes")) == "[3,40]" && f.game.players[1].levels[40] == 4,
          "all of it is put back, two a step: " + f.json_of(ref("nodes")) + ", node 40 at " + std::to_string(f.game.players[1].levels[40]));
    check(f.json_of(ref("knowledge")) == "[]", "and the knowledge, one a step: " + f.json_of(ref("knowledge")));
}

// A receipt says what was read after the change: a character that left between the change and the result has no values then
// (the receipt said nodes 0, level 0), and the points the game gave stay true
void test_receipt_without_a_read() {
    Fixture f;
    const KilnOwner m = f.mod("m");
    f.game.players[1].nodes = {5};
    f.game.hold_results = true;
    const uint64_t tu = f.act(m, ref("unlock"), R"({"node":21})");
    const uint64_t tg = f.act(m, ref("giveSkillPoints"), R"({"points":3})");
    const uint64_t tl = f.put(m, ref("level"), vi(9));
    f.turn();
    f.game.run();
    f.game.players.erase(1);
    f.game.finish();
    check(f.out(tu).outcome == KILN_GATE_APPLIED && !has(f.receipt(tu), "nodes") && !has(f.receipt(tu), "level"),
          "unlock, then the character left: APPLIED, no value that was not read: " + f.receipt(tu));
    check(f.out(tg).outcome == KILN_GATE_UNCERTAIN && has(why_of(f, tg), "gate:uncertain") && !has(f.receipt(tg), "given"),
          "giveSkillPoints: the points wait in the game's queue, and nobody saw them arrive: UNCERTAIN (" + why_of(f, tg) + ")");
    check(f.out(tl).outcome == KILN_GATE_APPLIED && f.out(tl).after.type == KILN_CV_NONE,
          "a level write: APPLIED without a value, not the game kept 0 (outcome " + std::to_string(f.out(tl).outcome) + " " + why_of(f, tl) + ")");
}

// The session ends: a change the game already made is not answered as one it never made
void test_session_end_after_the_change() {
    Fixture f;
    const KilnOwner m = f.mod("m");
    f.game.hold_results = true;
    const uint64_t tk = f.act(m, ref("grantKnowledge"), R"({"id":700})");
    const uint64_t tl = f.put(m, ref("knowledge"), KilnContentValue{}, R"({"add":[701]})");
    const uint64_t tu = f.act(m, ref("unlock"), R"({"node":21})");
    const uint64_t tp = f.act(m, ref("giveSkillPoints"), R"({"points":2})");
    f.game.refuse_node = 23;
    const uint64_t tr = f.act(m, ref("unlock"), R"({"node":23})");
    f.turn();
    f.game.run();  // applied; kiln.knowledge answered, the binder's next Pre never comes
    const uint64_t tn = f.act(m, ref("unlock"), R"({"node":22})");
    const uint64_t tq = f.act(m, ref("grantKnowledge"), R"({"id":702})");
    f.turn();  // asked, never applied
    f.game.close();
    gp::session_end();
    check(f.out(tk).outcome == KILN_GATE_APPLIED && has(f.receipt(tk), "\"status\":\"done\"") && f.out(tl).outcome == KILN_GATE_APPLIED,
          "knowledge the game had granted: APPLIED at the session's end (outcome " + std::to_string(f.out(tk).outcome) + " " + why_of(f, tk) + ")");
    check(f.out(tq).outcome == KILN_GATE_DROPPED && has(why_of(f, tq), "gate:stale_key"), "and the grant it had not: DROPPED");
    check(f.out(tu).outcome == KILN_GATE_APPLIED && f.receipt(tu) == "{}" && f.game.players[1].nodes.count(21),
          "an unlock the game made: APPLIED, and its receipt claims no value that was never read (outcome " + std::to_string(f.out(tu).outcome) + " " +
              why_of(f, tu) + " " + f.receipt(tu) + ")");
    check(f.out(tp).outcome == KILN_GATE_UNCERTAIN && has(why_of(f, tp), "gate:uncertain"),
          "points that wait in the game's queue when the world closes: UNCERTAIN (outcome " + std::to_string(f.out(tp).outcome) + " " + why_of(f, tp) + ")");
    check(f.out(tr).outcome == KILN_GATE_REFUSED && has(why_of(f, tr), "not linked"), "an unlock the game refused: its own reason (" + why_of(f, tr) + ")");
    check(f.out(tn).outcome == KILN_GATE_REFUSED && has(why_of(f, tn), "the world closed"), "and the one it never made: REFUSED");
    check(!has(f.records(), "\"pending\":1"), "no record stays pending");
}

// What the game's services say about a change that is not quite what was asked reaches the ticket and the receipt
void test_notes_and_partial_lists() {
    Fixture f;
    const KilnOwner m = f.mod("m");
    f.game.players[1].knowledge = {700};
    const uint64_t t1 = f.act(m, ref("grantKnowledge"), R"({"id":700})");
    const uint64_t t2 = f.act(m, ref("grantKnowledge"), R"({"id":701})");
    f.tick();
    check(f.out(t1).outcome == KILN_GATE_APPLIED && has(f.receipt(t1), "\"status\":\"unchanged\"") && has(why_of(f, t1), "no change"),
          "a grant of known knowledge: unchanged, with kiln.knowledge's note: " + f.receipt(t1) + " " + why_of(f, t1));
    check(has(f.receipt(t2), "\"status\":\"done\"") && why_of(f, t2).empty(), "a grant that changed it: done");
    f.game.know_fallback = true;
    const uint64_t t3 = f.act(m, ref("grantKnowledge"), R"({"id":702})");
    f.tick();
    f.game.know_fallback = false;
    check(f.out(t3).outcome == KILN_GATE_APPLIED && has(f.receipt(t3), "\"status\":\"unconfirmed\"") && has(why_of(f, t3), "not measured"),
          "a grant kiln.knowledge only queued: unconfirmed: " + f.receipt(t3) + " " + why_of(f, t3));
    const KilnOwner q = f.mod("q");
    f.game.know_fallback = true;
    f.put(q, ref("knowledge"), KilnContentValue{}, R"({"add":[703]})");
    f.tick();
    f.game.know_fallback = false;
    check(has(f.json_of(ref("knowledge")), "703"), "a list's grant that was only queued reached the game");
    f.core.revoke(q);
    f.tick(), f.tick();
    check(!has(f.json_of(ref("knowledge")), "703"), "it is its mod's: the removal takes it back: " + f.json_of(ref("knowledge")));
    f.game.points_left = 2;
    const uint64_t t4 = f.act(m, ref("giveSkillPoints"), R"({"points":5})");
    const uint64_t t5 = f.act(m, ref("unlock"), R"({"node":21,"force":true})");
    f.tick();
    check(f.out(t4).outcome == KILN_GATE_APPLIED && has(why_of(f, t4), "only 2 of 5"), "fewer points than asked: why (" + why_of(f, t4) + ")");
    check(f.out(t5).outcome == KILN_GATE_APPLIED && has(why_of(f, t5), "forced:"), "a forced unlock: kiln.progression's warning (" + why_of(f, t5) + ")");
    f.game.refuse_node = 99;
    const uint64_t t6 = f.put(m, ref("nodes"), KilnContentValue{}, R"({"add":[31,99,32]})");
    f.tick();
    check(f.out(t6).outcome == KILN_GATE_REFUSED && has(why_of(f, t6), "not linked") && has(why_of(f, t6), "2 of 3") &&
              f.json_of(ref("nodes")) == "[21,31,32]",
          "a list write the game took in part says so (" + why_of(f, t6) + ")");
}

// Non-dyadic float rule values (0.4) round to float32 in KilnRulesPlayer. out->after must report the stored float32 value so
// compare-before-write matches k_read on release(REVERT) and mod removal.
void test_rules_float_revert() {
    Fixture f;
    const KilnOwner m = f.mod("m");
    for (const char* field : {"rules.buildCost", "rules.buildRefund", "rules.digDamage"})
        f.g->set_mapping(gp::field(field), KILN_REGISTRY_MAPPED, ks(""));
    const auto get_field = [&](const char* field) -> float {
        const auto& r = f.game.players[1].rules;
        if (std::string_view(field) == "rules.buildCost") return r.build_cost;
        if (std::string_view(field) == "rules.buildRefund") return r.build_refund;
        return r.dig_damage;
    };
    for (const char* field : {"rules.buildCost", "rules.buildRefund", "rules.digDamage"}) {
        const std::string r = ref(field);
        KilnGateHold h = hd(0, KilnGateKey{}, KILN_GATE_MAX, KilnContentValue{}, vf(0.4));
        h.ref = ks(r);
        KilnHandle hh = 0;
        uint64_t th = 0;
        check(f.g->hold(m, &h, &hh, &th) == KILN_OK && hh, std::string(field) + ": max hold 0.4 queued");
        f.turn();
        const KilnGateResult rh = f.out(th);
        check(rh.outcome == KILN_GATE_APPLIED && get_field(field) == 0.4f && rh.after.f == static_cast<double>(0.4f),
              std::string(field) + ": hold applied as float32 (" + std::to_string(get_field(field)) + ", after " + std::to_string(rh.after.f) + ")");
        const int sets_before = f.game.rules_sets;
        const auto st0 = f.g->stats(KILN_WORLD_SERVER);
        for (int i = 0; i < 5; ++i) f.turn();
        const auto st1 = f.g->stats(KILN_WORLD_SERVER);
        check(st1.game_changes == st0.game_changes && f.game.rules_sets == sets_before,
              std::string(field) + ": float32 hold causes no spurious game_change or re-writes (" +
                  std::to_string(st1.game_changes - st0.game_changes) + " changes, " + std::to_string(f.game.rules_sets - sets_before) + " sets)");
        check(f.g->release(m, hh, KILN_GATE_REMOVAL_REVERT) == KILN_OK, std::string(field) + ": release(REVERT)");
        f.turn();
        check(get_field(field) == 1.0f, std::string(field) + ": release(REVERT) restored 1.0 (got " + std::to_string(get_field(field)) + ")");
    }
    const uint64_t tw = f.put(m, ref("rules.buildCost"), vf(0.4));
    f.turn();
    check(f.out(tw).outcome == KILN_GATE_APPLIED && f.game.players[1].rules.build_cost == 0.4f &&
              f.out(tw).after.f == static_cast<double>(0.4f),
          "rules.buildCost ONCE 0.4 applied with float32 after");
    f.core.revoke(m);
    f.turn();
    f.turn();
    check(f.game.players[1].rules.build_cost == 1.0f,
          "rules.buildCost ONCE 0.4 reverted on owner removal (got " + std::to_string(f.game.players[1].rules.build_cost) + ")");
    // attributes.* float fields store truncated int32 in combat: non-integer float write/hold also reverts cleanly
    const KilnOwner m2 = f.mod("m2");
    f.g->set_mapping(gp::field("attributes.stamina"), KILN_REGISTRY_MAPPED, ks(""));
    {
        std::lock_guard l(f.cr.mu);
        f.cr.ents[1].stamina = 80;
    }
    const uint64_t ts = f.put(m2, ref("attributes.stamina"), vf(42.4));
    f.turn();
    check(f.out(ts).outcome == KILN_GATE_APPLIED && f.cr.get(1).stamina == 42.0 && f.out(ts).after.f == 42.0,
          "attributes.stamina ONCE 42.4 applied with truncated after 42");
    f.core.revoke(m2);
    f.turn();
    f.turn();
    check(f.cr.get(1).stamina == 80.0,
          "attributes.stamina ONCE 42.4 reverted on owner removal (got " + std::to_string(f.cr.get(1).stamina) + ")");
}

// All 23 playerState.rules.* rows: read, write (ONCE), hold (pin/min/max), release/revert, and GlideBoost/GlideSteer defaults.
void test_rules_all_23_fields() {
    Fixture f;
    const KilnOwner m = f.mod("m");
    KilnRulesPolicyNative pol = kiln_rules_store::default_policy();
    pol.allow_flags |= KILN_RULES_IGNORE_BASE_PERMISSIONS | KILN_RULES_NOCLIP;
    f.game.rules_store.set_policy(&pol, f.game.rules_hooks);

    const std::pair<const char*, uint32_t> bools[] = {
        {"rules.flyAnywhere", KILN_RULES_FLY_ANYWHERE},
        {"rules.buildOutsideBases", KILN_RULES_BUILD_OUTSIDE_BASES},
        {"rules.ignoreNoBuildZones", KILN_RULES_IGNORE_NO_BUILD_ZONES},
        {"rules.ignoreEnemies", KILN_RULES_IGNORE_ENEMIES},
        {"rules.ignoreShroud", KILN_RULES_IGNORE_SHROUD},
        {"rules.ignoreBasePermissions", KILN_RULES_IGNORE_BASE_PERMISSIONS},
        {"rules.ignoreTooFar", KILN_RULES_IGNORE_TOO_FAR},
        {"rules.ignoreOccupied", KILN_RULES_IGNORE_OCCUPIED},
        {"rules.ignoreSurfaceAngle", KILN_RULES_IGNORE_SURFACE_ANGLE},
        {"rules.ignoreTerrainMaterial", KILN_RULES_IGNORE_TERRAIN_MATERIAL},
        {"rules.ignoreWater", KILN_RULES_IGNORE_WATER},
        {"rules.shroudFreeze", KILN_RULES_SHROUD_FREEZE},
        {"rules.glideUnlimited", KILN_RULES_GLIDE_UNLIMITED},
        {"rules.glideBoost", KILN_RULES_GLIDE_BOOST},
        {"rules.glideSteer", KILN_RULES_GLIDE_STEER},
        {"rules.noGlider", KILN_RULES_NO_GLIDER},
        {"rules.freeCrafting", KILN_RULES_FREE_CRAFTING},
        {"rules.keepConsumables", KILN_RULES_KEEP_CONSUMABLES},
        {"rules.flight", KILN_RULES_CHARACTER_FLIGHT},
        {"rules.noclip", KILN_RULES_NOCLIP},
    };
    for (const auto& [name, bit] : bools) {
        f.g->set_mapping(gp::field(name), KILN_REGISTRY_MAPPED, ks(""));
        check(f.json_of(ref(name)) == "false", std::string(name) + ": default reads false");
        const uint64_t tw = f.put(m, ref(name), vb(true));
        f.turn();
        const KilnRulesPlayer eff = f.game.rules_store.get_effective(1, f.game.rules_hooks);
        check(f.out(tw).outcome == KILN_GATE_APPLIED && f.json_of(ref(name)) == "true" && (eff.flags & bit) != 0,
              std::string(name) + ": ONCE true applies to unified store and reads true");
        if (bit == KILN_RULES_GLIDE_BOOST)
            check(eff.glide_thrust == 15.0f && eff.glide_max_speed == 35.0f && eff.glide_coast == 8.0f && eff.glide_climb == 15.0f,
                  "rules.glideBoost populates GlideBoostRule.Default (15/35/0/8/15)");
        if (bit == KILN_RULES_GLIDE_STEER)
            check(eff.glide_steer_limit == 85.0f, "rules.glideSteer populates GlideSteerRule.Default (85 deg)");
        KilnGateHold h = hd(0, KilnGateKey{}, KILN_GATE_PIN, vb(true));
        const std::string r = ref(name);
        h.ref = ks(r);
        KilnHandle hh = 0;
        check(f.g->hold(m, &h, &hh, nullptr) == KILN_OK && hh, std::string(name) + ": pin hold added");
        f.turn();
        f.g->release(m, hh, KILN_GATE_REMOVAL_REVERT);
        f.turn();
        check(f.json_of(ref(name)) == "true", std::string(name) + ": pin release leaves ONCE true intact");
        f.put(m, ref(name), vb(false));
        f.turn();
        check(f.json_of(ref(name)) == "false" && (f.game.rules_store.get_effective(1, f.game.rules_hooks).flags & bit) == 0,
              std::string(name) + ": ONCE false clears back to false");
    }
    for (const char* name : {"rules.buildCost", "rules.buildRefund", "rules.digDamage"}) {
        f.g->set_mapping(gp::field(name), KILN_REGISTRY_MAPPED, ks(""));
        check(f.json_of(ref(name)) == "1", std::string(name) + ": default reads 1");
        const uint64_t tw = f.put(m, ref(name), vf(2.5));
        f.turn();
        check(f.out(tw).outcome == KILN_GATE_APPLIED && f.json_of(ref(name)) == "2.5",
              std::string(name) + ": ONCE 2.5 applies and reads 2.5");
        KilnGateHold hmin = hd(0, KilnGateKey{}, KILN_GATE_MIN, vf(4.0));
        const std::string r = ref(name);
        hmin.ref = ks(r);
        KilnHandle hh = 0;
        f.g->hold(m, &hmin, &hh, nullptr);
        f.turn();
        check(f.json_of(ref(name)) == "4", std::string(name) + ": min 4 raises above 2.5");
        f.g->release(m, hh, KILN_GATE_REMOVAL_REVERT);
        f.turn();
        check(f.json_of(ref(name)) == "2.5", std::string(name) + ": min release restores ONCE 2.5");
    }
    f.core.revoke(m);
    f.turn();
    f.turn();
    check(kiln_rules_store::is_default(f.game.rules_store.get_effective(1, f.game.rules_hooks)),
          "all 23 rules.* revert cleanly to defaults on mod removal");
}

// One-truth coexistence between managed Rules.Apply (set_managed), native set_by, and Gate writes/holds.
void test_rules_managed_and_gate_coexistence() {
    Fixture f;
    const KilnOwner g1 = f.mod("g1"), g2 = f.mod("g2"), nat1 = f.mod("nat1"), nat2 = f.mod("nat2");
    for (const char* name : {"rules.flyAnywhere", "rules.buildOutsideBases", "rules.buildCost", "rules.digDamage", "rules.flight"})
        f.g->set_mapping(gp::field(name), KILN_REGISTRY_MAPPED, ks(""));

    // 1. Different fields: Managed + Gate compose; updating Managed leaves Gate intact.
    KilnRulesPlayer m = kiln_rules_store::kDefault;
    m.flags = KILN_RULES_FLY_ANYWHERE;
    m.build_cost = 0.5f;
    f.game.rules_store.set_managed(1, &m, KILN_RULES_CLIENT_ALL, f.game.rules_hooks);
    f.game.sync_player_rules(1);
    f.put(g1, ref("rules.buildOutsideBases"), vb(true));
    f.turn();
    KilnRulesPlayer eff = f.game.rules_store.get_effective(1, f.game.rules_hooks);
    check((eff.flags & KILN_RULES_FLY_ANYWHERE) && (eff.flags & KILN_RULES_BUILD_OUTSIDE_BASES) && eff.build_cost == 0.5f &&
              f.json_of(ref("rules.flyAnywhere")) == "true" && f.json_of(ref("rules.buildCost")) == "0.5",
          "managed Rules.Apply and Gate coexist on different fields and Gate.Read sees managed rules");
    // Managed clears flyAnywhere: Gate's buildOutsideBases stays.
    f.game.rules_store.set_managed(1, nullptr, KILN_RULES_CLIENT_ALL, f.game.rules_hooks);
    f.game.sync_player_rules(1);
    eff = f.game.rules_store.get_effective(1, f.game.rules_hooks);
    check(!(eff.flags & KILN_RULES_FLY_ANYWHERE) && (eff.flags & KILN_RULES_BUILD_OUTSIDE_BASES) && eff.build_cost == 1.0f,
          "clearing managed layer leaves Gate rules intact");

    // 2. Same field (HOLD max + managed): lower managed value shines through without Gate fighting it; when managed ends,
    // Gate max hold clamps right back on the next turn.
    KilnGateHold hmax = hd(0, KilnGateKey{}, KILN_GATE_MAX, KilnContentValue{}, vf(0.5));
    const std::string cr = ref("rules.buildCost");
    hmax.ref = ks(cr);
    KilnHandle hh = 0;
    f.g->hold(g1, &hmax, &hh, nullptr);
    f.turn();
    check(f.game.rules_store.get_effective(1, f.game.rules_hooks).build_cost == 0.5f, "Gate max 0.5 clamps default 1.0 to 0.5");
    m = kiln_rules_store::kDefault;
    m.build_cost = 0.25f;
    f.game.rules_store.set_managed(1, &m, KILN_RULES_CLIENT_ALL, f.game.rules_hooks);
    f.turn();
    check(f.game.rules_store.get_effective(1, f.game.rules_hooks).build_cost == 0.25f && f.json_of(cr) == "0.25",
          "managed 0.25 below Gate max 0.5 wins cleanly with no stale clamp");
    f.game.rules_store.set_managed(1, nullptr, KILN_RULES_CLIENT_ALL, f.game.rules_hooks);
    f.turn();
    check(f.game.rules_store.get_effective(1, f.game.rules_hooks).build_cost == 0.5f,
          "when managed 0.25 ends, Gate max 0.5 clamps back to 0.5 on the same step's turn");
    f.g->release(g1, hh, KILN_GATE_REMOVAL_REVERT);
    f.turn();
    check(f.game.rules_store.get_effective(1, f.game.rules_hooks).build_cost == 1.0f,
          "releasing Gate max 0.5 restores default 1.0");

    // 3. Same field (ONCE + managed disposed before Gate reverts): revoking Gate clears Gate layer without resurrecting old 0.5.
    m = kiln_rules_store::kDefault;
    m.build_cost = 0.5f;
    f.game.rules_store.set_managed(1, &m, KILN_RULES_CLIENT_ALL, f.game.rules_hooks);
    f.put(g2, cr, vf(0.25));
    f.turn();
    check(f.game.rules_store.get_effective(1, f.game.rules_hooks).build_cost == 0.25f, "Gate ONCE 0.25 overrides managed 0.5");
    f.game.rules_store.set_managed(1, nullptr, KILN_RULES_CLIENT_ALL, f.game.rules_hooks);
    f.core.revoke(g2);
    f.turn();
    f.turn();
    check(f.game.rules_store.get_effective(1, f.game.rules_hooks).build_cost == 1.0f,
          "revoking Gate ONCE after managed disposed restores live below (1.0), never resurrecting stale 0.5");

    // 4. Same field (managed true + Gate pin true): releasing Gate pin leaves managed true intact.
    m = kiln_rules_store::kDefault;
    m.flags = KILN_RULES_CHARACTER_FLIGHT;
    f.game.rules_store.set_managed(1, &m, KILN_RULES_CLIENT_ALL, f.game.rules_hooks);
    KilnGateHold hpin = hd(0, KilnGateKey{}, KILN_GATE_PIN, vb(true));
    const std::string fr = ref("rules.flight");
    hpin.ref = ks(fr);
    KilnHandle hfh = 0;
    f.g->hold(g1, &hpin, &hfh, nullptr);
    f.turn();
    f.g->release(g1, hfh, KILN_GATE_REMOVAL_REVERT);
    f.turn();
    check((f.game.rules_store.get_effective(1, f.game.rules_hooks).flags & KILN_RULES_CHARACTER_FLIGHT) != 0,
          "releasing Gate pin leaves managed CharacterFlight intact");
    f.game.rules_store.set_managed(1, nullptr, KILN_RULES_CLIENT_ALL, f.game.rules_hooks);

    // 5. Two native owners granting flyAnywhere: revoking nat1 must NOT clobber nat2 via Gate's noted ONCE revert.
    KilnRulesPlayer n = kiln_rules_store::kDefault, b4{}, af{};
    n.flags = KILN_RULES_FLY_ANYWHERE;
    f.game.rules_store.set_native(nat1, 1, &n, f.game.rules_hooks, &b4, &af);
    gp::rules_set(nat1, 1, b4, af);
    f.game.rules_store.set_native(nat2, 1, &n, f.game.rules_hooks, &b4, &af);
    gp::rules_set(nat2, 1, b4, af);
    f.turn();
    f.game.rules_store.revoke_owner(nat1, f.game.rules_hooks);
    f.core.revoke(nat1);
    f.turn();
    f.turn();
    check((f.game.rules_store.get_effective(1, f.game.rules_hooks).flags & KILN_RULES_FLY_ANYWHERE) != 0,
          "revoking native owner nat1 leaves nat2's flyAnywhere intact (Gate revert never clobbers another layer)");
    f.game.rules_store.revoke_owner(nat2, f.game.rules_hooks);
    f.core.revoke(nat2);
    f.turn();
    check((f.game.rules_store.get_effective(1, f.game.rules_hooks).flags & KILN_RULES_FLY_ANYWHERE) == 0,
          "revoking final native owner nat2 clears flyAnywhere");
}

// Policy denial, float clamping, live reload, and missing native hook refusal through playerState.
void test_rules_policy_and_hooks() {
    Fixture f;
    const KilnOwner m = f.mod("m");
    for (const char* name : {"rules.noclip", "rules.ignoreBasePermissions", "rules.buildCost", "rules.digDamage", "rules.freeCrafting"})
        f.g->set_mapping(gp::field(name), KILN_REGISTRY_MAPPED, ks(""));

    // Default policy denies noclip and ignoreBasePermissions.
    const uint64_t tn = f.put(m, ref("rules.noclip"), vb(true));
    const uint64_t tb = f.put(m, ref("rules.ignoreBasePermissions"), vb(true));
    f.turn();
    check(f.out(tn).outcome == KILN_GATE_REFUSED && has(why_of(f, tn), "rules.json denies rules.noclip") &&
              f.json_of(ref("rules.noclip")) == "false",
          "default rules.json denies Gate rules.noclip (" + why_of(f, tn) + ")");
    check(f.out(tb).outcome == KILN_GATE_REFUSED && has(why_of(f, tb), "rules.json denies rules.ignoreBasePermissions"),
          "default rules.json denies Gate rules.ignoreBasePermissions (" + why_of(f, tb) + ")");

    // Missing native hook refuses with gate:unmapped.
    f.game.rules_hooks &= ~KILN_RULES_HOOK_CRAFT;
    const uint64_t tc = f.put(m, ref("rules.freeCrafting"), vb(true));
    f.turn();
    check(f.out(tc).outcome == KILN_GATE_REFUSED && has(why_of(f, tc), "gate:unmapped"),
          "missing HOOK_CRAFT refuses Gate rules.freeCrafting (" + why_of(f, tc) + ")");
    f.game.rules_hooks |= KILN_RULES_HOOK_CRAFT;

    // Policy clamps buildCost >= minBuildCost and digDamage <= maxDigDamage, and allows noclip when enabled.
    KilnRulesPolicyNative pol = kiln_rules_store::default_policy();
    pol.allow_flags |= KILN_RULES_NOCLIP;
    pol.min_build_cost = 0.4f;
    pol.max_dig_damage = 8.0f;
    f.game.rules_store.set_policy(&pol, f.game.rules_hooks);

    const uint64_t tcost = f.put(m, ref("rules.buildCost"), vf(0.1));
    const uint64_t tdig = f.put(m, ref("rules.digDamage"), vf(50.0));
    const uint64_t tn2 = f.put(m, ref("rules.noclip"), vb(true));
    f.turn();
    check(f.out(tcost).outcome == KILN_GATE_CLAMPED && f.out(tcost).after.f == static_cast<double>(0.4f) &&
              f.game.rules_store.get_effective(1, f.game.rules_hooks).build_cost == 0.4f,
          "minBuildCost 0.4 clamps Gate buildCost 0.1 (" + why_of(f, tcost) + ")");
    check(f.out(tdig).outcome == KILN_GATE_CLAMPED && f.out(tdig).after.f == 8.0 &&
              f.game.rules_store.get_effective(1, f.game.rules_hooks).dig_damage == 8.0f,
          "maxDigDamage 8 clamps Gate digDamage 50 (" + why_of(f, tdig) + ")");
    check(f.out(tn2).outcome == KILN_GATE_APPLIED && f.json_of(ref("rules.noclip")) == "true",
          "rules.noclip applies once rules.json allows it");

    // Live reload turns off allowNoClip -> effective drops immediately; mod unloads while denied -> re-enabling does not resurrect!
    pol.allow_flags &= ~KILN_RULES_NOCLIP;
    f.game.rules_store.set_policy(&pol, f.game.rules_hooks);
    check(f.json_of(ref("rules.noclip")) == "false", "live policy reload disabling NoClip turns off active Gate rules.noclip");
    f.core.revoke(m);
    f.turn();
    f.turn();
    pol.allow_flags |= KILN_RULES_NOCLIP;
    f.game.rules_store.set_policy(&pol, f.game.rules_hooks);
    check(f.json_of(ref("rules.noclip")) == "false", "revoked ONCE noclip does not resurrect when policy later re-enables NoClip");
}

// Character-keyed Gate rules across relogs: entity-id reuse gives new player clean defaults, original player keeps
// ONCE and HOLD on new entity (or same entity with new session stamp), and unload-while-away reverts on rejoin.
void test_rules_relog_and_entity_reuse() {
    namespace es = kiln::entitystamp;
    Fixture f;
    const KilnOwner m = f.mod("m");
    for (const char* name : {"rules.flyAnywhere", "rules.buildCost", "rules.shroudFreeze"})
        f.g->set_mapping(gp::field(name), KILN_REGISTRY_MAPPED, ks(""));

    f.game.players[1].stamp = es::player(0x10, 10);
    f.put(m, ref("rules.flyAnywhere"), vb(true));
    KilnGateHold h = hd(0, KilnGateKey{}, KILN_GATE_PIN, vf(0.25));
    const std::string cr = ref("rules.buildCost");
    h.ref = ks(cr);
    KilnHandle hh = 0;
    f.g->hold(m, &h, &hh, nullptr);
    f.turn();
    check(f.json_of(ref("rules.flyAnywhere")) == "true" && f.json_of(cr) == "0.25",
          "relog: ONCE flyAnywhere and pin buildCost 0.25 active on entity 1");

    // Character 1 leaves entity 1 (Kiln.Rules.Leave clears entity 1's session); Character 2 joins on entity 1.
    const Player p1 = f.game.players[1];
    f.game.players.erase(1);
    f.game.rules_store.clear_entity_session(1);
    static const uint8_t kId2[16] = {0x20, 0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28, 0x29, 0x2a, 0x2b, 0x2c, 0x2d, 0x2e, 0x2f};
    Player p2;
    gp::words_of(kId2, &p2.a, &p2.b);
    p2.account = 0x0110000100abcd22ull;
    p2.stamp = es::player(0x20, 20);
    f.game.players[1] = p2;
    gp::pump();
    f.turn();
    const KilnRulesPlayer p2_eff = f.game.rules_store.get_effective(1, f.game.rules_hooks);
    check(kiln_rules_store::is_default(p2_eff), "relog: different player reusing entity 1 starts with clean defaults");

    // Character 1 rejoins on new entity 4: BOTH ONCE and HOLD re-project onto entity 4!
    f.game.players[4] = p1;
    f.game.players[4].stamp = es::player(0x30, 30);
    gp::pump();
    f.turn();
    const KilnRulesPlayer p1_e4 = f.game.rules_store.get_effective(4, f.game.rules_hooks);
    check((p1_e4.flags & KILN_RULES_FLY_ANYWHERE) && p1_e4.build_cost == 0.25f &&
              f.json_of(ref("rules.flyAnywhere")) == "true" && f.json_of(cr) == "0.25",
          "relog: original player rejoining on entity 4 keeps ONCE flyAnywhere and pin buildCost 0.25");

    // Same-entity-id relog (entity 4 leaves, Leave wipes entity 4, rejoins on entity 4 with new session stamp).
    f.game.rules_store.clear_entity_session(4);
    f.game.players[4].stamp = es::player(0x40, 40);
    gp::pump();
    f.turn();
    const KilnRulesPlayer p1_e4_b = f.game.rules_store.get_effective(4, f.game.rules_hooks);
    check((p1_e4_b.flags & KILN_RULES_FLY_ANYWHERE) && p1_e4_b.build_cost == 0.25f,
          "relog: same-entity-id rejoin with new session stamp re-projects Gate rules");

    // Character 1 leaves entity 4; mod m unloads WHILE AWAY; Character 1 rejoins on entity 5 -> clean revert!
    f.game.players.erase(4);
    f.game.rules_store.clear_entity_session(4);
    gp::pump();
    f.core.revoke(m);
    f.turn();
    f.turn();
    f.game.players[5] = p1;
    f.game.players[5].stamp = es::player(0x50, 50);
    gp::pump();
    // Gate checks waiting away-key reverts every 32 turns (expire_orphans).
    for (int i = 0; i < 35; ++i) f.turn();
    check(kiln_rules_store::is_default(f.game.rules_store.get_effective(5, f.game.rules_hooks)) &&
              f.json_of(ref("rules.flyAnywhere")) == "false" && f.json_of(cr) == "1",
          "relog: mod unloaded while character was away reverts both ONCE and HOLD on rejoin");
}

// Server restart with persistent holds: save="world" saves persistent holds (and skips session holds) via
// for_each_record(saved_only=true), restores them into a fresh Gate before the character joins, and re-arms on join.
void test_rules_restart_persistent_hold() {
    std::vector<kiln::gate::Record> saved;
    {
        Fixture f1;
        const KilnOwner m = f1.mod("m");
        for (const char* name : {"rules.buildOutsideBases", "rules.buildCost", "rules.flyAnywhere"})
            f1.g->set_mapping(gp::field(name), KILN_REGISTRY_MAPPED, ks(""));
        KilnGateHold h1 = hd(0, KilnGateKey{}, KILN_GATE_PIN, vb(true));
        const std::string r1 = ref("rules.buildOutsideBases");
        h1.ref = ks(r1);
        KilnHandle hh1 = 0;
        f1.g->hold(m, &h1, &hh1, nullptr);

        KilnGateHold h2 = hd(0, KilnGateKey{}, KILN_GATE_MAX, KilnContentValue{}, vf(0.25));
        const std::string r2 = ref("rules.buildCost");
        h2.ref = ks(r2);
        KilnHandle hh2 = 0;
        f1.g->hold(m, &h2, &hh2, nullptr);

        KilnGateHold hs = hd(0, KilnGateKey{}, KILN_GATE_PIN, vb(true));
        const std::string rs = ref("rules.flyAnywhere");
        hs.ref = ks(rs);
        hs.flags = KILN_GATE_SESSION;
        KilnHandle hhs = 0;
        f1.g->hold(m, &hs, &hhs, nullptr);

        f1.turn();
        check(f1.json_of(r1) == "true" && f1.json_of(r2) == "0.25" && f1.json_of(rs) == "true",
              "restart boot 1: persistent holds and session hold all active before save");

        f1.g->for_each_record(KILN_WORLD_SERVER, true, [&](const kiln::gate::Record& rec) {
            if (rec.registry == "playerState") saved.push_back(rec);
        });
        bool got_outside = false, got_cost = false, got_session = false;
        for (const auto& rec : saved) {
            got_outside |= rec.field_name == "rules.buildOutsideBases" && rec.hold;
            got_cost |= rec.field_name == "rules.buildCost" && rec.hold;
            got_session |= rec.field_name == "rules.flyAnywhere";
        }
        check(got_outside && got_cost && !got_session,
              "restart boot 1: for_each_record(saved_only=true) saves persistent rules.* holds and omits Session hold");
    }
    {
        Fixture f2;
        const Player p1 = f2.game.players[1];
        f2.game.players.erase(1);  // server boots before the character joins
        const KilnOwner m = f2.mod("m");
        (void)m;
        for (const char* name : {"rules.buildOutsideBases", "rules.buildCost", "rules.flyAnywhere"})
            f2.g->set_mapping(gp::field(name), KILN_REGISTRY_MAPPED, ks(""));
        for (kiln::gate::Record rec : saved) {
            rec.field = gp::field(rec.field_name);
            std::string why;
            const KilnResult rc = f2.g->restore(rec, &why);
            check(rc == KILN_OK, "restart boot 2: restore " + rec.field_name + " succeeded (" + why + ")");
        }
        f2.turn();
        // Character joins on a fresh entity id (7) after boot: persistent holds re-arm automatically!
        f2.game.players[7] = p1;
        gp::pump();
        f2.turn();
        const KilnRulesPlayer eff = f2.game.rules_store.get_effective(7, f2.game.rules_hooks);
        check((eff.flags & KILN_RULES_BUILD_OUTSIDE_BASES) != 0 && eff.build_cost == 0.25f &&
                  (eff.flags & KILN_RULES_FLY_ANYWHERE) == 0 &&
                  f2.json_of(ref("rules.buildOutsideBases")) == "true" && f2.json_of(ref("rules.buildCost")) == "0.25" &&
                  f2.json_of(ref("rules.flyAnywhere")) == "false",
              "restart boot 2: persistent holds re-armed when character joined on entity 7 (session hold did not)");
    }
}

// A ONCE write that returns a rule to the value below Gate (e.g. Gate.Write(true) then Gate.Write(false) on default)
// clears the Gate override so a later managed Rules.Apply (such as Creative) is not blocked, and unloading the mod
// afterwards cleanly succeeds without touching managed rules.
void test_rules_once_return_to_below() {
    Fixture f;
    const KilnOwner m = f.mod("m");
    for (const char* name : {"rules.flyAnywhere", "rules.buildCost"})
        f.g->set_mapping(gp::field(name), KILN_REGISTRY_MAPPED, ks(""));

    const uint64_t t1 = f.put(m, ref("rules.flyAnywhere"), vb(true));
    const uint64_t c1 = f.put(m, ref("rules.buildCost"), vf(0.5));
    f.turn();
    check(f.out(t1).outcome == KILN_GATE_APPLIED && f.out(c1).outcome == KILN_GATE_APPLIED &&
              f.json_of(ref("rules.flyAnywhere")) == "true" && f.json_of(ref("rules.buildCost")) == "0.5",
          "once return: initial ONCE writes applied");

    const uint64_t t2 = f.put(m, ref("rules.flyAnywhere"), vb(false));
    const uint64_t c2 = f.put(m, ref("rules.buildCost"), vf(1.0));
    f.turn();
    check(f.out(t2).outcome == KILN_GATE_APPLIED && f.out(c2).outcome == KILN_GATE_APPLIED &&
              f.json_of(ref("rules.flyAnywhere")) == "false" && f.json_of(ref("rules.buildCost")) == "1",
          "once return: writing back to default applied");

    // Later managed Rules.Apply must now take effect unobstructed.
    KilnRulesPlayer managed = kiln_rules_store::kDefault;
    managed.flags = KILN_RULES_FLY_ANYWHERE;
    managed.build_cost = 0.25f;
    f.game.rules_store.set_managed(1, &managed, 0, f.game.rules_hooks);
    const KilnRulesPlayer eff = f.game.rules_store.get_effective(1, f.game.rules_hooks);
    check((eff.flags & KILN_RULES_FLY_ANYWHERE) != 0 && eff.build_cost == 0.25f &&
              f.json_of(ref("rules.flyAnywhere")) == "true" && f.json_of(ref("rules.buildCost")) == "0.25",
          "once return: later managed Rules.Apply shines through unobstructed");

    // Revoking m must leave managed Rules.Apply untouched.
    f.core.revoke(m);
    f.turn();
    const KilnRulesPlayer after = f.game.rules_store.get_effective(1, f.game.rules_hooks);
    check((after.flags & KILN_RULES_FLY_ANYWHERE) != 0 && after.build_cost == 0.25f,
          "once return: revoking mod after writing back to default leaves managed Rules.Apply untouched");
}

// Review regressions: stale char_rules mirror on relog, two-mod + Rules.Apply layering, ONCE not saved to world,
// Gate::restore refusing unproven/session fields, and range/form (digDamage 1000 allowed, NaN/Inf/negative refused).
void test_rules_review_regressions() {
    namespace es = kiln::entitystamp;

    // 1A. Hold Max 0.5 + Managed 0.25 -> release Max 0.5 -> clear Managed -> relog must NOT resurrect 0.5.
    {
        Fixture f;
        const KilnOwner m = f.mod("m");
        f.g->set_mapping(gp::field("rules.buildCost"), KILN_REGISTRY_MAPPED, ks(""));
        f.game.players[1].stamp = es::player(0x11, 11);
        const std::string cr = ref("rules.buildCost");
        KilnGateHold hmax = hd(0, KilnGateKey{}, KILN_GATE_MAX, KilnContentValue{}, vf(0.5));
        hmax.ref = ks(cr);
        KilnHandle hh = 0;
        f.g->hold(m, &hmax, &hh, nullptr);
        f.turn();
        check(f.game.rules_store.get_effective(1, f.game.rules_hooks).build_cost == 0.5f, "1A: max 0.5 applied");

        KilnRulesPlayer managed = kiln_rules_store::kDefault;
        managed.build_cost = 0.25f;
        f.game.rules_store.set_managed(1, &managed, KILN_RULES_CLIENT_ALL, f.game.rules_hooks);
        f.turn();
        check(f.game.rules_store.get_effective(1, f.game.rules_hooks).build_cost == 0.25f, "1A: managed 0.25 shines through");

        f.g->release(m, hh, KILN_GATE_REMOVAL_REVERT);
        f.turn();
        f.game.rules_store.set_managed(1, nullptr, KILN_RULES_CLIENT_ALL, f.game.rules_hooks);
        f.turn();

        const Player p1 = f.game.players[1];
        f.game.players.erase(1);
        f.game.rules_store.clear_entity_session(1);
        gp::pump();
        f.game.players[4] = p1;
        f.game.players[4].stamp = es::player(0x12, 12);
        gp::pump();
        f.turn();
        check(f.game.rules_store.get_effective(4, f.game.rules_hooks).build_cost == 1.0f && f.json_of(cr) == "1",
              "1A: relog after releasing hold under managed 0.25 does not resurrect stale 0.5 (got " + f.json_of(cr) + ")");
    }

    // 1B. Policy denies active Gate ONCE noclip -> mod revokes -> policy re-allows -> relog must NOT resurrect noclip.
    {
        Fixture f;
        const KilnOwner m = f.mod("m");
        f.g->set_mapping(gp::field("rules.noclip"), KILN_REGISTRY_MAPPED, ks(""));
        f.game.players[1].stamp = es::player(0x21, 21);
        KilnRulesPolicyNative pol = kiln_rules_store::default_policy();
        pol.allow_flags |= KILN_RULES_NOCLIP;
        f.game.rules_store.set_policy(&pol, f.game.rules_hooks);

        f.put(m, ref("rules.noclip"), vb(true));
        f.turn();
        check(f.json_of(ref("rules.noclip")) == "true", "1B: noclip active");

        pol.allow_flags &= ~KILN_RULES_NOCLIP;
        f.game.rules_store.set_policy(&pol, f.game.rules_hooks);
        f.core.revoke(m);
        f.turn();
        f.turn();

        pol.allow_flags |= KILN_RULES_NOCLIP;
        f.game.rules_store.set_policy(&pol, f.game.rules_hooks);
        const Player p1 = f.game.players[1];
        f.game.players.erase(1);
        f.game.rules_store.clear_entity_session(1);
        gp::pump();
        f.game.players[4] = p1;
        f.game.players[4].stamp = es::player(0x22, 22);
        gp::pump();
        f.turn();
        check(f.json_of(ref("rules.noclip")) == "false" &&
                  (f.game.rules_store.get_effective(4, f.game.rules_hooks).flags & KILN_RULES_NOCLIP) == 0,
              "1B: relog after policy-denied ONCE revoke does not resurrect noclip (got " + f.json_of(ref("rules.noclip")) + ")");
    }

    // 2A. Two Gate mods (ONCE 0.5 + Hold Max 0.25) + Rules.Apply(0.8): releasing Max 0.25 must keep ONCE 0.5, not lose it to 0.8.
    {
        Fixture f;
        const KilnOwner a = f.mod("a"), b = f.mod("b");
        f.g->set_mapping(gp::field("rules.buildCost"), KILN_REGISTRY_MAPPED, ks(""));
        const std::string cr = ref("rules.buildCost");

        f.put(a, cr, vf(0.5));
        f.turn();
        KilnGateHold hmax = hd(0, KilnGateKey{}, KILN_GATE_MAX, KilnContentValue{}, vf(0.25));
        hmax.ref = ks(cr);
        KilnHandle hh = 0;
        f.g->hold(b, &hmax, &hh, nullptr);
        f.turn();
        check(f.json_of(cr) == "0.25", "2A: Max 0.25 clamps ONCE 0.5");

        KilnRulesPlayer managed = kiln_rules_store::kDefault;
        managed.build_cost = 0.8f;
        f.game.rules_store.set_managed(1, &managed, KILN_RULES_CLIENT_ALL, f.game.rules_hooks);
        f.turn();
        f.g->release(b, hh, KILN_GATE_REMOVAL_REVERT);
        f.turn();
        check(f.game.rules_store.get_effective(1, f.game.rules_hooks).build_cost == 0.5f && f.json_of(cr) == "0.5",
              "2A: releasing Hold Max 0.25 preserves mod a's ONCE 0.5 over managed 0.8 (got " + f.json_of(cr) + ")");

        f.core.revoke(a);
        f.turn();
        f.turn();
        check(f.game.rules_store.get_effective(1, f.game.rules_hooks).build_cost == 0.8f,
              "2A: revoking mod a uncovers live managed 0.8 (got " + f.json_of(cr) + ")");
    }

    // 2B. Rules.Apply(0.5) + Gate ONCE 0.25 + Gate Hold Max 0.5 -> dispose Rules.Apply -> revoke ONCE mod:
    // Hold Max 0.5 must keep buildCost at 0.5 immediately (no jump to 1.0 or 64-step stall).
    {
        Fixture f;
        const KilnOwner b = f.mod("b"), d = f.mod("d");
        f.g->set_mapping(gp::field("rules.buildCost"), KILN_REGISTRY_MAPPED, ks(""));
        const std::string cr = ref("rules.buildCost");

        KilnRulesPlayer managed = kiln_rules_store::kDefault;
        managed.build_cost = 0.5f;
        f.game.rules_store.set_managed(1, &managed, KILN_RULES_CLIENT_ALL, f.game.rules_hooks);
        f.put(b, cr, vf(0.25));
        f.turn();
        KilnGateHold hmax = hd(0, KilnGateKey{}, KILN_GATE_MAX, KilnContentValue{}, vf(0.5));
        hmax.ref = ks(cr);
        KilnHandle hh = 0;
        f.g->hold(d, &hmax, &hh, nullptr);
        f.turn();
        check(f.json_of(cr) == "0.25", "2B: ONCE 0.25 under Max 0.5");

        f.game.rules_store.set_managed(1, nullptr, KILN_RULES_CLIENT_ALL, f.game.rules_hooks);
        f.core.revoke(b);
        f.turn();
        f.turn();
        check(f.game.rules_store.get_effective(1, f.game.rules_hooks).build_cost == 0.5f && f.json_of(cr) == "0.5",
              "2B: revoking ONCE mod after managed disposed lets active Max 0.5 hold clamp 1.0 to 0.5 immediately (got " +
                  f.json_of(cr) + ")");
        for (int i = 0; i < 5; ++i) f.turn();
        check(f.game.rules_store.get_effective(1, f.game.rules_hooks).build_cost == 0.5f,
              "2B: Max 0.5 remains steady across subsequent turns (got " + f.json_of(cr) + ")");
        f.g->release(d, hh, KILN_GATE_REMOVAL_REVERT);
        f.turn();
        check(f.game.rules_store.get_effective(1, f.game.rules_hooks).build_cost == 1.0f,
              "2B: releasing Max 0.5 restores default 1.0 (got " + f.json_of(cr) + ")");
    }

    // 5A. Saved holds only: ONCE writes and native rules_set notes on playerState.rules.* must NOT save to world bundles.
    {
        Fixture f;
        const KilnOwner m = f.mod("m"), nat = f.mod("nat");
        for (const char* name : {"rules.buildOutsideBases", "rules.flyAnywhere", "rules.shroudFreeze"})
            f.g->set_mapping(gp::field(name), KILN_REGISTRY_MAPPED, ks(""));
        KilnGateHold h = hd(0, KilnGateKey{}, KILN_GATE_PIN, vb(true));
        const std::string ro = ref("rules.buildOutsideBases");
        h.ref = ks(ro);
        KilnHandle hh = 0;
        f.g->hold(m, &h, &hh, nullptr);
        f.put(m, ref("rules.flyAnywhere"), vb(true));
        KilnRulesPlayer n = kiln_rules_store::kDefault, b4{}, af{};
        n.flags = KILN_RULES_SHROUD_FREEZE;
        f.game.rules_store.set_native(nat, 1, &n, f.game.rules_hooks, &b4, &af);
        gp::rules_set(nat, 1, b4, af);
        f.turn();
        bool saved_hold = false, saved_once = false, saved_note = false;
        f.g->for_each_record(KILN_WORLD_SERVER, true, [&](const kiln::gate::Record& rec) {
            if (rec.registry != "playerState") return;
            if (rec.field_name == "rules.buildOutsideBases" && rec.hold) saved_hold = true;
            if (rec.field_name == "rules.flyAnywhere") saved_once = true;
            if (rec.field_name == "rules.shroudFreeze") saved_note = true;
        });
        check(saved_hold && !saved_once && !saved_note,
              "5A: for_each_record(saved_only=true) saves persistent rules.* holds and omits ONCE writes and native notes");
    }

    // 5B. Gate::restore refuses unproven and session-only fields (protects 1.0 pre-flip and downgrade saves).
    {
        Fixture f(true, false);
        f.g->set_mapping(gp::field("rules.buildCost"), KILN_REGISTRY_UNPROVEN, ks("use Rules.Apply"));
        kiln::gate::Record r{};
        r.world_kind = KILN_WORLD_SERVER;
        r.field = gp::field("rules.buildCost");
        r.registry = "playerState";
        r.field_name = "rules.buildCost";
        r.mod = "m";
        r.hold = true;
        r.hold_kind = KILN_GATE_PIN;
        r.lo = vf(0.5);
        r.hi = vf(0.5);
        r.key = KilnGateKey{sizeof(KilnGateKey), KILN_GATE_KEY_CHARACTER, f.game.players[1].a, f.game.players[1].b};
        std::string why;
        const KilnResult rc_unp = f.g->restore(r, &why);
        check(rc_unp == KILN_ERR_UNAVAILABLE && has(why, "gate:unproven"),
              "5B: Gate::restore refuses unproven field (" + why + ")");

        r.field = gp::field("nodes");
        r.field_name = "nodes";
        r.hold = false;
        why.clear();
        const KilnResult rc_sess = f.g->restore(r, &why);
        check(rc_sess == KILN_ERR_UNAVAILABLE && has(why, "gate:session_only"),
              "5B: Gate::restore refuses session-only field (" + why + ")");
    }

    // 6A & 6B. Range and form: digDamage 1000 allowed (no arbitrary 100 cap); NaN/Inf/negative/float32-overflow refused with plain gate:range.
    {
        Fixture f;
        const KilnOwner m = f.mod("m");
        for (const char* name : {"rules.buildCost", "rules.buildRefund", "rules.digDamage"})
            f.g->set_mapping(gp::field(name), KILN_REGISTRY_MAPPED, ks(""));
        const uint64_t t1000 = f.put(m, ref("rules.digDamage"), vf(1000.0));
        f.turn();
        check(f.out(t1000).outcome == KILN_GATE_APPLIED && f.game.rules_store.get_effective(1, f.game.rules_hooks).dig_damage == 1000.0f,
              "6A: digDamage 1000 succeeds without arbitrary 100 cap (" + why_of(f, t1000) + ")");

        const double bads[] = {std::numeric_limits<double>::quiet_NaN(), std::numeric_limits<double>::infinity(),
                               -std::numeric_limits<double>::infinity(), -1.0, 1e300};
        for (double bad : bads) {
            const uint64_t tw = f.put(m, ref("rules.buildCost"), vf(bad));
            f.turn();
            check(f.out(tw).outcome == KILN_GATE_REFUSED && has(why_of(f, tw), "gate:range"),
                  "6B: write bad float refused with gate:range (" + why_of(f, tw) + ")");
            KilnGateHold hb = hd(0, KilnGateKey{}, KILN_GATE_PIN, vf(bad));
            const std::string cr = ref("rules.buildCost");
            hb.ref = ks(cr);
            KilnHandle hh = 0;
            uint64_t th = 0;
            const KilnResult hrc = f.g->hold(m, &hb, &hh, &th);
            check(hrc != KILN_OK && hh == 0 && has(why_of(f, th), "gate:range"),
                  "6B: hold bad float refused with gate:range (" + why_of(f, th) + ")");
        }
    }
}

void test_review2_rules_regressions() {
    auto ref = [](const char* f) { return std::string("playerState[") + kText1 + "]." + f; };

    // R2-1: ADD and MUL on playerState.rules.{buildCost,buildRefund,digDamage} must apply (not be refused as SET_ONLY)
    // and resolve() must not leak KILN_GATE_FIELD_SAVE_HOLDS_ONLY.
    {
        Fixture f;
        const KilnOwner m = f.mod("m");
        for (const char* name : {"rules.buildCost", "rules.buildRefund", "rules.digDamage"})
            f.g->set_mapping(gp::field(name), KILN_REGISTRY_MAPPED, ks(""));
        KilnGateField rf{};
        rf.size = sizeof rf;
        const std::string cr = ref("rules.buildCost");
        check(f.g->resolve(ks(cr), &rf, nullptr) == KILN_OK &&
                  !(rf.flags & (KILN_GATE_FIELD_SET_ONLY | KILN_GATE_FIELD_SAVE_HOLDS_ONLY)),
              "R2-1: resolve(rules.buildCost) hides private flag bits");

        KilnGateWrite wa = wr(0, KilnGateKey{}, vf(0.5), KILN_GATE_OP_ADD);
        wa.ref = ks(cr);
        uint64_t ta = 0;
        check(f.g->write(m, &wa, &ta) == KILN_OK, "R2-1: ADD on rules.buildCost queues");
        f.turn();
        check(f.out(ta).outcome == KILN_GATE_APPLIED && f.game.rules_store.get_effective(1, f.game.rules_hooks).build_cost == 1.5f,
              "R2-1: ADD +0.5 on rules.buildCost applies -> 1.5 (" + why_of(f, ta) + ")");

        const std::string dr = ref("rules.digDamage");
        KilnGateWrite wm = wr(0, KilnGateKey{}, vf(4.0), KILN_GATE_OP_MUL);
        wm.ref = ks(dr);
        uint64_t tm = 0;
        check(f.g->write(m, &wm, &tm) == KILN_OK, "R2-1: MUL on rules.digDamage queues");
        f.turn();
        check(f.out(tm).outcome == KILN_GATE_APPLIED && f.game.rules_store.get_effective(1, f.game.rules_hooks).dig_damage == 4.0f,
              "R2-1: MUL *4 on rules.digDamage applies -> 4.0 (" + why_of(f, tm) + ")");
    }

    // R2-2a: ONCE 0.4 + Hold Max 0.5 -> revoke ONCE -> Hold Max 0.5 stays, and Rules.Apply(0.2) must shine through!
    {
        Fixture f;
        const KilnOwner a = f.mod("a"), b = f.mod("b");
        f.g->set_mapping(gp::field("rules.buildCost"), KILN_REGISTRY_MAPPED, ks(""));
        const std::string cr = ref("rules.buildCost");
        f.put(a, cr, vf(0.4));
        f.turn();
        KilnGateHold hmax = hd(0, KilnGateKey{}, KILN_GATE_MAX, KilnContentValue{}, vf(0.5));
        hmax.ref = ks(cr);
        KilnHandle hh = 0;
        f.g->hold(b, &hmax, &hh, nullptr);
        f.turn();
        f.core.revoke(a);
        f.turn();
        f.turn();
        check(f.game.rules_store.get_effective(1, f.game.rules_hooks).build_cost == 0.5f,
              "R2-2a: revoking ONCE 0.4 under Max 0.5 lands at 0.5");

        KilnRulesPlayer managed = kiln_rules_store::kDefault;
        managed.build_cost = 0.2f;
        f.game.rules_store.set_managed(1, &managed, KILN_RULES_CLIENT_ALL, f.game.rules_hooks);
        f.turn();
        check(f.game.rules_store.get_effective(1, f.game.rules_hooks).build_cost == 0.2f,
              "R2-2a: Rules.Apply(0.2) shines through Max 0.5 after ONCE mod revoked (got " + f.json_of(cr) + ")");
    }

    // R2-2b: ONCE 0.4 + Hold Pin 1.0 (matches default) -> revoke ONCE -> release Pin 1.0 -> zero Gate layer must remain!
    {
        Fixture f;
        const KilnOwner a = f.mod("a"), b = f.mod("b");
        f.g->set_mapping(gp::field("rules.buildCost"), KILN_REGISTRY_MAPPED, ks(""));
        const std::string cr = ref("rules.buildCost");
        f.put(a, cr, vf(0.4));
        f.turn();
        KilnGateHold hpin = hd(0, KilnGateKey{}, KILN_GATE_PIN, vf(1.0));
        hpin.ref = ks(cr);
        KilnHandle hh = 0;
        f.g->hold(b, &hpin, &hh, nullptr);
        f.turn();
        f.core.revoke(a);
        f.turn();
        f.turn();
        f.g->release(b, hh, KILN_GATE_REMOVAL_REVERT);
        f.turn();
        check(f.game.rules_store.get_gate_layer(1).present_mask == 0,
              "R2-2b: no zombie Gate layer remains after ONCE revoked under Pin 1.0 and Pin released");
        KilnRulesPlayer managed = kiln_rules_store::kDefault;
        managed.build_cost = 0.25f;
        f.game.rules_store.set_managed(1, &managed, KILN_RULES_CLIENT_ALL, f.game.rules_hooks);
        f.turn();
        check(f.game.rules_store.get_effective(1, f.game.rules_hooks).build_cost == 0.25f,
              "R2-2b: future Rules.Apply(0.25) is not blocked by zombie 1.0 layer (got " + f.json_of(cr) + ")");
    }

    // R2-2c: Two ONCE mods (a=0.5, b=0.25) + Rules.Apply(0.5) -> revoke b -> end Rules.Apply(0.5): mod a's ONCE 0.5 must survive!
    {
        Fixture f;
        const KilnOwner a = f.mod("a"), b = f.mod("b");
        f.g->set_mapping(gp::field("rules.buildCost"), KILN_REGISTRY_MAPPED, ks(""));
        const std::string cr = ref("rules.buildCost");
        f.put(a, cr, vf(0.5));
        f.turn();
        f.put(b, cr, vf(0.25));
        f.turn();
        KilnRulesPlayer managed = kiln_rules_store::kDefault;
        managed.build_cost = 0.5f;
        f.game.rules_store.set_managed(1, &managed, KILN_RULES_CLIENT_ALL, f.game.rules_hooks);
        f.turn();
        f.core.revoke(b);
        f.turn();
        f.turn();
        check(f.game.rules_store.get_effective(1, f.game.rules_hooks).build_cost == 0.5f,
              "R2-2c: revoking mod b reverts to mod a's 0.5");
        f.game.rules_store.set_managed(1, nullptr, KILN_RULES_CLIENT_ALL, f.game.rules_hooks);
        f.turn();
        check(f.game.rules_store.get_effective(1, f.game.rules_hooks).build_cost == 0.5f,
              "R2-2c: ending matching Rules.Apply(0.5) does not wipe surviving mod a ONCE 0.5 (got " + f.json_of(cr) + ")");
        f.core.revoke(a);
        f.turn();
        f.turn();
        check(f.game.rules_store.get_effective(1, f.game.rules_hooks).build_cost == 1.0f,
              "R2-2c: revoking mod a finally restores default 1.0 (got " + f.json_of(cr) + ")");
    }

    // R2-2d: playerState.attributes.stamina (truncating int-backed float) under Hold Max 12.7 + ONCE 5.0 ->
    // revoking ONCE and releasing Hold must revert to base 15.0 (not clobber c.unheld to 12.0!).
    {
        Fixture f;
        const KilnOwner a = f.mod("a"), b = f.mod("b");
        f.cr.ents[1].stamina = 15.0;
        const std::string sr = ref("attributes.stamina");
        KilnGateHold hmax = hd(0, KilnGateKey{}, KILN_GATE_MAX, KilnContentValue{}, vf(12.7));
        hmax.ref = ks(sr);
        KilnHandle hh = 0;
        f.g->hold(b, &hmax, &hh, nullptr);
        f.turn();
        f.put(a, sr, vf(5.0));
        f.turn();
        check(f.cr.ents[1].stamina == 5.0, "R2-2d: stamina ONCE 5.0 applied under Max 12.7");
        f.core.revoke(a);
        f.turn();
        f.turn();
        check(f.cr.ents[1].stamina == 12.0, "R2-2d: revoking ONCE lands at truncated 12.0");
        f.g->release(b, hh, KILN_GATE_REMOVAL_REVERT);
        f.turn();
        check(f.cr.ents[1].stamina == 15.0,
              "R2-2d: releasing Max 12.7 on playerState.attributes.stamina reverts to 15.0 (got " +
                  std::to_string(f.cr.ents[1].stamina) + ")");
    }

    // R2-2e: Hold Pin 0.5 replaced by non-clamping Hold Max 1.0, then released -> end_hold must still send
    // CLEAR_LAYER so no zombie Gate layer stays in rules_store or char_rules.
    {
        Fixture f;
        const KilnOwner b = f.mod("b");
        f.g->set_mapping(gp::field("rules.buildCost"), KILN_REGISTRY_MAPPED, ks(""));
        const std::string cr = ref("rules.buildCost");
        KilnGateHold hpin = hd(0, KilnGateKey{}, KILN_GATE_PIN, vf(0.5));
        hpin.ref = ks(cr);
        KilnHandle h1 = 0, h2 = 0;
        f.g->hold(b, &hpin, &h1, nullptr);
        f.turn();
        check(f.game.rules_store.get_effective(1, f.game.rules_hooks).build_cost == 0.5f,
              "R2-2e: Hold Pin 0.5 applied");
        KilnGateHold hmax = hd(0, KilnGateKey{}, KILN_GATE_MAX, KilnContentValue{}, vf(1.0));
        hmax.ref = ks(cr);
        f.g->hold(b, &hmax, &h2, nullptr);
        f.turn();
        f.g->release(b, h2, KILN_GATE_REMOVAL_REVERT);
        f.turn();
        check(f.game.rules_store.get_gate_layer(1).present_mask == 0,
              "R2-2e: releasing replaced non-clamping hold leaves zero zombie Gate layer");
    }

    // R2-5a: Gate::restore refuses earlier-1.0 saved ONCE record on mapped playerState.rules.buildCost (no silent drop).
    {
        Fixture f;
        f.g->set_mapping(gp::field("rules.buildCost"), KILN_REGISTRY_MAPPED, ks(""));
        kiln::gate::Record r{};
        r.world_kind = KILN_WORLD_SERVER;
        r.field = gp::field("rules.buildCost");
        r.registry = "playerState";
        r.field_name = "rules.buildCost";
        r.mod = "m";
        r.hold = false;
        r.base = vf(1.0);
        r.last = vf(0.5);
        r.key = KilnGateKey{sizeof(KilnGateKey), KILN_GATE_KEY_CHARACTER, f.game.players[1].a, f.game.players[1].b};
        std::string why;
        check(f.g->restore(r, &why) == KILN_ERR_UNAVAILABLE && has(why, "gate:session_only"),
              "R2-5a: Gate::restore refuses saved ONCE on mapped rules.buildCost (" + why + ")");
    }

    // R2-3: With 20 players carrying Gate rules, steady-state sync_char_rules() must not poll rules_get_gate_layer
    // or scan entity_of per player on every idle step when neither roster nor external_revision changed.
    {
        Fixture f;
        const KilnOwner m = f.mod("m");
        f.g->set_mapping(gp::field("rules.flyAnywhere"), KILN_REGISTRY_MAPPED, ks(""));
        for (uint32_t i = 2; i <= 20; ++i) {
            uint8_t id[16]{};
            for (int k = 0; k < 16; ++k) id[k] = static_cast<uint8_t>(k + i * 7);
            Player p{};
            gp::words_of(id, &p.a, &p.b);
            p.account = 0x0110000100000000ull + i;
            p.stamp = kiln::entitystamp::player(i, i);
            p.rules.size = sizeof(KilnRulesPlayer);
            p.rules.build_cost = p.rules.build_refund = p.rules.dig_damage = 1.0f;
            f.game.players[i] = p;
        }
        for (uint32_t i = 1; i <= 20; ++i) {
            const Player& p = f.game.players[i];
            const std::string r = "playerState[" + gp::format_char(p.a, p.b, p.account) + "].rules.flyAnywhere";
            f.put(m, r, vb(true));
        }
        f.turn();
        gp::pump();
        const int layer0 = f.game.rules_get_layer_calls;
        const int ent0 = f.game.entity_of_calls;
        for (int s = 0; s < 10; ++s) gp::pump();
        check(f.game.rules_get_layer_calls == layer0,
              "R2-3: 10 idle pumps with 20 players do 0 redundant rules_get_gate_layer calls (got " +
                  std::to_string(f.game.rules_get_layer_calls - layer0) + ")");
        check(f.game.entity_of_calls == ent0,
              "R2-3: 10 idle pumps with 20 players use batch live_chars instead of per-character entity_of (got " +
                  std::to_string(f.game.entity_of_calls - ent0) + ")");
    }

    // R2-6: Creative/Rules.Apply matching a Gate PIN hold or ONCE write must never drop the Gate layer or
    // clear get_external() (Creative.Effects OtherOwners), in either order or after restart, without looping.
    {
        // R2-6a: Gate Pin FlyAnywhere=true -> 2 steps -> Creative.Set(on) -> 2 steps -> get_external still reports FLY_ANYWHERE.
        Fixture f;
        const KilnOwner m = f.mod("m");
        f.g->set_mapping(gp::field("rules.flyAnywhere"), KILN_REGISTRY_MAPPED, ks(""));
        const std::string fr = ref("rules.flyAnywhere");
        KilnGateHold hpin = hd(0, KilnGateKey{}, KILN_GATE_PIN, vb(true));
        hpin.ref = ks(fr);
        KilnHandle hh = 0;
        f.g->hold(m, &hpin, &hh, nullptr);
        f.turn();
        f.turn();

        KilnRulesPlayer managed = kiln_rules_store::kDefault;
        managed.flags = KILN_RULES_FLY_ANYWHERE;
        f.game.rules_store.set_managed(1, &managed, KILN_RULES_CLIENT_ALL, f.game.rules_hooks);
        f.game.sync_player_rules(1);
        f.turn();
        f.turn();

        const KilnRulesExternal ext = f.game.rules_store.get_external(1);
        check((ext.present_flags & KILN_RULES_FLY_ANYWHERE) != 0 && (ext.flag_values & KILN_RULES_FLY_ANYWHERE) != 0,
              "R2-6a: Gate Pin FlyAnywhere stays in get_external when Creative turns on (OtherOwners=true)");

        // Simulating "/creative effect building-flight off" synchronously before next Gate turn:
        f.game.rules_store.set_managed(1, nullptr, KILN_RULES_CLIENT_ALL, f.game.rules_hooks);
        f.game.sync_player_rules(1);
        const KilnRulesExternal extOff = f.game.rules_store.get_external(1);
        const KilnRulesPlayer effOff = f.game.rules_store.get_effective(1, f.game.rules_hooks);
        check((extOff.present_flags & KILN_RULES_FLY_ANYWHERE) != 0 && (extOff.flag_values & KILN_RULES_FLY_ANYWHERE) != 0 &&
                  (effOff.flags & KILN_RULES_FLY_ANYWHERE) != 0,
              "R2-6a: synchronous Creative off keeps Gate Pin in get_external and effective immediately");

        f.g->release(m, hh, KILN_GATE_REMOVAL_REVERT);
        f.turn();
        check((f.game.rules_store.get_external(1).present_flags & KILN_RULES_FLY_ANYWHERE) == 0 &&
                  (f.game.rules_store.get_effective(1, f.game.rules_hooks).flags & KILN_RULES_FLY_ANYWHERE) == 0,
              "R2-6a: releasing Gate Pin clears get_external and reverts to default");
    }
    {
        // R2-6b: Reverse order: Creative on FIRST -> Gate Pin FlyAnywhere=true -> get_external reports it -> release leaves Creative intact.
        Fixture f;
        const KilnOwner m = f.mod("m");
        f.g->set_mapping(gp::field("rules.flyAnywhere"), KILN_REGISTRY_MAPPED, ks(""));
        KilnRulesPlayer managed = kiln_rules_store::kDefault;
        managed.flags = KILN_RULES_FLY_ANYWHERE;
        f.game.rules_store.set_managed(1, &managed, KILN_RULES_CLIENT_ALL, f.game.rules_hooks);
        f.game.sync_player_rules(1);

        const std::string fr = ref("rules.flyAnywhere");
        KilnGateHold hpin = hd(0, KilnGateKey{}, KILN_GATE_PIN, vb(true));
        hpin.ref = ks(fr);
        KilnHandle hh = 0;
        f.g->hold(m, &hpin, &hh, nullptr);
        f.turn();

        const KilnRulesExternal ext = f.game.rules_store.get_external(1);
        check((ext.present_flags & KILN_RULES_FLY_ANYWHERE) != 0 && (ext.flag_values & KILN_RULES_FLY_ANYWHERE) != 0,
              "R2-6b: Gate Pin armed while Creative already on registers in get_external");

        f.g->release(m, hh, KILN_GATE_REMOVAL_REVERT);
        f.turn();
        check((f.game.rules_store.get_external(1).present_flags & KILN_RULES_FLY_ANYWHERE) == 0 &&
                  (f.game.rules_store.get_effective(1, f.game.rules_hooks).flags & KILN_RULES_FLY_ANYWHERE) != 0,
              "R2-6b: releasing Gate Pin clears get_external while keeping Creative FlyAnywhere active");
    }
    {
        // R2-6c: Reverse order with ONCE: Creative on FIRST -> Gate ONCE FlyAnywhere=true -> get_external reports it, survives Creative off, reverts on mod revoke.
        Fixture f;
        const KilnOwner m = f.mod("m");
        f.g->set_mapping(gp::field("rules.flyAnywhere"), KILN_REGISTRY_MAPPED, ks(""));
        KilnRulesPlayer managed = kiln_rules_store::kDefault;
        managed.flags = KILN_RULES_FLY_ANYWHERE;
        f.game.rules_store.set_managed(1, &managed, KILN_RULES_CLIENT_ALL, f.game.rules_hooks);
        f.game.sync_player_rules(1);

        f.put(m, ref("rules.flyAnywhere"), vb(true));
        f.turn();
        const KilnRulesExternal ext = f.game.rules_store.get_external(1);
        check((ext.present_flags & KILN_RULES_FLY_ANYWHERE) != 0 && (ext.flag_values & KILN_RULES_FLY_ANYWHERE) != 0,
              "R2-6c: Gate ONCE written while Creative already on registers in get_external");

        f.game.rules_store.set_managed(1, nullptr, KILN_RULES_CLIENT_ALL, f.game.rules_hooks);
        f.game.sync_player_rules(1);
        check((f.game.rules_store.get_effective(1, f.game.rules_hooks).flags & KILN_RULES_FLY_ANYWHERE) != 0,
              "R2-6c: turning Creative off leaves Gate ONCE FlyAnywhere active");

        f.core.revoke(m);
        f.turn();
        f.turn();
        check((f.game.rules_store.get_external(1).present_flags & KILN_RULES_FLY_ANYWHERE) == 0 &&
                  (f.game.rules_store.get_effective(1, f.game.rules_hooks).flags & KILN_RULES_FLY_ANYWHERE) == 0,
              "R2-6c: revoking mod after Creative off reverts Gate ONCE to default");
    }
    {
        // R2-6d: Pin 0.5 replaced by Max 0.5 on buildCost must NOT keep hold_mask=0 or leak once_mask; managed 0.25 shines through.
        Fixture f;
        const KilnOwner m = f.mod("m");
        f.g->set_mapping(gp::field("rules.buildCost"), KILN_REGISTRY_MAPPED, ks(""));
        const std::string cr = ref("rules.buildCost");
        KilnGateHold hpin = hd(0, KilnGateKey{}, KILN_GATE_PIN, vf(0.5));
        hpin.ref = ks(cr);
        KilnHandle h1 = 0, h2 = 0;
        f.g->hold(m, &hpin, &h1, nullptr);
        f.turn();
        KilnGateHold hmax = hd(0, KilnGateKey{}, KILN_GATE_MAX, KilnContentValue{}, vf(0.5));
        hmax.ref = ks(cr);
        f.g->hold(m, &hmax, &h2, nullptr);
        f.turn();
        KilnRulesPlayer managed = kiln_rules_store::kDefault;
        managed.build_cost = 0.25f;
        f.game.rules_store.set_managed(1, &managed, KILN_RULES_CLIENT_ALL, f.game.rules_hooks);
        f.game.sync_player_rules(1);
        f.turn();
        check(f.game.rules_store.get_effective(1, f.game.rules_hooks).build_cost == 0.25f,
              "R2-6d: Pin 0.5 replaced by Max 0.5 still allows managed 0.25 to shine through");
    }
    {
        // R2-6e: Mod a ONCE true + Mod b Pin true while Creative on -> revoking a keeps b's Pin in get_external.
        Fixture f;
        const KilnOwner a = f.mod("a"), b = f.mod("b");
        f.g->set_mapping(gp::field("rules.flyAnywhere"), KILN_REGISTRY_MAPPED, ks(""));
        KilnRulesPlayer managed = kiln_rules_store::kDefault;
        managed.flags = KILN_RULES_FLY_ANYWHERE;
        f.game.rules_store.set_managed(1, &managed, KILN_RULES_CLIENT_ALL, f.game.rules_hooks);
        f.game.sync_player_rules(1);
        f.put(a, ref("rules.flyAnywhere"), vb(true));
        const std::string fr = ref("rules.flyAnywhere");
        KilnGateHold hpin = hd(0, KilnGateKey{}, KILN_GATE_PIN, vb(true));
        hpin.ref = ks(fr);
        KilnHandle hb = 0;
        f.g->hold(b, &hpin, &hb, nullptr);
        f.turn();
        f.core.revoke(a);
        f.turn();
        f.turn();
        const KilnRulesExternal ext = f.game.rules_store.get_external(1);
        check((ext.present_flags & KILN_RULES_FLY_ANYWHERE) != 0 && (ext.flag_values & KILN_RULES_FLY_ANYWHERE) != 0,
              "R2-6e: revoking ONCE mod while another mod holds Pin true under Creative keeps Pin in get_external");
        f.g->release(b, hb, KILN_GATE_REMOVAL_REVERT);
        f.turn();
        check((f.game.rules_store.get_external(1).present_flags & KILN_RULES_FLY_ANYWHERE) == 0 &&
                  (f.game.rules_store.get_effective(1, f.game.rules_hooks).flags & KILN_RULES_FLY_ANYWHERE) != 0,
              "R2-6e: releasing remaining Pin clears get_external while keeping Creative active");
    }
    {
        // R2-6f: Restored Pin hold while player away -> player joins with Creative already on -> check_cell syncs once without looping.
        Fixture f;
        const KilnOwner m = f.mod("m");
        f.g->set_mapping(gp::field("rules.flyAnywhere"), KILN_REGISTRY_MAPPED, ks(""));
        const Player saved_p = f.game.players[1];
        f.game.players.erase(1);
        kiln::gate::Record rec{};
        rec.world_kind = KILN_WORLD_SERVER;
        rec.field = gp::field("rules.flyAnywhere");
        rec.registry = "playerState";
        rec.field_name = "rules.flyAnywhere";
        rec.mod = "m";
        rec.hold = true;
        rec.hold_kind = KILN_GATE_PIN;
        rec.lo = vb(true);
        rec.hi = vb(true);
        rec.base = vb(false);
        rec.last = vb(true);
        rec.key = KilnGateKey{sizeof(KilnGateKey), KILN_GATE_KEY_CHARACTER, saved_p.a, saved_p.b};
        std::string why;
        check(f.g->restore(rec, &why) == KILN_OK, "R2-6f: restore Pin hold while away (" + why + ")");
        f.turn();

        // Player joins with Creative already on before the first check_cell runs.
        f.game.players[1] = saved_p;
        KilnRulesPlayer managed = kiln_rules_store::kDefault;
        managed.flags = KILN_RULES_FLY_ANYWHERE;
        f.game.rules_store.set_managed(1, &managed, KILN_RULES_CLIENT_ALL, f.game.rules_hooks);
        f.game.sync_player_rules(1);
        f.turn();
        const KilnRulesExternal ext = f.game.rules_store.get_external(1);
        check((ext.present_flags & KILN_RULES_FLY_ANYWHERE) != 0 && (ext.flag_values & KILN_RULES_FLY_ANYWHERE) != 0,
              "R2-6f: restored Pin syncs into get_external when player joins under Creative");
        const int sets_after_sync = f.game.rules_sets;
        for (int s = 0; s < 5; ++s) f.turn();
        check(f.game.rules_sets == sets_after_sync,
              "R2-6f: subsequent idle turns perform 0 redundant rules_sets writes (got " +
                  std::to_string(f.game.rules_sets - sets_after_sync) + ")");
        (void)m;
    }
}

void test_review3_rules_regressions() {
    // R3-1: Releasing a LIVE_REVERT Gate hold while the player is away must clear the character's Gate layer on rejoin
    // (both with Creative on before leaving and without Creative), leaving present_mask/hold_mask/once_mask all zero.
    {
        Fixture f;
        const KilnOwner m = f.mod("m");
        f.g->set_mapping(gp::field("rules.flyAnywhere"), KILN_REGISTRY_MAPPED, ks(""));
        const std::string fr = ref("rules.flyAnywhere");
        KilnRulesPlayer managed = kiln_rules_store::kDefault;
        managed.flags = KILN_RULES_FLY_ANYWHERE;
        f.game.rules_store.set_managed(1, &managed, KILN_RULES_CLIENT_ALL, f.game.rules_hooks);
        f.game.sync_player_rules(1);

        KilnGateHold hpin = hd(0, KilnGateKey{}, KILN_GATE_PIN, vb(true));
        hpin.ref = ks(fr);
        KilnHandle hh = 0;
        f.g->hold(m, &hpin, &hh, nullptr);
        f.turn();
        check((f.game.rules_store.get_gate_layer(1).present_mask & (1u << KILN_RULES_FIELD_FLY_ANYWHERE)) != 0,
              "R3-1: Gate Pin active alongside Creative before leave");

        // Player leaves (Creative ends on leave; character goes away).
        const Player saved_p = f.game.players[1];
        f.game.players.erase(1);
        gp::sync_rules();
        f.game.rules_store.clear_entity_session(1, KILN_RULES_CLEAR_ALL, f.game.rules_hooks, 0);
        f.turn();

        // Mod explicitly releases the hold while the player is away.
        check(f.g->release(m, hh, KILN_GATE_REMOVAL_REVERT) == KILN_OK, "R3-1: release while player away succeeds");
        f.turn();

        // Player rejoins later (without Creative): wait_away reverts and wipes the character's Gate layer.
        f.game.players[1] = saved_p;
        f.game.players[1].handle = 200;
        f.game.players[1].stamp = kiln::entitystamp::player(200, 100);
        gp::sync_rules();
        for (int i = 0; i < 35; ++i) f.turn();
        const KilnRulesGateLayer gl = f.game.rules_store.get_gate_layer(1);
        check(gl.present_mask == 0 && gl.hold_mask == 0 &&
                  (f.game.rules_store.get_effective(1, f.game.rules_hooks).flags & KILN_RULES_FLY_ANYWHERE) == 0,
              "R3-1: releasing Gate Pin while player away clears present_mask and rule on rejoin");
    }

    // R3-2: Mod A Pin 0.5 + Mod B Max 0.8 on buildCost -> Creative sets 0.0 -> releasing Pin 0.5 must uncover
    // live below (0.0), not clamp stale unheld (1.0) to 0.8 and override Creative. Also check away-release variant.
    {
        Fixture f;
        const KilnOwner a = f.mod("a"), b = f.mod("b");
        f.g->set_mapping(gp::field("rules.buildCost"), KILN_REGISTRY_MAPPED, ks(""));
        const std::string cr = ref("rules.buildCost");
        KilnGateHold hpin = hd(0, KilnGateKey{}, KILN_GATE_PIN, vf(0.5));
        hpin.ref = ks(cr);
        KilnGateHold hmax = hd(0, KilnGateKey{}, KILN_GATE_MAX, KilnContentValue{}, vf(0.8));
        hmax.ref = ks(cr);
        KilnHandle ha = 0, hb = 0;
        f.g->hold(a, &hpin, &ha, nullptr);
        f.g->hold(b, &hmax, &hb, nullptr);
        f.turn();
        check(f.game.rules_store.get_effective(1, f.game.rules_hooks).build_cost == 0.5f, "R3-2: Pin 0.5 applies");

        KilnRulesPlayer creative = kiln_rules_store::kDefault;
        creative.build_cost = 0.0f;
        f.game.rules_store.set_managed(1, &creative, KILN_RULES_CLIENT_ALL, f.game.rules_hooks);
        f.game.sync_player_rules(1);
        f.turn();
        check(f.game.rules_store.get_effective(1, f.game.rules_hooks).build_cost == 0.5f,
              "R3-2: Pin 0.5 still wins over Creative 0.0 while active");

        f.g->release(a, ha, KILN_GATE_REMOVAL_REVERT);
        f.turn();
        const KilnRulesGateLayer gl1 = f.game.rules_store.get_gate_layer(1);
        check(f.game.rules_store.get_effective(1, f.game.rules_hooks).build_cost == 0.0f && gl1.present_mask == 0 &&
                  gl1.hold_mask == 0,
              "R3-2: releasing Pin 0.5 with Max 0.8 remaining lets Creative 0.0 shine through (got " +
                  std::to_string(f.game.rules_store.get_effective(1, f.game.rules_hooks).build_cost) + ")");

        // Turning Creative off makes Mod B's Max 0.8 cap the default 1.0 to 0.8; releasing Mod B returns to 1.0 cleanly.
        f.game.rules_store.set_managed(1, nullptr, KILN_RULES_CLIENT_ALL, f.game.rules_hooks);
        f.game.sync_player_rules(1);
        f.turn();
        check(f.game.rules_store.get_effective(1, f.game.rules_hooks).build_cost == 0.8f,
              "R3-2: Creative off lets remaining Max 0.8 apply");
        f.g->release(b, hb, KILN_GATE_REMOVAL_REVERT);
        f.turn();
        const KilnRulesGateLayer gl2 = f.game.rules_store.get_gate_layer(1);
        check(f.game.rules_store.get_effective(1, f.game.rules_hooks).build_cost == 1.0f && gl2.present_mask == 0 &&
                  gl2.hold_mask == 0,
              "R3-2: releasing Max 0.8 leaves buildCost 1.0 and all masks zero");
    }
    {
        // Away-release variant: Pin 0.5 + Max 0.8, player leaves, Mod A releases Pin 0.5 while away, player rejoins
        // with Creative 0.0 -> Max 0.8 must not raise 0.0 to 0.8.
        Fixture f;
        const KilnOwner a = f.mod("a"), b = f.mod("b");
        f.g->set_mapping(gp::field("rules.buildCost"), KILN_REGISTRY_MAPPED, ks(""));
        const std::string cr = ref("rules.buildCost");
        KilnGateHold hpin = hd(0, KilnGateKey{}, KILN_GATE_PIN, vf(0.5));
        hpin.ref = ks(cr);
        KilnGateHold hmax = hd(0, KilnGateKey{}, KILN_GATE_MAX, KilnContentValue{}, vf(0.8));
        hmax.ref = ks(cr);
        KilnHandle ha = 0, hb = 0;
        f.g->hold(a, &hpin, &ha, nullptr);
        f.g->hold(b, &hmax, &hb, nullptr);
        f.turn();

        const Player saved_p = f.game.players[1];
        f.game.players.erase(1);
        gp::sync_rules();
        f.game.rules_store.clear_entity_session(1, KILN_RULES_CLEAR_ALL, f.game.rules_hooks, 0);
        f.turn();

        f.g->release(a, ha, KILN_GATE_REMOVAL_REVERT);
        f.turn();

        f.game.players[1] = saved_p;
        f.game.players[1].handle = 200;
        f.game.players[1].stamp = kiln::entitystamp::player(200, 100);
        gp::sync_rules();
        KilnRulesPlayer creative = kiln_rules_store::kDefault;
        creative.build_cost = 0.0f;
        f.game.rules_store.set_managed(1, &creative, KILN_RULES_CLIENT_ALL, f.game.rules_hooks);
        f.game.sync_player_rules(1);
        f.turn();
        check(f.game.rules_store.get_effective(1, f.game.rules_hooks).build_cost == 0.0f &&
                  f.game.rules_store.get_gate_layer(1).present_mask == 0,
              "R3-2b: away-release of Pin 0.5 leaving Max 0.8 lets Creative 0.0 shine through on rejoin (got " +
                  std::to_string(f.game.rules_store.get_effective(1, f.game.rules_hooks).build_cost) + ")");
        f.g->release(b, hb, KILN_GATE_REMOVAL_REVERT);
        f.turn();
    }

    // R3-3: Same-step handle change on the same entity when session stamp is unchanged (e.g. stamp == 0) must still
    // update ent.gate.owner_handle so clear_entity_session(KEEP_GATE, new_handle) keeps the player's own Gate rules.
    {
        Fixture f;
        const KilnOwner m = f.mod("m");
        f.g->set_mapping(gp::field("rules.flyAnywhere"), KILN_REGISTRY_MAPPED, ks(""));
        f.game.players[1].stamp = 0;
        f.game.players[1].handle = 100;
        f.put(m, ref("rules.flyAnywhere"), vb(true));
        f.turn();
        check(f.game.rules_store.get_gate_layer(1).owner_handle == 100u, "R3-3: initial owner_handle tagged as 100");

        // Same character reconnects on entity 1 with handle 200 (no stamp change).
        f.game.players[1].handle = 200;
        gp::sync_rules();
        f.game.rules_store.clear_entity_session(1, KILN_RULES_CLEAR_KEEP_GATE, f.game.rules_hooks, 200);
        gp::sync_rules();
        check((f.game.rules_store.get_effective(1, f.game.rules_hooks).flags & KILN_RULES_FLY_ANYWHERE) != 0 &&
                  f.game.rules_store.get_gate_layer(1).owner_handle == 200u,
              "R3-3: same-step handle change updates owner_handle and keeps player's Gate rules across KEEP_GATE");

        // Body change to entity 2 (same handle 200) moves Gate rules onto entity 2 and clears entity 1.
        Player moved = f.game.players[1];
        f.game.players.erase(1);
        f.game.players[2] = moved;
        gp::sync_rules();
        f.game.rules_store.clear_entity_session(1, KILN_RULES_CLEAR_ALL, f.game.rules_hooks, 0);
        check((f.game.rules_store.get_effective(1, f.game.rules_hooks).flags & KILN_RULES_FLY_ANYWHERE) == 0 &&
                  (f.game.rules_store.get_effective(2, f.game.rules_hooks).flags & KILN_RULES_FLY_ANYWHERE) != 0 &&
                  f.game.rules_store.get_gate_layer(2).owner_handle == 200u,
              "R3-3: body change moves Gate rules to new entity and clears old entity");
    }

    // R3-4: Removing an absent mod's saved record via remove_absent must not wipe another mod's active Gate Pin hold.
    {
        Fixture f;
        const KilnOwner b = f.mod("b");
        f.g->set_mapping(gp::field("rules.flyAnywhere"), KILN_REGISTRY_MAPPED, ks(""));
        const std::string fr = ref("rules.flyAnywhere");
        KilnGateHold hpin = hd(0, KilnGateKey{}, KILN_GATE_PIN, vb(true));
        hpin.ref = ks(fr);
        KilnHandle hb = 0;
        f.g->hold(b, &hpin, &hb, nullptr);
        f.turn();

        KilnRulesPlayer creative = kiln_rules_store::kDefault;
        creative.flags = KILN_RULES_FLY_ANYWHERE;
        f.game.rules_store.set_managed(1, &creative, KILN_RULES_CLIENT_ALL, f.game.rules_hooks);
        f.game.sync_player_rules(1);
        f.turn();

        // 1) Absent mod A had a saved Hold Pin true -> remove_absent must not wipe Mod B's active Gate Pin.
        kiln::gate::Record abs_hold{};
        abs_hold.world_kind = KILN_WORLD_SERVER;
        abs_hold.field = gp::field("rules.flyAnywhere");
        abs_hold.registry = "playerState";
        abs_hold.field_name = "rules.flyAnywhere";
        abs_hold.mod = "absent-hold-mod";
        abs_hold.hold = true;
        abs_hold.hold_kind = KILN_GATE_PIN;
        abs_hold.lo = abs_hold.hi = vb(true);
        abs_hold.base = vb(false);
        abs_hold.last = vb(true);
        abs_hold.key = KilnGateKey{sizeof(KilnGateKey), KILN_GATE_KEY_CHARACTER, f.game.players[1].a, f.game.players[1].b};
        f.g->remove_absent(abs_hold);
        f.turn();

        const KilnRulesExternal ext1 = f.game.rules_store.get_external(1);
        check((ext1.present_flags & KILN_RULES_FLY_ANYWHERE) != 0 && (ext1.flag_values & KILN_RULES_FLY_ANYWHERE) != 0,
              "R3-4a: remove_absent for uninstalled mod hold leaves Mod B's active Gate Pin intact in get_external");

        // 2) Absent mod A2 had a saved ONCE true (c.unheld is false != last true) -> remove_absent must not wipe Mod B.
        kiln::gate::Record abs_once = abs_hold;
        abs_once.mod = "absent-once-mod";
        abs_once.hold = false;
        f.g->remove_absent(abs_once);
        f.turn();

        const KilnRulesExternal ext2 = f.game.rules_store.get_external(1);
        check((ext2.present_flags & KILN_RULES_FLY_ANYWHERE) != 0 && (ext2.flag_values & KILN_RULES_FLY_ANYWHERE) != 0,
              "R3-4b: remove_absent for uninstalled mod ONCE leaves Mod B's active Gate Pin intact in get_external");

        f.game.rules_store.set_managed(1, nullptr, KILN_RULES_CLIENT_ALL, f.game.rules_hooks);
        f.game.sync_player_rules(1);
        check((f.game.rules_store.get_effective(1, f.game.rules_hooks).flags & KILN_RULES_FLY_ANYWHERE) != 0,
              "R3-4: Mod B's active Gate Pin stays effective synchronously when Creative turns off");

        f.g->release(b, hb, KILN_GATE_REMOVAL_REVERT);
        f.turn();
        const KilnRulesGateLayer gl = f.game.rules_store.get_gate_layer(1);
        check(gl.present_mask == 0 && gl.hold_mask == 0 &&
                  (f.game.rules_store.get_effective(1, f.game.rules_hooks).flags & KILN_RULES_FLY_ANYWHERE) == 0,
              "R3-4: releasing Mod B clears all masks and returns to default");
    }

    // R3-5: A concurrent external_revision bump during sync_char_rules (e.g. mod thread calling set_by while
    // live_chars runs) must NOT be swallowed by overwriting last_rules_ext_rev with a post-sync read.
    {
        Fixture f;
        const KilnOwner m = f.mod("m");
        f.g->set_mapping(gp::field("rules.buildCost"), KILN_REGISTRY_MAPPED, ks(""));
        const std::string cr = ref("rules.buildCost");
        KilnGateHold hmax = hd(0, KilnGateKey{}, KILN_GATE_MAX, KilnContentValue{}, vf(0.8));
        hmax.ref = ks(cr);
        KilnHandle hh = 0;
        f.g->hold(m, &hmax, &hh, nullptr);
        f.turn();
        gp::sync_rules();  // settles last_rules_ext_rev

        bool injected = false;
        f.game.on_live_chars = [&]() {
            if (injected) return;
            injected = true;
            // Simulates a mod thread calling set_native between rev read at start of sync_char_rules and its return.
            KilnRulesPlayer nat = kiln_rules_store::kDefault;
            nat.build_cost = 0.25f;
            f.game.rules_store.set_native(99, 1, &nat, f.game.rules_hooks, nullptr, nullptr);
        };
        gp::sync_rules();
        f.game.on_live_chars = nullptr;

        // Next sync_rules must notice the bumped revision and call rules_get_gate_layer to mirror the invalidated hold.
        const int before_calls = f.game.rules_get_layer_calls;
        gp::sync_rules();
        check(f.game.rules_get_layer_calls > before_calls,
              "R3-5: concurrent external_revision bump during sync_char_rules is caught on next sync (delta=" +
                  std::to_string(f.game.rules_get_layer_calls - before_calls) + ")");
    }

    // R3-6: Policy deny -> allow while Creative stays on must re-sync a constant Gate Pin into get_external once.
    {
        Fixture f;
        const KilnOwner m = f.mod("m");
        f.g->set_mapping(gp::field("rules.flyAnywhere"), KILN_REGISTRY_MAPPED, ks(""));
        KilnRulesPlayer creative = kiln_rules_store::kDefault;
        creative.flags = KILN_RULES_FLY_ANYWHERE;
        f.game.rules_store.set_managed(1, &creative, KILN_RULES_CLIENT_ALL, f.game.rules_hooks);
        f.game.sync_player_rules(1);

        const std::string fr = ref("rules.flyAnywhere");
        KilnGateHold hpin = hd(0, KilnGateKey{}, KILN_GATE_PIN, vb(true));
        hpin.ref = ks(fr);
        KilnHandle hh = 0;
        f.g->hold(m, &hpin, &hh, nullptr);
        f.turn();
        check((f.game.rules_store.get_external(1).present_flags & KILN_RULES_FLY_ANYWHERE) != 0,
              "R3-6: Pin present before policy deny");

        KilnRulesPolicyNative deny = kiln_rules_store::default_policy();
        deny.allow_flags &= ~KILN_RULES_FLY_ANYWHERE;
        f.game.rules_store.set_policy(&deny, f.game.rules_hooks);
        f.game.sync_player_rules(1);
        gp::sync_rules();
        f.turn();
        check((f.game.rules_store.get_external(1).present_flags & KILN_RULES_FLY_ANYWHERE) == 0,
              "R3-6: policy deny clears Pin from get_external");

        KilnRulesPolicyNative allow = kiln_rules_store::default_policy();
        f.game.rules_store.set_policy(&allow, f.game.rules_hooks);
        f.game.sync_player_rules(1);
        gp::sync_rules();
        f.turn();
        check((f.game.rules_store.get_external(1).present_flags & KILN_RULES_FLY_ANYWHERE) != 0 &&
                  (f.game.rules_store.get_external(1).flag_values & KILN_RULES_FLY_ANYWHERE) != 0,
              "R3-6: policy re-allow re-syncs constant Gate Pin into get_external while Creative stays on");

        const int sets_after = f.game.rules_sets;
        for (int i = 0; i < 5; ++i) f.turn();
        check(f.game.rules_sets == sets_after,
              "R3-6: 5 idle turns after policy re-allow do 0 redundant writes (delta=" +
                  std::to_string(f.game.rules_sets - sets_after) + ")");
    }

    // R3-7: char_matches_player rejects non-simulated live records when player_handle == 0 (matching PlayerCharacter.cs),
    // while accepting simulated entries and exact live handle matches (including hosted world slot 0).
    {
        uint8_t id[16]{};
        id[0] = 1;
        uint8_t zero[16]{};
        constexpr uint32_t kLive = 0x01u, kSim = 0x02u;
        check(gp::char_matches_player(kLive, 0x40u, id, 0x40u),
              "R3-7: live hosted/dedicated player with matching handle matches");
        check(!gp::char_matches_player(kLive, 0x40u, id, 0x80u),
              "R3-7: live player with mismatched handle does not match stale slot");
        check(!gp::char_matches_player(kLive, 0x40u, id, 0u),
              "R3-7: log-only player (handle 0) must not adopt non-simulated live character record");
        check(!gp::char_matches_player(kLive, 0u, id, 0u),
              "R3-7: handle 0 live entry without simulated flag does not match");
        check(gp::char_matches_player(kLive | kSim, 0u, id, 0u) && gp::char_matches_player(kLive | kSim, 0u, id, 0x40u),
              "R3-7: simulated character matches regardless of player handle");
        check(!gp::char_matches_player(kLive | kSim, 0x40u, zero, 0x40u),
              "R3-7: all-zero character id never matches");
    }
}

// Replays the exact server-trial sequence (all23 -> policy -> policy_deny_live -> coexist -> wire_on/wire_off),
// asserting effective values and (present, hold, once) masks after every step, then the same order across relog,
// mod unload, and world save + load.
void test_trial_coexist_regressions() {
    namespace es = kiln::entitystamp;

    auto assert_masks = [](Fixture& f, KilnEntity ent, uint32_t sf, bool wp, bool wh, bool wo, const std::string& msg) {
        const uint32_t bit = 1u << sf;
        const KilnRulesGateLayer gl = f.game.rules_store.get_gate_layer(ent);
        const auto pit = f.game.players.find(ent);
        const uint32_t om = pit != f.game.players.end() ? gp::rules_once_mask(pit->second.a, pit->second.b) : 0u;
        const bool p = (gl.present_mask & bit) != 0;
        const bool h = (gl.hold_mask & bit) != 0;
        const bool o = (om & bit) != 0;
        check(p == wp && h == wh && o == wo,
              msg + " [present=" + std::to_string(p) + "/" + std::to_string(wp) +
                  " hold=" + std::to_string(h) + "/" + std::to_string(wh) +
                  " once=" + std::to_string(o) + "/" + std::to_string(wo) + "]");
    };

    auto map_trial_fields = [](Fixture& f) {
        for (const char* name : {"rules.flyAnywhere", "rules.buildOutsideBases", "rules.ignoreEnemies",
                                 "rules.shroudFreeze", "rules.buildCost"})
            f.g->set_mapping(gp::field(name), KILN_REGISTRY_MAPPED, ks(""));
    };

    auto hold_pin_bool = [](Fixture& f, KilnOwner m, const char* name, bool v) {
        const std::string r = ref(name);
        KilnGateHold h = hd(0, KilnGateKey{}, KILN_GATE_PIN, vb(v));
        h.ref = ks(r);
        KilnHandle hh = 0;
        uint64_t t = 0;
        check(f.g->hold(m, &h, &hh, &t) == KILN_OK && hh, std::string(name) + ": pin hold queued");
        f.turn();
        return hh;
    };

    auto hold_float = [](Fixture& f, KilnOwner m, const char* name, uint32_t kind, double lo, double hi) {
        const std::string r = ref(name);
        KilnGateHold h = hd(0, KilnGateKey{}, kind, vf(lo), vf(hi));
        h.ref = ks(r);
        KilnHandle hh = 0;
        uint64_t t = 0;
        check(f.g->hold(m, &h, &hh, &t) == KILN_OK && hh, std::string(name) + ": float hold queued");
        f.turn();
        return hh;
    };

    // 1. Exact probe order on one player: all23 (bool + buildCost) -> Write(default) beneath hold ->
    //    policy (clamped 0.1 + Write 1.0) -> policy_deny_live -> full coexist (incl. r1.Update beneath Max,
    //    Creative on/off with Gate Pin) -> wire_on/wire_off.
    {
        Fixture f;
        const KilnOwner m = f.mod("gate-rules");
        map_trial_fields(f);
        auto eff = [&]() { return f.game.rules_store.get_effective(1, f.game.rules_hooks); };

        // all23 bool step for flyAnywhere, buildOutsideBases, ignoreEnemies, shroudFreeze:
        // Write true -> Write false -> Hold Pin true -> Release(Revert).
        const std::pair<const char*, std::pair<uint32_t, uint32_t>> bools[] = {
            {"rules.flyAnywhere", {KILN_RULES_FIELD_FLY_ANYWHERE, KILN_RULES_FLY_ANYWHERE}},
            {"rules.buildOutsideBases", {KILN_RULES_FIELD_BUILD_OUTSIDE_BASES, KILN_RULES_BUILD_OUTSIDE_BASES}},
            {"rules.ignoreEnemies", {KILN_RULES_FIELD_IGNORE_ENEMIES, KILN_RULES_IGNORE_ENEMIES}},
            {"rules.shroudFreeze", {KILN_RULES_FIELD_SHROUD_FREEZE, KILN_RULES_SHROUD_FREEZE}},
        };
        for (const auto& [name, fb] : bools) {
            const uint32_t sf = fb.first, bit = fb.second;
            assert_masks(f, 1, sf, false, false, false, std::string("T1 all23 start ") + name);
            f.put(m, ref(name), vb(true));
            f.turn();
            check((eff().flags & bit) != 0 && f.json_of(ref(name)) == "true", std::string("T1 all23 Write true ") + name);
            assert_masks(f, 1, sf, true, false, true, std::string("T1 all23 Write true masks ") + name);

            f.put(m, ref(name), vb(false));
            f.turn();
            check((eff().flags & bit) == 0 && f.json_of(ref(name)) == "false", std::string("T1 all23 Write false ") + name);
            assert_masks(f, 1, sf, false, false, false, std::string("T1 all23 Write false clears masks ") + name);

            const KilnHandle hp = hold_pin_bool(f, m, name, true);
            check((eff().flags & bit) != 0 && f.json_of(ref(name)) == "true", std::string("T1 all23 Pin true ") + name);
            assert_masks(f, 1, sf, true, false, false, std::string("T1 all23 Pin true masks ") + name);

            f.g->release(m, hp, KILN_GATE_REMOVAL_REVERT);
            f.turn();
            check((eff().flags & bit) == 0 && f.json_of(ref(name)) == "false", std::string("T1 all23 Release ") + name);
            assert_masks(f, 1, sf, false, false, false, std::string("T1 all23 Release leaves zero masks ") + name);
        }

        // all23 buildCost step: Write 0.4 -> Hold Min 2.5 -> Write 0.75 beneath -> Release(Revert) -> Write 1.0.
        assert_masks(f, 1, KILN_RULES_FIELD_BUILD_COST, false, false, false, "T1 all23 buildCost start");
        f.put(m, ref("rules.buildCost"), vf(0.4));
        f.turn();
        check(eff().build_cost == 0.4f, "T1 all23 buildCost Write 0.4");
        assert_masks(f, 1, KILN_RULES_FIELD_BUILD_COST, true, false, true, "T1 all23 buildCost Write 0.4 masks");

        const KilnHandle hmin = hold_float(f, m, "rules.buildCost", KILN_GATE_MIN, 2.5, 2.5);
        check(eff().build_cost == 2.5f, "T1 all23 buildCost Min 2.5");
        assert_masks(f, 1, KILN_RULES_FIELD_BUILD_COST, true, false, true, "T1 all23 buildCost Min 2.5 over ONCE masks");

        const uint64_t tw75 = f.put(m, ref("rules.buildCost"), vf(0.75));
        f.turn();
        check(f.out(tw75).outcome == KILN_GATE_CLAMPED && eff().build_cost == 2.5f, "T1 all23 buildCost Write 0.75 clamped beneath Min 2.5");
        assert_masks(f, 1, KILN_RULES_FIELD_BUILD_COST, true, false, true, "T1 all23 buildCost Write 0.75 beneath masks");

        f.g->release(m, hmin, KILN_GATE_REMOVAL_REVERT);
        f.turn();
        check(eff().build_cost == 0.75f && f.json_of(ref("rules.buildCost")) == "0.75", "T1 all23 buildCost Release restores 0.75");
        assert_masks(f, 1, KILN_RULES_FIELD_BUILD_COST, true, false, true, "T1 all23 buildCost Release 0.75 masks");

        f.put(m, ref("rules.buildCost"), vf(1.0));
        f.turn();
        check(eff().build_cost == 1.0f, "T1 all23 buildCost Write 1.0");
        assert_masks(f, 1, KILN_RULES_FIELD_BUILD_COST, false, false, false, "T1 all23 buildCost Write 1.0 clears masks");

        // Extra default-beneath-hold check: Write 0.4 -> Hold Min 2.5 -> Write 1.0 beneath -> Release(Revert) clears layer.
        f.put(m, ref("rules.buildCost"), vf(0.4));
        f.turn();
        const KilnHandle hmin_def = hold_float(f, m, "rules.buildCost", KILN_GATE_MIN, 2.5, 2.5);
        f.put(m, ref("rules.buildCost"), vf(1.0));
        f.turn();
        f.g->release(m, hmin_def, KILN_GATE_REMOVAL_REVERT);
        f.turn();
        check(eff().build_cost == 1.0f, "T1 default-beneath-hold restores 1.0");
        assert_masks(f, 1, KILN_RULES_FIELD_BUILD_COST, false, false, false, "T1 default-beneath-hold clears masks");

        // policy step: minBuildCost 0.4 clamps Write 0.1 -> 0.4, then Write 1.0 clears layer.
        KilnRulesPolicyNative pol = kiln_rules_store::default_policy();
        pol.min_build_cost = 0.4f;
        f.game.rules_store.set_policy(&pol, f.game.rules_hooks);
        const uint64_t tw01 = f.put(m, ref("rules.buildCost"), vf(0.1));
        f.turn();
        check(f.out(tw01).outcome == KILN_GATE_CLAMPED && eff().build_cost == 0.4f, "T1 policy Write 0.1 clamped to 0.4");
        assert_masks(f, 1, KILN_RULES_FIELD_BUILD_COST, true, false, true, "T1 policy Write 0.1 masks");
        f.put(m, ref("rules.buildCost"), vf(1.0));
        f.turn();
        check(eff().build_cost == 1.0f, "T1 policy Write 1.0");
        assert_masks(f, 1, KILN_RULES_FIELD_BUILD_COST, false, false, false, "T1 policy Write 1.0 clears masks");
        pol = kiln_rules_store::default_policy();
        f.game.rules_store.set_policy(&pol, f.game.rules_hooks);

        // policy_deny_live on shroudFreeze: Write true -> policy deny -> policy re-allow.
        f.put(m, ref("rules.shroudFreeze"), vb(true));
        f.turn();
        assert_masks(f, 1, KILN_RULES_FIELD_SHROUD_FREEZE, true, false, true, "T1 policy_deny_live Write true");
        pol.allow_flags &= ~KILN_RULES_SHROUD_FREEZE;
        f.game.rules_store.set_policy(&pol, f.game.rules_hooks);
        gp::sync_rules();
        check((eff().flags & KILN_RULES_SHROUD_FREEZE) == 0, "T1 policy_deny_live denied");
        assert_masks(f, 1, KILN_RULES_FIELD_SHROUD_FREEZE, false, false, false, "T1 policy_deny_live cleared masks");
        pol.allow_flags |= KILN_RULES_SHROUD_FREEZE;
        f.game.rules_store.set_policy(&pol, f.game.rules_hooks);
        gp::sync_rules();
        check((eff().flags & KILN_RULES_SHROUD_FREEZE) == 0, "T1 policy_deny_live stays false after re-allow");

        // coexist step 1: Rules.Apply(creative preset) shines through ALL bools and buildCost=0.0.
        KilnRulesPlayer creative = kiln_rules_store::kDefault;
        creative.flags = KILN_RULES_FLY_ANYWHERE | KILN_RULES_BUILD_OUTSIDE_BASES | KILN_RULES_IGNORE_ENEMIES | KILN_RULES_SHROUD_FREEZE;
        creative.build_cost = 0.0f;
        f.game.rules_store.set_managed(1, &creative, KILN_RULES_CLIENT_ALL, f.game.rules_hooks);
        f.game.sync_player_rules(1);
        f.turn();
        check((eff().flags & creative.flags) == creative.flags && eff().build_cost == 0.0f,
              "T1 coexist: creative preset shines through after all23/policy/policy_deny_live");
        for (const auto& [name, fb] : bools)
            assert_masks(f, 1, fb.first, false, false, false, std::string("T1 coexist creative masks ") + name);
        assert_masks(f, 1, KILN_RULES_FIELD_BUILD_COST, false, false, false, "T1 coexist creative buildCost masks");

        // coexist step 2: Gate Pin buildCost=0.5 over Creative 0.0, release -> uncovers 0.0 WITHOUT writing 0.0 into Gate layer.
        const KilnHandle gPin = hold_float(f, m, "rules.buildCost", KILN_GATE_PIN, 0.5, 0.5);
        check(eff().build_cost == 0.5f && f.json_of(ref("rules.buildCost")) == "0.5", "T1 coexist: Gate Pin 0.5 over creative 0.0");
        assert_masks(f, 1, KILN_RULES_FIELD_BUILD_COST, true, false, false, "T1 coexist: Gate Pin 0.5 masks");
        f.g->release(m, gPin, KILN_GATE_REMOVAL_REVERT);
        f.turn();
        check(eff().build_cost == 0.0f && f.json_of(ref("rules.buildCost")) == "0", "T1 coexist: Pin release restores creative 0.0");
        assert_masks(f, 1, KILN_RULES_FIELD_BUILD_COST, false, false, false, "T1 coexist: Pin release clears Gate layer (never writes 0.0)");

        // Also Gate Pin over Creative on shroudFreeze (after policy_deny_live) and flyAnywhere (matching true):
        const KilnHandle gShroudPin = hold_pin_bool(f, m, "rules.shroudFreeze", false);
        check((eff().flags & KILN_RULES_SHROUD_FREEZE) == 0, "T1 coexist: shroudFreeze Pin false over creative");
        assert_masks(f, 1, KILN_RULES_FIELD_SHROUD_FREEZE, true, false, false, "T1 coexist: shroudFreeze Pin false masks");
        f.g->release(m, gShroudPin, KILN_GATE_REMOVAL_REVERT);
        f.turn();
        check((eff().flags & KILN_RULES_SHROUD_FREEZE) != 0, "T1 coexist: shroudFreeze Pin release uncovers creative true");
        assert_masks(f, 1, KILN_RULES_FIELD_SHROUD_FREEZE, false, false, false, "T1 coexist: shroudFreeze Pin release clears masks");

        const KilnHandle gFlyPin = hold_pin_bool(f, m, "rules.flyAnywhere", true);
        assert_masks(f, 1, KILN_RULES_FIELD_FLY_ANYWHERE, true, false, false, "T1 coexist: flyAnywhere Pin true over creative masks");
        f.g->release(m, gFlyPin, KILN_GATE_REMOVAL_REVERT);
        f.turn();
        check((eff().flags & KILN_RULES_FLY_ANYWHERE) != 0, "T1 coexist: flyAnywhere Pin release keeps creative true");
        assert_masks(f, 1, KILN_RULES_FIELD_FLY_ANYWHERE, false, false, false, "T1 coexist: flyAnywhere Pin release clears masks");

        // coexist step 3: dispose Creative -> returns cleanly to defaults.
        f.game.rules_store.set_managed(1, nullptr, KILN_RULES_CLIENT_ALL, f.game.rules_hooks);
        f.game.sync_player_rules(1);
        f.turn();
        check(kiln_rules_store::is_default(eff()), "T1 coexist: disposing creative returns to clean defaults (not stuck at 0.0)");
        assert_masks(f, 1, KILN_RULES_FIELD_BUILD_COST, false, false, false, "T1 coexist: post-creative buildCost masks");
        assert_masks(f, 1, KILN_RULES_FIELD_FLY_ANYWHERE, false, false, false, "T1 coexist: post-creative flyAnywhere masks");
        assert_masks(f, 1, KILN_RULES_FIELD_SHROUD_FREEZE, false, false, false, "T1 coexist: post-creative shroudFreeze masks");

        // coexist step 4: Rules.Apply(0.8, ignoreEnemies) + Gate Max 0.5 + Gate Pin buildOutsideBases=true.
        KilnRulesPlayer r1 = kiln_rules_store::kDefault;
        r1.flags = KILN_RULES_IGNORE_ENEMIES;
        r1.build_cost = 0.8f;
        f.game.rules_store.set_managed(1, &r1, KILN_RULES_CLIENT_ALL, f.game.rules_hooks);
        f.game.sync_player_rules(1);
        const KilnHandle gMax = hold_float(f, m, "rules.buildCost", KILN_GATE_MAX, 0.0, 0.5);
        const KilnHandle gOut = hold_pin_bool(f, m, "rules.buildOutsideBases", true);
        check((eff().flags & KILN_RULES_IGNORE_ENEMIES) && (eff().flags & KILN_RULES_BUILD_OUTSIDE_BASES) &&
                  eff().build_cost == 0.5f,
              "T1 coexist: r1(0.8, enemies) + Gate(Max 0.5, outside)");
        assert_masks(f, 1, KILN_RULES_FIELD_BUILD_COST, true, true, false, "T1 coexist: Max 0.5 masks");
        assert_masks(f, 1, KILN_RULES_FIELD_BUILD_OUTSIDE_BASES, true, false, false, "T1 coexist: Pin outside masks");

        // coexist step 5: r1.Update(0.65) beneath Max 0.5 -> still 0.5; release Max 0.5 -> uncovers 0.65.
        r1.build_cost = 0.65f;
        f.game.rules_store.set_managed(1, &r1, KILN_RULES_CLIENT_ALL, f.game.rules_hooks);
        f.game.sync_player_rules(1);
        f.turn();
        check(eff().build_cost == 0.5f, "T1 coexist: r1.Update(0.65) still clamped by Max 0.5");
        assert_masks(f, 1, KILN_RULES_FIELD_BUILD_COST, true, true, false, "T1 coexist: r1.Update(0.65) Max 0.5 masks");
        f.g->release(m, gMax, KILN_GATE_REMOVAL_REVERT);
        f.turn();
        check(eff().build_cost == 0.65f && std::abs(std::stod(f.json_of(ref("rules.buildCost"))) - 0.65) < 1e-6,
              "T1 coexist: releasing Max 0.5 uncovers updated r1=0.65 (got " + f.json_of(ref("rules.buildCost")) + ")");
        assert_masks(f, 1, KILN_RULES_FIELD_BUILD_COST, false, false, false, "T1 coexist: releasing Max 0.5 clears masks");

        // coexist step 6: re-arm Max 0.5 -> r1.Update(0.25) shines through -> r1.Dispose -> Max 0.5 clamps 1.0 -> 0.5.
        const KilnHandle gMax2 = hold_float(f, m, "rules.buildCost", KILN_GATE_MAX, 0.0, 0.5);
        check(eff().build_cost == 0.5f, "T1 coexist: re-armed Max 0.5 clamps 0.65");
        assert_masks(f, 1, KILN_RULES_FIELD_BUILD_COST, true, true, false, "T1 coexist: re-armed Max 0.5 masks");
        r1.build_cost = 0.25f;
        f.game.rules_store.set_managed(1, &r1, KILN_RULES_CLIENT_ALL, f.game.rules_hooks);
        f.game.sync_player_rules(1);
        f.turn();
        check(eff().build_cost == 0.25f && f.json_of(ref("rules.buildCost")) == "0.25",
              "T1 coexist: r1.Update(0.25) below Max 0.5 shines through");
        assert_masks(f, 1, KILN_RULES_FIELD_BUILD_COST, false, false, false, "T1 coexist: 0.25 below Max clears layer");

        f.game.rules_store.set_managed(1, nullptr, KILN_RULES_CLIENT_ALL, f.game.rules_hooks);
        f.game.sync_player_rules(1);
        f.turn();
        check((eff().flags & KILN_RULES_IGNORE_ENEMIES) == 0 && (eff().flags & KILN_RULES_BUILD_OUTSIDE_BASES) != 0 &&
                  eff().build_cost == 0.5f,
              "T1 coexist: disposing r1 leaves Gate outside=true & Max 0.5");
        assert_masks(f, 1, KILN_RULES_FIELD_BUILD_COST, true, true, false, "T1 coexist: post-r1 Max 0.5 masks");

        f.g->release(m, gMax2, KILN_GATE_REMOVAL_REVERT);
        f.g->release(m, gOut, KILN_GATE_REMOVAL_REVERT);
        f.turn();
        check(kiln_rules_store::is_default(eff()), "T1 coexist: releasing remaining holds returns to defaults");
        assert_masks(f, 1, KILN_RULES_FIELD_BUILD_COST, false, false, false, "T1 coexist: end buildCost masks");
        assert_masks(f, 1, KILN_RULES_FIELD_BUILD_OUTSIDE_BASES, false, false, false, "T1 coexist: end outside masks");

        // wire_on / wire_off
        const KilnHandle gW1 = hold_pin_bool(f, m, "rules.buildOutsideBases", true);
        const KilnHandle gW2 = hold_float(f, m, "rules.buildCost", KILN_GATE_MAX, 0.0, 0.25);
        check((eff().flags & KILN_RULES_BUILD_OUTSIDE_BASES) != 0 && eff().build_cost == 0.25f, "T1 wire_on active");
        assert_masks(f, 1, KILN_RULES_FIELD_BUILD_OUTSIDE_BASES, true, false, false, "T1 wire_on outside masks");
        assert_masks(f, 1, KILN_RULES_FIELD_BUILD_COST, true, true, false, "T1 wire_on buildCost masks");
        f.g->release(m, gW1, KILN_GATE_REMOVAL_REVERT);
        f.g->release(m, gW2, KILN_GATE_REMOVAL_REVERT);
        f.turn();
        check(kiln_rules_store::is_default(eff()), "T1 wire_off returns to defaults");
        assert_masks(f, 1, KILN_RULES_FIELD_BUILD_OUTSIDE_BASES, false, false, false, "T1 wire_off outside masks");
        assert_masks(f, 1, KILN_RULES_FIELD_BUILD_COST, false, false, false, "T1 wire_off buildCost masks");
    }

    // 2. Same order across relog (entity change + new session stamp/handle).
    {
        Fixture f;
        const KilnOwner m = f.mod("gate-rules");
        map_trial_fields(f);
        f.game.players[1].stamp = es::player(0x101, 10);
        f.game.players[1].handle = 10;

        // Run all23 bool + buildCost + policy on entity 1.
        f.put(m, ref("rules.flyAnywhere"), vb(true));
        f.turn();
        f.put(m, ref("rules.flyAnywhere"), vb(false));
        f.turn();
        const KilnHandle hp = hold_pin_bool(f, m, "rules.flyAnywhere", true);
        f.g->release(m, hp, KILN_GATE_REMOVAL_REVERT);
        f.turn();
        f.put(m, ref("rules.buildCost"), vf(0.4));
        f.turn();
        f.put(m, ref("rules.buildCost"), vf(1.0));
        f.turn();

        // Relog from entity 1 -> entity 4 before coexist.
        const Player p1 = f.game.players[1];
        f.game.players.erase(1);
        f.game.rules_store.clear_entity_session(1);
        gp::pump();
        f.game.players[4] = p1;
        f.game.players[4].stamp = es::player(0x102, 20);
        f.game.players[4].handle = 20;
        gp::pump();
        f.turn();

        assert_masks(f, 4, KILN_RULES_FIELD_FLY_ANYWHERE, false, false, false, "T2 relog: flyAnywhere clean on entity 4");
        assert_masks(f, 4, KILN_RULES_FIELD_BUILD_COST, false, false, false, "T2 relog: buildCost clean on entity 4");

        // Creative + Gate Pin 0.5 on entity 4 -> relog to entity 5 while Pin active -> re-apply Creative -> release Pin -> dispose Creative.
        KilnRulesPlayer creative = kiln_rules_store::kDefault;
        creative.flags = KILN_RULES_FLY_ANYWHERE;
        creative.build_cost = 0.0f;
        f.game.rules_store.set_managed(4, &creative, KILN_RULES_CLIENT_ALL, f.game.rules_hooks);
        f.game.sync_player_rules(4);
        check((f.game.rules_store.get_effective(4, f.game.rules_hooks).flags & KILN_RULES_FLY_ANYWHERE) != 0 &&
                  f.game.rules_store.get_effective(4, f.game.rules_hooks).build_cost == 0.0f,
              "T2 relog: creative shines through on entity 4");
        const KilnHandle gPin = hold_float(f, m, "rules.buildCost", KILN_GATE_PIN, 0.5, 0.5);
        assert_masks(f, 4, KILN_RULES_FIELD_BUILD_COST, true, false, false, "T2 relog: Pin 0.5 masks on entity 4");

        f.game.players.erase(4);
        f.game.rules_store.clear_entity_session(4);
        gp::pump();
        f.game.players[5] = p1;
        f.game.players[5].stamp = es::player(0x103, 30);
        f.game.players[5].handle = 30;
        gp::pump();
        f.game.rules_store.set_managed(5, &creative, KILN_RULES_CLIENT_ALL, f.game.rules_hooks);
        f.game.sync_player_rules(5);
        f.turn();
        check(f.game.rules_store.get_effective(5, f.game.rules_hooks).build_cost == 0.5f, "T2 relog: Pin 0.5 survived onto entity 5");
        assert_masks(f, 5, KILN_RULES_FIELD_BUILD_COST, true, false, false, "T2 relog: Pin 0.5 masks on entity 5");

        f.g->release(m, gPin, KILN_GATE_REMOVAL_REVERT);
        f.turn();
        check(f.game.rules_store.get_effective(5, f.game.rules_hooks).build_cost == 0.0f,
              "T2 relog: releasing Pin 0.5 on entity 5 uncovers creative 0.0");
        assert_masks(f, 5, KILN_RULES_FIELD_BUILD_COST, false, false, false, "T2 relog: Pin release clears masks on entity 5");

        f.game.rules_store.set_managed(5, nullptr, KILN_RULES_CLIENT_ALL, f.game.rules_hooks);
        f.game.sync_player_rules(5);
        f.turn();
        check(kiln_rules_store::is_default(f.game.rules_store.get_effective(5, f.game.rules_hooks)),
              "T2 relog: disposing creative on entity 5 returns to defaults");
        assert_masks(f, 5, KILN_RULES_FIELD_BUILD_COST, false, false, false, "T2 relog: post-creative buildCost masks on entity 5");
    }

    // 3. Same order across mod unload (+ native set_by coexistence with Gate hold).
    {
        Fixture f;
        const KilnOwner a = f.mod("a"), b = f.mod("b"), nat = f.mod("nat");
        map_trial_fields(f);
        auto eff = [&]() { return f.game.rules_store.get_effective(1, f.game.rules_hooks); };

        // Mod a runs all23 bool + buildCost -> Write default, then mod b holds Pin flyAnywhere=true.
        f.put(a, ref("rules.flyAnywhere"), vb(true));
        f.turn();
        f.put(a, ref("rules.flyAnywhere"), vb(false));
        f.turn();
        const KilnHandle ha = hold_pin_bool(f, a, "rules.flyAnywhere", true);
        f.g->release(a, ha, KILN_GATE_REMOVAL_REVERT);
        f.turn();
        f.put(a, ref("rules.buildCost"), vf(0.4));
        f.turn();
        f.put(a, ref("rules.buildCost"), vf(1.0));
        f.turn();

        KilnRulesPlayer creative = kiln_rules_store::kDefault;
        creative.flags = KILN_RULES_FLY_ANYWHERE;
        creative.build_cost = 0.0f;
        f.game.rules_store.set_managed(1, &creative, KILN_RULES_CLIENT_ALL, f.game.rules_hooks);
        f.game.sync_player_rules(1);
        const KilnHandle gPin = hold_float(f, a, "rules.buildCost", KILN_GATE_PIN, 0.5, 0.5);
        f.g->release(a, gPin, KILN_GATE_REMOVAL_REVERT);
        f.turn();
        const KilnHandle hb = hold_pin_bool(f, b, "rules.buildOutsideBases", true);

        // Unload mod a while Creative and mod b's Pin are active: neither Creative nor mod b may be disturbed.
        f.core.revoke(a);
        f.turn();
        f.turn();
        check((eff().flags & KILN_RULES_FLY_ANYWHERE) != 0 && (eff().flags & KILN_RULES_BUILD_OUTSIDE_BASES) != 0 &&
                  eff().build_cost == 0.0f,
              "T3 unload: revoking mod a after all23+coexist leaves creative and mod b intact");
        assert_masks(f, 1, KILN_RULES_FIELD_FLY_ANYWHERE, false, false, false, "T3 unload: flyAnywhere masks zero");
        assert_masks(f, 1, KILN_RULES_FIELD_BUILD_COST, false, false, false, "T3 unload: buildCost masks zero");
        assert_masks(f, 1, KILN_RULES_FIELD_BUILD_OUTSIDE_BASES, true, false, false, "T3 unload: mod b Pin stays");

        f.game.rules_store.set_managed(1, nullptr, KILN_RULES_CLIENT_ALL, f.game.rules_hooks);
        f.game.sync_player_rules(1);
        f.g->release(b, hb, KILN_GATE_REMOVAL_REVERT);
        f.turn();
        check(kiln_rules_store::is_default(eff()), "T3 unload: disposing creative + mod b returns to defaults");

        // Native set_by (noted ONCE in Gate) + Gate Hold Pin false + release: must NOT copy native's true into ent.gate!
        KilnRulesPlayer n = kiln_rules_store::kDefault, b4{}, af{};
        n.flags = KILN_RULES_FLY_ANYWHERE;
        f.game.rules_store.set_native(nat, 1, &n, f.game.rules_hooks, &b4, &af);
        gp::rules_set(nat, 1, b4, af);
        f.turn();
        const KilnHandle hb2 = hold_pin_bool(f, b, "rules.flyAnywhere", false);
        check((eff().flags & KILN_RULES_FLY_ANYWHERE) == 0, "T3 native+hold: Gate Pin false overrides native true");
        f.g->release(b, hb2, KILN_GATE_REMOVAL_REVERT);
        f.turn();
        check((eff().flags & KILN_RULES_FLY_ANYWHERE) != 0, "T3 native+hold: releasing Pin uncovers native true");
        assert_masks(f, 1, KILN_RULES_FIELD_FLY_ANYWHERE, false, false, false,
                     "T3 native+hold: releasing Pin clears ent.gate instead of copying native true");
        f.game.rules_store.revoke_owner(nat, f.game.rules_hooks);
        f.core.revoke(nat);
        f.turn();
        f.turn();
        check((eff().flags & KILN_RULES_FLY_ANYWHERE) == 0, "T3 native+hold: revoking native returns flyAnywhere to false");

        // Stacked ONCE (c1=0.4, c2=0.75) under Pin 0.5 -> revoke c2 -> release Pin 0.5 restores c1's 0.4 (not 0.75).
        const KilnOwner c1 = f.mod("c1"), c2 = f.mod("c2"), c3 = f.mod("c3");
        f.put(c1, ref("rules.buildCost"), vf(0.4));
        f.turn();
        f.put(c2, ref("rules.buildCost"), vf(0.75));
        f.turn();
        const KilnHandle hc3 = hold_float(f, c3, "rules.buildCost", KILN_GATE_PIN, 0.5, 0.5);
        f.core.revoke(c2);
        f.turn();
        f.turn();
        f.g->release(c3, hc3, KILN_GATE_REMOVAL_REVERT);
        f.turn();
        check(eff().build_cost == 0.4f, "T3 stacked ONCE: releasing Pin after newer ONCE unloaded restores c1=0.4");
        assert_masks(f, 1, KILN_RULES_FIELD_BUILD_COST, true, false, true, "T3 stacked ONCE: c1 ONCE masks intact");
        f.core.revoke(c1);
        f.turn();
        f.turn();
        check(eff().build_cost == 1.0f, "T3 stacked ONCE: revoking c1 returns buildCost to 1.0");
        assert_masks(f, 1, KILN_RULES_FIELD_BUILD_COST, false, false, false, "T3 stacked ONCE: revoking c1 clears masks");
    }

    // 4. Same order across world save + load (boot 1 runs all23 + policy + coexist + persistent holds;
    //    boot 2 restores holds and replays Creative + Gate Pin + release + dispose).
    {
        std::vector<kiln::gate::Record> saved;
        {
            Fixture f1;
            const KilnOwner m = f1.mod("gate-rules");
            map_trial_fields(f1);

            f1.put(m, ref("rules.flyAnywhere"), vb(true));
            f1.turn();
            f1.put(m, ref("rules.flyAnywhere"), vb(false));
            f1.turn();
            const KilnHandle hp = hold_pin_bool(f1, m, "rules.flyAnywhere", true);
            f1.g->release(m, hp, KILN_GATE_REMOVAL_REVERT);
            f1.turn();
            f1.put(m, ref("rules.buildCost"), vf(0.4));
            f1.turn();
            f1.put(m, ref("rules.buildCost"), vf(1.0));
            f1.turn();

            // Arm persistent holds (like arm_restart) plus a session-only ONCE write.
            (void)hold_pin_bool(f1, m, "rules.buildOutsideBases", true);
            (void)hold_float(f1, m, "rules.buildCost", KILN_GATE_MAX, 0.0, 0.25);
            f1.put(m, ref("rules.flyAnywhere"), vb(true));
            f1.turn();

            f1.g->for_each_record(KILN_WORLD_SERVER, true, [&](const kiln::gate::Record& rec) {
                if (rec.registry == "playerState") saved.push_back(rec);
            });
            check(saved.size() == 2, "T4 save/load: only the 2 persistent holds saved (got " + std::to_string(saved.size()) + ")");
        }
        {
            Fixture f2;
            const Player p1 = f2.game.players[1];
            f2.game.players.erase(1);
            const KilnOwner m = f2.mod("gate-rules");
            f2.g->declare_generation(m, 1);
            map_trial_fields(f2);
            for (kiln::gate::Record rec : saved) {
                rec.field = gp::field(rec.field_name);
                std::string why;
                check(f2.g->restore(rec, &why) == KILN_OK, "T4 save/load: restore " + rec.field_name + " (" + why + ")");
            }
            f2.turn();

            f2.game.players[7] = p1;
            f2.game.players[7].stamp = es::player(0x201, 50);
            f2.game.players[7].handle = 50;
            gp::pump();
            f2.turn();
            auto eff = [&]() { return f2.game.rules_store.get_effective(7, f2.game.rules_hooks); };
            check((eff().flags & KILN_RULES_BUILD_OUTSIDE_BASES) != 0 && eff().build_cost == 0.25f &&
                      (eff().flags & KILN_RULES_FLY_ANYWHERE) == 0,
                  "T4 save/load: persistent holds re-armed on entity 7 without session ONCE");
            assert_masks(f2, 7, KILN_RULES_FIELD_BUILD_OUTSIDE_BASES, true, false, false, "T4 save/load: restored outside masks");
            assert_masks(f2, 7, KILN_RULES_FIELD_BUILD_COST, true, true, false, "T4 save/load: restored Max 0.25 masks");
            assert_masks(f2, 7, KILN_RULES_FIELD_FLY_ANYWHERE, false, false, false, "T4 save/load: flyAnywhere zero masks");

            // Creative (flyAnywhere=true, buildCost=0.0) + Gate Pin buildCost=0.5 -> release Pin -> Creative 0.0 shines through Max 0.25 -> dispose Creative -> Max 0.25 clamps 1.0 -> 0.25!
            KilnRulesPlayer creative = kiln_rules_store::kDefault;
            creative.flags = KILN_RULES_FLY_ANYWHERE;
            creative.build_cost = 0.0f;
            f2.game.rules_store.set_managed(7, &creative, KILN_RULES_CLIENT_ALL, f2.game.rules_hooks);
            f2.game.sync_player_rules(7);
            f2.turn();
            check((eff().flags & KILN_RULES_FLY_ANYWHERE) != 0 && eff().build_cost == 0.0f,
                  "T4 save/load: creative shines through restored Max 0.25 and clean flyAnywhere");
            assert_masks(f2, 7, KILN_RULES_FIELD_BUILD_COST, false, false, false, "T4 save/load: creative 0.0 below Max clears masks");

            const KilnOwner other = f2.mod("other");
            const KilnHandle gPin = hold_float(f2, other, "rules.buildCost", KILN_GATE_PIN, 0.5, 0.5);
            check(eff().build_cost == 0.5f, "T4 save/load: other mod Pin 0.5 over creative 0.0");
            assert_masks(f2, 7, KILN_RULES_FIELD_BUILD_COST, true, false, false, "T4 save/load: Pin 0.5 masks");

            f2.g->release(other, gPin, KILN_GATE_REMOVAL_REVERT);
            f2.turn();
            check(eff().build_cost == 0.0f, "T4 save/load: releasing Pin 0.5 uncovers creative 0.0 under remaining Max 0.25");
            assert_masks(f2, 7, KILN_RULES_FIELD_BUILD_COST, false, false, false, "T4 save/load: releasing Pin clears masks");

            f2.game.rules_store.set_managed(7, nullptr, KILN_RULES_CLIENT_ALL, f2.game.rules_hooks);
            f2.game.sync_player_rules(7);
            f2.turn();
            check((eff().flags & KILN_RULES_FLY_ANYWHERE) == 0 && eff().build_cost == 0.25f,
                  "T4 save/load: disposing creative lets restored Max 0.25 clamp back to 0.25");
            assert_masks(f2, 7, KILN_RULES_FIELD_BUILD_COST, true, true, false, "T4 save/load: restored Max 0.25 masks active");

            f2.core.revoke(m);
            f2.turn();
            f2.turn();
            check(kiln_rules_store::is_default(eff()), "T4 save/load: revoking mod m clears all restored holds cleanly");
            assert_masks(f2, 7, KILN_RULES_FIELD_BUILD_OUTSIDE_BASES, false, false, false, "T4 save/load: final outside masks");
            assert_masks(f2, 7, KILN_RULES_FIELD_BUILD_COST, false, false, false, "T4 save/load: final buildCost masks");
        }
    }
}

}  // namespace

int main() {
    test_keys();
    test_values();
    test_lists_and_revert();
    test_rules_and_actions();
    test_rules_float_revert();
    test_rules_all_23_fields();
    test_rules_managed_and_gate_coexistence();
    test_rules_policy_and_hooks();
    test_rules_relog_and_entity_reuse();
    test_rules_restart_persistent_hold();
    test_rules_once_return_to_below();
    test_rules_review_regressions();
    test_review2_rules_regressions();
    test_review3_rules_regressions();
    test_trial_coexist_regressions();
    test_claim();
    test_creature_values_like_creature_state();
    test_claim_generation();
    test_claim_entity_ref();
    test_completion_kept_value();
    test_completion_unread_values();
    test_hold_over_cap();
    test_actions_true_success();
    test_actions_refused();
    test_knowledge_values();
    test_list_layer_only_applied();
    test_stale_and_teardown();
    test_unproven_and_old_apis();
    test_wrong_side();
    test_removed_while_in_flight();
    test_layer_over_a_reload();
    test_unchanged_is_no_layer();
    test_put_back_as_it_was();
    test_put_back_over_a_full_queue();
    test_receipt_without_a_read();
    test_session_end_after_the_change();
    test_notes_and_partial_lists();
    return finish("gate_players_test");
}

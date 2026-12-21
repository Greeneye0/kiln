// SPDX-License-Identifier: MIT
// Execute the production flight hooks, including entity selection, fast paths and lifecycle, without a game.
#define KILN_RULES_HOST_TEST
#include "rules.cpp"
#include "flight.cpp"
#include "fake_gf.h"
#include "fake_game_types.h"
#include "game_bits.h"

#include <cstdlib>

namespace kiln_rules_creative {
bool flame_creative() { return false; }
}

// noclip.cpp is not part of this test (noclip_hook_test.cpp runs it with these hooks)
namespace kiln_rules_noclip {
int ticks = 0;
void tick() { ++ticks; }
}

namespace {
int failures = 0, entities = 0, flags = 0;
void check(bool ok, const char* why) { std::printf("%s %s\n", ok ? "PASS" : "FAIL", why); failures += !ok; }
kiln_rules_test::GfHost g_gf;
kiln::gate::functions::ScopedFake g_fake_entity, g_fake_actor, g_fake_mover;
bool entity_faults = false, actor_faults = false;
kiln::gate::functions::CallResult<void*> entity(void* p, void* out_raw) {
    ++entities;
    if (entity_faults) return {KILN_GF_ERR_FAULTED, nullptr};
    auto* out = static_cast<uint32_t*>(out_raw);
    *out = *static_cast<uint32_t*>(p);
    return {KILN_OK, out};
}
kiln::gate::functions::CallResult<bool> actor_flag(const void* p, uint8_t flag) {
    ++flags;
    if (actor_faults) return {KILN_GF_ERR_FAULTED, false};
    return {KILN_OK, static_cast<const bool*>(p)[flag]};
}
uint32_t session = KILN_SESSION_REMOTE, local = 3;
KilnResult KILN_CALL client_state(KilnClientState* s) { s->local_player = local; s->session = session; return KILN_OK; }
const void* KILN_CALL service(KilnStr n, uint32_t) {
    return std::string_view(n.ptr, n.len) == KILN_GATE_FUNCTIONS_SERVICE ? g_gf.table() : nullptr;
}
bool feat_on = true;
bool KILN_CALL feature(KilnStr) { return false; }
bool KILN_CALL have_feature(KilnStr) { return true; }
KilnResult KILN_CALL symbol(KilnStr n, uintptr_t* out) {
    const std::string_view s(n.ptr, n.len);
    if (s == "world/CurrentEntityId") *out = 0x1000;
    else if (s == "combat/ActorStateTest") *out = 0x1100;
    else if (s == "rules/LocoStateWrite") *out = 0x1200;
    else if (s == "rules/FlightGravity") *out = 0x1300;
    else if (s == "rules/FlightMover") *out = 0x1400;
    else *out = 0x1500;
    return KILN_OK;
}
KilnResult KILN_CALL constant(KilnStr name, int64_t* out) {
    const std::string n(name.ptr, name.len);
    *out = n == "rules/flight.locomotion" ? 0x10 : n == "rules/flight.spring_rows" ? 4 : 8;
    return KILN_OK;
}

// The game's BuildingFlying mover as far as the rows go: Locomotion from the iterator's slot, the row from the actor's
// InSneakMode and Strafing flags (rules_sigdb_test.py checks this shape on both exes).
bool mover_sneak = false, mover_strafe = false;
float mover_row[4]{};
uint8_t* mover_slot = nullptr;
int mover_calls = 0;
bool mover_throws = false;
void game_mover(void* it_raw) {
    auto* it = static_cast<uint8_t*>(it_raw);
    ++mover_calls;
    mover_slot = *reinterpret_cast<uint8_t**>(it + 24);
    std::memcpy(mover_row, mover_slot + 4 + 16 * (int(mover_sneak) + 2 * int(mover_strafe)), sizeof mover_row);
    if (mover_throws) throw 1;  // the host tests stand C++ exceptions in for SEH (tests/stubs/windows.h)
}
void run_state(KilnRegisters& c) {
    auto ev = kiln_rules_flight::StateTap::ModifyEvent::from_regs_(&c, 0);
    kiln_rules_flight::state_body(ev);
    ev.flush_(&c);
}
void run_grav(KilnRegisters& c) {
    auto ev = kiln_rules_flight::FlightGravTap::ModifyEvent::from_regs_(&c, 0);
    kiln_rules_flight::grav_body(ev);
    ev.flush_(&c);
}
void set_xmm6(KilnRegisters& c, float v) { std::memcpy(c.xmm6.bytes, &v, sizeof v); }
float get_xmm6(const KilnRegisters& c) {
    float v = 0.0f;
    std::memcpy(&v, c.xmm6.bytes, sizeof v);
    return v;
}
void rebuild_gf() {
    g_fake_entity.reset();
    g_fake_actor.reset();
    g_fake_mover.reset();
    kiln_rules_flight::g_subs.state.reset();
    kiln_rules_flight::g_subs.grav.reset();
    kiln_rules_flight::g_subs.mover_before.reset();
    kiln_rules_flight::g_subs.mover_after.reset();
    g_gf.rebuild();
    g_fake_entity = kiln::gate::functions::world::currentEntityId::set_fake(&entity);
    g_fake_actor = kiln::gate::functions::combat::actorStateTest::set_fake(&actor_flag);
    g_fake_mover = kiln::gate::functions::rules::flightMover::set_fake(&game_mover);
}
// Locomotion.springAccelerationConfig of the player body (1_Player): enabled, then velocityDefault, velocityCrouched,
// strafingDefault, strafingCrouched (walk, run, sprint acceleration, braking deceleration)
struct Spring {
    uint8_t enabled[4] = {1, 0, 0, 0};
    float rows[4][4] = {{20, 20, 25, 30}, {15, 15, -1, -1}, {20, 20, -1, -1}, {15, 15, -1, -1}};
};
void set_rule(uint32_t e, const KilnRulesPlayer* rule) {
    if (e <= kMaxPlayer) { store(g_players[e], rule); return; }
    store(g_extra[0], rule); g_extra_ids[0] = rule ? e : 0; g_extra_hint[0] = rule ? e : 0;
}
}

int main() {
    namespace f = kiln_rules_flight;
    // server 26430253 / client 26430625's keen::ecs::PlayerInputType bits (Jump 32, Sprint 53, Sneak 55), as on_ready
    // resolves them from kiln.types
    fake_types::use(fake_types::kOld);
    kiln_rules_bits::resolve(fake_types::types(), nullptr);
    g_gf.custom_resolve = [](std::string_view name, uintptr_t* out) {
        return symbol(KilnStr{name.data(), name.size()}, out) == KILN_OK;
    };
    g_gf.custom_feature = [](std::string_view) { return feat_on; };
    rebuild_gf();
    f::L.loco_actor = 16; f::L.loco_dynloco = 8; f::L.loco_state = 0x59; f::L.grav_actor = 16;
    f::L.mover_dynloco = 8; f::L.player_input = 16; f::L.input_mask = 0; f::L.mover_locomotion = 24; f::L.spring_rows = 4;
    alignas(16) uint8_t dyn[128]{};
    bool actor[64]{};
    void* frame[4] = {nullptr, dyn, actor, nullptr};
    uint32_t e = 3;
    KilnRegisters c{};
    c.rbp = c.rsp = reinterpret_cast<uintptr_t>(frame); c.rsi = c.rdi = reinterpret_cast<uintptr_t>(&e);
    c.rax = flight_math::kFalling;
    run_state(c);
    check(entities == 0 && flags == 0, "no flight rules: no entity lookup, locks or actor tests");
    auto rule = kDefault; rule.flags = KILN_RULES_CHARACTER_FLIGHT;
    set_rule(e, &rule);
    e = 5000;
    run_state(c);
    check(flags == 0 && c.rax == flight_math::kFalling, "unrelated actors never read flags or acquire flight");
    e = 3;
    // since 0.2.0-dev.32.37: with the flight key the rule arms only while the key has flight on
    rule.flags = KILN_RULES_CHARACTER_FLIGHT | KILN_RULES_FLIGHT_KEY;
    set_rule(e, &rule);
    run_state(c);
    check(c.rax == flight_math::kFalling, "flight key off: airborne, the player falls as in the game (a jump is a jump)");
    set_xmm6(c, 9);
    run_grav(c);
    check(get_xmm6(c) == 9, "flight key off: the game's gravity");
    rule.flags = KILN_RULES_CHARACTER_FLIGHT | KILN_RULES_FLIGHT_KEY | KILN_RULES_FLIGHT_ON;
    set_rule(e, &rule);
    c.rax = flight_math::kFalling;
    run_state(c);
    check(c.rax == flight_math::kBuildingFlying, "flight key on: airborne, the player takes off");
    rule.flags = KILN_RULES_CHARACTER_FLIGHT;
    set_rule(e, &rule);
    c.rax = flight_math::kFalling;
    run_state(c);
    check(c.rax == flight_math::kBuildingFlying, "the rule's player takes off through the production hook");
    set_xmm6(c, 9);
    run_grav(c);
    check(get_xmm6(c) == 0, "only the authorized player's gravity is waived");
    e = 4; set_xmm6(c, 9);
    run_grav(c);
    check(get_xmm6(c) == 9, "another player's gravity stays intact");
    e = 3;
    uint64_t input[2] = {0, uint64_t{1} << 32};
    Spring spring;
    void* it[4] = {&e, dyn, input, &spring};
    f::mover_pre(reinterpret_cast<uint8_t*>(it));
    check(reinterpret_cast<float*>(dyn)[1] == flight_math::kClimb, "replicated held jump drives vertical flight");
    {  // since 0.2.0-dev.33.23: the rule's vertical speed and sprint factor reach the mover (Jump 32, Sprint 53, Sneak 55 here)
        auto* vy = reinterpret_cast<float*>(dyn) + 1;
        auto slow = rule;
        slow.flight_vertical_speed = 3, slow.flight_vertical_sprint = 2;
        set_rule(e, &slow);
        f::mover_pre(reinterpret_cast<uint8_t*>(it));
        const bool up = *vy == 3;
        input[1] = (uint64_t{1} << 32) | (uint64_t{1} << 53);
        f::mover_pre(reinterpret_cast<uint8_t*>(it));
        const bool fast = *vy == 6;
        input[1] = (uint64_t{1} << 55) | (uint64_t{1} << 53);
        f::mover_pre(reinterpret_cast<uint8_t*>(it));
        check(up && fast && *vy == -6, "server world: the player's rule climbs at 3 m/s, x2 with sprint, and sinks the same");
        input[1] = uint64_t{1} << 32;
        slow.flight_vertical_speed = 0;
        set_rule(e, &slow);
        f::mover_pre(reinterpret_cast<uint8_t*>(it));
        check(*vy == 0, "a vertical speed of 0: a held jump does not climb");
        // a joined client: no per-entity rules in its process, the local player's own (set_local) for the prediction
        set_rule(e, nullptr);
        auto mine = kDefault;
        mine.flags = KILN_RULES_NOCLIP, mine.flight_vertical_speed = 0.5f, mine.flight_vertical_sprint = 4;
        store(g_local, &mine);
        f::g_local_player.store(e);
        input[1] = (uint64_t{1} << 32) | (uint64_t{1} << 53);
        f::mover_pre(reinterpret_cast<uint8_t*>(it));
        check(*vy == 2, "a joined client's prediction (NoClip's flight too) climbs at its own rule's speed and factor");
        store(g_local, nullptr);
        f::g_local_player.store(0);
        set_rule(e, &rule);
        f::mover_pre(reinterpret_cast<uint8_t*>(it));
        check(*vy == flight_math::kClimb * flight_math::kFast, "a rule that leaves the speeds alone flies at 8 m/s, x2.5 with sprint");
        input[1] = uint64_t{1} << 32;
        f::mover_pre(reinterpret_cast<uint8_t*>(it));
    }
    // Server 27054986 inserted BuildingModeFlyHorizonLock at 40 into keen::ecs::PlayerInputType: Sprint 54, Walk 55,
    // Sneak 56. Flight reads the build's numbers.
    fake_types::use(fake_types::kNew);
    kiln_rules_bits::resolve(fake_types::types(), nullptr);
    reinterpret_cast<float*>(dyn)[1] = 7;
    input[1] = uint64_t{1} << 56;
    f::mover_pre(reinterpret_cast<uint8_t*>(it));
    check(reinterpret_cast<float*>(dyn)[1] == -flight_math::kClimb, "27054986: held Sneak (bit 56) sinks");
    input[1] = uint64_t{1} << 55;
    f::mover_pre(reinterpret_cast<uint8_t*>(it));
    check(reinterpret_cast<float*>(dyn)[1] == 0, "27054986: held Walk (bit 55, Sneak's old number) does not sink");
    input[1] = uint64_t{1} << 32;
    f::mover_pre(reinterpret_cast<uint8_t*>(it));
    check(reinterpret_cast<float*>(dyn)[1] == flight_math::kClimb, "27054986: held Jump (bit 32) still climbs");
    kiln_rules_bits::resolve(nullptr, nullptr);
    f::mover_pre(reinterpret_cast<uint8_t*>(it));
    check(reinterpret_cast<float*>(dyn)[1] == 0, "without kiln.types no input bit reads as held");
    fake_types::use(fake_types::kOld);
    kiln_rules_bits::resolve(fake_types::types(), nullptr);


    // GitHub issue #25: in the game's sneak mode (or strafing) the mover took the crouched (strafing) row, whose sprint
    // acceleration and braking are -1: no steering at speed and none when braking. Kiln's flight steers with the default
    // row in every case, for the length of the call only.
    f::g_subs.mover_after = f::MoverFn::after(0, &f::hk_mover_after, 0, 0, "rules/FlightMover");
    f::g_subs.mover_before = f::MoverFn::before(0, &f::hk_mover_before, 0, 0, "rules/FlightMover");
    auto* iter = reinterpret_cast<uint8_t*>(it);
    input[1] = uint64_t{1} << 55;
    for (int k = 0; k < 4; ++k) {
        mover_sneak = k & 1; mover_strafe = k & 2;
        f::MoverFn::invoke_for_test(iter);
        check(mover_row[2] == 25 && mover_row[3] == 30 && reinterpret_cast<float*>(dyn)[1] == -flight_math::kClimb,
              k == 0 ? "flying: the mover steers with the default row and sneak sinks"
              : k == 1 ? "flying in the game's sneak mode: still the default row (sprint 25, braking 30), and sneak sinks"
              : k == 2 ? "flying while strafing: the default row"
                       : "flying, sneaking and strafing: the default row");
    }
    check(mover_slot != reinterpret_cast<uint8_t*>(&spring) && it[3] == &spring && spring.rows[1][2] == -1,
          "the mover saw Kiln's copy; the iterator's slot and the game's own rows are as they were");
    {
        // the after link puts the slot back as a fault unwinds through the gate (the RawHook's __finally did)
        mover_throws = true;
        bool threw = false;
        KilnCallFrame frame{};
        frame.gpr[0] = reinterpret_cast<uint64_t>(iter);
        try {
            g_gf.core->invoke_hook_for_test(f::MoverFn::kStableId, &frame, 0);
        } catch (int) {
            threw = true;
        }
        mover_throws = false;
        check(threw && mover_slot != reinterpret_cast<uint8_t*>(&spring) && it[3] == &spring && f::t_mover_depth == 0,
              "a fault in the mover passes on, and the slot is put back");
    }
    mover_sneak = true;
    entity_faults = true;
    const uint64_t faults_before = f::S.faults.load();
    f::MoverFn::invoke_for_test(iter);
    entity_faults = false;
    check(it[3] == &spring && mover_slot == reinterpret_cast<uint8_t*>(&spring) && f::S.faults.load() == faults_before + 1,
          "a fault resolving the entity leaves the iterator's slot untouched and counts");
    e = 4;  // a player without the rule, in a BuildingFlying state: the game's own rows
    f::MoverFn::invoke_for_test(iter);
    check(mover_slot == reinterpret_cast<uint8_t*>(&spring) && mover_row[2] == -1, "a character Kiln does not fly keeps the game's rows");
    e = 3;
    void* spark[4] = {&e, dyn, nullptr, &spring};  // the building spark: no PlayerInput
    f::MoverFn::invoke_for_test(reinterpret_cast<uint8_t*>(spark));
    check(mover_slot == reinterpret_cast<uint8_t*>(&spring), "the building spark keeps the game's rows");
    check(f::t_mover_depth == 0, "mover TLS stack returns to depth 0 across flying, faulted, and skipped calls");
    {
        const uint64_t fb = f::S.faults.load();
        actor_faults = true;
        check(!f::actor_flag(actor, 0) && f::S.faults.load() == fb + 1, "actorStateTest fault increments flight fault counter");
        actor_faults = false;
    }
    mover_sneak = false;
    input[1] = uint64_t{1} << 32;
    dyn[0x59] = flight_math::kBuildingFlying;
    input[1] = uint64_t{1} << 55;
    f::mover_pre(reinterpret_cast<uint8_t*>(it));
    actor[0] = true; c.rax = flight_math::kBuildingFlying;
    run_state(c);
    check(c.rax == flight_math::kWalking, "sinking while grounded lands through the production hook");
    actor[0] = false;
    dyn[0x59] = flight_math::kFalling; c.rax = flight_math::kFalling;
    run_state(c); dyn[0x59] = flight_math::kBuildingFlying;
    set_rule(3, nullptr); c.rax = flight_math::kBuildingFlying;
    run_state(c);
    check(c.rax == flight_math::kFalling && !(kiln_rules_bridge::flags_seen() & KILN_RULES_CHARACTER_FLIGHT),
          "revoking the last flight rule falls without a wall-clock expiry and clears the fast hint");
    e = 5000; c.rax = flight_math::kBuildingFlying;
    run_state(c);
    check(c.rax == flight_math::kBuildingFlying, "a building spark is untouched");
    // an entity WITH the rule, in a BuildingFlying state Kiln did not start: left alone too, and not taken over
    e = 6; set_rule(6, &rule); dyn[0x59] = flight_math::kBuildingFlying; c.rax = flight_math::kBuildingFlying;
    actor[0] = true; input[1] = uint64_t{1} << 55; f::mover_pre(reinterpret_cast<uint8_t*>(it));  // grounded and sinking: Kiln's own flight would land
    run_state(c);
    check(c.rax == flight_math::kBuildingFlying && !f::flown_recently(6, dyn), "a flight Kiln did not start is not landed, ended or adopted, rule or not");
    set_rule(6, nullptr); actor[0] = false; e = 5000;
    set_rule(e, &rule); f::note_flying(e, dyn); set_rule(e, nullptr);
    run_state(c);
    check(c.rax == flight_math::kFalling, "a simulated character falls after revocation too");
    uint8_t other_dyn[128]{};
    check(!f::flown_recently(e, other_dyn), "a reused non-player id does not borrow an old object's flight ownership");
    f::reset();
    check(!f::flight_possible() && !f::flown_recently(e, dyn), "world reset forgets flight ownership and restores the fast path");
    // a world that starts while a flight runs in another one (a host's prediction beside its server world)
    set_rule(e, &rule); f::note_flying(e, dyn); f::note_flying(3, dyn);
    f::world(KILN_WORLD_STARTED, KILN_WORLD_PREDICTION, 1, true);
    check(f::flown_recently(e, dyn) && f::flown_recently(3, dyn) && f::flight_possible(),
          "a world that starts leaves the flights of a running world Kiln's");
    dyn[0x59] = flight_math::kBuildingFlying; c.rax = flight_math::kBuildingFlying; set_rule(e, nullptr);
    run_state(c);
    check(c.rax == flight_math::kFalling, "and such a flight still ends when its rule goes");
    f::note_flying(e, dyn); f::note_flying(3, dyn);
    f::world(KILN_WORLD_STOPPING, KILN_WORLD_SERVER, 1, true);
    check(!f::flown_recently(e, dyn) && !f::flown_recently(3, dyn) && !f::flight_possible(), "a world that stops forgets flight ownership");
    // where the core does not see world stops, a start may replace a world nobody saw stop: everything is forgotten
    f::note_flying(e, dyn); f::note_flying(3, dyn);
    f::world(KILN_WORLD_STARTED, KILN_WORLD_PREDICTION, 1, false);
    check(f::flown_recently(e, dyn) && f::flown_recently(3, dyn),
          "without seen stops, the first world of its kind still replaces nothing: a host's server flight stays Kiln's when its prediction starts");
    f::world(KILN_WORLD_STARTED, KILN_WORLD_CLIENT, 2, false);
    check(f::flown_recently(e, dyn), "the client's own world holds no characters: its start forgets nothing");
    f::world(KILN_WORLD_STARTED, KILN_WORLD_SERVER, 2, false);
    check(!f::flown_recently(e, dyn) && !f::flown_recently(3, dyn) && !f::flight_possible(),
          "without seen stops, a second world of its kind forgets flight ownership (no old flight meets a new character)");
    // ...and the prediction world of that same new session, starting after its server world, forgets nothing more
    f::note_flying(e, dyn); f::note_flying(3, dyn);
    f::world(KILN_WORLD_STARTED, KILN_WORLD_PREDICTION, 2, false);
    check(f::flown_recently(e, dyn) && f::flown_recently(3, dyn) && f::flight_possible(),
          "without seen stops, a host's second prediction world keeps the flights its new server world started");
    f::world(KILN_WORLD_STARTED, KILN_WORLD_PREDICTION, 3, false);
    check(!f::flown_recently(e, dyn) && !f::flown_recently(3, dyn),
          "without seen stops, a prediction world with no server start before it (a joined game after hosting) forgets them");
    f::note_flying(e, dyn); f::note_flying(3, dyn);
    f::world(KILN_WORLD_STOPPING, KILN_WORLD_CLIENT, 1, true);
    check(f::flown_recently(e, dyn) && f::flown_recently(3, dyn), "the client's own world stopping forgets no flight");
    f::world(KILN_WORLD_STOPPING, KILN_WORLD_PREDICTION, 1, true);
    check(!f::flown_recently(e, dyn) && !f::flown_recently(3, dyn), "a world with characters stopping forgets them");
    dyn[0x59] = flight_math::kFalling; c.rax = flight_math::kFalling;
    // the game moves a character's records when a component is added or taken away (every teleport adds the Teleport
    // component and takes it away again, docs/re/creatures.md 1.4): Kiln's flight follows the record
    {
        alignas(16) uint8_t moved[128]{}, again[128]{};
        e = 3; set_rule(3, &rule); actor[0] = false;
        run_state(c); dyn[0x59] = static_cast<uint8_t>(c.rax);
        std::memcpy(moved, dyn, sizeof moved); std::memset(dyn, 0, sizeof dyn);
        frame[1] = moved; it[1] = moved;
        c.rax = flight_math::kBuildingFlying; run_state(c);
        check(c.rax == flight_math::kBuildingFlying && f::flown_recently(3, moved),
              "character flight goes on after a teleport moved the character's records");
        actor[0] = true; input[1] = uint64_t{1} << 55; f::mover_pre(reinterpret_cast<uint8_t*>(it));
        c.rax = flight_math::kBuildingFlying; run_state(c);
        check(c.rax == flight_math::kWalking && !f::flown_recently(3, moved), "and it lands there as before (grounded, sinking)");
        moved[0x59] = flight_math::kFalling; actor[0] = false; input[1] = 0;
        c.rax = flight_math::kFalling; run_state(c); moved[0x59] = static_cast<uint8_t>(c.rax);  // off again
        std::memcpy(again, moved, sizeof again); std::memset(moved, 0, sizeof moved);
        frame[1] = again; it[1] = again;
        set_rule(3, nullptr); c.rax = flight_math::kBuildingFlying; run_state(c);
        check(c.rax == flight_math::kFalling && !f::flown_recently(3, again), "a flight whose record moved ends with its rule: it falls");
        frame[1] = dyn; it[1] = dyn;
        f::reset(); dyn[0x59] = flight_math::kFalling; c.rax = flight_math::kFalling;
    }

    // The owner's report on 0.2.0-dev.33.23 (a hosting game): character flight, Creative on, the flight rule ended, Creative
    // off, and the character still flew, where the camera pointed and with no up and down: the game's own BuildingFlying
    // mover, in a state no hook of Kiln's ended any more. A hosting game runs the player twice, in its server world and in
    // its prediction (one entity id, two locomotion records), and the game may set one copy's state from the other's.
    namespace fm = flight_math;
    alignas(16) uint8_t srv[128]{}, pred[128]{}, sparkrec[128]{};
    // one locomotion step of a copy: the game's own decision (BuildingFlying stays, otherwise the airborne character
    // falls), Kiln's hook, and the state the game then writes
    auto step = [&](uint8_t* rec) {
        frame[1] = rec; it[1] = rec;
        c.rax = rec[0x59] == fm::kBuildingFlying ? fm::kBuildingFlying : fm::kFalling;
        run_state(c);
        rec[0x59] = static_cast<uint8_t>(c.rax);
        return rec[0x59];
    };
    auto fresh = [&] {
        f::reset();
        std::memset(srv, 0, sizeof srv); std::memset(pred, 0, sizeof pred);
        srv[0x59] = pred[0x59] = fm::kFalling;
        sparkrec[0x59] = fm::kBuildingFlying;
    };
    // the building spark: another entity, no rules, BuildingFlying from its spawn
    auto spark_flies = [&] { const uint32_t was = e; e = 5000; step(sparkrec); e = was; return sparkrec[0x59] == fm::kBuildingFlying; };
    constexpr uint8_t kFly = fm::kBuildingFlying, kFall = fm::kFalling;
    KilnRulesPlayer fly = kDefault, creative = kDefault, both = kDefault, fly_clip = kDefault, creative_clip = kDefault;
    fly.flags = KILN_RULES_CHARACTER_FLIGHT | KILN_RULES_FLIGHT_POSE_LEVITATE;  // More Spells' Fly (his log: 0xc000800)
    creative.flags = KILN_RULES_FLY_ANYWHERE | KILN_RULES_BUILD_OUTSIDE_BASES | KILN_RULES_IGNORE_NO_BUILD_ZONES |
                     KILN_RULES_IGNORE_ENEMIES | KILN_RULES_IGNORE_SHROUD | KILN_RULES_SHROUD_FREEZE | KILN_RULES_GLIDE_UNLIMITED |
                     KILN_RULES_GLIDE_BOOST | KILN_RULES_FREE_CRAFTING | KILN_RULES_KEEP_CONSUMABLES | KILN_RULES_GLIDE_STEER |
                     KILN_RULES_IGNORE_ACTIVE_ALTAR_REMOVAL;  // Kiln's creative (his log: 0x2027df)
    both.flags = fly.flags | creative.flags;
    fly_clip.flags = fly.flags | KILN_RULES_NOCLIP;
    creative_clip.flags = creative.flags | KILN_RULES_NOCLIP;
    e = 3; actor[0] = false; input[1] = 0;
    {
        // his order; the prediction steps more often than the server world, so it sees the rule end first, and the game
        // then sets its state from the server's copy, which has not stepped yet
        fresh();
        set_rule(3, &fly);
        check(step(srv) == kFly && step(pred) == kFly, "his order: both copies of a hosting player take off");
        set_rule(3, &both);
        check(step(pred) == kFly && step(srv) == kFly, "his order: Creative on, both copies fly on");
        set_rule(3, &creative);
        check(step(pred) == kFall, "his order: the flight rule ends, the prediction falls");
        pred[0x59] = kFly;
        step(pred); step(srv); step(pred); step(srv);
        check(srv[0x59] != kFly && pred[0x59] != kFly,
              "his order: the flight rule ended, no copy flies, also one the game put back in the server copy's state");
        set_rule(3, nullptr);
        step(pred); step(srv);
        check(srv[0x59] != kFly && pred[0x59] != kFly, "his order: Creative off, no copy flies");
        check(spark_flies(), "his order: the building spark keeps its own flight throughout");
    }
    {
        // the same with the server world stepping first: both copies end, and Kiln has no record left of either when the
        // game puts one back (his log: no record move was followed after the flight began)
        fresh();
        set_rule(3, &fly); step(srv); step(pred);
        set_rule(3, &both); step(srv); step(pred);
        set_rule(3, &creative);
        check(step(srv) == kFall && step(pred) == kFall, "server first: the flight rule ends, both copies fall");
        pred[0x59] = kFly;
        step(pred); step(srv);
        check(pred[0x59] != kFly, "server first: a copy the game put back in the flying state ends again");
        set_rule(3, nullptr);
        pred[0x59] = kFly;
        step(pred); step(srv);
        check(pred[0x59] != kFly && srv[0x59] != kFly, "server first: Creative off, no copy flies, also one put back again");
    }
    {
        // a copy Kiln has no record of: the game gave the prediction the server copy's flying state before the
        // prediction's own step took off, and the two copies' records took turns in Kiln's table
        fresh();
        set_rule(3, &fly);
        check(step(srv) == kFly, "a copy with no record: the server's copy takes off");
        pred[0x59] = kFly;
        step(pred); step(srv); step(pred); step(srv);
        check(pred[0x59] == kFly && srv[0x59] == kFly, "a copy with no record: both copies fly as one flight");
        set_rule(3, &creative);
        step(pred); step(srv);
        check(pred[0x59] == kFall && srv[0x59] == kFall, "a copy with no record: the flight rule ends, both copies fall");
        set_rule(3, nullptr);
        step(pred); step(srv);
        check(pred[0x59] != kFly && srv[0x59] != kFly, "a copy with no record: Creative off, no copy flies");
    }
    {
        // Creative first, then character flight, ending in either order
        fresh();
        set_rule(3, &creative);
        check(step(srv) == kFall && step(pred) == kFall, "Creative first: FlyAnywhere does not fly the character (the game's fall)");
        set_rule(3, &both);
        check(step(srv) == kFly && step(pred) == kFly, "Creative first, then character flight: both copies take off");
        set_rule(3, &fly);
        check(step(pred) == kFly && step(srv) == kFly, "Creative ends first: the flight goes on");
        set_rule(3, nullptr);
        check(step(pred) == kFall && step(srv) == kFall, "then the flight rule ends: both copies fall");
        fresh();
        set_rule(3, &creative); step(srv); step(pred);
        set_rule(3, &both); step(srv); step(pred);
        set_rule(3, &creative);
        check(step(srv) == kFall && step(pred) == kFall, "Creative first, the flight rule ends first: both copies fall");
        set_rule(3, nullptr);
        check(step(srv) == kFall && step(pred) == kFall, "then Creative ends: nothing flies");
        check(spark_flies(), "Creative first: the building spark keeps its own flight throughout");
    }
    {
        // NoClip overlapping character flight and Creative
        fresh();
        set_rule(3, &fly_clip);
        check(step(srv) == kFly && step(pred) == kFly, "NoClip with character flight: both copies take off");
        set_rule(3, &fly);
        check(step(srv) == kFly && step(pred) == kFly, "NoClip ends first: character flight goes on");
        set_rule(3, &creative_clip);
        check(step(srv) == kFly && step(pred) == kFly, "the flight rule ends while NoClip comes back with Creative: NoClip flies on");
        set_rule(3, &creative);
        check(step(pred) == kFall, "NoClip ends under Creative: the prediction falls");
        pred[0x59] = kFly;
        step(pred); step(srv); step(pred); step(srv);
        check(pred[0x59] != kFly && srv[0x59] != kFly, "NoClip ends under Creative: no copy flies, also one the game put back");
        set_rule(3, nullptr);
        step(pred); step(srv);
        check(pred[0x59] != kFly && srv[0x59] != kFly, "NoClip, then Creative off: no copy flies");
    }
    {
        // how long the end of Kiln's flight stays Kiln's (flight_math.h end_owed)
        fresh();
        set_rule(3, &fly); step(srv);
        set_rule(3, nullptr);
        check(step(srv) == kFall, "end window: Kiln's flight ends with its rule");
        for (int i = 0; i < 10; ++i) f::refresh();
        srv[0x59] = kFly;
        check(step(srv) == kFall && f::g_taken_after.load() == 10 && f::g_taken_thread.load() == 1,
              "end window: put back a few ticks later, it ends again (the log line's ticks after the end and thread)");
        for (uint64_t i = 0; i < fm::kEndTicks; ++i) f::refresh();
        srv[0x59] = kFly;
        check(step(srv) == kFall && f::g_left_why.load() == 0, "end window: put back on the window's last tick, it ends again");
        for (uint64_t i = 0; i <= fm::kEndTicks; ++i) f::refresh();
        srv[0x59] = kFly;
        check(step(srv) == kFly && !f::flown_recently(3, srv),
              "end window: a flying state that turns up after the window is not Kiln's (left alone)");
        check(f::g_left_why.load() == f::kLate && f::g_left_entity.load() == 3 && f::g_left_after.load() == fm::kEndTicks + 1,
              "end window: the log hears of the first flight left alone after the window, and when it came");
        step(srv);
        check(f::g_left_why.load() == f::kLate && f::g_left_after.load() == fm::kEndTicks + 1,
              "end window: and of no later one in that world");
        // a flying state written back step after step (another party forcing it): ended a bounded number of times
        fresh();
        set_rule(3, &fly); step(srv);
        set_rule(3, nullptr); step(srv);
        uint32_t ended = 0;
        for (uint32_t i = 0; i < fm::kEndTakes + 4; ++i) {
            srv[0x59] = kFly;
            if (step(srv) != kFly) ++ended;
        }
        check(ended == fm::kEndTakes, "end window: a flying state forced back every step is ended kEndTakes times, then left alone");
        check(f::g_left_why.load() == f::kSpent && f::g_left_entity.load() == 3,
              "end window: the log hears that the last record Kiln takes back was taken");
        srv[0x59] = kFly;
        check(step(srv) == kFly, "end window: and stays the other party's");
        // Kiln's next take-off makes the end of that flight Kiln's again
        srv[0x59] = kFall;
        set_rule(3, &fly);
        check(step(srv) == kFly, "end window: a new take-off");
        set_rule(3, nullptr); step(srv);
        srv[0x59] = kFly;
        check(step(srv) == kFall, "end window: a new take-off's flight ends again when put back");
        // another party's take-off through the game's decision right after Kiln's flight ended: not Kiln's at once
        fresh();
        set_rule(3, &fly); step(pred);
        set_rule(3, nullptr);
        check(step(pred) == kFall, "their take-off: Kiln's flight ended");
        frame[1] = pred; it[1] = pred; c.rax = kFly;
        run_state(c);
        pred[0x59] = static_cast<uint8_t>(c.rax);
        check(pred[0x59] == kFly, "their take-off: another party's decision to fly the character stands");
        check(step(pred) == kFly && step(pred) == kFly && !f::flown_recently(3, pred),
              "their take-off: its flight is left alone, not ended or adopted");
        check(spark_flies(), "end window: the building spark keeps its own flight throughout");
    }
    {
        // inside the window: the rule comes back (a second Fly), a teleport, a world that stops or starts
        alignas(16) uint8_t moved[128]{};
        fresh();
        set_rule(3, &fly); step(srv); step(pred);
        set_rule(3, nullptr); step(srv); step(pred);
        set_rule(3, &fly);
        pred[0x59] = kFly;
        check(step(pred) == kFly && f::flown_recently(3, pred),
              "in the window, the rule back: a copy put back in the flying state flies on as Kiln's flight");
        set_rule(3, nullptr);
        check(step(pred) == kFall && step(srv) == kFall, "in the window, the rule back: it ends with that rule");
        std::memcpy(moved, pred, sizeof moved); moved[0x59] = kFly;
        check(step(moved) == kFall, "in the window, a teleport: the copy put back at the record's new place ends too");
        f::world(KILN_WORLD_STARTED, KILN_WORLD_SERVER, 1, true);
        f::world(KILN_WORLD_STARTED, KILN_WORLD_PREDICTION, 1, true);
        pred[0x59] = kFly;
        check(step(pred) == kFall, "in the window, a host's worlds start (nothing forgotten): put back, it ends again");
        f::world(KILN_WORLD_STOPPING, KILN_WORLD_SERVER, 1, true);
        pred[0x59] = kFly;
        check(step(pred) == kFly && !f::flown_recently(3, pred),
              "in the window, the world stops: the next world's flying state is not Kiln's (its records die with the world)");
        // the log: one line a tick for the first few records taken back of a world, then none
        fresh();
        set_rule(3, &fly); step(srv);
        set_rule(3, nullptr); step(srv);
        for (int i = 0; i < 20; ++i) {
            srv[0x59] = kFly;
            step(srv);
            f::report_taken();
        }
        check(f::g_taken.load() == 20 && f::g_taken_told.load() == f::kMovesTold,
              "the log: the records taken back get a line for the first few of a world only");
        f::report_left(); f::report_left();
        check(f::g_left_why.load() == 0 && !f::g_left_told.load(), "the log: no flight left alone, no line about one");
    }
    set_rule(3, nullptr);
    f::reset(); frame[1] = dyn; it[1] = dyn; dyn[0x59] = fm::kFalling; c.rax = fm::kFalling;

    KilnApi api{}; api.size = sizeof api; api.service = &service; api.feature = &feature;
    KilnClientApi client{}; client.state = &client_state;
    f::g_api = &api; f::g_client = &client;
    store(g_local, &rule); e = 3; c.rax = flight_math::kFalling; dyn[0x59] = flight_math::kFalling;
    f::refresh(); run_state(c);
    check(c.rax == flight_math::kBuildingFlying, "a joined client's local player predicts its flight");
    const int ticks = kiln_rules_noclip::ticks;
    f::client_pre(nullptr, nullptr);
    check(kiln_rules_noclip::ticks == ticks + 1, "a joined client's tick ages NoClip's activity");
    session = KILN_SESSION_HOST; f::refresh(); c.rax = flight_math::kFalling;
    run_state(c);
    check(c.rax == flight_math::kFalling, "a host never regrants revoked server flight from stale local rules");
    const int host_ticks = kiln_rules_noclip::ticks;
    f::client_pre(nullptr, nullptr);
    check(kiln_rules_noclip::ticks == host_ticks, "a host's client tick does not age it (its server tick does)");
    session = KILN_SESSION_REMOTE; f::refresh();
    check(f::g_local_player != 0, "a joined client caches its local player");
    f::world(KILN_WORLD_STARTED, KILN_WORLD_PREDICTION, 1, true);
    check(f::g_local_player == 0, "a world that starts drops the cached local identity immediately");
    f::refresh(); f::reset();
    check(f::g_local_player == 0, "world reset drops the cached local identity immediately");
    set_rule(e, &rule);
    {
        // Creative Mode's flight beside Kiln's (since 0.2.0-dev.32.37 nothing stands aside for it as a whole): a player
        // whose Kiln rules no longer fly them lands from Kiln's flight, and a flight Kiln did not start is left alone
        // (here Kiln never took the player off since the last reset, so no end of a flight is Kiln's to take back; the
        // end window's cases are above)
        const uint32_t was = rule.flags;
        rule.flags = 0;
        set_rule(e, &rule);
        f::note_flying(e, dyn); dyn[0x59] = flight_math::kBuildingFlying; c.rax = flight_math::kBuildingFlying;
        run_state(c);
        check(c.rax == flight_math::kFalling, "a Kiln flight whose rule is gone ends (Creative Mode's flight may take over)");
        c.rax = flight_math::kBuildingFlying;
        run_state(c);
        check(c.rax == flight_math::kBuildingFlying, "a BuildingFlying Kiln did not start (Creative Mode's own flight) is left alone");
        rule.flags = was;
        set_rule(e, &rule);
    }
    {
        // the owner's order on a joined client: one copy (the prediction) with the local player's rules
        set_rule(3, nullptr); f::reset();
        session = KILN_SESSION_REMOTE; local = 3; e = 3; f::refresh();
        std::memset(pred, 0, sizeof pred); pred[0x59] = kFall;
        store(g_local, &fly);
        check(step(pred) == kFly, "joined client: the local player takes off");
        store(g_local, &both);
        check(step(pred) == kFly, "joined client: Creative on, it flies on");
        store(g_local, &creative);
        check(step(pred) == kFall, "joined client: the flight rule ends, it falls");
        pred[0x59] = kFly;  // the server's copy, a step behind, puts the prediction back in the flying state
        step(pred);
        check(pred[0x59] != kFly, "joined client: put back in the flying state after the flight rule ended, it ends again");
        store(g_local, nullptr);
        pred[0x59] = kFly;
        step(pred);
        check(pred[0x59] != kFly, "joined client: Creative off, it does not fly, also put back once more");
        store(g_local, nullptr); f::reset(); frame[1] = dyn; it[1] = dyn;
    }
    std::string off;
    feat_on = false;
    check(f::install(&api, 0, off) == 0 && off.find("rules.flight") != std::string::npos,
          "a missing flight feature disables flight alone without changing other rule snapshots");
    feat_on = true;
    api.feature = &have_feature; api.symbol = &symbol; api.constant = &constant;
    rebuild_gf();
    g_gf.fail_all = true;
    check(f::install(&api, 0, off) == 0 && !f::g_subs.state && !f::g_subs.grav && !f::g_subs.mover_before &&
              !f::g_subs.mover_after,
          "a failed mover hook removes both state and gravity hooks too");
    g_gf.fail_all = false;
    return failures ? EXIT_FAILURE : EXIT_SUCCESS;
}

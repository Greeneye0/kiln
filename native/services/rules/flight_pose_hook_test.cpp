// SPDX-License-Identifier: MIT
// Execute the production hooks of character flight's look and ranged weapon (flight_pose.cpp) against flight.cpp's own
// ownership, without a game: the state locomotion_animation is shown, the locomotion-mode id that follows it, the
// ranged weapon's readiness test, the install's fail-soft paths, and (built with -fsanitize=thread by
// test-flight-pose-tsan.sh) two program threads running the pass at once.
#define KILN_RULES_HOST_TEST
#include "rules.cpp"
#include "flight.cpp"
#include "flight_pose.cpp"
#include "fake_gf.h"
#include "game_bits.h"
#include "services/kiln_caps.h"

#include <cstdlib>
#include <thread>

namespace kiln_rules_creative {
bool flame_creative() { return false; }
}
namespace kiln_rules_noclip {
void tick() {}
}

namespace {
int failures = 0;
void check(bool ok, const char* why) { std::printf("%s %s\n", ok ? "PASS" : "FAIL", why); failures += !ok; }
kiln_rules_test::GfHost g_gf;
kiln::gate::functions::ScopedFake g_fake_entity, g_fake_actor;
std::atomic<int> entities{0};
std::atomic<bool> entity_faults{false}, actor_faults{false};
// the ProgramContext stands for its entity: the fake CurrentEntityId reads the id from it
kiln::gate::functions::CallResult<void*> entity(void* p, void* out_raw) {
    entities.fetch_add(1, std::memory_order_relaxed);
    if (entity_faults.load()) return {KILN_GF_ERR_FAULTED, nullptr};
    auto* out = static_cast<uint32_t*>(out_raw);
    *out = *static_cast<uint32_t*>(p);
    return {KILN_OK, out};
}
// an Actor is a bool per keen::actor::StateFlag
kiln::gate::functions::CallResult<bool> actor_flag(const void* p, uint8_t flag) {
    if (actor_faults.load()) return {KILN_GF_ERR_FAULTED, false};
    return {KILN_OK, static_cast<const bool*>(p)[flag]};
}
bool feat_on = true, levitate_on = true;
bool KILN_CALL feature(KilnStr n) {
    const std::string_view name(n.ptr, n.len);
    return feat_on && name != "rules.off_in_test" && (levitate_on || name != "rules.flight_levitate");
}
// The managed rules handshake uses the effective capability, even when the original sigdb feature resolved.
KilnCapsApi caps{};
uint32_t lowered = KILN_CAP_REASON_NONE;
KilnResult KILN_CALL cap_report(KilnOwner owner, KilnStr name, uint32_t state, uint32_t reason, KilnStr detail) {
    if (!owner || std::string_view(name.ptr, name.len) != "rules.flight_levitate" ||
        state != KILN_CAP_UNAVAILABLE || !detail.len) return KILN_ERR_INVALID_ARGUMENT;
    lowered = reason;
    return KILN_OK;
}
const void* KILN_CALL service(KilnStr name, uint32_t version) {
    return version == KILN_CAPS_VERSION && std::string_view(name.ptr, name.len) == KILN_CAPS_SERVICE ? &caps : nullptr;
}
KilnResult KILN_CALL symbol(KilnStr n, uintptr_t* out) {
    const std::string_view s(n.ptr, n.len);
    *out = s == "world/CurrentEntityId" ? 0x1000 : s == "combat/ActorStateTest" ? 0x1100 : s == "rules/FlightPoseState" ? 0x1600
         : s == "rules/FlightPoseMode" ? 0x1700 : s == "rules/FlightRangedGate" ? 0x1800 : 0x1500;
    return KILN_OK;
}
int64_t ranged_dyn_const = 0x20;
int64_t ids_const = 0x158;
constexpr uint32_t kAirIdle = 0x6afd7104u, kStaff = 0xe2f54165u, kWand = 0x2ab91c30u;
constexpr size_t kSelector = (0x10 + 0x158) / sizeof(uint32_t);
KilnResult KILN_CALL constant(KilnStr name, int64_t* out) {
    const std::string n(name.ptr, name.len);
    *out = n == "rules/anim.dynloco" ? 8 : n == "rules/anim.actor" ? 16 : n == "rules/ranged.dynloco" ? ranged_dyn_const :
           n == "rules/anim.graph_input" ? 24 : n == "rules/anim.inputs" ? 16 : n == "rules/anim.state_id" ? 0x22c :
           n == "rules/anim.velocity" ? 32 : n == "rules/anim.xform" ? 40 : n == "rules/xform.rotation" ? 24 :
           n == "rules/anim.action" ? 0xd24 : n == "rules/anim.ids" ? ids_const : n == "rules/anim.levitate" ? kAirIdle : 8;
    return KILN_OK;
}
void rebuild_gf() {
    g_fake_entity.reset();
    g_fake_actor.reset();
    kiln_rules_flight_pose::g_subs.state.reset();
    kiln_rules_flight_pose::g_subs.mode.reset();
    kiln_rules_flight_pose::g_subs.ranged.reset();
    g_gf.rebuild();
    g_fake_entity = kiln::gate::functions::world::currentEntityId::set_fake(&entity);
    g_fake_actor = kiln::gate::functions::combat::actorStateTest::set_fake(&actor_flag);
}
void set_rule(uint32_t e, const KilnRulesPlayer* rule) { store(g_players[e], rule); }

// One character as locomotion_animation's pass sees it: the frame (rbp) with DynamicLocomotion at +8 and the Actor at
// +16 (anim.dynloco, anim.actor as the constant() above), its record and its actor flags.
struct Character {
    uint32_t id;
    alignas(16) uint8_t dyn[0x100]{};
    bool actor[0xd28]{};
    void* frame[6]{};
    uint32_t graph[0x240 / 4]{};
    float velocity[3]{5, 0, 0};
    float transform[10]{};
    uint32_t& state_id() { return graph[0x22c / 4]; }
    void pitch(float value) {
        graph[6] = 0x3c857884u;
        std::memcpy(graph + 7, &value, sizeof value);
    }
    explicit Character(uint32_t e) : id(e) {
        transform[9] = 1; // identity rotation
        graph[4] = flight_math::kLeanYawInput;
        graph[kSelector] = 0x6287fe46u;
        graph[kSelector + 1] = kStaff;
        frame[1] = dyn;
        frame[2] = actor;
        frame[3] = graph;
        frame[4] = velocity;
        frame[5] = transform;
    }
    // the pose tap's registers: rbp the frame, r12 the context (here: the entity id), rax the record, sil the state
    uint8_t shown(uint8_t state) {
        KilnRegisters c{};
        c.rbp = reinterpret_cast<uintptr_t>(frame);
        c.r12 = reinterpret_cast<uintptr_t>(&id);
        c.rax = reinterpret_cast<uintptr_t>(dyn);
        c.rsi = 0xabcdef00u | state;
        auto ev = kiln_rules_flight_pose::StateTap::ModifyEvent::from_regs_(&c, 0);
        kiln_rules_flight_pose::hk_state(ev);
        ev.flush_(&c);
        return static_cast<uint8_t>(c.rsi);
    }
    uint8_t mode(uint8_t state) {
        KilnRegisters c{};
        c.rbp = reinterpret_cast<uintptr_t>(frame);
        c.rcx = state;
        auto ev = kiln_rules_flight_pose::ModeTap::ModifyEvent::from_regs_(&c, 0);
        kiln_rules_flight_pose::hk_mode(ev);
        ev.flush_(&c);
        return static_cast<uint8_t>(c.rcx);
    }
    // the ranged weapon's readiness test: rsi the iterator (the context first, the record at ranged.dynloco), al its
    // Grounded answer
    uint8_t ready(uint8_t grounded) {
        void* it[8]{};
        it[0] = &id;
        it[ranged_dyn_const / 8] = dyn;
        KilnRegisters c{};
        c.rsi = reinterpret_cast<uintptr_t>(it);
        c.rax = 0x55aa5500u | grounded;
        auto ev = kiln_rules_flight_pose::RangedTap::ModifyEvent::from_regs_(&c, 0);
        kiln_rules_flight_pose::hk_ranged(ev);
        ev.flush_(&c);
        check((c.rax & ~uintptr_t{0xff}) == 0x55aa5500u, "the ranged tap writes al only");
        return static_cast<uint8_t>(c.rax);
    }
    void fly() {  // Kiln took this character off (flight.cpp's state hook records it)
        dyn[0x59] = flight_math::kBuildingFlying;
        kiln_rules_flight::note_flying(id, dyn);
    }
};
}  // namespace

int main() {
    namespace f = kiln_rules_flight;
    namespace p = kiln_rules_flight_pose;
    using flight_math::kBuildingFlying;
    using flight_math::kDiving;
    using flight_math::kFalling;
    using flight_math::kSwimming;
    using flight_math::kWalking;
    g_gf.custom_resolve = [](std::string_view name, uintptr_t* out) { return symbol(KilnStr{name.data(), name.size()}, out) == KILN_OK; };
    g_gf.custom_feature = [](std::string_view) { return feat_on; };
    rebuild_gf();
    KilnApi api{};
    api.size = sizeof api;
    api.service = &service;
    api.feature = &feature;
    api.symbol = &symbol;
    api.constant = &constant;
    f::g_api = &api;
    f::L.loco_state = 0x59;
    p::L.anim_dyn = 8;
    p::L.anim_actor = 16;
    p::L.ranged_dyn = ranged_dyn_const;

    Character a(3);
    a.dyn[0x59] = kBuildingFlying;
    check(a.shown(kBuildingFlying) == kBuildingFlying && a.ready(0) == 0 && entities == 0,
          "no flight rule and no Kiln flight anywhere: the game's state and answer, no entity lookup");
    a.fly();
    auto rule = kDefault;
    rule.flags = KILN_RULES_CHARACTER_FLIGHT;
    set_rule(a.id, &rule);

    // the freeze: BuildingFlying has no case in locomotion_animation's switch; Kiln shows it the pose's state
    check(a.shown(kBuildingFlying) == kDiving, "Superman (no pose bit): locomotion_animation sees Diving (a floating idle, a level swim)");
    check(a.mode(kBuildingFlying) == kDiving, "the locomotion-mode id is made from Diving too (feet IK off, the dive variants)");
    check(a.mode(kBuildingFlying) == kBuildingFlying, "the mode follows one state answer only (no answer: the game's)");
    rule.flags = KILN_RULES_CHARACTER_FLIGHT | KILN_RULES_FLIGHT_POSE_HOVER;
    set_rule(a.id, &rule);
    check(a.shown(kBuildingFlying) == kSwimming && a.mode(kBuildingFlying) == kSwimming, "Hover: Swimming (upright, treading the air), mode too");
    rule.flags = KILN_RULES_CHARACTER_FLIGHT | KILN_RULES_FLIGHT_POSE_NONE;
    set_rule(a.id, &rule);
    check(a.shown(kBuildingFlying) == kBuildingFlying && a.mode(kBuildingFlying) == kBuildingFlying, "None: the game's own state and mode");
    rule.flags = KILN_RULES_CHARACTER_FLIGHT | KILN_RULES_FLIGHT_POSE_MASK;
    set_rule(a.id, &rule);
    check(a.shown(kBuildingFlying) == kBuildingFlying, "without a usable graph, Levitate never exposes the water animation");
    rule.flags = KILN_RULES_CHARACTER_FLIGHT;
    set_rule(a.id, &rule);

    a.actor[0] = true;
    check(a.shown(kBuildingFlying) == kWalking && a.mode(kBuildingFlying) == kWalking,
          "a low hover touching the ground (Grounded): the game's standing and walking");
    a.actor[0] = false;
    a.actor[25] = true;
    check(a.shown(kBuildingFlying) == kFalling && a.mode(kBuildingFlying) == kFalling,
          "a ranged weapon in use (InRangeCombat) in the air: the game's falling branch (its mid-air aim)");
    a.actor[25] = false;

    // what is left alone
    for (uint8_t s : {kWalking, kFalling, uint8_t{4}, kSwimming, kDiving, uint8_t{8}})
        if (a.shown(s) != s || a.mode(s) != s) check(false, "another state is shown as it is");
    check(a.shown(kWalking) == kWalking, "every other state (walking, a fall, the glider, water, a ladder) is shown as it is");
    Character spark(4);  // in BuildingFlying, rule or not, but not a flight Kiln started (the building spark, Creative Mode's)
    spark.dyn[0x59] = kBuildingFlying;
    set_rule(spark.id, &rule);
    check(spark.shown(kBuildingFlying) == kBuildingFlying && spark.mode(kBuildingFlying) == kBuildingFlying,
          "a BuildingFlying Kiln did not start keeps the game's look");
    check(!f::flown_recently(spark.id, spark.dyn), "and the look never adopts it as Kiln's flight");
    set_rule(spark.id, nullptr);
    {
        Character b(5);
        b.fly();
        set_rule(b.id, &rule);
        check(a.shown(kBuildingFlying) == kDiving && b.mode(kBuildingFlying) == kBuildingFlying,
              "a mode tap for another record does not take this record's answer");
        set_rule(b.id, nullptr);
    }
    check(a.shown(kWalking) == kWalking && a.mode(kBuildingFlying) == kBuildingFlying,
          "a pass whose state needed nothing clears an older answer");

    // NoClip flies with the same flight: the same look
    rule.flags = KILN_RULES_NOCLIP | KILN_RULES_FLIGHT_POSE_HOVER;
    set_rule(a.id, &rule);
    check(a.shown(kBuildingFlying) == kSwimming, "NoClip's flight gets the pose too");
    // the rule ends: the flight is still Kiln's until the state hook ends it (it falls); meanwhile the default look
    set_rule(a.id, nullptr);
    {
        auto keep = kDefault;
        keep.flags = KILN_RULES_CHARACTER_FLIGHT;
        set_rule(9, &keep);  // another player keeps flight in the world: the fast path stays open
        check(a.shown(kBuildingFlying) == kDiving, "a flight whose rule just ended keeps the default look until it ends");
        set_rule(9, nullptr);
    }
    rule.flags = KILN_RULES_CHARACTER_FLIGHT;
    set_rule(a.id, &rule);

    // the ranged weapon's readiness
    check(a.ready(0) == 1, "in Kiln's flight the ranged weapon's grounded test answers yes: a staff casts in the air");
    check(a.ready(1) == 1, "a grounded answer stays");
    check(spark.ready(0) == 0, "a character not in Kiln's flight keeps the game's answer (no, in the air)");
    a.dyn[0x59] = kFalling;
    check(a.ready(0) == 0, "a character of Kiln's whose record left BuildingFlying (it fell) keeps the game's answer");
    a.dyn[0x59] = kBuildingFlying;

    // faults count, and the game's value stands
    {
        const uint64_t before = p::S.faults.load();
        entity_faults = true;
        check(a.shown(kBuildingFlying) == kBuildingFlying && a.ready(0) == 0, "an entity lookup that faults: the game's state and answer");
        entity_faults = false;
        actor_faults = true;
        check(a.shown(kBuildingFlying) == kDiving, "an actor flag that faults reads as unset (the pose stands)");
        actor_faults = false;
        check(p::S.faults.load() >= before + 3, "each fault is counted");
        void* nothing[4]{};
        KilnRegisters c{};
        c.rbp = reinterpret_cast<uintptr_t>(nothing);
        c.r12 = reinterpret_cast<uintptr_t>(&a.id);
        c.rax = reinterpret_cast<uintptr_t>(a.dyn);
        c.rsi = kBuildingFlying;
        auto ev = p::StateTap::ModifyEvent::from_regs_(&c, 0);
        p::hk_state(ev);
        ev.flush_(&c);
        check(static_cast<uint8_t>(c.rsi) == kDiving, "no Actor in the frame: no flag tests, the pose stands");
    }
    {
        uint64_t shown = 0, modes = 0, ranged = 0, faults = 0;
        p::counters(&shown, &modes, &ranged, &faults);
        check(shown > 0 && modes > 0 && ranged > 0, "the counters see the poses, the modes and the ranged answers");
    }

    // two program threads at once (TSan): each pass pairs its own state and mode, never another thread's
    {
        Character c1(11), c2(12);
        auto r1 = kDefault, r2 = kDefault;
        r1.flags = KILN_RULES_CHARACTER_FLIGHT;
        r2.flags = KILN_RULES_CHARACTER_FLIGHT | KILN_RULES_FLIGHT_POSE_HOVER;
        set_rule(c1.id, &r1);
        set_rule(c2.id, &r2);
        c1.fly();
        c2.fly();
        std::atomic<int> bad{0};
        auto run = [&bad](Character* ch, uint8_t want) {
            for (int i = 0; i < 2000; ++i) {
                if (ch->shown(kBuildingFlying) != want || ch->mode(kBuildingFlying) != want) bad.fetch_add(1);
                if (ch->mode(kBuildingFlying) != kBuildingFlying) bad.fetch_add(1);
            }
        };
        std::thread t1(run, &c1, kDiving), t2(run, &c2, kSwimming);
        t1.join();
        t2.join();
        check(bad == 0, "two threads' passes keep their own answers (Superman and Hover side by side)");
    }

    // install: fail soft
    std::string off;
    caps.header = {sizeof caps, KILN_CAPS_VERSION};
    caps.report = &cap_report;
    check(p::install(&api, 1, false, off) == 0 && off.find("character flight is off") != std::string::npos && !p::g_subs.state,
          "without character flight's hooks nothing is placed (no flight is Kiln's)");
    check(lowered == KILN_CAP_REASON_POLICY, "a disabled character flight also withholds Levitate");
    lowered = KILN_CAP_REASON_NONE;
    off.clear();
    check(p::install(&api, 0, true, off) == (KILN_RULES_HOOK_FLIGHT_POSE | KILN_RULES_HOOK_FLIGHT_RANGED) && off.empty() &&
              p::g_subs.state && p::g_subs.mode && p::g_subs.ranged,
          "with character flight: the look's two links and the ranged link go in");
    {
        // The game picks its locomotion or action state between the two taps.
        using namespace flight_math;
        auto levitate = kDefault;
        levitate.flags = KILN_RULES_CHARACTER_FLIGHT | KILN_RULES_FLIGHT_POSE_LEVITATE;
        set_rule(a.id, &levitate);
        for (uint32_t id : {kDiveIdle, kDiveMove, kDiveSprint, kDiveSuffocating}) {
            const auto branch = a.shown(kBuildingFlying);
            a.state_id() = id;
            a.pitch(id == kDiveIdle ? -57.0f : 80.0f);
            a.graph[kSelector + 1] = kStaff; // the game clears and refills the presentation inputs each pass
            uint32_t expected[sizeof a.graph / sizeof a.graph[0]];
            std::memcpy(expected, a.graph, sizeof expected);
            const auto mode = a.mode(kBuildingFlying);
            check(branch == kDiving && mode == kFlying && a.state_id() == kAirIdle && a.graph[kSelector + 1] == kWand,
                  "Levitate: one upright airborne loop, independent of speed, with Flying mode");
            expected[0x22c / 4] = kAirIdle;
            expected[kSelector + 1] = kWand;
            expected[7] = 0; // neutral presentation pitch selects the empty upper-body additive
            check(!std::memcmp(expected, a.graph, sizeof expected) && a.dyn[0x59] == kBuildingFlying,
                  "Levitate keeps arms relaxed across camera pitches, leaving lean, progression, retriggers and physics alone");
        }
        a.graph[kSelector + 1] = kStaff;
        a.pitch(28.0f);
        const uint32_t game_pitch = a.graph[7];
        a.actor[0xd26] = true; // a high byte of the 32-bit action guard
        check(a.shown(kBuildingFlying) == kBuildingFlying && a.mode(kBuildingFlying) == kBuildingFlying &&
                  a.graph[kSelector + 1] == kStaff, "a cast or held action keeps the game's pass from the first tap");
        a.actor[0xd26] = false;
        actor_faults = true;
        check(a.shown(kBuildingFlying) == kBuildingFlying && a.mode(kBuildingFlying) == kBuildingFlying,
              "Levitate requires known grounding and aim flags");
        actor_faults = false;
        a.shown(kBuildingFlying);
        a.state_id() = 0x14ba1e25u; // a cast or other action that owns the state
        const auto action_mode = a.mode(kBuildingFlying);
        check(a.state_id() == 0x14ba1e25u && action_mode == kBuildingFlying && a.graph[kSelector + 1] == kStaff && a.graph[7] == game_pitch,
              "Levitate preserves an action's state, equipment, pitch and mode");
        a.actor[25] = true;
        check(a.shown(kBuildingFlying) == kFalling && a.mode(kBuildingFlying) == kFalling && a.ready(0) == 1 &&
                  a.graph[kSelector + 1] == kStaff && a.graph[7] == game_pitch,
              "Levitate yields to the game's airborne aim, charge and cast");
        a.actor[25] = false;
        a.actor[0] = true;
        check(a.shown(kBuildingFlying) == kWalking && a.mode(kBuildingFlying) == kWalking, "Levitate yields on ground contact");
        a.actor[0] = false;
        a.graph[6] = 0; // missing pitch is not synthesized
        for (auto set : {0x72b9b21eu, 0xf60ba591u, 0x2e3f7ee8u, 0xb36ce9c0u, 0xb9dc0386u,
                         0xeb419a54u, kStaff, kWand, 0x5d873232u}) {
            a.shown(kBuildingFlying);
            a.state_id() = kDiveIdle;
            a.graph[kSelector + 1] = set;
            check(a.mode(kBuildingFlying) == kFlying && a.graph[kSelector + 1] == kWand && !a.graph[6] && a.graph[7] == game_pitch,
                  "a recognized equipment presentation uses the same airborne idle");
        }
        a.graph[kSelector] = 1;
        a.graph[kSelector + 2] = 2;
        a.graph[kSelector + 4] = 3;
        a.graph[kSelector + 6] = kAnimationSetInput;
        a.graph[kSelector + 7] = kStaff;
        a.shown(kBuildingFlying);
        a.state_id() = kDiveIdle;
        check(a.mode(kBuildingFlying) == kFlying && a.graph[kSelector + 7] == kWand, "selector also works in the last id slot");
        a.graph[kSelector] = kAnimationSetInput;
        a.graph[kSelector + 1] = kStaff;
        a.shown(kBuildingFlying);
        a.state_id() = kDiveIdle;
        check(a.mode(kBuildingFlying) == kDiving && a.state_id() == kSkyDive && a.graph[kSelector + 1] == kStaff,
              "a duplicate selector leaves both inputs alone and uses the default look");
        std::memset(a.graph + kSelector, 0, sizeof(uint32_t) * 8);
        a.pitch(28.0f);
        for (auto key : {0u, kAnimationSetInput}) {
            a.shown(kBuildingFlying);
            a.state_id() = kDiveMove;
            a.graph[kSelector] = key;
            a.graph[kSelector + 1] = 0xdeadbeefu;
            check(a.mode(kBuildingFlying) == kDiving && a.state_id() == kSkyDive &&
                      a.graph[kSelector] == key && a.graph[kSelector + 1] == 0xdeadbeefu && a.graph[7] == game_pitch,
                  "absent or unknown selector falls back to Superman without publishing a swimming stroke");
        }
        a.graph[kSelector + 1] = kStaff;
        set_rule(a.id, &rule);
        a.shown(kBuildingFlying);
        a.state_id() = kDiveIdle;
        check(a.mode(kBuildingFlying) == kDiving && a.state_id() == kSkyDive && a.graph[kSelector + 1] == kStaff,
              "releasing Levitate returns immediately to the original flight and the game's rebuilt selector");
        set_rule(a.id, &levitate);
        Character prediction(27), other(28);
        prediction.fly();
        other.fly();
        f::g_local_player = prediction.id;
        store(g_local, &levitate);
        a.shown(kBuildingFlying);
        prediction.state_id() = kDiveIdle;
        check(prediction.mode(kBuildingFlying) == kBuildingFlying && prediction.state_id() == kDiveIdle &&
                  prediction.graph[kSelector + 1] == kStaff, "a mismatched mode cannot use another actor's Levitate state");
        prediction.shown(kBuildingFlying);
        prediction.state_id() = kDiveIdle;
        check(prediction.mode(kBuildingFlying) == kFlying && prediction.state_id() == kAirIdle &&
                  prediction.graph[kSelector + 1] == kWand, "joined client's local prediction levitates");
        other.shown(kBuildingFlying);
        other.state_id() = kDiveMove;
        check(other.mode(kBuildingFlying) == kDiving && other.state_id() == kSkyDive, "other actor keeps the default pose");
        f::forget_local();
        store(g_local, nullptr);
        auto hover = kDefault;
        hover.flags = KILN_RULES_CHARACTER_FLIGHT | KILN_RULES_FLIGHT_POSE_HOVER;
        set_rule(other.id, &hover);
        std::atomic<int> crossed{0};
        auto run = [&crossed](Character* who, bool opt_in) {
            for (int i = 0; i < 1000; ++i) {
                who->shown(kBuildingFlying);
                who->state_id() = opt_in ? kDiveMove : kSkyDive;
                who->graph[kSelector + 1] = kStaff;
                if (who->mode(kBuildingFlying) != (opt_in ? kFlying : kSwimming) ||
                    who->graph[kSelector + 1] != (opt_in ? kWand : kStaff)) ++crossed;
            }
        };
        std::thread t1(run, &a, true), t2(run, &other, false);
        t1.join();
        t2.join();
        check(!crossed, "only the opted-in character gets the presentation override across concurrent program threads");
        set_rule(other.id, nullptr);
        set_rule(spark.id, &levitate);
        check(spark.shown(kBuildingFlying) == kBuildingFlying && spark.mode(kBuildingFlying) == kBuildingFlying,
              "an unowned building spark never levitates");
        set_rule(spark.id, nullptr);
        levitate_on = false;
        rebuild_gf();
        off.clear();
        p::install(&api, 1, true, off);
        check(lowered == KILN_CAP_REASON_NONE, "an absent sigdb feature keeps its original reason");
        a.shown(kBuildingFlying);
        a.state_id() = kDiveMove;
        check(a.mode(kBuildingFlying) == kDiving && a.state_id() == kSkyDive, "unqualified Levitate keeps the old Superman fallback");
        levitate_on = true;
        ids_const = 0x220;
        rebuild_gf();
        off.clear();
        p::install(&api, 1, true, off);
        check(!p::L.levitate && p::L.body, "an id array overlapping the animation state disables only Levitate");
        check(lowered == KILN_CAP_REASON_FAULTED, "a rejected layout cannot advertise Levitate to the other world");
        lowered = KILN_CAP_REASON_NONE;
        ids_const = 0x158;
    }
    feat_on = false;
    rebuild_gf();
    off.clear();
    check(p::install(&api, 0, true, off) == 0 && off.find("rules.flight_pose") != std::string::npos &&
              off.find("rules.flight_ranged") != std::string::npos,
          "a build without the features: both off, the flight itself unaffected");
    feat_on = true;
    rebuild_gf();
    g_gf.fail_target = 0x1700;  // the mode link cannot be placed
    off.clear();
    check(p::install(&api, 1, true, off) == KILN_RULES_HOOK_FLIGHT_RANGED && !p::g_subs.state && !p::g_subs.mode &&
              off.find("hook failed") != std::string::npos,
          "the look's links go in both or neither (a state without its mode is not placed)");
    check(lowered == KILN_CAP_REASON_FAULTED, "a failed pose hook withdraws the measured Levitate capability");
    rebuild_gf();  // a fresh core: a hook the last install placed is not placed again
    g_gf.fail_target = 0x1600;  // the state link fails after mode was subscribed
    off.clear();
    check(p::install(&api, 0, true, off) == KILN_RULES_HOOK_FLIGHT_RANGED && !p::g_subs.state && !p::g_subs.mode &&
              off.find("hook failed") != std::string::npos,
          "a failed state tap also removes its mode tap, leaving only ranged readiness");
    rebuild_gf();
    g_gf.fail_target = 0x1800;
    off.clear();
    lowered = KILN_CAP_REASON_NONE;
    {
        const uint32_t got = p::install(&api, 1, true, off);
        std::printf("     install with the ranged link failing: hooks 0x%x, off \"%s\"\n", got, off.c_str());
        check(got == KILN_RULES_HOOK_FLIGHT_POSE && !p::g_subs.ranged, "a ranged link that fails leaves the look in");
        check(lowered == KILN_CAP_REASON_NONE, "a failed ranged hook leaves Levitate available");
    }
    g_gf.fail_target = 0;
    rebuild_gf();
    ranged_dyn_const = 0x401;
    off.clear();
    check((p::install(&api, 0, true, off) & KILN_RULES_HOOK_FLIGHT_RANGED) == 0, "an iterator slot outside the layout keeps the ranged link out");
    ranged_dyn_const = 0x20;
    p::g_subs.state.reset();
    p::g_subs.mode.reset();
    p::g_subs.ranged.reset();
    std::printf("flight pose hooks: %d failure(s)\n", failures);
    return failures ? EXIT_FAILURE : EXIT_SUCCESS;
}

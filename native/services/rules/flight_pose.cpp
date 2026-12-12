// SPDX-License-Identifier: MIT
// gate: binder playerState (rules.flight_pose, rules.flight_ranged: how Kiln's character flight looks, and the ranged
// weapon in it)
// kiln.rules' character flight, its look and its actions (since 0.2.0-dev.32.37; docs/re/rules.md 10,
// docs/kiln/services/rules.md "Character flight"). The flight itself is flight.cpp's: the character is in the game's
// BuildingFlying locomotion state, the building spark's, which has no animation.
//
//  - The look (feature rules.flight_pose, KILN_RULES_FLIGHT_POSE_*): locomotion_animation picks the animation state
//    from the locomotion state with a jump table over 0..10. BuildingFlying (11) takes the default branch it shares with
//    the ladder, which writes no animation state, so the graph kept what the last jump or action asked for and a clip
//    that does not loop held its last frame: the character froze. A mid hook right after locomotion_animation reads the
//    state (rules/FlightPoseState: sil the state, rax the DynamicLocomotion, r12 the ProgramContext, the Actor at
//    [rbp + anim.actor]) shows it another state for a character in Kiln's flight (flight_math::shown_state): Diving for
//    Superman, Swimming for Hover (upright, treading the air), Walking while the Grounded flag is set (a low hover on the
//    ground), Falling while a ranged weapon is in use (the game's own mid-air aim and air bow overlay). The game's branch then writes the animation state, its
//    blend inputs and its ids as in water or in a fall, and steps aside while an action plays its own animation (a cast,
//    a swing, a drink: those branches skip their write while Actor's action animation runs), so actions animate over the
//    flight. A second mid hook before the call that makes the locomotion-mode id input (rules/FlightPoseMode, cl) gives
//    that call the same state for the same record, so the graph's mode (feet IK off, the dive variants) matches. All of
//    it is the server's ServerAnimationGraphInput, replicated by the game to every client (a game without Kiln too); the
//    player's own prediction runs the same hooks with the same rules.
//  - The body and the lean (since flight-anim-2, the owner's playtest: "Superman plays the swim animation", "strafe when
//    moving left and right"): the Diving branch animates the game's underwater swimming (a breaststroke), so at the mode
//    hook, after the pass has written its state and its float inputs, a dive locomotion state of Superman's flight
//    becomes the game's sky-dive (flight_math::superman_state; an action's own state stays), and the lean yaw input gets
//    the sideways part of the velocity (flight_math::strafe_lean: the sky-dive banks, Hover's swim leans; the states
//    have no sideways clips). The graph input is the pass's ServerAnimationGraphInput (rbp + anim.graph_input), the
//    velocity and the rotation its Velocity and CurrentTransform (rbp + anim.velocity, rbp + anim.xform).
//  - Levitate (rules.flight_levitate): the same action-aware branch as Superman. Replace only its locomotion outputs
//    with the upright airborne idle loop, the graph's wand idle variant and Flying mode. The game rebuilds its id
//    inputs every pass. No action, equipment, progression, root motion or movement record is changed.
//  - The ranged weapon (feature rules.flight_ranged): server_player_ranged_weapon's readiness test answers "blocked"
//    for an actor that is neither Grounded nor already in ranged combat, so a staff could not cast and a bow could not
//    draw in the air. A mid hook right after its Grounded test (rules/FlightRangedGate: al, rsi the iterator) answers
//    "grounded" for a character in Kiln's flight. Dead, sky diving and sliding stay refused before it.
//
// Only characters whose locomotion record is in a flight Kiln started are touched (kiln_rules_flight::kiln_flight): the
// building spark and everyone else keep the game's own. Every body runs under a structured-exception guard; a fault
// counts, and the game's own value stands.
#include <windows.h>

#include <atomic>
#include <cstddef>
#include <cstdarg>
#include <cstdio>
#include <cstring>

#include "creative.h"
#include "flight_math.h"
#include "game_functions/combat.g.h"
#include "game_functions/rules.g.h"
#include "services/kiln_caps.h"

namespace kiln_rules_flight_pose {
namespace {

namespace gf = kiln::gate::functions;
using StateTap = gf::rules::locomotionAnimation::tap_flightPoseState;
using ModeTap = gf::rules::locomotionAnimation::tap_flightPoseMode;
using RangedTap = gf::rules::rangedWeaponReady::tap_flightRangedGate;

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;

void logf(int level, const char* fmt, ...) {
    char b[512];
    va_list ap;
    va_start(ap, fmt);
    const int n = std::vsnprintf(b, sizeof b, fmt, ap);
    va_end(ap);
    if (n > 0) kiln_rules_bridge::log(level, b);
}

bool cst(const char* name, int64_t* out) { return g_api->constant(KilnStr{name, std::strlen(name)}, out) == KILN_OK; }
bool feat(const char* name) { return g_api->feature(KilnStr{name, std::strlen(name)}); }

struct Subs {
    gf::Subscription state;
    gf::Subscription mode;
    gf::Subscription ranged;
};
Subs& g_subs = *new Subs();

struct Layout {
    int64_t anim_dyn = 0;    // locomotion_animation: the DynamicLocomotion slot, rbp + (int8)
    int64_t anim_actor = 0;  // locomotion_animation: the Actor slot, rbp + (int8)
    int64_t ranged_dyn = 0;  // the ranged weapon's iterator: DynamicLocomotion
    // the body and the lean (flight-anim-2); `body` false: the pose stays the shown state's own
    bool body = false;
    int64_t graph = 0;     // locomotion_animation: the ServerAnimationGraphInput slot, rbp + (int32)
    int64_t inputs = 0;    // ServerAnimationGraphInput: its AnimationGraphInputs (float inputs first)
    int64_t state_id = 0;  // ServerAnimationGraphInput: animationStateId
    int64_t xform = 0;     // locomotion_animation: the CurrentTransform local, rbp + (int8)
    int64_t rotation = 0;  // CurrentTransform: the rotation quaternion (x, y, z, w)
    int64_t velocity = 0;  // locomotion_animation: the Velocity slot, rbp + (int8)
    bool levitate = false;
    int64_t action = 0;    // Actor's active animation guard, as tested by the Diving branch
    int64_t ids = 0;       // AnimationGraphInputs.idInputs, relative to inputs
    int64_t air_idle = 0;  // animationStateId from the airborne idle branch
} L;

// keen::AnimationGraphInputs.floatInputs: StaticArray<AnimationGraphFloatInput {hash, value}, 16>, filled from the first
// empty (hash 0) slot by the pass's setter.
// kiln-game-value: kept: AnimationGraphFloatInput {InputIdHash, float32} x 16 at AnimationGraphInputs +0, unchanged in the sigdb/types captures of all nine pinned builds (flight-anim-2)
constexpr int kFloatInputs = 16, kFloatInputBytes = 8;
// kiln-game-value: kept: keen::AnimationGraphInputs.idInputs is StaticArray<AnimationGraphIdInput,4> in sigdb/types
constexpr int kIdInputs = 4;
struct IdInput {
    uint32_t hash, value;
};
// kiln-game-value: kept: keen::AnimationGraphIdInput is two 32-bit words in sigdb/types and the qualified id setter uses an 8-byte stride.
static_assert(sizeof(IdInput) == 8);

// keen::actor::StateFlag bits (unchanged since 26430253)
// kiln-game-value: kept: keen::actor::StateFlag's InRangeCombat bit, 25 in the sigdb/types captures of all nine pinned builds
constexpr uint8_t kGrounded = 0, kInRangeCombat = 25;

struct Stats {
    std::atomic<uint64_t> shown{0}, modes{0}, ranged{0}, faults{0}, skydive{0}, lean{0};
} S;

// The state tap's answer for the mode tap later in the same entity's pass: one program thread runs the whole pass, and
// the record's address ties the two (an answer of another record, or none, leaves the mode the game's).
thread_local const void* t_dyn = nullptr;
thread_local uint8_t t_shown = 0;
thread_local flight_math::Pose t_pose = flight_math::Pose::Superman;

bool actor_flag(void* actor, uint8_t flag, bool& known) {
    const auto res = gf::combat::actorStateTest::call(g_owner, actor, flag);
    if (res.status == KILN_GF_ERR_FAULTED) S.faults.fetch_add(1, std::memory_order_relaxed);
    if (!res.ok()) known = false;
    return res.ok() && res.value;
}

// ---- locomotion_animation, right after it reads the state ----
void state_body(StateTap::ModifyEvent& ev) {
    t_dyn = nullptr;
    if (ev.state != flight_math::kBuildingFlying) return;
    const auto* dyn = static_cast<const uint8_t*>(ev.dynLoco);
    KilnRulesPlayer r{};
    bool faulted = false;
    if (!kiln_rules_flight::kiln_flight(ev.programCtx, dyn, &r, &faulted)) {
        if (faulted) S.faults.fetch_add(1, std::memory_order_relaxed);
        return;
    }
    auto pose = flight_math::pose_of(r.flags);
    if (pose == flight_math::Pose::None) return;
    if (pose == flight_math::Pose::Levitate && !L.levitate) {
        if (!L.body) return;  // no qualified graph to replace the water animation
        pose = flight_math::Pose::Superman;
    }
    void* actor = *reinterpret_cast<void**>(reinterpret_cast<uintptr_t>(ev.frameBase) + static_cast<int8_t>(L.anim_actor));
    bool known = actor != nullptr;
    const bool grounded = actor && actor_flag(actor, kGrounded, known);
    const bool aiming = actor && actor_flag(actor, kInRangeCombat, known);
    const uint8_t shown = flight_math::shown_state(ev.state, true, pose, grounded, aiming);
    if (shown == ev.state) return;
    if (pose == flight_math::Pose::Levitate) {
        if (!known) return;
        if (shown == flight_math::kDiving) {
            uint32_t action;
            std::memcpy(&action, static_cast<const uint8_t*>(actor) + L.action, sizeof action);
            if (action) return;
        }
    }
    ev.state = shown;
    t_dyn = dyn;
    t_shown = shown;
    t_pose = pose;
    S.shown.fetch_add(1, std::memory_order_relaxed);
}

// ---- the body and the lean, after the pass has written its state and its float inputs ----
uint8_t* float_input(uint8_t* graph, uint32_t wanted) {
    auto* in = graph + L.inputs;
    for (int i = 0; i < kFloatInputs; ++i) {
        auto* e = in + i * kFloatInputBytes;
        uint32_t hash;
        std::memcpy(&hash, e, sizeof hash);
        if (hash == 0) break;  // the setter fills from the front: the rest is empty
        if (hash == wanted) return e + sizeof hash;
    }
    return nullptr;
}

// Superman shows Diving: its locomotion states (underwater swimming) become the sky-dive. Superman and Hover (Swimming)
// get the sideways part of the velocity on the lean yaw input. Walking and Falling (grounded, aiming) stay the game's.
void body_fixup(uintptr_t fb, uint8_t shown, flight_math::Pose pose) {
    if (shown != flight_math::kDiving && shown != flight_math::kSwimming) return;
    auto* gi = *reinterpret_cast<uint8_t**>(fb + static_cast<int32_t>(L.graph));
    if (!gi) return;
    const bool superman = shown == flight_math::kDiving && pose == flight_math::Pose::Superman;
    if (superman) {
        auto* id = reinterpret_cast<uint32_t*>(gi + L.state_id);
        const uint32_t want = flight_math::superman_state(*id);
        if (want != *id) {
            *id = want;  // the pass marked the component written when its own state write changed it
            S.skydive.fetch_add(1, std::memory_order_relaxed);
        }
    }
    const auto* v = *reinterpret_cast<const float* const*>(fb + static_cast<int8_t>(L.velocity));
    const auto* xf = *reinterpret_cast<const uint8_t* const*>(fb + static_cast<int8_t>(L.xform));
    if (!v || !xf) return;
    float q[4];
    std::memcpy(q, xf + L.rotation, sizeof q);
    if (auto* yaw = float_input(gi, flight_math::kLeanYawInput)) {
        float game;
        std::memcpy(&game, yaw, sizeof game);
        const float lean = flight_math::strafe_lean(v[0], v[2], q, game, superman ? flight_math::kSkyDiveLean : flight_math::kSwimLean);
        std::memcpy(yaw, &lean, sizeof lean);
        S.lean.fetch_add(1, std::memory_order_relaxed);
    }
}

// The game's idle transition handles the blend. Neither a play request nor a retrigger is needed. Inspect the
// active inputs only (never the previous frame) and keep the original lean intact.
bool levitate(uint8_t* graph) {
    auto* ids = graph + L.inputs + L.ids;
    uint8_t* selector = nullptr;
    for (int i = 0; i < kIdInputs; ++i) {
        auto* slot = ids + i * sizeof(IdInput);
        IdInput input;
        std::memcpy(&input, slot, sizeof input);
        if (!input.hash) break;
        if (input.hash != flight_math::kAnimationSetInput) continue;
        if (selector || !flight_math::known_animation_set(input.value)) return false;
        selector = slot + offsetof(IdInput, value);
    }
    if (!selector) return false;
    // Neutral pitch selects EmptyAdditivePose for the idle's upper body. This is a per-pass presentation copy
    // of the look pitch. Never change ClientLocomotion, an actual aim, or a cast.
    // kiln-game-value: kept: player graph's UpperBodyRangedAiming pitch input, docs/re/rules.md 10.2
    constexpr uint32_t kPitchInput = 0x3c857884u;
    if (auto* pitch = float_input(graph, kPitchInput)) {
        constexpr float neutral = 0.0f;
        std::memcpy(pitch, &neutral, sizeof neutral);
    }
    const auto idle = static_cast<uint32_t>(L.air_idle);
    std::memcpy(selector, &flight_math::kWandIdleSet, sizeof flight_math::kWandIdleSet);
    std::memcpy(graph + L.state_id, &idle, sizeof idle);
    return true;
}

// ---- locomotion_animation, before the locomotion-mode id is made from the state ----
void mode_body(ModeTap::ModifyEvent& ev) {
    const void* want = t_dyn;
    t_dyn = nullptr;
    if (!want || ev.state != flight_math::kBuildingFlying) return;
    const void* dyn = *reinterpret_cast<void* const*>(reinterpret_cast<uintptr_t>(ev.frameBase) + static_cast<int8_t>(L.anim_dyn));
    if (dyn != want) return;
    const auto fb = reinterpret_cast<uintptr_t>(ev.frameBase);
    if (t_pose == flight_math::Pose::Levitate && t_shown == flight_math::kDiving) {
        auto* graph = *reinterpret_cast<uint8_t**>(fb + static_cast<int32_t>(L.graph));
        if (!graph) return;
        uint32_t state;
        std::memcpy(&state, graph + L.state_id, sizeof state);
        if (!flight_math::dive_locomotion(state)) return;  // an action owns the animation and its mode
        if (levitate(graph)) {
            ev.state = flight_math::kFlying;
        } else {
            // The producer did not supply a recognized selector for this pass. Keep the old default flight look.
            ev.state = t_shown;
            body_fixup(fb, t_shown, flight_math::Pose::Superman);
        }
    } else {
        ev.state = t_shown;
        if (L.body) body_fixup(fb, t_shown, t_pose);
    }
    S.modes.fetch_add(1, std::memory_order_relaxed);
}

// ---- the ranged weapon's readiness test, right after its Grounded test ----
void ranged_body(RangedTap::ModifyEvent& ev) {
    if (ev.grounded || !ev.iterator) return;
    auto* it = static_cast<uint8_t*>(ev.iterator);
    void* ctx = *reinterpret_cast<void**>(it);  // the program iterator's first qword (the engine's IterBegin stores it)
    const auto* dyn = *reinterpret_cast<const uint8_t* const*>(it + L.ranged_dyn);
    bool faulted = false;
    const bool flying = ctx && kiln_rules_flight::kiln_flight(ctx, dyn, nullptr, &faulted);
    if (faulted) S.faults.fetch_add(1, std::memory_order_relaxed);
    if (!flight_math::ranged_ready(false, flying)) return;
    ev.grounded = 1;
    S.ranged.fetch_add(1, std::memory_order_relaxed);
}

void hk_state(StateTap::ModifyEvent& ev) {
    __try {
        state_body(ev);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        t_dyn = nullptr;
        S.faults.fetch_add(1, std::memory_order_relaxed);
    }
}

void hk_mode(ModeTap::ModifyEvent& ev) {
    __try {
        mode_body(ev);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        S.faults.fetch_add(1, std::memory_order_relaxed);
    }
}

void hk_ranged(RangedTap::ModifyEvent& ev) {
    __try {
        ranged_body(ev);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        S.faults.fetch_add(1, std::memory_order_relaxed);
    }
}

}  // namespace

uint32_t install(const KilnApi* api, KilnOwner owner, bool flight, std::string& off) {
    g_api = api;
    g_owner = owner;
    if (!gf::bound() && api) gf::bind_from(api);
    g_subs.state.reset();
    g_subs.mode.reset();
    g_subs.ranged.reset();
    L.levitate = false;
    auto note = [&off](const char* what) { off += off.empty() ? what : std::string(", ") + what; };
    // The rules handshake checks this row as well as the shared pose hook. A resolved signature alone
    // cannot qualify a rejected graph, even when the other poses still work.
    constexpr char kLevitate[] = "rules.flight_levitate";
    const bool measured = feat(kLevitate);
    auto lower = [&](uint32_t reason, const char* why) {
        if (!measured) return;  // preserve sigdb's own reason
        const auto* caps = static_cast<const KilnCapsApi*>(
            api->service(KilnStr{KILN_CAPS_SERVICE, sizeof(KILN_CAPS_SERVICE) - 1}, KILN_CAPS_VERSION));
        if (caps && caps->report)
            caps->report(owner, KilnStr{kLevitate, sizeof kLevitate - 1}, KILN_CAP_UNAVAILABLE, reason,
                         KilnStr{why, std::strlen(why)});
    };
    uint32_t hooks = 0;
    if (!flight) {
        // the ownership of a flight is flight.cpp's: without its hooks no character is in Kiln's flight
        note("character flight's look and ranged weapon (character flight is off)");
        lower(KILN_CAP_REASON_POLICY, "Levitate requires character flight");
        return 0;
    }
    const auto base = reinterpret_cast<uintptr_t>(GetModuleHandleW(nullptr));
    const uintptr_t state_site = StateTap::address(), mode_site = ModeTap::address(), ranged_site = RangedTap::address();
    // the body and the lean: all or nothing (flight-anim-2); without them the pose is the shown state's own
    L.body = cst("rules/anim.graph_input", &L.graph) && cst("rules/anim.inputs", &L.inputs) &&
             cst("rules/anim.state_id", &L.state_id) && cst("rules/anim.xform", &L.xform) &&
             cst("rules/xform.rotation", &L.rotation) && cst("rules/anim.velocity", &L.velocity) && L.graph > 0 &&
             L.graph < 0x10000 && L.graph % 8 == 0 && L.inputs >= 0 && L.inputs < 0x100 && L.state_id > L.inputs &&
             L.state_id < 0x1000 && L.xform >= 0 && L.xform < 0x100 && L.velocity >= 0 && L.velocity < 0x100 &&
             L.rotation >= 0 && L.rotation < 0x100;
    L.levitate = L.body && measured && cst("rules/anim.action", &L.action) &&
                 cst("rules/anim.levitate", &L.air_idle) && cst("rules/anim.ids", &L.ids) &&
                 L.action > 0 && L.action < 0x1000 && L.action % 4 == 0 &&
                 L.air_idle == flight_math::kAirIdleState && L.ids >= kFloatInputs * kFloatInputBytes &&
                 L.ids < L.state_id && L.ids % 4 == 0 &&
                 L.inputs + L.ids + static_cast<int64_t>(kIdInputs * sizeof(IdInput)) <= L.state_id;
    if (feat("rules.flight_pose") && gf::combat::actorStateTest::is_resolved() && state_site && mode_site &&
        cst("rules/anim.dynloco", &L.anim_dyn) && cst("rules/anim.actor", &L.anim_actor)) {
        // both or neither: a mode that follows no state, or a state whose mode stays the default, is not the pose
        g_subs.mode = ModeTap::modify<&hk_mode>(owner, 0, 0, "rules/FlightPoseMode");
        if (g_subs.mode) g_subs.state = StateTap::modify<&hk_state>(owner, 0, 0, "rules/FlightPoseState");
        if (g_subs.state && g_subs.mode) {
            hooks |= KILN_RULES_HOOK_FLIGHT_POSE;
            logf(KILN_LOG_INFO, "character flight's look: locomotion_animation's state rva 0x%llx and mode rva 0x%llx%s%s",
                 (unsigned long long)(state_site - base), (unsigned long long)(mode_site - base),
                 L.body ? "; Superman's sky-dive body and the sideways lean on" : "; Superman's sky-dive body and the sideways lean off (not resolved)",
                 L.levitate ? "; Levitate available" : "; Levitate off (unqualified graph)");
        } else {
            logf(KILN_LOG_ERROR, "character flight's look: hooking failed (state %d, mode %d); the flight keeps the game's look",
                 bool(g_subs.state), bool(g_subs.mode));
            g_subs.state.reset();
            g_subs.mode.reset();
            note("character flight's look (rules.flight_pose: hook failed)");
        }
    } else {
        note("character flight's look (rules.flight_pose)");
    }
    if (!(hooks & KILN_RULES_HOOK_FLIGHT_POSE)) {
        L.levitate = false;
        lower(KILN_CAP_REASON_FAULTED, "Levitate requires both character flight pose hooks");
    } else if (!L.levitate) {
        lower(KILN_CAP_REASON_FAULTED, "Levitate rejected the animation graph layout");
    }
    if (feat("rules.flight_ranged") && ranged_site && cst("rules/ranged.dynloco", &L.ranged_dyn) && L.ranged_dyn > 0 &&
        L.ranged_dyn < 0x400 && L.ranged_dyn % 8 == 0) {
        g_subs.ranged = RangedTap::modify<&hk_ranged>(owner, 0, 0, "rules/FlightRangedGate");
        if (g_subs.ranged) {
            hooks |= KILN_RULES_HOOK_FLIGHT_RANGED;
            logf(KILN_LOG_INFO, "character flight's ranged weapon: the readiness test's grounded answer at rva 0x%llx",
                 (unsigned long long)(ranged_site - base));
        } else {
            logf(KILN_LOG_ERROR, "character flight's ranged weapon: hooking failed; ranged weapons wait for the ground in flight");
            note("character flight's ranged weapon (rules.flight_ranged: hook failed)");
        }
    } else {
        note("character flight's ranged weapon (rules.flight_ranged)");
    }
    return hooks;
}

void counters(uint64_t* shown, uint64_t* modes, uint64_t* ranged, uint64_t* faults) {
    *shown = S.shown.load();
    *modes = S.modes.load();
    *ranged = S.ranged.load();
    *faults = S.faults.load();
}

}  // namespace kiln_rules_flight_pose

// SPDX-License-Identifier: MIT
// Plain decisions of kiln.rules' character flight (flight.cpp), kept apart so the host tests check them without a game
// (docs/re/creative-mode-146.md Part 3 section 6, Part 4).
//
// The character flies in the game's own BuildingFlying locomotion state (11), the building spark's: the state program
// keeps 11 once it is set (LocoNextState returns 11 first of all), and the BuildingFlying mover steers Velocity toward
// DynamicLocomotion.inputVelocity in three dimensions. Kiln decides, after the game's own decision each step:
//  - take-off: armed (the rule, and the server confirmed a real altar zone for "building area only"), airborne (not Grounded), the
//    game says Falling, not dead, gliding, swimming or climbing: BuildingFlying;
//  - while flying: the same conditions keep it; when they fail (the rule ended, the zone left, death, the glider,
//    water) the character falls (Falling: the game decides from there);
//  - landing: grounded while sinking (the player holds the sneak key): Walking;
//  - a BuildingFlying entity Kiln did not put there (the building spark) is left alone.
// The vertical input: Jump climbs, Sneak sinks, Sprint makes both faster; the horizontal part stays the game's.
//
// The take-off (since 0.2.0-dev.32.37): by default a jump (any airborne step) takes off. With the flight key
// (KILN_RULES_FLIGHT_KEY) the rule arms only while the player has turned flight on with it (KILN_RULES_FLIGHT_ON):
// off, a jump is a jump and a flight in progress ends (the character falls); on, the character walks, runs and sprints
// on the ground as in the game and takes off as soon as it leaves the ground. character_flight() decides; next_state
// takes its answer as `armed`.
//
// NoClip (KILN_RULES_NOCLIP; noclip.cpp skips the collision step of a character in this flight) is the same flight with
// three differences: it takes off at once, from the ground and from water too (a character with no collision cannot
// walk: it would fall through the world); water does not end it; and it never lands, because without the collision
// step there is no ground to stand on. Death, the glider, a ladder or a wall end it, and the collision step comes back
// with the same decision.
#pragma once
#include <cfloat>
#include <cstdint>

namespace flight_math {

constexpr uint8_t kWalking = 0, kSliding = 1, kFalling = 2, kFlying = 3, kSwimming = 9, kDiving = 10, kBuildingFlying = 11;
// The vertical speed's defaults (KilnRulesPlayer.flight_vertical_speed and flight_vertical_sprint, since 0.2.0-dev.33.23:
// a rule set may give its own).
constexpr float kClimb = 8.0f;  // m/s up or down
constexpr float kFast = 2.5f;   // x with sprint held

// The actor state flags flight looks at (keen::actor::StateFlag).
struct Actor {
    bool grounded = false;   // Grounded 0
    bool dead = false;       // Dead 7
    bool gliding = false;    // HangGliding 37
    bool water = false;      // FloatingOnWater 43, UnderWater 44
    bool climbing = false;   // Climbing 34, Attached 36
    bool near_zone = false;  // IsNearBuildingZone 54
};

// The character-flight rule arms now: the rule (KILN_RULES_CHARACTER_FLIGHT), and with the flight key (`key`,
// KILN_RULES_FLIGHT_KEY) only while the player turned flight on (`on`, KILN_RULES_FLIGHT_ON).
inline bool character_flight(bool rule, bool key, bool on) { return rule && (!key || on); }

// The rule allows flight now.
inline bool allowed(bool armed, bool base_only, const Actor& a) {
    // The server resolves BuildingArea against actual altar bounds and sends an ordinary flight bit on both sides.
    // A raw base-only request cannot safely use IsNearBuildingZone (build-anywhere forces that actor flag).
    return armed && !base_only && !a.dead && !a.gliding && !a.water && !a.climbing;
}

// NoClip allows its flight now: everywhere, water included.
inline bool allowed_noclip(bool noclip, const Actor& a) { return noclip && !a.dead && !a.gliding && !a.climbing; }

// The game states NoClip takes off from: every state in which the character's own body moves it. Not the glider, the
// hook and the climbing states (the game is moving the character along something), and not the game's own Flying.
inline bool noclip_takeoff(uint8_t game) {
    return game == kWalking || game == kSliding || game == kFalling || game == kSwimming || game == kDiving;
}

// The state after the game's decision `game` for an entity in state `cur`. `ours`: the entity has rules (a spark never
// has) or Kiln owns its flight (its rules just ended). `input_vy`: DynamicLocomotion.inputVelocity.y (the sink).
// `noclip`: the entity's rules carry NoClip (and Kiln's flight is not idle).
inline uint8_t next_state(uint8_t cur, uint8_t game, bool ours, bool armed, bool base_only, const Actor& a, float input_vy,
                          bool noclip = false) {
    const bool clip = allowed_noclip(noclip, a);
    const bool ok = clip || allowed(armed, base_only, a);
    if (cur == kBuildingFlying) {
        if (game != kBuildingFlying || !ours) return game;  // not sticky (another build) or the building spark
        if (!ok) return kFalling;
        if (!clip && a.grounded && input_vy < 0.0f) return kWalking;  // landed (NoClip has no ground)
        return kBuildingFlying;
    }
    if (ours && clip && noclip_takeoff(game)) return kBuildingFlying;
    if (ours && ok && game == kFalling && !a.grounded) return kBuildingFlying;
    return game;
}

// ---- when Kiln's flight of a character is over (since 0.2.0-dev.33.23; flight.cpp owned()) ----
//
// Kiln knows its flights by a character's locomotion records. A record it has no record of in BuildingFlying is not its
// flight, and nothing of Kiln's would end it: the state sticks, and the game's own mover flies the character where the
// camera points. A hosting game has the player twice (its server world's copy and its prediction's), and the game may
// set one copy's state from the other's: after Kiln ended both, a copy came back in BuildingFlying, and the player flew
// on after every rule had ended (the owner's report on 33.23). So a flight Kiln took off is still Kiln's for a while
// after Kiln ended or landed it: a record of that character in BuildingFlying that Kiln has no record of, up to
// kEndTicks ticks (the server's and the client's ticks) after Kiln last saw a flight of it end, is Kiln's flight, and
// ends or flies on by the character's rules like any other. At most kEndTakes such records per take-off: a flight that
// keeps coming back after that is someone else's (another mod putting the state there every step), and a take-off that
// another party decided (the state decision turning another state into BuildingFlying while the character's rules do
// not fly it) is someone else's at once. The building spark is another entity: never Kiln's.
//
// The numbers (estimates until a real game counts them: kiln.log's lines say how many ticks after the end each record
// came back): a correction of a copy from the server arrives within the round trip to the server, a few ticks on a host
// and well under a second on a joined game. 600 ticks is a few seconds (a host counts its server world's ticks and its
// client's, a dedicated server its own, a joined game its client's), several times that, and short enough that a flight
// another mod starts later is not touched. A correction is expected to put back one record per copy, about a dozen at
// most at a high ping; 64 is several times that, and bounds what a mod that writes the flying state itself, every step,
// right after Kiln's flight ended, loses: 64 steps (about a second) before Kiln leaves its flight alone.
constexpr uint64_t kEndTicks = 600;
constexpr uint32_t kEndTakes = 64;

// `takes`: the records Kiln may still take since the character's last take-off; `until`: the tick until which the end of
// its flight is Kiln's (0: Kiln has not seen a flight of it end); `now`: the tick now.
inline bool end_owed(uint32_t takes, uint64_t until, uint64_t now) { return takes > 0 && until != 0 && now <= until; }

// The tick until which the end of a flight that ended at `now` is Kiln's.
inline uint64_t end_until(uint64_t now) { return now + kEndTicks; }

// ---- the flight's look and the actions in it (since 0.2.0-dev.32.37; flight_pose.cpp, docs/re/rules.md 10) ----
//
// locomotion_animation picks the player's animation state from the locomotion state with a jump table over 0..10;
// BuildingFlying (11) takes the default branch it shares with the ladder, which writes no animation state at all. So in
// Kiln's flight the animation graph kept whatever the last jump or action asked for, and a clip that does not loop held
// its last frame: the character froze. Kiln shows locomotion_animation another state for a character in its flight, so
// the game's own branch picks the animation, its blend inputs and its id inputs, and steps aside for an action that
// plays its own animation, as in water or in a fall. The physics stay BuildingFlying.
//
// KilnRulesPlayer.flags bits 26-27 (KILN_RULES_FLIGHT_POSE_*): which look.
enum class Pose : uint8_t {
    Superman = 0,  // the game's sky-dive body (its long fall: tilted forward, arms out), banking with sideways movement
    Hover = 1,     // the game's swimming: upright, treading the air; a swim stroke when moving, leaning with sideways movement
    None = 2,      // Kiln shows nothing: the game's own (no flying animation; for a mod that animates the flight itself)
    Levitate = 3,  // upright airborne loop with the Flying graph mode, between actions
};
constexpr uint32_t kPoseShift = 26, kPoseMask = 3u << kPoseShift;

inline Pose pose_of(uint32_t flags) {
    return static_cast<Pose>((flags & kPoseMask) >> kPoseShift);
}

// What the animation sees of a character in Kiln's flight (`kiln_flight`: its locomotion record is in a flight Kiln
// started). `grounded`: the Grounded actor flag (a low hover that touches the ground: the game's standing and walking);
// `aiming`: a ranged weapon is in use (InRangeCombat; the game's own mid-air aim and its air bow overlay, as in a jump).
// Every other state, and a BuildingFlying that is not Kiln's (the building spark), is shown as it is.
inline uint8_t shown_state(uint8_t state, bool kiln_flight, Pose pose, bool grounded, bool aiming) {
    if (state != kBuildingFlying || !kiln_flight || pose == Pose::None) return state;
    if (grounded) return kWalking;
    if (aiming) return kFalling;
    // Superman and Levitate both use the action-aware branch. The mode hook replaces its idle/move state.
    return pose == Pose::Hover ? kSwimming : kDiving;
}

// Superman's body (since flight-anim-2, the owner's playtest of 32.37: "it plays the swim animation"). The Diving branch
// Superman is shown animates the game's underwater swimming: Diving_Idle floats with the arms back, Diving_Move and
// Diving_Sprint are a breaststroke. Nothing in the player's graph holds a level arms-forward pose; the game's own body
// for flying through the air is the sky-dive (SM_Fall_FullBody's Jump_Long_Fall: tilted forward, arms out, a lean blend
// on the lean yaw input from -45 to 45). So after the Diving branch has written its state, a dive locomotion state of a
// character in Superman's flight becomes the sky-dive; an action's state (a cast, a drink: the branch steps aside and
// writes nothing) stays. The ids are the FNV-1a hashes of the states' GUIDs (LocomotionWaterConfig's dive animations,
// the long fall's), docs/re/rules.md 10.1.
// kiln-game-value: kept: animation state ids of the player's graph and LocomotionWaterConfig (game data, GUID hashes, not code layout); checked on the 27234833 graph (docs/re/rules.md 10.1, flight-anim-2)
constexpr uint32_t kDiveIdle = 0x196d4ca3u, kDiveSuffocating = 0x82d433afu, kDiveMove = 0x837acc99u, kDiveSprint = 0xd2627c39u;
// kiln-game-value: kept: the long fall's (sky-dive's) state id in the player's graph (docs/re/rules.md 10.1, flight-anim-2)
constexpr uint32_t kSkyDive = 0x8f0240abu;

inline bool dive_locomotion(uint32_t id) {
    return id == kDiveIdle || id == kDiveSuffocating || id == kDiveMove || id == kDiveSprint;
}

// The state Superman's flight shows for the state the Diving branch left: its locomotion states become the sky-dive.
inline uint32_t superman_state(uint32_t id) { return dive_locomotion(id) ? kSkyDive : id; }

// Levitate selects the airborne idle's wand variant in the *presentation* graph. The game clears these inputs
// each pass. Only replace a selector the game filled with a known PrimaryAnimationSet, never an empty slot.
// kiln-game-value: kept: verified non-aim airborne state, PrimaryAnimationSet input and wand idle variant (docs/re/rules.md 10.2)
constexpr uint32_t kAirIdleState = 0x6afd7104u, kAnimationSetInput = 0x6287fe46u, kWandIdleSet = 0x2ab91c30u;

inline bool known_animation_set(uint32_t id) {
    // kiln-game-value: kept: graph ids emitted for the nine PrimaryAnimationSet values, in enum order (docs/re/rules.md 10.2)
    constexpr uint32_t sets[] = {0x72b9b21eu, 0xf60ba591u, 0x2e3f7ee8u, 0xb36ce9c0u, 0xb9dc0386u,
                                 0xeb419a54u, 0xe2f54165u, kWandIdleSet, 0x5d873232u};
    for (uint32_t set : sets)
        if (id == set) return true;
    return false;
}

// Strafing (flight-anim-2, the owner: "strafe animations for moving left and right"). The states a flight shows have no
// sideways clips: the game's strafe rows (Move_Ranged, Walk_Run_TargetLocked, on moveDirection) are ground walking.
// What they have is a lean on the lean yaw input (ClientLocomotion.currentLeanYawAngle, graph input 0x399d81a5): the
// sky-dive banks over -45..45, Swimming_Move and Swimming_Sprint lean over -90..90; a negative value leans the body
// toward its own +x side. Kiln adds the sideways part of the character's velocity to that input: full lean when it
// moves straight sideways at kLeanSpeed or faster, none below kLeanMin, nothing for forward and backward (no clip).
// kiln-game-value: kept: the lean yaw input's hash in the player's graph (an FNV-1a GUID hash, game data; docs/re/npc-internals.md)
constexpr uint32_t kLeanYawInput = 0x399d81a5u;
// kiln-game-value: kept: the blend points of the sky-dive's and the swim's lean in the player's graph (27234833, docs/re/rules.md 10.1)
constexpr float kSkyDiveLean = 45.0f, kSwimLean = 90.0f;
constexpr float kLeanSpeed = 3.0f;  // m/s sideways for a full lean
constexpr float kLeanMin = 0.25f;   // m/s: slower than this is standing still

// The lean (degrees, the input's unit) for a velocity (world x, z: y is up) and the body's rotation quaternion (x, y, z, w;
// its +x axis is the body's side the negative lean leans to). `game` is the game's own lean this pass (its turn lean);
// the sum stays within +-max.
inline float strafe_lean(float vx, float vz, const float q[4], float game, float max) {
    const float x = q[0], y = q[1], z = q[2], w = q[3];
    const float sx = 1.0f - 2.0f * (y * y + z * z), sz = 2.0f * (x * z - w * y);  // the body's +x axis in the world (x, z)
    const float side = vx * sx + vz * sz;
    float lean = 0.0f;
    if (side > kLeanMin || side < -kLeanMin) {
        float f = side / kLeanSpeed;
        f = f > 1.0f ? 1.0f : f < -1.0f ? -1.0f : f;
        lean = -f * max;
    }
    float v = game + lean;
    if (!(v == v)) v = lean;  // a NaN from the game's side
    return v > max ? max : v < -max ? -max : v;
}

// The ranged weapon's gate (server_player_ranged_weapon's "may the weapon act": the actor is Grounded, or already in
// ranged combat; dead, sky diving or sliding stay refused before this test). A character in Kiln's flight counts as on
// the ground there, so a staff casts and a bow draws in the air as on the ground.
inline bool ranged_ready(bool game_answer, bool kiln_flight) { return game_answer || kiln_flight; }

// A rule's vertical speed or sprint factor as the flight uses it: a negative or non-finite value is `fallback`.
inline float vertical(float v, float fallback) { return v >= 0.0f && v <= FLT_MAX ? v : fallback; }

// DynamicLocomotion.inputVelocity.y while flying: `speed` m/s up or down, x `fast` with sprint held (the rule's values,
// vertical() applied; 8 and 2.5 by default). A product past the float range is held at the largest finite speed.
inline float climb(bool jump, bool sneak, bool sprint, float speed = kClimb, float fast = kFast) {
    const float v = (jump ? speed : 0.0f) - (sneak ? speed : 0.0f);
    if (!sprint) return v;
    const float f = v * fast;
    return f > FLT_MAX ? FLT_MAX : f < -FLT_MAX ? -FLT_MAX : f;
}

// The mover's spring-acceleration rows (Locomotion.springAccelerationConfig, after its `enabled` bool): velocityDefault,
// velocityCrouched, strafingDefault, strafingCrouched, four floats each (walk, run, sprint acceleration, braking). The
// mover takes row InSneakMode + 2 x Strafing. A player body's crouched and strafing rows hold -1 for sprint and braking,
// and -1 means "do not steer": the velocity is left as it is. So in the game's sneak mode (the sneak key's own toggle) a
// flight at speed did not answer the sneak key at all, and with no key held it drifted on instead of stopping.
constexpr int kRows = 4, kRowBytes = 16;
constexpr int kRowsMax = 0x40;  // the rows' offset in Locomotion is small (4 on 26430253); a larger one is not this layout
constexpr int kPinnedBytes = kRowsMax + kRows * kRowBytes;

// Fills `out` (kPinnedBytes) so that the mover, given `out` for the Locomotion slot, finds velocityDefault in every row:
// `out` + rows_at + 16 x k is the default row for k = 0..3. The bytes before the rows are copied as they are. False
// (nothing to pin) for a rows offset outside 0..kRowsMax.
inline bool pin_rows(const uint8_t* locomotion, int64_t rows_at, uint8_t* out) {
    if (!locomotion || rows_at < 0 || rows_at > kRowsMax) return false;
    for (int64_t i = 0; i < rows_at; ++i) out[i] = locomotion[i];
    for (int k = 0; k < kRows; ++k)
        for (int b = 0; b < kRowBytes; ++b) out[rows_at + k * kRowBytes + b] = locomotion[rows_at + b];
    return true;
}

}  // namespace flight_math

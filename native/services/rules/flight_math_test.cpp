// SPDX-License-Identifier: MIT
// Host checks of character flight's decisions (flight_math.h).
#include "flight_math.h"

#include <cmath>
#include <cstdio>
#include <cstring>
#include <cstdlib>

namespace {
int failures = 0;
void check(bool ok, const char* message) {
    std::printf("%s %s\n", ok ? "PASS" : "FAIL", message);
    failures += !ok;
}
}  // namespace

int main() {
    using namespace flight_math;
    Actor air;  // airborne, nothing else
    Actor ground;
    ground.grounded = true;

    check(next_state(kFalling, kFalling, true, true, false, air, 0) == kBuildingFlying, "armed and airborne: take off");
    check(next_state(kWalking, kWalking, true, true, false, ground, 0) == kWalking, "armed on the ground: walk (jump to take off)");
    check(next_state(kFalling, kFalling, true, false, false, air, 0) == kFalling, "not armed: the game's fall");
    Actor glide = air;
    glide.gliding = true;
    check(next_state(kFalling, 4, true, true, false, glide, 0) == 4, "the glider stays the game's");
    check(next_state(kBuildingFlying, kBuildingFlying, true, true, false, glide, 0) == kFalling, "opening the glider ends the flight");
    Actor dead = air;
    dead.dead = true;
    check(next_state(kBuildingFlying, kBuildingFlying, true, true, false, dead, 0) == kFalling, "death ends the flight");
    Actor wet = air;
    wet.water = true;
    check(next_state(kBuildingFlying, kBuildingFlying, true, true, false, wet, 0) == kFalling, "water ends the flight");

    check(next_state(kBuildingFlying, kBuildingFlying, true, true, false, air, 0) == kBuildingFlying, "flying stays flying");
    check(next_state(kBuildingFlying, kBuildingFlying, true, true, false, ground, 0) == kBuildingFlying,
          "grounded while not sinking: still flying (hovering low)");
    check(next_state(kBuildingFlying, kBuildingFlying, true, true, false, ground, -kClimb) == kWalking, "grounded while sinking: landed");
    check(next_state(kBuildingFlying, kBuildingFlying, true, false, false, air, 0) == kFalling, "the rule ends in the air: fall");
    check(next_state(kBuildingFlying, kBuildingFlying, false, false, false, air, 0) == kBuildingFlying,
          "a BuildingFlying entity Kiln did not fly (the building spark) is left alone");
    check(next_state(kBuildingFlying, kWalking, true, true, false, air, 0) == kWalking, "a build whose state is not sticky decides itself");

    Actor zone = air;
    zone.near_zone = true;
    check(next_state(kFalling, kFalling, true, true, true, zone, 0) == kFalling, "a forced actor zone bit cannot authorize a raw base-only request");
    check(next_state(kFalling, kFalling, true, true, true, air, 0) == kFalling, "building area only: outside, no take-off");
    check(next_state(kBuildingFlying, kBuildingFlying, true, true, true, air, 0) == kFalling, "building area only: leaving the zone ends it");
    check(!allowed(true, true, zone) && !allowed(true, true, air) && !allowed(false, false, air), "base-only gravity needs the server-authored snapshot too");

    // NoClip: the same flight, at once and everywhere, never landing
    check(next_state(kWalking, kWalking, true, false, false, ground, 0, true) == kBuildingFlying, "NoClip takes off from the ground at once");
    check(next_state(kFalling, kFalling, true, false, false, air, 0, true) == kBuildingFlying, "NoClip takes off in the air");
    check(next_state(kSliding, kSliding, true, false, false, ground, 0, true) == kBuildingFlying &&
          next_state(kSwimming, kSwimming, true, false, false, wet, 0, true) == kBuildingFlying &&
          next_state(kDiving, kDiving, true, false, false, wet, 0, true) == kBuildingFlying,
          "NoClip takes off from a slide and from water");
    check(next_state(4, 4, true, false, false, glide, 0, true) == 4 && next_state(7, 7, true, false, false, air, 0, true) == 7 &&
          next_state(8, 8, true, false, false, air, 0, true) == 8 && next_state(5, 5, true, false, false, air, 0, true) == 5 &&
          next_state(3, 3, true, false, false, air, 0, true) == 3,
          "NoClip leaves the glider, the hook, a wall, a ladder and the game's own flying alone");
    check(next_state(kBuildingFlying, kBuildingFlying, true, false, false, wet, 0, true) == kBuildingFlying, "water does not end NoClip's flight");
    check(next_state(kBuildingFlying, kBuildingFlying, true, false, false, ground, -kClimb, true) == kBuildingFlying,
          "NoClip never lands: grounded while sinking keeps flying");
    check(next_state(kBuildingFlying, kBuildingFlying, true, false, false, dead, 0, true) == kFalling &&
          next_state(kBuildingFlying, kBuildingFlying, true, false, false, glide, 0, true) == kFalling,
          "death and the glider end NoClip's flight");
    Actor climbing = air;
    climbing.climbing = true;
    check(next_state(kBuildingFlying, kBuildingFlying, true, false, false, climbing, 0, true) == kFalling &&
          next_state(kWalking, kWalking, true, false, false, climbing, 0, true) == kWalking,
          "a ladder or a wall ends NoClip's flight and stops its take-off");
    check(next_state(kBuildingFlying, kBuildingFlying, true, false, false, air, 0, false) == kFalling, "NoClip's rule ends in the air: fall");
    check(next_state(kBuildingFlying, kBuildingFlying, true, true, false, ground, -kClimb, false) == kWalking,
          "NoClip ended, character flight still on: it lands as character flight does");
    check(next_state(kBuildingFlying, kBuildingFlying, true, true, false, wet, 0, true) == kBuildingFlying,
          "with both rules, NoClip's wider flight wins in water");
    check(next_state(kWalking, kWalking, false, false, false, ground, 0, true) == kWalking, "an entity without rules never takes off, whatever the flag says");
    check(next_state(kBuildingFlying, kBuildingFlying, true, false, true, air, 0, true) == kBuildingFlying,
          "building area only does not narrow NoClip");
    check(allowed_noclip(true, wet) && !allowed_noclip(true, dead) && !allowed_noclip(false, air) && noclip_takeoff(kWalking) &&
          !noclip_takeoff(kBuildingFlying) && !noclip_takeoff(6), "NoClip's own conditions");

    // the flight key (since 0.2.0-dev.32.37): the rule arms only while the player turned flight on with it
    check(character_flight(true, false, false) && character_flight(true, false, true), "jump take-off (no key): the rule alone arms");
    check(!character_flight(true, true, false) && character_flight(true, true, true), "flight key: armed only while turned on");
    check(!character_flight(false, true, true) && !character_flight(false, false, false), "no rule: never armed, key or not");
    {
        const bool off = character_flight(true, true, false), on = character_flight(true, true, true);
        check(next_state(kFalling, kFalling, true, off, false, air, 0) == kFalling, "flight key off: a jump is a jump (no take-off)");
        check(next_state(kWalking, kWalking, true, on, false, ground, 0) == kWalking,
              "flight key on, on the ground: the game's walking, running and sprinting");
        check(next_state(kFalling, kFalling, true, on, false, air, 0) == kBuildingFlying, "flight key on, airborne: take off");
        check(next_state(kBuildingFlying, kBuildingFlying, true, off, false, air, 0) == kFalling,
              "flight key turned off in the air: the flight ends (it falls)");
        check(next_state(kBuildingFlying, kBuildingFlying, true, on, false, ground, -kClimb) == kWalking,
              "flight key on: sinking onto the ground lands, and flight stays on for the next take-off");
        check(next_state(kWalking, kWalking, true, off, false, ground, 0, true) == kBuildingFlying,
              "the flight key does not touch NoClip: it still takes off at once");
    }

    // the flight's look (since 0.2.0-dev.32.37): locomotion_animation has no case for BuildingFlying
    check(pose_of(0) == Pose::Superman && pose_of(1u << kPoseShift) == Pose::Hover && pose_of(2u << kPoseShift) == Pose::None &&
          pose_of(3u << kPoseShift) == Pose::Levitate && pose_of(~kPoseMask) == Pose::Superman,
          "pose bits: none set is Superman, 1 Hover, 2 None, 3 Levitate, other flags do not count");
    check(kPoseMask == 0xC000000u, "pose bits are KilnRulesPlayer.flags bits 26-27 (KILN_RULES_FLIGHT_POSE_MASK)");
    check(shown_state(kBuildingFlying, true, Pose::Superman, false, false) == kDiving,
          "Superman in the air: the game's diving branch (floating idle, a level swim pitched along the flight)");
    check(shown_state(kBuildingFlying, true, Pose::Hover, false, false) == kSwimming, "Hover in the air: the game's swimming branch");
    check(shown_state(kBuildingFlying, true, Pose::Levitate, false, false) == kDiving &&
          shown_state(kBuildingFlying, true, Pose::Levitate, false, true) == kFalling &&
          shown_state(kBuildingFlying, true, Pose::Levitate, true, true) == kWalking &&
          shown_state(kBuildingFlying, false, Pose::Levitate, false, false) == kBuildingFlying,
          "Levitate uses the action-aware branch only on an owned, airborne flight outside aim");
    check(shown_state(kBuildingFlying, true, Pose::None, false, false) == kBuildingFlying &&
          shown_state(kBuildingFlying, true, Pose::None, true, true) == kBuildingFlying,
          "None: the game's own state, whatever else holds");
    check(shown_state(kBuildingFlying, true, Pose::Superman, true, false) == kWalking &&
          shown_state(kBuildingFlying, true, Pose::Hover, true, true) == kWalking,
          "a low hover that touches the ground: the game's standing and walking (also while aiming: the ground's aim)");
    check(shown_state(kBuildingFlying, true, Pose::Superman, false, true) == kFalling &&
          shown_state(kBuildingFlying, true, Pose::Hover, false, true) == kFalling,
          "aiming a ranged weapon in the air: the game's falling branch (its mid-air aim and air bow overlay)");
    check(shown_state(kBuildingFlying, false, Pose::Superman, false, false) == kBuildingFlying,
          "a BuildingFlying Kiln did not start (the building spark) is shown as it is");
    {
        bool same = true;
        for (uint8_t s = 0; s < kBuildingFlying; ++s)
            same = same && shown_state(s, true, Pose::Superman, false, true) == s && shown_state(s, true, Pose::Hover, true, false) == s &&
                   shown_state(s, true, Pose::Levitate, false, false) == s;
        check(same, "every state other than BuildingFlying is shown as it is (walking, a fall, the glider, water, ladders)");
    }
    check(ranged_ready(false, true) && ranged_ready(true, false) && ranged_ready(true, true) && !ranged_ready(false, false),
          "the ranged weapon's gate: Kiln's flight counts as on the ground; otherwise the game's answer");
    // Superman's body and the sideways lean (flight-anim-2)
    check(superman_state(kDiveIdle) == kSkyDive && superman_state(kDiveMove) == kSkyDive && superman_state(kDiveSprint) == kSkyDive &&
              superman_state(kDiveSuffocating) == kSkyDive,
          "Superman: the Diving branch's locomotion states (underwater swimming) become the sky-dive");
    check(superman_state(0x14ba1e25u) == 0x14ba1e25u && superman_state(kSkyDive) == kSkyDive && superman_state(0) == 0,
          "an action's own state (Diving_Drink_Potion), the sky-dive itself and no state stay");
    {
        const float id[4] = {0, 0, 0, 1};  // no rotation: the body's +x is the world's +x
        check(strafe_lean(kLeanSpeed, 0, id, 0, kSkyDiveLean) == -kSkyDiveLean && strafe_lean(-kLeanSpeed * 2, 0, id, 0, kSkyDiveLean) == kSkyDiveLean,
              "straight sideways at the lean speed or faster: the full lean, toward the side it moves to (negative = +x)");
        check(strafe_lean(0, 5, id, 0, kSwimLean) == 0 && strafe_lean(0.1f, 5, id, 0, kSwimLean) == 0,
              "forward and backward: no lean (no clip); a drift under the dead zone: none");
        check(strafe_lean(kLeanSpeed / 2, 0, id, 10, kSwimLean) == 10 - kSwimLean / 2 && strafe_lean(-kLeanSpeed, 0, id, 80, kSwimLean) == kSwimLean,
              "the game's own (turn) lean is added, and the sum stays within the pose's lean");
        const float yaw90[4] = {0, 0.70710678f, 0, 0.70710678f};  // a quarter turn about y: the body's +x is the world's -z
        const float l = strafe_lean(0, -kLeanSpeed, yaw90, 0, kSkyDiveLean);
        check(l < -kSkyDiveLean + 0.01f, "the side is the body's: turned a quarter, moving along world -z is moving toward its +x");
    }

    check(climb(true, false, false) == kClimb && climb(false, true, false) == -kClimb && climb(true, true, false) == 0,
          "jump climbs, sneak sinks, both hold");
    check(climb(true, false, true) == kClimb * kFast && climb(false, false, true) == 0, "sprint is faster, alone it adds nothing");
    // since 0.2.0-dev.33.23: the rule's speed and sprint factor (KilnRulesPlayer.flight_vertical_speed, _sprint)
    check(kClimb == 8.0f && kFast == 2.5f && climb(true, false, true) == 20.0f && climb(false, true, false) == -8.0f,
          "the defaults are the speeds before the rule: 8 m/s up or down, x2.5 with sprint");
    check(climb(true, false, false, 3.0f, 2.0f) == 3.0f && climb(false, true, false, 3.0f, 2.0f) == -3.0f &&
              climb(true, false, true, 3.0f, 2.0f) == 6.0f && climb(false, true, true, 3.0f, 2.0f) == -6.0f &&
              climb(true, true, true, 3.0f, 2.0f) == 0.0f,
          "a rule's speed climbs and sinks, its sprint factor multiplies it");
    check(climb(true, false, false, 0.0f, 2.0f) == 0.0f && climb(false, true, true, 0.0f, 2.0f) == 0.0f &&
              climb(true, false, true, 3.0f, 0.0f) == 0.0f && climb(true, false, true, 3.0f, 1.0f) == 3.0f,
          "speed 0: no vertical movement; sprint factor 0: none while sprint is held; 1: sprint changes nothing");
    check(climb(true, false, true, FLT_MAX, 4.0f) == FLT_MAX && climb(false, true, true, FLT_MAX, 4.0f) == -FLT_MAX,
          "no upper bound: a product past the float range is held at the largest finite speed");
    check(vertical(3.0f, kClimb) == 3.0f && vertical(0.0f, kClimb) == 0.0f && vertical(-1.0f, kClimb) == kClimb &&
              vertical(NAN, kFast) == kFast && vertical(INFINITY, kClimb) == kClimb &&
              vertical(-INFINITY, kFast) == kFast && vertical(FLT_MAX, kClimb) == FLT_MAX,
          "a negative or non-finite speed or factor is the default; 0 and any finite value stay");
    // the mover's rows (issue #25): every row the game may pick is the body's default row
    uint8_t loco[4 + kRows * kRowBytes]{1};
    const float def[4] = {20, 20, 25, 30}, crouched[4] = {15, 15, -1, -1};
    std::memcpy(loco + 4, def, sizeof def);
    std::memcpy(loco + 4 + kRowBytes, crouched, sizeof crouched);
    uint8_t pinned[kPinnedBytes]{};
    bool all = pin_rows(loco, 4, pinned) && pinned[0] == 1;
    for (int k = 0; k < kRows; ++k) all = all && std::memcmp(pinned + 4 + k * kRowBytes, def, sizeof def) == 0;
    check(all, "pinned rows: velocityDefault in all four, the bytes before them copied");
    check(!pin_rows(loco, -1, pinned) && !pin_rows(loco, kRowsMax + 1, pinned) && !pin_rows(nullptr, 4, pinned),
          "pinned rows: a rows offset outside the layout or no Locomotion pins nothing");

    check(end_until(100) == 100 + kEndTicks, "end window: kEndTicks ticks from the end");
    check(end_owed(kEndTakes, end_until(100), 100) && end_owed(1, end_until(100), 100 + kEndTicks),
          "end window: owed from the end through its last tick, while takes are left");
    check(!end_owed(kEndTakes, end_until(100), 101 + kEndTicks), "end window: not owed after it");
    check(!end_owed(0, end_until(100), 100), "end window: not owed once its takes are spent (or another party took off)");
    check(!end_owed(kEndTakes, 0, 0), "end window: not owed before any end");
    std::printf("flight math: %d failure(s)\n", failures);
    return failures ? EXIT_FAILURE : EXIT_SUCCESS;
}

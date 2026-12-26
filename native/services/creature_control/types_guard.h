// SPDX-License-Identifier: MIT
// kiln.creature_control: the layout guard. Every field the broker reads or writes in a body is resolved by name through
// kiln.types (the game's own reflection, base classes walked) and compared with the layout the contract was written
// against (19d §3, research evidence out/pets/evidence/broker-{types,trigger}-*.json, identical on server 26430253 and
// client 26430625). A path that does not resolve, or resolves elsewhere, lowers creature_control: the broker never
// guesses a nearby field. The footprint paths (pets' placement) are checked and reported without lowering it.
// tests/guard_dump_test.py checks this table against the committed type dumps (sigdb/types/).
#pragma once

#include <cstdint>
#include <string>

#include "services/kiln_types.h"

namespace kcc {

enum class GuardUse : uint8_t {
    Broker = 0,     // the broker reads or writes it: a mismatch lowers creature_control
    Flight = 4,     // guarded flight body and take-off event
    Landing = 5,    // loaded landing envelope and native stop event
    FlightProfile = 6,  // defaults read only at the start of scripted control
    FlightEntry = 7,    // the engine's enter event: only the take-off at a run
    FlightRun = 8,      // the body's touchdown sequence: only the landing at a run
    Attitude = 9,       // the body's rotation: only a flight's pitch and roll
    FlightBody = 10,    // the movement step's config: only a flight's own collision body
    Contact = 11,       // the movement step's result: only what a flying body hit
    Water = 12,         // how the body moves: only that a flight is over in the water
    GroundPivot = 13,   // a turn about a point along the body; leaves direction and gait available
    GroundJump = 3, // the native jump consumer; leaves direction and gait available
    Ground = 2,     // the ground program; leaves the broker available
    Abilities = 14, // giving a taken-over body back moving and turning; leaves the broker available
    Footprint = 1,  // pets' placement footprint: reported, does not lower creature_control
};

struct GuardPath {
    const char* type;    // qualified name of the root type
    const char* path;    // dotted field path ("" = the type's own size; "::Name" = an enum value)
    uint32_t expect;     // offset from the root (enum: the value; size check: the size)
    uint32_t size;       // the leaf's size (0 for enum values and size checks)
    GuardUse use;
    const char* enumeration = nullptr;  // for fields interpreted as enum values or flag masks
    uint8_t kind = KILN_TYPE_ENUM;
};

// guard-table-begin (one entry per line: tests/guard_dump_test.py reads these lines)
inline constexpr GuardPath kGuardPaths[] = {
    {"keen::ecs::SteeringAgent", "", 80, 0, GuardUse::Broker},
    {"keen::ecs::SteeringAgent", "queryId", 0x0, 4, GuardUse::Broker},
    {"keen::ecs::SteeringAgent", "desiredVelocity", 0x8, 12, GuardUse::Broker},
    {"keen::ecs::SteeringAgent", "velocity", 0x1c, 12, GuardUse::Broker},
    {"keen::ecs::ActorInput", "", 456, 0, GuardUse::Broker},
    {"keen::ecs::ActorInput", "triggerContext.sequenceRuntimeId.sequenceId", 0x8, 4, GuardUse::Broker},
    {"keen::ecs::ActorInput", "desiredLocalMoveInput", 0x18c, 12, GuardUse::Broker},
    {"keen::ecs::ActorInput", "desiredWorldMoveInput", 0x198, 12, GuardUse::Broker},
    {"keen::ecs::ActorInput", "desiredWorldLookDirection", 0x1b8, 12, GuardUse::Broker},
    {"keen::ecs::ActorInput", "locomotionSpeed", 0x1c4, 1, GuardUse::Broker, "keen::ecs::LocomotionSpeedSelector"},
    {"keen::ecs::Actor", "currentAction.playbackContext.state", 0x1b1, 1, GuardUse::Broker, "keen::actor::ActionSequenceFlags", KILN_TYPE_BITMASK8},
    {"keen::ecs::Actor", "currentState", 0xbf8, 8, GuardUse::Broker, "keen::actor::StateFlag", KILN_TYPE_BITMASK64},
    {"keen::actor::ActionSequenceFlags", "::IsActive", 0, 0, GuardUse::Broker},
    {"keen::actor::StateFlag", "::IsReadyForGameplay", 50, 0, GuardUse::Broker},
    {"keen::actor::StateFlag", "::Dead", 7, 0, GuardUse::Broker},
    {"keen::actor::StateFlag", "::Flying", 39, 0, GuardUse::Ground},
    {"keen::ecs::Actor", "currentAbilityMask", 0xc00, 4, GuardUse::Abilities, "keen::actor::AbilityFlag", KILN_TYPE_BITMASK32},
    {"keen::actor::AbilityFlag", "::CanMove", 26, 0, GuardUse::Abilities},
    {"keen::actor::AbilityFlag", "::CanRotate", 27, 0, GuardUse::Abilities},
    {"keen::ecs::EnemyFeature", "::Move", 3, 0, GuardUse::Abilities},
    {"keen::ecs::EnemyFeature", "::Rotate", 5, 0, GuardUse::Abilities},
    {"keen::ecs::LocomotionSpeedSelector", "::Zero", 0, 0, GuardUse::Ground},
    {"keen::ecs::LocomotionSpeedSelector", "::Walk", 2, 0, GuardUse::Ground},
    {"keen::ecs::LocomotionSpeedSelector", "::Run", 3, 0, GuardUse::Ground},
    {"keen::ecs::LocomotionSpeedSelector", "::Sprint", 4, 0, GuardUse::Ground},
    {"keen::ecs::ActorInput", "externalTriggerJumpType", 0x179, 1, GuardUse::GroundJump, "keen::actor::JumpType"},
    {"keen::ecs::ActorInput", "externalTriggerJumpTime", 0x180, 8, GuardUse::GroundJump},
    {"keen::actor::JumpType", "::Invalid", 0, 0, GuardUse::GroundJump},
    {"keen::actor::JumpType", "::Default", 1, 0, GuardUse::GroundJump},
    {"keen::actor::StateFlag", "::Grounded", 0, 0, GuardUse::GroundJump},
    {"keen::actor::StateFlag", "::Jumping", 1, 0, GuardUse::GroundJump},
    {"keen::actor::StateFlag", "::Sitting", 9, 0, GuardUse::GroundJump},
    {"keen::ecs::Flying", "", 176, 0, GuardUse::Flight},
    {"keen::ecs::Flying", "maxAcceleration", 0, 4, GuardUse::FlightProfile},
    {"keen::ecs::Movement", "", 80, 0, GuardUse::FlightProfile},
    {"keen::ecs::Movement", "dataStorage", 8, 72, GuardUse::FlightProfile},
    {"keen::ecs::Velocity", "", 12, 0, GuardUse::Flight},
    {"keen::ecs::Velocity", "velocity", 0x0, 12, GuardUse::Flight},
    {"keen::ecs::StartFlyingEvent", "", 16, 0, GuardUse::Flight},
    {"keen::ecs::StartFlyingEvent", "targetId", 8, 4, GuardUse::Flight},
    {"keen::actor::StateFlag", "::Grounded", 0, 0, GuardUse::Flight},
    {"keen::ecs::EnterFlyingStateEvent", "", 16, 0, GuardUse::FlightEntry},
    {"keen::ecs::EnterFlyingStateEvent", "targetId", 8, 4, GuardUse::FlightEntry},
    {"keen::ecs::Flying", "stopFlyingSequence", 20, 16, GuardUse::FlightRun},
    {"keen::ecs::StopFlyingEvent", "", 16, 0, GuardUse::Landing},
    {"keen::ecs::StopFlyingEvent", "targetId", 8, 4, GuardUse::Landing},
    {"keen::ecs::CurrentTransform", "transform.scale", 40, 12, GuardUse::Landing},
    {"keen::ecs::CurrentTransform", "transform.orientation", 24, 16, GuardUse::Attitude},
    {"keen::ecs::MovementColliderConfig", "maxStepHeightVoxels", 8, 4, GuardUse::Landing},
    {"keen::ecs::MovementColliderConfig", "maxStepHeightProps", 12, 4, GuardUse::Landing},
    {"keen::ecs::SlopeConfig", "slopeDefinition.slidingAngle", 4, 4, GuardUse::Landing},
    {"keen::ecs::MovementCollider", "isWorldColliderReady", 4, 1, GuardUse::Flight},
    {"keen::ecs::MovementCollider", "isEnabled", 5, 1, GuardUse::Flight},
    {"keen::ecs::MovementCollider", "results.m_isSet", 80, 1, GuardUse::Flight},
    {"keen::ecs::MovementCollider", "results.m_value.groundDistance", 52, 4, GuardUse::Flight},
    {"keen::ecs::DynamicLocomotion", "state", 0x59, 1, GuardUse::Water, "keen::ecs::LocomotionState"},
    {"keen::ecs::LocomotionState", "::Swimming", 9, 0, GuardUse::Water},
    {"keen::ecs::LocomotionState", "::Diving", 10, 0, GuardUse::Water},
    {"keen::ecs::MovementColliderConfig", "width", 0x0, 4, GuardUse::Footprint},
    {"keen::ecs::MovementColliderConfig", "height", 0x4, 4, GuardUse::Footprint},
    {"keen::ecs::MovementColliderConfig", "", 32, 0, GuardUse::FlightBody},
    {"keen::ecs::MovementColliderConfig", "width", 0, 4, GuardUse::FlightBody},
    {"keen::ecs::MovementColliderConfig", "height", 4, 4, GuardUse::FlightBody},
    {"keen::ecs::MovementColliderConfig", "maxStepHeightVoxels", 8, 4, GuardUse::FlightBody},
    {"keen::ecs::MovementColliderConfig", "maxStepHeightProps", 12, 4, GuardUse::FlightBody},
    {"keen::ecs::MovementCollider", "results.m_value.spheroidNormal", 16, 12, GuardUse::Contact},
    {"keen::ecs::MovementCollider", "results.m_value.groundNormal", 28, 12, GuardUse::Contact},
    {"keen::ecs::MovementCollider", "results.m_value.attachmentEntityId", 56, 4, GuardUse::Contact},
    {"keen::ecs::MovementCollider", "results.m_value.groundVoxelTypeId", 64, 1, GuardUse::Contact},
    {"keen::ecs::MovementCollider", "results.m_value.hasGroundCollision", 73, 1, GuardUse::Contact},
    {"keen::ecs::MovementCollider", "results.m_value.hasSpheroidCollision", 75, 1, GuardUse::Contact},
    {"keen::ecs::PathWalker", "horizontalRadius", 0x38, 4, GuardUse::Footprint},
    {"keen::ecs::PathWalker", "height", 0x3c, 4, GuardUse::Footprint},
    {"keen::ecs::CurrentTransform", "", 56, 0, GuardUse::GroundPivot},
    {"keen::ecs::CurrentTransform", "transform.position", 0, 24, GuardUse::GroundPivot},
    {"keen::ecs::CurrentTransform", "transform.orientation", 24, 16, GuardUse::GroundPivot},
    {"keen::ecs::LastTransform", "transform.position", 0, 24, GuardUse::GroundPivot},
    {"keen::ecs::MovementVector", "", 24, 0, GuardUse::GroundPivot},
    {"keen::ecs::MovementVector", "velocity", 0, 12, GuardUse::GroundPivot},
    {"keen::ecs::MovementVector", "movement", 12, 12, GuardUse::GroundPivot},
    {"keen::ecs::NetworkMovementVelocity", "", 16, 0, GuardUse::GroundPivot},
    {"keen::ecs::NetworkMovementVelocity", "speed", 0, 4, GuardUse::GroundPivot},
    {"keen::ecs::NetworkMovementVelocity", "direction", 4, 12, GuardUse::GroundPivot},
};
// guard-table-end

// What the broker uses, as the guard resolved it (equal to the table when `broker_ok`).
struct Layout {
    uint32_t steering_size = 80, steering_query_id = 0, steering_desired_velocity = 8, steering_velocity = 0x1c;
    uint32_t input_size = 456, input_trigger_sequence = 8, input_trigger_sequence_size = 4;
    uint32_t input_local_move = 0x18c, input_world_move = 0x198, input_look = 0x1b8, input_speed = 0x1c4;
    uint32_t actor_play_state = 0x1b1, actor_state = 0xbf8, actor_abilities = 0xc00;
    uint32_t bit_active = 0, bit_ready = 50, bit_dead = 7;
    uint32_t collider_world_ready = 4, collider_enabled = 5, collider_ground_distance = 52, collider_result_set = 80;
    uint32_t transform_scale = 40, orientation = 24;
    uint32_t transform_size = 56, position = 0;
    uint32_t vector_size = 24, moved_velocity = 0, moved_by = 12;           // MovementVector
    uint32_t network_size = 16, network_speed = 0, network_direction = 4;  // NetworkMovementVelocity
    uint32_t step_voxels = 8, step_props = 12, sliding_angle = 4;  // MovementColliderConfig, SlopeConfig
    uint32_t config_size = 32, config_width = 0, config_height = 4;
    // MovementCollider.results
    uint32_t hit_normal = 16, ground_normal = 28, ground_entity = 56, ground_voxel = 64, has_ground = 73, has_hit = 75;
    uint32_t locomotion_state = 0x59, swimming = 9, diving = 10;   // DynamicLocomotion
};

struct GuardResult {
    bool broker_ok = false;     // every Broker path matched
    bool flight_ok = false;
    std::string flight_why;
    bool landing_ok = false, flight_profile_ok = false, flight_entry_ok = false, flight_run_ok = false;
    bool attitude_ok = false;
    bool flight_body_ok = false, contact_ok = false, water_ok = false;
    bool pivot_ok = false;
    bool jump_ok = false;
    std::string jump_why;
    bool abilities_ok = false;  // every Abilities path matched
    std::string abilities_why;
    bool ground_ok = false;     // every Ground path matched
    std::string ground_why;
    bool footprint_ok = false;  // every Footprint path matched
    uint32_t matched = 0, total = 0;
    std::string line;           // every path with "ok" or what was found, for kiln.log
    std::string why;            // the first Broker mismatch, empty when broker_ok
};

// Runs the guard against kiln.types (any thread; the type table is immutable). types NULL: nothing matches.
GuardResult run_guard(const KilnTypesApi* types, Layout* out);
void log_guard(const KilnApi* api, KilnOwner owner, const GuardResult& guard);

}  // namespace kcc

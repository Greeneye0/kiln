// SPDX-License-Identifier: MIT
// kiln.creature_control: what the parts of kiln-creature-control.dll share (the broker, its world program, the service
// glue). Private to this DLL target; 19d-pets' native sources link into the same target and include it.
#pragma once

#include <atomic>
#include <cstddef>
#include <cstdint>
#include <string>
#include <vector>

#include "kiln_api.h"
#include "registry.h"
#include "services/kiln_world.h"
#include "types_guard.h"

namespace kcc {

extern const KilnApi* g_api;
extern KilnOwner g_owner;
extern Broker* g_broker;  // process lifetime
extern Layout g_layout;   // as the types guard resolved it

void logf(int32_t level, const char* fmt, ...);
bool on_tick();

inline bool has_template_component_api(const KilnWorldApi* w) {
    return w && w->header.size >= offsetof(KilnWorldApi, template_component) + sizeof(w->template_component) &&
           w->template_component;
}

// program.cpp: the broker's serial world program (SYSTEM, host only, other-write ActorInput and SteeringAgent).
// Registered once from on_ready; executes the ops each Pre hands it, in the step that follows.
bool program_register(const KilnWorldApi* world, std::string* why);
KilnResult control_phase();  // a server tick outside a program update, wrap or system hook
// KILN_PROGRAM_* (PENDING before the first server world registers its programs); *engine_id: the program's id in the
// world while ACTIVE, else 0
uint32_t program_state(uint32_t* engine_id = nullptr);
// ground.cpp: the source-independent input program and its per-world capability.
constexpr char kGroundRow[] = "creature_control.ground";
bool ground_program_register(const KilnWorldApi* world, std::string* why);
void ground_program_update(uint64_t epoch, uint32_t broker_program_id, uint64_t step);
bool ground_shape(KilnEntity entity);
bool ground_lifetime_ready();
bool ground_ready(uint64_t epoch);
KilnResult ground_submit(KilnOwner owner, const KilnGroundDriveCommand* command, uint32_t* result);
bool ground_jump_init(const KilnWorldApi* world);
void ground_jump_pre(uint64_t epoch, const KilnTickInfo* tick);
bool ground_jump_supported(KilnEntity entity);
void ground_jump_queue(KilnOwner owner, const KilnControlBodyKey& key, KilnHandle lease, uint64_t sequence);
void jump_report(uint32_t reason, const std::string& why);
void ground_report(uint32_t reason, const std::string& why);
bool world_stopping(uint64_t epoch);
bool flight_runtime_allowed();

bool flight_register(const KilnWorldApi* world, bool landing_layout, bool profile_layout, bool entry_layout,
                     bool run_layout, bool attitude_layout, bool body_layout, bool contact_layout,
                     bool water_layout, std::string* why);
void flight_pre(uint64_t epoch, uint32_t broker_program_id, const KilnTickInfo* tick, uint64_t sim_ns);
bool flight_owns_body(KilnEntity entity);
// A take-off at a run waits for the engine to fly: the ground drive repeats its newest order until then.
bool flight_entering(KilnEntity entity);
void flight_reset_for_test();
KilnResult flight_start(KilnOwner owner, const KilnFlightAuthority*, const KilnFlightProfile*, KilnFlightState*);
KilnResult flight_submit(KilnOwner owner, const KilnFlightCommand*, uint32_t*);
KilnResult flight_inspect(KilnOwner owner, const KilnFlightAuthority*, KilnFlightState*);
KilnResult flight_land(KilnOwner owner, const KilnFlightAuthority*, const KilnVec3*, KilnFlightState*);
// "No" (0 is ACCEPTED), as far as the caller's size reaches: set before anything can return an error.
void no_answer(KilnFlightState* out);
void no_answer(uint32_t* result);
void no_answer(KilnFlightReading* out);
void no_answer(KilnLandingCheck* out);
KilnResult flight_take_off(KilnOwner owner, const KilnFlightAuthority*, const KilnFlightTakeOff*, KilnFlightState*);
KilnResult flight_submit_velocity(KilnOwner owner, const KilnFlightVelocity*, uint32_t*);
KilnResult flight_read(KilnOwner owner, const KilnFlightAuthority*, KilnFlightReading*);
KilnResult flight_check_landing(KilnOwner owner, const KilnFlightAuthority*, const KilnFlightLanding*, KilnLandingCheck*);
KilnResult flight_land_checked(KilnOwner owner, const KilnFlightAuthority*, const KilnFlightLanding*, KilnLandingCheck*);
KilnResult flight_cancel_landing(KilnOwner owner, const KilnFlightAuthority*, KilnFlightState*);
void flight_profiles_report(uint32_t reason, const std::string& why);
void landing_report(uint32_t reason, const std::string& why);
void flight_report(uint32_t reason, const std::string& why);
void ridden_report(uint32_t reason, const std::string& why);
void flight_body_report(uint32_t reason, const std::string& why);

void program_publish(std::vector<Op>&& ops);  // replaces what the program has not run yet
struct ProgramCounters {
    uint64_t runs, zeroed, removed, added, failed;
};
ProgramCounters program_counters();

// inject.cpp: the native-only test surface, on only with the lab switch kiln/data/kiln.creature_control/inject.
void inject_init();

// control.cpp, for the pets module (dev.32): the server world's epoch (0: none) and whether an entity exists in it (tick).
uint64_t server_epoch();
bool body_exists(KilnEntity e);

// pets_service.cpp: kiln.pets v1, the native safety module of Kiln.Pets in this same DLL.
void pets_register(const KilnApi* api, KilnOwner owner);
void pets_pre(uint64_t epoch, uint64_t step);

}  // namespace kcc

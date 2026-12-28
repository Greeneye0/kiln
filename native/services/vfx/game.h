// SPDX-License-Identifier: MIT
// kiln.vfx: the real game (game.cpp) and the simulated one (sim.cpp), both behind kvx::Game (core.h).
#pragma once
#include "core.h"

namespace kvx {

// Resolves symbols and installs the hooks: the guard (features vfx.guard), the FxController capture and calls (vfx.play). nullptr:
// the guard's signatures did not resolve; nothing was hooked and the service stays off.
Game* real_game(const KilnApi* api, KilnOwner owner);
// kiln/config/vfx.json "trace": log every VFX the game creates within `seconds` of a play from Kiln (0 = off). Call before real_game.
void real_game_trace(double seconds);

// A simulated game: its own registered set (sim_known), FX pool, an entity that exists and one that goes away. For tests and
// labs (kiln/config/vfx.json "sim"), so the whole path from Kiln.Vfx to the game's door runs without a client.
Game* sim_game();
// Host-test controls for the simulated resource table (reset with capacity kSimKnown).
void sim_resource_table(uint64_t capacity, bool shrink_between_reads = false);

void sim_update();  // one simulated FxController update
unsigned sim_culling_reads();
unsigned sim_culling_writes();
uint64_t sim_params_applied();
void sim_last_param(uint32_t* hash, uint32_t* type, float* first_float);
uint64_t sim_preloads();
// The effects' data store of the simulated game (data_store.h): further VFX it knows, what each takes (-1: not known, as at first),
// what preloads may hold (no limit at first), what data_use answers (null: nothing, as at first), and what an effect still needs.
void sim_add_known(const uint8_t guid[16]);
void sim_set_data_bytes(int64_t bytes);
void sim_set_data_missing(uint32_t bytes);
void sim_set_hold_limit(uint32_t bytes);
void sim_set_data_use(const datastore::Use* use);
FxParams sim_last_start_params();  // the parameter block of the last simulated start
FxTiming sim_last_start_timing();  // and its timing (since 1.0)
void sim_advance(int64_t ns);      // the simulated game's clock jumps that far ahead (since 1.0)
// Vfx.Move in the simulated game (since 0.2.0-dev.32.12): its VfxSetTransform calls, the last one, the transform of the last start
// at a position, whether it can move (on by default), and every live FX given a new instance (the FxController re-creating one).
uint64_t sim_moves();
void sim_last_move(uint32_t* instance, WorldTransform* t);
WorldTransform sim_last_start_transform();
void sim_set_can_move(bool on);
void sim_set_usage_missing(bool missing);
void sim_renew_instances();
// Every live FX without an instance gets its first one (the FxController's retried start succeeding at last, as an attachment that
// resolves late), from its start block. Since 1.0.
void sim_give_instances();
// The 64-byte parameter block of a live simulated instance, as the game keeps it at slot+0x74 (since 1.0): it starts as the start block
// (or the VFX's defaults), VfxSetParameter writes it by the game's rule, and a new instance starts from the start block again.
bool sim_instance_block(uint32_t instance, uint32_t out[16]);

// The GUIDs the simulated game has registered, in the game's byte order: Guid 5f5f5f5f-0000-4000-8000-00000000000<n + 1>. The first
// has a kill time of 10 s and no parameters, the second kill time 0, duration 2 and lifetime 1.5 (a 3.5 s one-shot) and a "color", magenta by default.
// The third (since 1.0) is as kiln-vfxcook builds one: Kiln's per-play parameters and nothing about how long it runs.
constexpr int kSimKnown = 3;
void sim_known_guid(int n, uint8_t out[16]);

// Entities of the simulated world: this one always exists at (1, 2, 3); the next goes away 30 updates after it is first asked for.
constexpr uint32_t kSimEntity = 0x70000001u;
constexpr uint32_t kSimEntityGoes = 0x70000002u;
// This one exists, but its slots never resolve: the start keeps retrying and no instance comes, as on a body without that slot.
constexpr uint32_t kSimEntityNoSlot = 0x70000003u;
// The entity the simulated host's server world has (0: none, or a joined client), and whether the client's world has it too. Since 1.0.
void sim_set_server_entity(uint32_t entity, bool client_has_it);
unsigned sim_server_asks();  // how often the server's world was asked for an entity

}  // namespace kvx

// SPDX-License-Identifier: MIT
// kiln.rules' creative hooks (creative.cpp) and the few things they take from rules.cpp. Internal to the service.
#pragma once
#include <cstdint>
#include <string>

#include "game_functions/rules.g.h"
#include "kiln_api.h"
#include "services/kiln_rules.h"

// rules.cpp gives creative.cpp the rule snapshots and its log.
namespace kiln_rules_bridge {
bool rules_of(uint32_t entity, KilnRulesPlayer* out);  // the server world's per-entity rules (false: defaults)
bool local_rules(KilnRulesPlayer* out);                // the local player's rules (client)
void log(int level, const char* text);
// Lock-free hints for hooks that run for every actor: may `entity` have server rules (a player id, or an extra id as
// set), and published flags (character flight and NoClip only while at least one snapshot carries them).
bool may_have_rules(uint32_t entity);
uint32_t flags_seen();
// The index of `entity`'s extra slot (a player character that is not a player: a lab's), or -1. Lock-free.
int extra_slot(uint32_t entity);
// The rules of the player a build cursor is about (cursor.cpp): its context's first qword is the ProgramContext; the
// server world's per-entity rules, else the local player's (false: no rules, defaults).
bool cursor_rules(void* cursor_ctx, KilnRulesPlayer* out);
bool any_altar_rules();
// The rules of a program's current entity (falls.cpp), looked up as the glider's are (rules.cpp glide_rules): the
// server world's per-entity rules, else the local player's for the local player (false: no rules, defaults).
bool program_rules(void* program_ctx, KilnRulesPlayer* out);
bool actor_gliding(void* actor);  // the Actor is gliding (its HangGliding state; falls.cpp leaves gliders to GlideSink)
// Exact live counts, lock-free: some snapshot carries KILN_RULES_NO_GLIDER / a fall_speed other than 1 now.
bool any_no_glider();
bool any_fall_speed();
bool any_air();  // some snapshot carries AIR_JUMPS or an air_jump_speed now
bool any_updraft();  // some snapshot carries UPDRAFTS now
bool any_landing_roll();  // some snapshot carries NO_LANDING_ROLL now
bool any_glide_turn();    // some snapshot carries a glider turn factor (plain or while Back is held) other than 1 now
bool any_glide_dive();    // some snapshot carries GLIDE_DIVE_ON_HELD now
uint32_t program_entity(void* program_ctx);  // a program's current entity (0: none)
// The glider's gravity tap is armed (rules.cpp sync_rule_hooks): FallSpeed's top speed waits for its falling gravity.
bool fall_gravity_armed();
bool any_tool_radius();  // some snapshot carries a tool radius other than 1 now (tuning.cpp's fast path)
// The local player's entity id in this game (kiln.client's state), 0 when there is none (a dedicated server, no world).
uint32_t local_entity();
void set_local_rules_hook(void (*fn)());
}  // namespace kiln_rules_bridge

struct KilnTypesApi;
namespace kiln_rules_tuning {
// Tool tuning (tuning.cpp, tool_tuning.h; features rules.tool_radius and rules.mine_any; docs/re/rules.md 4.1). Called
// from on_ready (kiln.types loads after kiln.rules): resolves the build's names and, for the radius, links TerraformImpact
// under its own owner (kiln.rules.tuning), ordered before kiln.tools, kiln.gameplay and kiln.rules. `dig`: rules.dig's
// hooks are in (mine any answers inside its terrain damage hook). Returns the KILN_RULES_HOOK_TOOL_RADIUS /
// KILN_RULES_HOOK_MINE_ANY bits that are on; `off` says why one is not.
uint32_t install(const KilnApi* api, const KilnTypesApi* types, bool dig, std::string& off);
// Mine any, for rules.cpp's terrain damage hook (a player whose rules carry KILN_RULES_MINE_ANY): `r` is the game's
// answer for `hardness`. When it refused the material (an error) or the tool deals it no damage, ask(ctx, h) asks the
// game again for each softer category, hardest first, and the first answer with damage is returned; with none, the
// game's own answer is asked for again and returned. Mine any off (no names on this build): `r` as it is.
uint8_t* mine_any(uint8_t* r, uint8_t hardness, uint8_t* (*ask)(void* ctx, uint8_t hardness), void* ctx);
uint64_t scaled();
uint64_t skipped();
uint64_t mines();
uint64_t faults();
}  // namespace kiln_rules_tuning

namespace kiln_rules_creative {
// True when Creative Mode (the Flame mod "creative") runs in this process (kiln.flame; logged once, stays true).
bool flame_creative();
// Installs what this build has (since 0.2.0-dev.32.37 also while Creative Mode runs); `off` collects what is off (for status). Returns
// KILN_RULES_HOOK_* bits. Called at the first world (kiln.flame answers only after every plugin's on_ready).
uint32_t install(const KilnApi* api, KilnOwner owner, std::string& off);
// rules.cpp's payment hook asks this for every payment that is not the storage upgrade's: true = answer "paid".
bool pay_free(uintptr_t ret, void* tx, uint32_t owner);
// rules.cpp could not hook the payment: free crafting goes off (the second payer too).
void pay_hook_failed();
KilnResult KILN_CALL map_reveal(uint32_t mode, float radius);
void reset_map();  // client world lifecycle; object addresses may be reused by the next world
KilnResult KILN_CALL creative_status(KilnRulesCreative* out);
}  // namespace kiln_rules_creative

namespace kiln_rules_flight {
void reset();                // forget local identity and flight ownership before ids/objects can be reused
// A world event (KilnWorldEvent's event, kind and session; whether the core sees world stops): flight.cpp says when
// flight ownership is forgotten and when only the cached local identity is.
void world(uint32_t event, uint32_t kind, uint32_t session, bool stops_seen);
void refresh();
// Character flight's three hooks (flight.cpp; feature rules.flight), also while Creative Mode runs. Returns
// KILN_RULES_HOOK_FLIGHT or 0 (`off` says why). Called with the creative hooks, at the first world.
uint32_t install(const KilnApi* api, KilnOwner owner, std::string& off);
void counters(uint64_t* takeoffs, uint64_t* landings, uint64_t* ends, uint64_t* faults);
// For noclip.cpp, on a program thread: `dyn` (an entity's DynamicLocomotion) is in a flight Kiln started, and the rules
// of `ctx`'s entity carry NoClip now (the server world's per-entity rules, or the local player's in a joined client's
// prediction). Fills `entity`. False before flight's hooks are installed.
bool noclip_flight(void* ctx, const uint8_t* dyn, uint32_t* entity, bool* faulted = nullptr);
// For flight_pose.cpp, on a program thread: `dyn` (an entity's DynamicLocomotion) is in BuildingFlying in a flight Kiln
// started (read-only: a record the state hook has not followed yet answers false). `rules` gets the rules of `ctx`'s
// entity (zero when it has none now). False before flight's hooks are installed.
bool kiln_flight(void* ctx, const uint8_t* dyn, KilnRulesPlayer* rules, bool* faulted = nullptr);
}  // namespace kiln_rules_flight

namespace kiln_rules_flight_pose {
// How a character in Kiln's flight looks, and the ranged weapon in it (flight_pose.cpp; features rules.flight_pose,
// rules.flight_levitate and rules.flight_ranged; docs/re/rules.md 10). Installed only with character flight's hooks, at the
// first world. Returns KILN_RULES_HOOK_FLIGHT_POSE / KILN_RULES_HOOK_FLIGHT_RANGED for what is in (`off` says why not).
uint32_t install(const KilnApi* api, KilnOwner owner, bool flight, std::string& off);
// Steps whose animation was shown another state, locomotion-mode ids that followed it, ranged weapon tests answered
// "ready" for a flying character, and faults (each counted, the game's own decision standing).
void counters(uint64_t* shown, uint64_t* modes, uint64_t* ranged, uint64_t* faults);
}  // namespace kiln_rules_flight_pose

namespace kiln_rules_noclip {
// NoClip's hook on the character's collision step (noclip.cpp; feature rules.noclip; docs/re/rules.md section 8).
// Installed only with character flight's hooks (`flight`: they are in): a character without collision that cannot fly
// falls through the world. Returns KILN_RULES_HOOK_NOCLIP or 0 (`off` says why).
uint32_t install(const KilnApi* api, KilnOwner owner, bool flight, std::string& off);
void reset();  // world lifecycle: entity ids start over
void tick();   // once per tick of the side that simulates (the server's; a joined game's client tick): ages "active"
KilnResult KILN_CALL state(KilnEntity entity, KilnRulesNoClip* out);
}  // namespace kiln_rules_noclip

struct KilnTypesApi;

namespace kiln_rules_cursor {
uint32_t install_altar(const KilnApi* api, KilnOwner owner, const KilnTypesApi* types, bool stored, bool reported);
// The build cursor's refusal flags (keen::ecs::CursorFlag) each rule waives: the build's own bit numbers, from its
// reflection (game_bits.h, resolved in on_ready; 27054986 renumbered the enum). Until then, or for a name the build
// lacks, a waiver clears nothing.
uint32_t waived(const KilnRulesPlayer& rules);  // the bits these rules clear
// The cursor waivers' mid hook (cursor.cpp; feature rules.cursor) where the game stores the flags
// (rules/CursorFlagsStored), never at the function's entry: other mods find that function by its first bytes. True when
// it is in (installed at load, with the other building hooks).
bool install(const KilnApi* api, KilnOwner owner);
// The later sites (0.2.0-dev.32.2): right after the function's collider query (rules/CursorFlagsOccupied, feature
// rules.cursor_occupied) and in the server world's cursor program after it takes the bits the player's game reported
// (rules/CursorReported, feature rules.cursor_reported). The KILN_RULES_HOOK_CURSOR_* bits that are in; `off` says why not.
uint32_t install_late(const KilnApi* api, KilnOwner owner, bool occupied, bool reported, std::string& off);
uint64_t cleared();  // cursor checks a rule changed
uint64_t faults();
}  // namespace kiln_rules_cursor

namespace kiln_rules_view_ranges {
// Client HUD only: local viewer's compass, nameplate and two near-flag thresholds. Each site is optional independently;
// returns its KILN_RULES_HOOK_PLAYER_* bits, with missing sites in `off`. A dedicated server installs nothing.
uint32_t install(const KilnApi* api, KilnOwner owner, std::string& off);
void sync();
}  // namespace kiln_rules_view_ranges

namespace kiln_rules_steer {
// Glider steering's mid hook (steer.cpp; feature rules.glide_steer). Returns KILN_RULES_HOOK_GLIDE_STEER (steering is
// available) or 0 (`off` says why). Called at boot with the other gliding hooks; it resolves and checks everything but
// places nothing.
uint32_t install(const KilnApi* api, KilnOwner owner, std::string& off);
void world_started();  // the first world started (on_world)
// On the tick thread (on_pre): places the hook once, after the first world, when a rule set has asked for GlideSteer.
// 1 placed now, -1 placing failed (steering stays off), 0 nothing to do.
int tick();
bool active();  // the hook is installed: GLIDE_STEER steers
// The glide wrap's steering form (rules.cpp glide_pre: GLIDE_BOOST along the nose, no altitude hold at sink 0) for a
// player's rules and PlayerInput: GLIDE_STEER, the hook installed, and the input mode the hook steers (0).
bool steers(const KilnRulesPlayer& r, const uint8_t* player_input);
uint64_t steered();
uint64_t faults();
}  // namespace kiln_rules_steer

namespace kiln_rules_falls {
// NoGlider's and FallSpeed's mid hooks (falls.cpp; features rules.no_glider, rules.fall_speed; docs/re/rules.md 7.2,
// 7.3). Called at boot after the gliding hooks (`glide`: they are in; the falling gravity rides on the glider's gravity
// hook, so FallSpeed needs them); resolves and checks everything, places nothing. Returns the KILN_RULES_HOOK_NO_GLIDER /
// KILN_RULES_HOOK_FALL_SPEED bits that are available; `off` says why one is not.
uint32_t install(const KilnApi* api, KilnOwner owner, bool glide, std::string& off);
void world_started();  // the first world started (on_world)
// On the tick thread (on_pre): places each hook once, after the first world, when some snapshot carries its rule.
// Returns the bits whose placing failed now (that rule stays off).
uint32_t tick();
bool active(uint32_t hook_bit);  // that hook is placed
// The falling gravity (rules.cpp's gravity hook, for an Actor that is not gliding, inside its guard): gravity = the
// gravity the game picked, programCtx = the ProgramContext, frameBase = rbp.
void gravity(kiln::gate::functions::rules::gravityApplyVelocityActor::tap_glideGravity::ModifyEvent& ev);
uint64_t blocked();  // steps a glider was kept closed
uint64_t falls();    // steps a top falling speed was scaled
uint64_t faults();
}  // namespace kiln_rules_falls

namespace kiln_rules_air {
// AirJumps' and AirJumpSpeed's mid hooks (air.cpp; feature rules.air_jumps; docs/re/rules.md 7.4). Boot: resolves and
// checks, places nothing. Returns the KILN_RULES_HOOK2_AIR_JUMPS bit when available; `off` says why not.
uint32_t install(const KilnApi* api, KilnOwner owner, std::string& off);
void world_started();  // the first world started (on_world)
// On the tick thread: the hooks are in while, after the first world, some snapshot carries the rule. 1: placed or taken
// out now; -1: placing failed now (the rule stays off).
int tick();
bool placed();
uint64_t jumps();  // jumps in the air a rule's player took
uint64_t faults();
}  // namespace kiln_rules_air

namespace kiln_rules_updraft {
// UpdraftsPerFlight's two mid hooks (updraft.cpp; feature rules.updrafts; docs/re/rules.md 7.5). Boot: resolves and
// checks, places nothing. Returns the KILN_RULES_HOOK2_UPDRAFTS bit when available; `off` says why not.
uint32_t install(const KilnApi* api, KilnOwner owner, std::string& off);
void world_started();  // the first world started (on_world)
// On the tick thread: the hooks are in while, after the first world, some snapshot carries the rule. 1: placed or taken
// out now; -1: placing failed now (the rule stays off).
int tick();
bool placed();
uint64_t updrafts();  // updrafts a rule's player started
uint64_t faults();
}  // namespace kiln_rules_updraft

namespace kiln_rules_roll {
// NoLandingRoll's two mid hooks (roll.cpp; feature rules.landing_roll; docs/re/rules.md 7.6). Boot: resolves and checks,
// places nothing. Returns the KILN_RULES_HOOK2_LANDING_ROLL bit when available; `off` says why not.
uint32_t install(const KilnApi* api, KilnOwner owner, std::string& off);
void world_started();  // the first world started (on_world)
// On the tick thread: the hooks are in while, after the first world, some snapshot carries the rule. 1: placed or taken
// out now; -1: placing failed now (the rule stays off).
int tick();
bool placed();
uint64_t rolls();  // rolls left out by a rule
uint64_t faults();
}  // namespace kiln_rules_roll

namespace kiln_rules_glide_input {
// GlideTurn's turn factors and dive on a held forward stick (glide_input.cpp; features rules.glide_turn, rules.glide_dive;
// docs/re/rules.md 7.7). One mid hook each. Boot: resolves and checks, places nothing. Returns the
// KILN_RULES_HOOK2_GLIDE_TURN and _DIVE bits of what is available; `off` says why not.
uint32_t install(const KilnApi* api, KilnOwner owner, std::string& off);
void world_started();  // the first world started (on_world)
// On the tick thread: each hook is in while, after the first world, some snapshot asks for it. 1: placed or taken out
// now; -1: placing failed now (lost() says which bits are gone).
int tick();
uint32_t lost();  // KILN_RULES_HOOK2_GLIDE_* bits whose hook could not be placed
bool turn_placed();
bool dive_placed();
uint64_t turns();  // yaw steps a rule's turn factor changed
uint64_t dives();  // glides whose held forward stick a rule let dive
uint64_t faults();
}  // namespace kiln_rules_glide_input

namespace kiln_rules_landing {
// The landing read (landing.cpp; feature rules.landing; since 0.2.0-dev.32.17): resolves the sigdb half at boot (`off`
// says why not); resolve() finishes it from on_ready, once kiln.types answers, and returns KILN_RULES_HOOK_LANDING when
// the build's reflection agrees. Nothing is hooked or written.
uint32_t install(const KilnApi* api, std::string& off);
uint32_t resolve(const KilnTypesApi* types, std::string& off);
bool on();
KilnResult KILN_CALL read(KilnEntity entity, KilnRulesLanding* out);  // kiln_rules.h landing()
}  // namespace kiln_rules_landing

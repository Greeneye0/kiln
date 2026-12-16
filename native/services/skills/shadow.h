// SPDX-License-Identifier: MIT
// kiln.skills shadow table: unlock state of skill-tree nodes past the game's caps (index >= 256 or no level byte),
// kept by Kiln and answered through hooks on the game's own skill functions (shadow.cpp; docs/kiln/services/skills.md).
#pragma once
#include <cstdint>
#include <memory>
#include <string>
#include <vector>

#include "kiln_api.h"
#include "kiln_skills.h"
#include "save_repair.h"
#include "tree.h"

namespace kiln::skills::shadow {

// Resolves the symbols and installs the hooks (kiln_plugin_main). Returns true when the server-side set is complete.
bool init(const KilnApi* api, KilnOwner owner);
// on_ready: kiln.world (players' component addresses) and kiln.client (the local player on a client).
void ready();
// 1 server-side hooks on, 2 also the client's screen hook, 0 off.
uint32_t level();
std::string why_off();
// Before a build that may place shadow nodes: arms the hooks as if it did and keeps them armed until set_tree. True when
// they are in (level 1, or 2 on a client): only then may the build place nodes past the game's caps.
bool prepare_tree();
// The shadow nodes (and native repair graph, for bidirectional bridges) of the tree Kiln serves now (after each build).
void set_tree(const std::vector<ShadowNode>& nodes, std::shared_ptr<const repair::Graph> native = nullptr);
// Server world Pre (tick thread): which component addresses belong to which player.
void pre_server();
// Server world stopping (tick thread): logs how often pre_server walked the entity map; the next world walks at once.
void server_world_stopping();
// Client world Pre (main thread): the local player's addresses.
void pre_client();
// Client world stopping: forgets client addresses and clears any remote-server bridge override.
void client_world_stopping();
// Login guard: a shadow node's id found in a player's UnlockedSkillNodes (component at `unlocked`) moves into the table.
bool migrate(const void* unlocked, uint32_t node, uint8_t level_byte);
bool is_shadow(uint32_t node);
// kiln#323: bidirectional shadow <-> game skill bridges.
// bridges_enabled(): true when the local server/host TreeConnected hook is active and unfaulted.
bool bridges_enabled();
// shadow_to_native_blocked(): true on a client SKILLS page when shadow -> native links must not unlock or anchor
// native nodes (e.g., server bridges are unavailable/faulted or connected to an older 33.x server).
bool shadow_to_native_blocked();
// The game's join check of `unlocked` should wait a step so the player's carried shadow table can load (bridges on)
// or pre_server() can map the entity (pre-33.4 shadow migration).
bool shadow_login_waits(const void* unlocked);
// Login repair plan considering the player's current shadow levels (carried + migrated) when bridges are active.
repair::Plan repair_plan(const repair::Graph& graph, const void* unlocked, const uint32_t* ids,
                         const uint8_t* level_bytes, int slots);
repair::Plan repair_plan_for_entity(const repair::Graph& graph, uint32_t world, KilnEntity e,
                                    const uint32_t* ids, const uint8_t* level_bytes, int slots);
KilnResult t_bridge_state(int32_t set, int32_t val, int32_t* out_active);
// The game's join check runs on this thread while on: PointsSpent counts native nodes only, so shadow costs can never
// make the game reset a valid native tree. Kiln.Skills checks the shadow nodes' budget itself (GameShadow.CheckBudget).
void native_costs_only(bool on);

// Skill unlock cost (PlayerRules.SkillCost; cost_ledger.h): what the cost hooks read of a game node (SkillNodeById: the
// price F::cost, F::max_level, F::level_index); skills.cpp sets the reader once.
struct NativeNode {
    uint16_t cost = 0;
    uint8_t max = 0;          // 0: a node without levels
    uint8_t level_index = 0;  // its byte in PlayerSkillsUi's levels (a node with levels)
};
void set_native_cost(bool (*fn)(uint32_t id, void* tree, NativeNode* out));
// The game's join check of the list at `unlocked` (an UnlockedSkillNodes) should wait a step: Kiln.Rules keeps skill cost
// records (cost_wait) and has not given this player's yet (cost_paid_set), for up to 10 s. The login guard then answers
// the game's own "not ready yet" (as while the player's knowledge loads), and the game asks again next step.
bool login_waits(const void* unlocked);
KilnResult t_cost_wait(int32_t on);
KilnResult t_cost_forget(uint32_t world, KilnEntity e);
KilnResult t_cost_set(uint32_t world, KilnEntity e, float factor);
KilnResult t_cost_paid(uint32_t world, KilnEntity e, KilnSkillsPaid* out, uint32_t cap, uint32_t* n);
KilnResult t_cost_paid_set(uint32_t world, KilnEntity e, const KilnSkillsPaid* in, uint32_t n);
KilnResult t_cost_discount(uint32_t world, KilnEntity e, int32_t* out);
KilnResult t_cost_client(float factor, int32_t discount);
uint64_t t_cost_seq();
// Kiln's own unlock (kiln.progression's apply_skill and its plan): the price the game's unlock charges now, and with note
// the discount noted for the scoped NodeSet that follows, as the game's Reachable notes it (kiln_skills.h cost_unlock).
KilnResult t_cost_unlock(uint32_t world, KilnEntity e, uint32_t node, void* tree, int32_t note, uint32_t* paid);

// table
KilnResult t_nodes(uint32_t* out, uint32_t cap, uint32_t* n);
KilnResult t_get(uint32_t world, KilnEntity e, KilnSkillsShadowEntry* out, uint32_t cap, uint32_t* n);
KilnResult t_set(uint32_t world, KilnEntity e, const KilnSkillsShadowEntry* in, uint32_t n);
KilnResult t_changes(uint64_t after, KilnSkillsShadowChange* out, uint32_t cap, uint32_t* n);
KilnResult t_spent(KilnEntity e, int32_t* out);
KilnResult t_is_unlocked(KilnEntity e, uint32_t node, int32_t* unlocked, int32_t* reachable);
KilnResult t_scope(uint32_t world, KilnEntity e);
KilnResult t_level(uint32_t world, KilnEntity e, uint32_t node, uint32_t* level, uint32_t* max_level);
KilnResult t_reset(uint32_t world, KilnEntity e, uint32_t* levels);
KilnResult t_linked(uint32_t world, KilnEntity e, const void* ui, void* tree, uint32_t without, int32_t* ok);

}  // namespace kiln::skills::shadow

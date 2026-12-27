// SPDX-License-Identifier: MIT
// kiln.skills shadow table: unlock state of skill-tree nodes past the game's caps (index >= 256 or no level byte),
// kept by Kiln and answered through hooks on the game's own skill functions (shadow.cpp; docs/kiln/services/skills.md).
#pragma once
#include <cstdint>
#include <string>
#include <unordered_map>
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
// The shadow nodes (and native connectivity graph) of the tree Kiln serves now (after each build).
void set_tree(const std::vector<ShadowNode>& nodes, const std::vector<RepairNode>& native_nodes = {});
// kiln#323: bidirectional shadow <-> native bridges are active while the TreeConnected hook is installed and healthy.
bool bridges_enabled();
// True when shadow nodes exist in the tree but shadow -> native bridges are disabled (TreeConnected hook unavailable/faulted):
// client SKILLS page suppresses shadow -> native reachability so the UI never offers a broken Unlock button.
bool shadow_to_native_blocked();
// Computes the login repair plan for `unlocked` using the player's current shadow levels when bridges are enabled.
// Returns false when no native graph is published yet (caller falls back to native-only repair).
// kiln#395: unseen_learned as repair::plan_combined's.
bool repair_plan_for(const void* unlocked, const uint32_t* ids, const uint8_t* levels, int slots, repair::Plan* out,
                     bool unseen_learned = true);
bool repair_plan_for_entity(uint32_t world, KilnEntity e, const uint32_t* ids, const uint8_t* levels, int slots, repair::Plan* out);
// The game's join check of `unlocked` should wait briefly for Kiln.Skills to load carried `gameShadow` data when the save
// holds native nodes that a shadow bridge in this tree could connect (and the player's shadow table doesn't connect them yet).
bool shadow_login_waits(const void* unlocked, const uint32_t* ids, const uint8_t* levels, int slots);
// Server world Pre (tick thread): which component addresses belong to which player.
void pre_server();
// Server world stopping (tick thread): logs how often pre_server walked the entity map; the next world walks at once.
void server_world_stopping();
// Client world Pre (main thread): the local player's addresses.
void pre_client();
// Client world stopping: clears any remote server bridge-state override so the next session starts clean.
void client_world_stopping();
// Queries local TreeConnected bridge state and optionally sets/clears the remote-server override on a joined client.
KilnResult t_bridge_state(int32_t set_remote, int32_t* out_active);
// Login guard: a shadow node's id found in a player's UnlockedSkillNodes (component at `unlocked`) moves into the table.
bool migrate(const void* unlocked, uint32_t node, uint8_t level_byte);
bool is_shadow(uint32_t node);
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

// Pre-unlock guard & refusal ring (kiln#393): cancelable GameNodeUnlockingEvent and refusal reasons for players.
void retire_guard(KilnOwner owner);
KilnResult t_set_unlock_guard(KilnOwner owner, KilnSkillsUnlockGuardFn cb, void* user);
KilnResult t_unlock_refusals(uint64_t after_seq, KilnSkillsUnlockRefusal* out, uint32_t cap, uint32_t* n);
KilnResult t_last_unlock_refusal(char* buf, size_t cap, size_t* out_len);
KilnResult t_unlock_force_scope(int32_t on);

// Named point pools (kiln#393): independent per-pool budgets and payment ledger built on cost_ledger.h.
void set_tree_pools(std::unordered_map<uint32_t, std::string> node_pools);
void set_pool_active_cb(void (*cb)(bool));
bool backfill_missing_pools(const void* unlocked, void* tree);
bool record_login_reset_notice(const void* unlocked);
void record_login_reset_notice_entity(KilnEntity entity);
// A tree over its points that the login guard gave levels back from (trim_afford.h): the player is told how many. False: whose
// list it is isn't known yet (the caller asks again by entity).
bool record_login_trim_notice(const void* unlocked, int levels);
void record_login_trim_notice_entity(KilnEntity entity, int levels);
// The list is a client world's: the server's own check decides what a tree keeps.
bool client_list(const void* unlocked);
// The player's learned shadow nodes (id, level) that have no way to a root with this native list.
std::vector<std::pair<uint32_t, uint8_t>> loose_shadow(const void* unlocked, const uint32_t* ids, const uint8_t* levels, int slots);
// The login guard took out the native node that held them: they leave the player's shadow table (KILN_SKILLS_SHADOW_LOGIN).
void drop_loose_shadow(const void* unlocked, const std::vector<std::pair<uint32_t, uint8_t>>& nodes);
KilnResult t_pool_define(KilnStr pool_id, KilnStr display_name);
KilnResult t_pool_remove(KilnStr pool_id);
KilnResult t_pool_set_node(uint32_t node, KilnStr pool_id);
KilnResult t_pool_node_of(uint32_t node, char* buf, size_t cap, size_t* out_len);
KilnResult t_pool_set_total(uint32_t world, KilnEntity e, KilnStr pool_id, int32_t total);
KilnResult t_pool_spent(uint32_t world, KilnEntity e, KilnStr pool_id, int32_t* out_spent);
KilnResult t_pool_discount(uint32_t world, KilnEntity e, int32_t* out_discount);
KilnResult t_pool_paid(uint32_t world, KilnEntity e, KilnSkillsPoolPaid* out, uint32_t cap, uint32_t* n);
KilnResult t_pool_paid_set(uint32_t world, KilnEntity e, const KilnSkillsPoolPaid* in, uint32_t n);
KilnResult t_pool_wait(int32_t on);
KilnResult t_pool_forget(uint32_t world, KilnEntity e);
KilnResult t_pool_client_set(const KilnSkillsClientPool* pools, uint32_t count, int32_t total_discount);
KilnResult t_pool_client_nodes(const KilnSkillsClientNodePool* nodes, uint32_t count);
uint64_t t_pool_seq();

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

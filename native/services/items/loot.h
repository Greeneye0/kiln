// SPDX-License-Identifier: MIT
// kiln.items loot (1.0): what a player's automatic collecting leaves, how far it reaches, instant pickup, and what a
// thing counts for. Server-side rules; nothing is hooked until something asks (loot.cpp).
#pragma once
#include "services/kiln_items.h"

namespace kitems::loot_game {

void resolve(const KilnApi* api, KilnOwner owner);  // once at service start; installs nothing
void end_owner(KilnOwner owner);                    // a mod unloads: its filters, settings, marks and asks end
void world_reset();                                 // a new world: entity ids are reused

uint32_t KILN_CALL t_status();
KilnResult KILN_CALL t_filter_add(KilnOwner owner, KilnEntity player, const KilnLootRule* rules, uint32_t count,
                                  uint64_t* handle);
KilnResult KILN_CALL t_filter_end(KilnOwner owner, uint64_t handle);
KilnResult KILN_CALL t_player_set(KilnOwner owner, KilnEntity player, const KilnLootPlayer* settings);
uint32_t KILN_CALL t_left(KilnEntity player, KilnLootLeft* rows, uint32_t capacity);
KilnResult KILN_CALL t_judge_container(KilnOwner owner, KilnEntity container, KilnEntity player, uint32_t source, uint32_t take,
                                       const KilnItemId* yield, uint32_t yield_count, uint32_t* wanted, uint32_t* left);
KilnResult KILN_CALL t_knowledge_ask(KilnOwner owner, KilnEntity player, KilnEntity entity, uint64_t* ticket);
KilnResult KILN_CALL t_knowledge_take(uint64_t ticket, KilnLootKnowledge* rows, uint32_t capacity, uint32_t* count);

}  // namespace kitems::loot_game

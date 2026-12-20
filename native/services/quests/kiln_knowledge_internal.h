/* SPDX-License-Identifier: MIT
 * Kiln-internal (NOT core/abi, NOT kiln-abi, NOT the SDK): checked with the build stamp, never an ABI promise.
 *
 * kiln.internal.knowledge v1 (1.0): what kiln-players.dll's playerState binder (players/gate_players.h) asks kiln-quests.dll,
 * so that a removed mod's knowledge list goes back to what the character has without that mod:
 *  - record_arrived: whether the character's own knowledge is in the game yet;
 *  - tell_game_grants: the game's own grants, which the binder cannot see otherwise (a grant of an entry a mod's list
 *    already gave changes nothing in the player's map).
 * Both on the tick thread. Resolved by name through the KilnApi of kiln/services DLLs (the core's kiln.internal. rule). */
#pragma once
#include "kiln_api.h"

#define KILN_KNOWLEDGE_INTERNAL_SERVICE "kiln.internal.knowledge"
#define KILN_KNOWLEDGE_INTERNAL_VERSION 1u

extern "C" {
typedef struct KilnKnowledgeInternalApi {
    KilnServiceHeader header; /* { sizeof(KilnKnowledgeInternalApi), KILN_KNOWLEDGE_INTERNAL_VERSION } */
    /* 1: the character that plays `player` now has its record in the game. The game puts it there some seconds after the join
     * and replaces what the player's map held until then. 0: it was not seen (yet) */
    uint32_t(KILN_CALL* record_arrived)(KilnEntity player);
    /* on: kiln.internal.players.gate's knowledge_done is told every grant the game makes for a player too (owner 0), in order
     * with the mods' changes, until it is off. The detour it needs goes in at the first use. KILN_ERR_UNAVAILABLE: this build
     * has no such detour */
    KilnResult(KILN_CALL* tell_game_grants)(uint32_t on);
} KilnKnowledgeInternalApi;
}
static_assert(sizeof(KilnKnowledgeInternalApi) == 24, "kiln.internal.knowledge v1 (Kiln-internal)");

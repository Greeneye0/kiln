/* SPDX-License-Identifier: MIT
 * Kiln-internal (NOT core/abi, NOT kiln-abi, NOT the SDK): checked with the build stamp, never an ABI promise.
 *
 * kiln.internal.players.gate v2 (0.2.0-dev.32 round 3, lane G8): kiln-players.dll's playerState binder (gate_players.h)
 * takes the old APIs' changes that other service DLLs make for a player, so the Gate knows them (owned, journaled,
 * revertible, in Conflicts) while the old calls keep their immediate behaviour (coordinator rule 11-28):
 *  - kiln.knowledge (kiln-quests.dll): a grant or revoke of a mod for a player that the game applied (an action: noted). While
 *    kiln.internal.knowledge's tell_game_grants is on also a mod's set, and the game's own grants (owner 0), all in the game's
 *    order: they are the character's own, which no removed mod's list takes back. op: KILN_KNOW_OP_* (v1 had a revoke flag), or
 *    KILN_PLAYERS_GATE_KNOW_AT_LEAST (owner 0): a catch-up saw to it that the character has at least value (a Flags entry: those
 *    flags), whoever gave it;
 *  - kiln.rules (kiln-rules.dll): a player's rules set (each changed rule: a ONCE of the owner; the unowned v1 set is told
 *    under kiln.rules' own owner, set_by under its caller's).
 * Calls the binder made itself (under kiln-players' owner) are not told again. Any thread; nothing waits.
 * Resolved by name through the KilnApi of kiln/services DLLs (the core's kiln.internal. rule). */
#pragma once
#include "kiln_api.h"
#include "services/kiln_rules.h"

#define KILN_PLAYERS_GATE_INTERNAL_SERVICE "kiln.internal.players.gate"
#define KILN_PLAYERS_GATE_INTERNAL_VERSION 2u
#define KILN_PLAYERS_GATE_KNOW_AT_LEAST 0x100u /* knowledge_done's op, beside KILN_KNOW_OP_* */

extern "C" {
typedef struct KilnPlayersGateInternalApi {
    KilnServiceHeader header; /* { sizeof(KilnPlayersGateInternalApi), KILN_PLAYERS_GATE_INTERNAL_VERSION } */
    void(KILN_CALL* knowledge_done)(KilnOwner owner, KilnEntity target, uint32_t id, uint32_t value, uint32_t op,
                                    uint32_t ok, KilnStr why);
    void(KILN_CALL* rules_set)(KilnOwner owner, KilnEntity entity, const KilnRulesPlayer* before, const KilnRulesPlayer* after);
    /* During server movement only. Clock of this step's accepted input, or the step's own clock. */
    uint32_t(KILN_CALL* movement_clock)(uint32_t entity, uint32_t connection, uint64_t step, uint32_t clock);
} KilnPlayersGateInternalApi;
}
static_assert(sizeof(KilnPlayersGateInternalApi) == 32, "kiln.internal.players.gate v2 (Kiln-internal)");

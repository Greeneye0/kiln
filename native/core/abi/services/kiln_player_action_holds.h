/* SPDX-License-Identifier: MIT
 * Server-authoritative, owner-scoped holds for player actions; releases never change another owner's hold.
 * Availability is a per-player operation check. Acquire and availability run in server Pre/Post; release can
 * run on any thread. An action for which any necessary gate is missing cannot be held. */
#ifndef KILN_PLAYER_ACTION_HOLDS_H
#define KILN_PLAYER_ACTION_HOLDS_H
#include "../kiln_api.h"

#define KILN_PLAYER_ACTION_HOLDS_SERVICE "kiln.player_action_holds"
#define KILN_PLAYER_ACTION_HOLDS_VERSION 1u

#ifdef __cplusplus
extern "C" {
#endif

enum {
    KILN_PLAYER_HOLD_MOVEMENT = 1u,
    KILN_PLAYER_HOLD_GLIDER = 2u,
    KILN_PLAYER_HOLD_DODGE = 4u,
    KILN_PLAYER_HOLD_BUILDING = 8u,
};

typedef struct KilnPlayerHoldStatus {
    uint32_t size;
    uint32_t available;  /* the requested subset that can be held now */
    uint32_t held;       /* the aggregate of this player's live holds */
    uint32_t reserved;
    char reason[160];    /* why any requested action is unavailable */
} KilnPlayerHoldStatus;

typedef struct KilnPlayerActionHoldsApi {
    KilnServiceHeader header;
    KilnResult(KILN_CALL* status)(KilnEntity entity, uint64_t player_stamp, uint32_t actions, KilnPlayerHoldStatus* out);
    KilnResult(KILN_CALL* acquire)(KilnOwner owner, KilnEntity entity, uint64_t player_stamp, uint32_t actions,
                                  KilnHandle* out);
    KilnResult(KILN_CALL* release)(KilnOwner owner, KilnHandle hold);
    /* True if this live hold is installed locally or confirmed by its current peer. Call in server Pre/Post. */
    KilnResult(KILN_CALL* is_installed)(KilnOwner owner, KilnHandle hold, uint32_t* out);
} KilnPlayerActionHoldsApi;

#ifdef __cplusplus
}
static_assert(sizeof(KilnPlayerHoldStatus) == 176 && offsetof(KilnPlayerHoldStatus, reason) == 16);
static_assert(sizeof(KilnPlayerActionHoldsApi) == 40 && offsetof(KilnPlayerActionHoldsApi, is_installed) == 32);
#endif
#endif

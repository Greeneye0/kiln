/* SPDX-License-Identifier: MIT
 * kiln.ui.entitycheck v1, since 0.2.0-dev.32.3 (EMBER #14d v2). Where a server world runs (a dedicated server, or a
 * client hosting single player or co-op): the server's yes or no before a client opens a storage chest, a factory or a
 * Flame Altar screen for its player (kiln.ui.entityscreens v2); since 0.2.0-dev.32.17 also an NPC's or a station's
 * crafting screen and the altar's subpages (kiln.ui.entityscreens v4; status().screens lists the kinds check() takes).
 * The server checks almost nothing per action on these
 * screens; its real gate is the interaction itself, so this runs the game's own interaction checks for that player and
 * entity:
 *  - the game's target selection: its own candidate test, the one its interaction query runs for every entity near a
 *    player (offered, the building spark, the knowledge lock, an NPC's dialogue condition, a verb or energy, the
 *    collider, the permission rules), called from inside that query for the player, without its range, view and
 *    occlusion tests (Kiln adds no distance limit);
 *  - the press's lock rules (the required item, buff, permission, daytime, toggle and water locks), with the press's
 *    own helpers; a lock whose required item was never used refuses: the game pays it when it accepts an interaction,
 *    and an open pays nothing;
 *  - the screen the press would open: the OpenHudScreen events of the sequence the press would play must all name the
 *    asked kind's screen (an altar's subpage: the altar's screen, the page is reached from it). Not for the two crafting
 *    kinds (an NPC's press opens its dialog; the client sees the workshop's crafting menu drawn itself);
 *  - since 0.2.0-dev.32.17, Kiln's own protection where kiln.gameplay runs: a protected object (the entity, or the one it
 *    is part of) or a zone at the entity that denies Interact to the player refuses, as it declines the player's own
 *    press (KILN_UI_ENTITY_SCREEN_WHY_PROTECTED).
 * done() gets KILN_UI_ENTITY_SCREEN_WHY_NONE (yes) or a refusal: NOT_OFFERED (not offered, or its interaction opens
 * another screen or none; for an altar NOT_AN_ALTAR), LOCKED, NO_PERMISSION, PROTECTED, NOT_CONFIRMED (the target
 * selection refused it, the check could not run in the wait, or faulted). No game pointer, function, address or game value reaches the
 * caller.
 *
 * Availability: servers 26430253, 27054986, 27094742, 27235125 and 27410843 and clients 26430625, 27054636, 27063612,
 * 27093864, 27234833 and 27410447. Each build needs its measured ui.entity_check values, every signature and the hooks
 * kiln-core installs in the interaction query and candidate test on the server tick after the first check. On other builds
 * status() says why not and check() is KILN_ERR_UNAVAILABLE. A check runs in the next server step that queries the
 * player (bounded by KILN_UI_ENTITY_CHECK_STEPS) and is decided on the server tick after it. done() is called once per
 * check, on the server tick thread, never inside the game's step. A fault of the game's code Kiln calls turns it off for
 * the session: open checks end NOT_CONFIRMED. A revoked owner's checks go without a call. Any thread.
 */
#ifndef KILN_UI_ENTITY_CHECK_H
#define KILN_UI_ENTITY_CHECK_H
#include "../kiln_api.h"
#include "kiln_ui_entity_screens.h"
#ifdef __cplusplus
extern "C" {
#endif
#define KILN_UI_ENTITY_CHECK_SERVICE "kiln.ui.entitycheck"
#define KILN_UI_ENTITY_CHECK_VERSION 1u

#define KILN_UI_ENTITY_CHECK_STEPS 30u    /* server steps a check may wait for the game's query of its player */
#define KILN_UI_ENTITY_CHECK_WAITING 64u  /* checks open at once, process-wide (and one per player) */

typedef struct KilnUiEntityCheckStatus {
    uint32_t size;      /* sizeof(KilnUiEntityCheckStatus): set by the caller */
    uint32_t available; /* 1: check() runs the game's checks here; 0: reason says why not */
    uint32_t pending;   /* checks not decided yet */
    uint32_t screens;   /* since 0.2.0-dev.32.17: bit (1u << kind) for each KILN_UI_ENTITY_SCREEN_* kind check() takes
                           (was reserved, 0: STORAGE_CHEST, FACTORY and FLAME_ALTAR only); 0 when unavailable */
    char reason[KILN_UI_ENTITY_SCREENS_REASON]; /* why available is 0; "" otherwise. UTF-8, NUL-terminated */
} KilnUiEntityCheckStatus;

/* The end of a check: once, on the server tick thread. why: KILN_UI_ENTITY_SCREEN_WHY_NONE (the game would let the player
 * use the entity this way) or the refusal; reason: its words (borrowed for the call; "" for a yes). */
typedef void(KILN_CALL* KilnUiEntityCheckDoneFn)(uint64_t id, uint32_t why, const char* reason, void* user);

typedef struct KilnUiEntityCheckApi {
    KilnServiceHeader header; /* { sizeof(KilnUiEntityCheckApi), KILN_UI_ENTITY_CHECK_VERSION } */
    /* Fills *out (out->size set first). INVALID_ARGUMENT: out NULL or too small. */
    KilnResult(KILN_CALL* status)(KilnUiEntityCheckStatus* out);
    /* Runs the game's checks for `player` (a player entity of the server world) using `target` as `screen`
     * (KILN_UI_ENTITY_SCREEN_STORAGE_CHEST, FACTORY or FLAME_ALTAR; since 0.2.0-dev.32.17 also NPC_CRAFTING,
     * STATION_CRAFTING and ALTAR_UPGRADE .. ALTAR_ITEM_PICKUP: status().screens). OK: *id (never 0) and done(user) once.
     * UNAVAILABLE: not here (status() says why), or another kind. BUFFER_TOO_SMALL: KILN_UI_ENTITY_CHECK_WAITING open,
     * or one open for this player already (one at a time per player: a client asks one at a time).
     * INVALID_ARGUMENT: owner, player, target or screen 0, done or id NULL. REVOKED: a retired owner. Every answer but OK
     * leaves *id 0 (when id is not NULL) and never calls done. */
    KilnResult(KILN_CALL* check)(KilnOwner owner, KilnEntity player, KilnEntity target, uint32_t screen,
                                 KilnUiEntityCheckDoneFn done, void* user, uint64_t* id);
} KilnUiEntityCheckApi;
#ifdef __cplusplus
}
static_assert(sizeof(KilnUiEntityCheckStatus) == 208);
static_assert(offsetof(KilnUiEntityCheckStatus, reason) == 16);
static_assert(sizeof(KilnUiEntityCheckApi) == 24);
static_assert(offsetof(KilnUiEntityCheckApi, status) == 8);
static_assert(offsetof(KilnUiEntityCheckApi, check) == 16);
#endif
#endif

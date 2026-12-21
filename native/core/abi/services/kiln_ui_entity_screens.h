/* SPDX-License-Identifier: MIT
 * kiln.ui.entityscreens v4, client only, v1 since 0.2.0-dev.32.2, v2 since 0.2.0-dev.32.3 (EMBER #14d), v3 since
 * 0.2.0-dev.32.16 (kiln#181), v4 since 0.2.0-dev.32.17 (EMBER #14d follow-ups). Opens one of the game's own screens about
 * an entity for the local player, the screen the game opens itself when the player talks to that NPC or uses that
 * station: an NPC's crafting screen (KILN_UI_ENTITY_SCREEN_NPC_CRAFTING) or a crafting station's
 * (KILN_UI_ENTITY_SCREEN_STATION_CRAFTING); since v2 a storage chest (STORAGE_CHEST), a factory (FACTORY) or a Flame
 * Altar (FLAME_ALTAR). The game draws it, with its look and input. No game pointer, function, address or game value
 * reaches the caller.
 *
 * The v2 kinds open only after the server's yes. The server checks almost nothing per action on those screens (item
 * moves, a factory's recipe, an altar's actions); its real gate is the interaction itself, which an open skips. So the
 * server runs the game's own interaction checks for this player and entity first (kiln.ui.entitycheck: its target
 * selection, the press's locks, the screen the press would open) and Kiln opens only on a yes. The question goes to the
 * server through a link Kiln's managed side sets (link, answer): Kiln.Ui sends it on its network channel, or on a host
 * asks its own server world. No link, or a server without that channel: NOT_OPENED with SERVER_MISSING, never a
 * client-only open. A yes opens only within KILN_UI_ENTITY_SCREENS_YES_MS of the question, and only while the press
 * rules this client sees itself agree (the entity offers an interaction, its lock's permission is in the local player's
 * permission bits, a required item was used on the lock; sigdb feature ui.entity_screens.view, required by every v2
 * kind): a disagreement waits within the step's frames, then ends with the client's reason. A factory opens only while
 * the local player stands in a base (the game shows a station's production only from inside its base): else
 * NOT_IN_STATION_BASE before the game is asked; in another base than the station's the game leaves its screen up empty,
 * so Kiln puts the HUD back (the game's own back) and answers NOT_IN_STATION_BASE.
 *
 * The entity: an id of this client's world (on a host the same as the server world's), present there now, with a
 * crafting workshop (the game reads it from the entity itself). Kiln adds no distance limit: the game's own open path
 * has none, so an entity the client has, near or far, opens like one the player stands at. Opening a screen grants
 * nothing: every craft from it is the server's decision, as for a screen the player opened himself.
 *
 * One request at a time for the whole client (the HUD shows one screen), first come first asked. Since
 * 0.2.0-dev.32.17 mod requests have no Kiln-side queue cap beyond status().pending's uint32_t representation.
 * Kiln asks the game in the local player's next
 * player-UI update (the entity becomes the screen's target, the previous crafting workshop is cleared, the screen is
 * selected; the game then reads the entity's workshop itself) and looks in the first such update after a UI frame:
 * OPENED when the game shows that screen about that entity with its workshop and, for NPC_CRAFTING and STATION_CRAFTING
 * (since 0.2.0-dev.32.11, kiln#179), when kiln.ui saw the game's crafting-menu builder draw that workshop in a UI frame
 * after the ask (the crafting model the screen draws from; a menu kiln.ui still showed from before the ask does not
 * count, so this look may wait a few UI frames); NOT_OPENED with why (KILN_UI_ENTITY_SCREEN_WHY_*) otherwise,
 * also when either step does not come within KILN_UI_ENTITY_SCREENS_FRAMES UI frames. A crafting screen the game set up
 * but did not draw (NO_CRAFTING_MENU), or one left up without a workshop, is put back with the game's own back (the HUD
 * screen setter with InGame) before the answer, unless that screen about the entity was already up before the request
 * (the player's own: Kiln leaves it). The game draws an NPC's crafting screen only when it comes from that
 * NPC's dialog: Kiln marks the open as one (the UI's record of the previous HUD screen, read by the game's NPC window;
 * sigdb feature ui.entity_screens.npc) so that the game's own NPC window draws it. The screen stays the game's: the
 * player's back, another screen or the entity leaving the client's world closes it as usual.
 *
 * Availability (sigdb feature and capability row ui.entity_screens): a game client build Kiln measured this on
 * (clients 26430625, 27054636, 27063612 and 27093864; each with its own measured values, the sigdb qualification of
 * ui.entity_screens and of each kind's own feature), every ui.entity_screens signature resolved, kiln.ui's UI tick, and
 * the one hook kiln-core puts in at the first status() or request() (a point inside the game's player-UI update). The
 * two crafting kinds also need kiln.ui's view of the crafting menu (sigdb feature ui.crafting); NPC_CRAFTING also needs
 * ui.entity_screens.npc and its hook in the game's NPC window (a kind that is missing is not in status().screens and
 * kiln.log says why once). Anything else: status() says
 * available 0 and why, request() answers UNAVAILABLE. A fault of the game's code that Kiln calls or writes turns it off
 * for the session: every open request finishes FAILED. done() is called once per request, on the game's main thread
 * after a UI frame (never inside the game's update or drawing). When the owner is revoked its requests go without a
 * call. Any thread.
 *
 * v4 (since 0.2.0-dev.32.17, EMBER #14d follow-ups):
 *  - The Flame Altar's subpages are kinds of their own (ALTAR_UPGRADE .. ALTAR_ITEM_PICKUP): opened and confirmed like
 *    FLAME_ALTAR (the server's yes, the client's view, the altar's data), shown on the page itself. Their screens are the
 *    running build's by name (kiln.types keen::HudScreenType AltarUpgrade, FlameUpgrade, AltarDeactivate, AltarReskill,
 *    AltarItemPickup), each inside the altar UI's own range of its subpages (sigdb feature ui.entity_screens.altar_pages,
 *    measured on clients 26430625, 27054636, 27063612 and 27093864). The page draws what the game has for the altar:
 *    every action on it stays the server's decision.
 *  - The two crafting kinds are asked to the server first as well, where it can check them (a server with Kiln
 *    0.2.0-dev.32.17 or newer: its interaction checks, as for the v2 kinds, without the screen the press opens, since an
 *    NPC's press opens its dialog). A refusal ends the request NOT_OPENED with the server's why. With no checking
 *    channel (a vanilla server or an older Kiln) they open on the client's own checks as before, and the result says
 *    so: KILN_UI_ENTITY_SCREEN_F_UNCHECKED. An unready connection, a failed send, a faulting link or an unavailable
 *    check on a server with that channel refuses instead: NOT_CONFIRMED. The v2 kinds and the pages never open
 *    without the server's yes.
 *  - On a Kiln server the check also asks Kiln's own protection (kiln.gameplay.protect: a protected object or a zone
 *    that denies Interact to the player, as for the player's own press): WHY_PROTECTED.
 *  - KilnUiEntityScreenResult.flags (was reserved, 0): for OPENED, F_CONFIRMED (the server checked it and said yes) or
 *    F_UNCHECKED (a crafting kind no server could check); 0 otherwise.
 *
 * v3 (since 0.2.0-dev.32.16, kiln#181): a navigation session (nav_status, nav_begin, nav_set, nav_switch, nav_end). A
 * mod's own entries in the top navigation bar of an NPC's or a station's crafting screen, in place of the game's (the
 * NPC's name | Item Upgrades | Manual Crafting | Backpack | Skills): the game draws them with its look, and its own
 * navigation (Q/E, LB/RB, the mouse) moves between them; the game's own entries, their screens, input and focus are not
 * there while the session shows (the screen keeps its crafting menu). Each entry the player picks is an event
 * (SELECTED); the mod answers it, for example by switching the screen to another entity with nav_switch (the session
 * stays the owner's across it, also from an NPC's screen to a station's and back). The session ends (ENDED, why) when
 * its screen closes or another takes the HUD (the player's back, death, a teleport, another interaction), the world
 * changes, the mod ends it, or the feature goes off; the game's own bar is back at the next UI frame. A revoked owner's
 * session ends without a call. One session at a time for the whole client (the HUD shows one screen). Availability
 * (sigdb feature and capability row ui.entity_screens.nav): the open path above (ui.entity_screens) and the bar's own
 * names, values and link, each measured on clients 26430625, 27054636, 27063612 and 27093864 (its qualification);
 * nav_status says why not. Events come on the game's main thread after a UI frame. Any thread.
 */
#ifndef KILN_UI_ENTITY_SCREENS_H
#define KILN_UI_ENTITY_SCREENS_H
#include "../kiln_api.h"
#ifdef __cplusplus
extern "C" {
#endif
#define KILN_UI_ENTITY_SCREENS_SERVICE "kiln.ui.entityscreens"
#define KILN_UI_ENTITY_SCREENS_VERSION 4u

#define KILN_UI_ENTITY_SCREENS_WAITING 16u  /* legacy queue cap before v4; retained for source compatibility, not enforced */
#define KILN_UI_ENTITY_SCREENS_FRAMES 30u   /* UI frames each step may take (to be asked, to be seen) */
#define KILN_UI_ENTITY_SCREENS_REASON 192u  /* bytes of a reason, with its NUL */
#define KILN_UI_ENTITY_SCREENS_SERVER_FRAMES 600u /* v2: UI frames the server's answer may take (about 10 s) */
#define KILN_UI_ENTITY_SCREENS_YES_MS 2000u /* v2: a server's yes opens only this many ms after the question at most; a
                                               later yes, or one the game cannot open in time, is dropped */

/* request()'s screen; KilnUiEntityScreenStatus.screens has bit (1u << kind) for each kind available */
#define KILN_UI_ENTITY_SCREEN_NPC_CRAFTING 1u      /* an NPC's crafting screen (a survivor's workshop) */
#define KILN_UI_ENTITY_SCREEN_STATION_CRAFTING 2u  /* a crafting station's crafting screen */
#define KILN_UI_ENTITY_SCREEN_STORAGE_CHEST 3u     /* v2: a storage container's screen (after the server's yes) */
#define KILN_UI_ENTITY_SCREEN_FACTORY 4u           /* v2: a production station's screen (inside its base) */
#define KILN_UI_ENTITY_SCREEN_FLAME_ALTAR 5u       /* v2: a Flame Altar's screen */
/* v4 (since 0.2.0-dev.32.17): a Flame Altar's subpages, each opened on its own (after the server's yes) */
#define KILN_UI_ENTITY_SCREEN_ALTAR_UPGRADE 6u     /* the altar's upgrade page (AltarUpgrade) */
#define KILN_UI_ENTITY_SCREEN_FLAME_UPGRADE 7u     /* the Flame's upgrade page (FlameUpgrade) */
#define KILN_UI_ENTITY_SCREEN_ALTAR_DEACTIVATE 8u  /* the page that abandons the base (AltarDeactivate) */
#define KILN_UI_ENTITY_SCREEN_ALTAR_RESKILL 9u     /* the skill reset page (AltarReskill) */
#define KILN_UI_ENTITY_SCREEN_ALTAR_ITEM_PICKUP 10u /* the item pickup page (AltarItemPickup) */

/* KilnUiEntityScreenResult.status */
#define KILN_UI_ENTITY_SCREEN_OPENED 1u       /* the game shows the screen about the entity */
#define KILN_UI_ENTITY_SCREEN_NOT_OPENED 2u   /* the game did not show it: why says why */
#define KILN_UI_ENTITY_SCREEN_CANCELLED 3u    /* cancel() */
#define KILN_UI_ENTITY_SCREEN_UNAVAILABLE 4u  /* the feature went unavailable before an answer */
#define KILN_UI_ENTITY_SCREEN_FAILED 5u       /* a fault of the game's code: off for the session */

/* KilnUiEntityScreenResult.why, for NOT_OPENED (0 otherwise) */
#define KILN_UI_ENTITY_SCREEN_WHY_NONE 0u
#define KILN_UI_ENTITY_SCREEN_WHY_NOT_IN_WORLD 1u   /* no local player in a client world when it was requested */
#define KILN_UI_ENTITY_SCREEN_WHY_WORLD_CHANGED 2u  /* the client world ended (or another began) before it showed */
#define KILN_UI_ENTITY_SCREEN_WHY_HUD_HIDDEN 3u     /* the game showed no HUD the whole wait (loading, UI hidden) */
#define KILN_UI_ENTITY_SCREEN_WHY_NO_UPDATE 4u      /* the local player's player-UI update did not come in the wait */
#define KILN_UI_ENTITY_SCREEN_WHY_TARGET_GONE 5u    /* the entity is not in this client's world (gone, never there) */
#define KILN_UI_ENTITY_SCREEN_WHY_NO_WORKSHOP 6u    /* the entity has no crafting workshop the game can show */
#define KILN_UI_ENTITY_SCREEN_WHY_REPLACED 7u       /* another screen or entity took the HUD before it showed */
#define KILN_UI_ENTITY_SCREEN_WHY_NOT_SEEN 8u       /* asked, but no later update came in the wait to see it */
/* 9 is left free (Kiln.Ui's managed Busy) */
#define KILN_UI_ENTITY_SCREEN_WHY_NO_INVENTORY 10u        /* v2: the entity's (or the player's) inventory is not in this
                                                              client's world: the game closed the screen */
#define KILN_UI_ENTITY_SCREEN_WHY_NOT_IN_STATION_BASE 11u /* v2: a factory shows only while the player is in its base */
#define KILN_UI_ENTITY_SCREEN_WHY_NOT_AN_ALTAR 12u        /* v2: no Flame Altar there (no altar data, or not one) */
#define KILN_UI_ENTITY_SCREEN_WHY_NO_PERMISSION 13u       /* v2: the player's user group lacks the lock's permission */
#define KILN_UI_ENTITY_SCREEN_WHY_LOCKED 14u              /* v2: a lock: a required item never used, or a buff,
                                                              daytime, toggle or water lock */
#define KILN_UI_ENTITY_SCREEN_WHY_NOT_OFFERED 15u         /* v2: no interaction offered now, or it opens another screen */
#define KILN_UI_ENTITY_SCREEN_WHY_SERVER_MISSING 16u      /* v2: no server to ask (no Kiln 0.2.0-dev.32.3 there) */
#define KILN_UI_ENTITY_SCREEN_WHY_NOT_CONFIRMED 17u       /* v2: the server said no (its target selection), or did not
                                                              answer in the wait */
#define KILN_UI_ENTITY_SCREEN_WHY_NO_CRAFTING_MENU 18u    /* NPC or station crafting (since 0.2.0-dev.32.11, kiln#179): the
                                                              game set the screen up but its crafting menu was not drawn
                                                              for the entity's workshop; Kiln put the HUD back */
#define KILN_UI_ENTITY_SCREEN_WHY_PROTECTED 19u           /* v4: Kiln's protection on the server refuses the player the
                                                              entity (a protected object or a zone denying Interact) */
/* 64 is left free (Kiln.Ui's managed ModUnloaded, since 1.0); native reasons stay below it */

/* KilnUiEntityScreenResult.flags (v4; OPENED only, 0 otherwise) */
#define KILN_UI_ENTITY_SCREEN_F_CONFIRMED 0x1u /* the server checked the open and said yes */
#define KILN_UI_ENTITY_SCREEN_F_UNCHECKED 0x2u /* a crafting kind opened on the client's own checks: no server could check
                                                  it (vanilla, or Kiln older than 0.2.0-dev.32.17) */

typedef struct KilnUiEntityScreenStatus {
    uint32_t size;       /* sizeof(KilnUiEntityScreenStatus): set by the caller */
    uint32_t available;  /* 1: request() asks the game; 0: reason says why not */
    uint32_t screens;    /* bit (1u << kind) for each KILN_UI_ENTITY_SCREEN_* kind request() takes; 0 when unavailable */
    uint32_t pending;    /* requests not finished (the one asked and those waiting) */
    char reason[KILN_UI_ENTITY_SCREENS_REASON]; /* why available is 0; "" otherwise. UTF-8, NUL-terminated */
} KilnUiEntityScreenStatus;

typedef struct KilnUiEntityScreenResult {
    uint32_t size;      /* sizeof(KilnUiEntityScreenResult) */
    uint32_t status;    /* KILN_UI_ENTITY_SCREEN_OPENED .. FAILED */
    uint64_t id;        /* the request's id (request's *id) */
    KilnEntity target;  /* the entity it was about */
    uint32_t screen;    /* the KILN_UI_ENTITY_SCREEN_* kind */
    uint32_t why;       /* KILN_UI_ENTITY_SCREEN_WHY_* for NOT_OPENED; 0 otherwise */
    uint32_t flags;     /* v4: KILN_UI_ENTITY_SCREEN_F_* for OPENED; 0 otherwise (and from an older Kiln) */
    char reason[KILN_UI_ENTITY_SCREENS_REASON]; /* NOT_OPENED, CANCELLED, UNAVAILABLE, FAILED: why; "" for OPENED */
} KilnUiEntityScreenResult;

/* The end of a request: once, on the game's main thread after a UI frame. `result` is borrowed for the call. */
typedef void(KILN_CALL* KilnUiEntityScreenDoneFn)(const KilnUiEntityScreenResult* result, void* user);

/* v2: the link's question (Kiln's managed side): ask the server about request `id`; on the game's main thread after a UI
 * frame. 1: asked (answer() comes); 0: no server to ask (the request ends SERVER_MISSING). */
typedef uint32_t(KILN_CALL* KilnUiEntityScreenAskFn)(uint64_t id, KilnEntity target, uint32_t screen, void* user);

/* v3 (since 0.2.0-dev.32.16): a navigation session's bounds */
#define KILN_UI_ENTITY_NAV_MAX 10u          /* entries of one session's bar (within the game's bar room on every
                                               measured build) */
#define KILN_UI_ENTITY_NAV_LABEL 128u       /* UTF-8 bytes of an entry's label at most (without its NUL) */
#define KILN_UI_ENTITY_NAV_WAIT_FRAMES 120u /* UI frames a session waits for its screen to show before NOT_SHOWN */

/* KilnUiEntityNavEvent.kind */
#define KILN_UI_ENTITY_NAV_SHOWN 1u    /* the session's screen is up: the game draws the mod's entries from now */
#define KILN_UI_ENTITY_NAV_SELECTED 2u /* the player picked an entry (the game's Q/E, LB/RB or the mouse): selected */
#define KILN_UI_ENTITY_NAV_ENDED 3u    /* the session ended (why, reason): the game's own bar is back; the last event */

/* KilnUiEntityNavEvent.why for ENDED (0 otherwise) */
#define KILN_UI_ENTITY_NAV_END_CLOSED 1u        /* the screen closed or another took the HUD (the player's back, death, a
                                                   teleport, another interaction or screen request) */
#define KILN_UI_ENTITY_NAV_END_NOT_SHOWN 2u     /* the screen did not show within KILN_UI_ENTITY_NAV_WAIT_FRAMES */
#define KILN_UI_ENTITY_NAV_END_WORLD_CHANGED 3u /* the client world ended, or another began */
#define KILN_UI_ENTITY_NAV_END_BY_MOD 4u        /* nav_end */
#define KILN_UI_ENTITY_NAV_END_UNAVAILABLE 5u   /* the override went unavailable (kiln.hooks refused its link, or the
                                                   game's bar had less room than the entries) */
#define KILN_UI_ENTITY_NAV_END_FAILED 6u        /* a fault of the game's code Kiln called or wrote: off for the session */

typedef struct KilnUiEntityNavStatus {
    uint32_t size;      /* sizeof(KilnUiEntityNavStatus): set by the caller */
    uint32_t available; /* 1: nav_begin takes a session; 0: reason says why not */
    uint32_t screens;   /* bit (1u << kind) for each kind a session can be over (NPC_CRAFTING, STATION_CRAFTING) */
    uint32_t open;      /* sessions open now (0 or 1) */
    char reason[KILN_UI_ENTITY_SCREENS_REASON]; /* why available is 0; "" otherwise. UTF-8, NUL-terminated */
} KilnUiEntityNavStatus;

typedef struct KilnUiEntityNav {
    uint32_t size;             /* sizeof(KilnUiEntityNav) */
    uint32_t count;            /* entries: 1 .. KILN_UI_ENTITY_NAV_MAX */
    uint32_t selected;         /* the entry shown selected: < count */
    uint32_t reserved;         /* 0 */
    const char* const* labels; /* count labels, borrowed for the call: UTF-8, NUL-terminated, 1 .. KILN_UI_ENTITY_NAV_LABEL
                                  bytes, each different (the game tells its entries apart by their text) */
} KilnUiEntityNav;

typedef struct KilnUiEntityNavEvent {
    uint32_t size;      /* sizeof(KilnUiEntityNavEvent) */
    uint32_t kind;      /* KILN_UI_ENTITY_NAV_SHOWN .. ENDED */
    uint64_t session;   /* nav_begin's *session */
    KilnEntity target;  /* the entity the session's screen is about now */
    uint32_t screen;    /* its KILN_UI_ENTITY_SCREEN_* kind now */
    uint32_t selected;  /* the entry selected now */
    uint32_t why;       /* ENDED: KILN_UI_ENTITY_NAV_END_*; 0 otherwise */
    char reason[KILN_UI_ENTITY_SCREENS_REASON]; /* ENDED: why in words; "" otherwise */
} KilnUiEntityNavEvent;

/* A session's event: on the game's main thread after a UI frame. `event` is borrowed for the call. */
typedef void(KILN_CALL* KilnUiEntityNavEventFn)(const KilnUiEntityNavEvent* event, void* user);

typedef struct KilnUiEntityScreensApi {
    KilnServiceHeader header; /* { sizeof(KilnUiEntityScreensApi), KILN_UI_ENTITY_SCREENS_VERSION } */
    /* Puts the hook in once when it is not in yet (a hook briefly stops the game's other threads) and fills *out
     * (out->size set first). INVALID_ARGUMENT: out NULL or too small. */
    KilnResult(KILN_CALL* status)(KilnUiEntityScreenStatus* out);
    /* Asks the game to show `screen` about `target` to the local player. OK: *id is its id (never 0) and done(user) is
     * called once with its end. UNAVAILABLE: not available here (status() says why), or a kind this build does not
     * open (status().screens). BUFFER_TOO_SMALL: pending would exceed its uint32_t ABI representation (older tables
     * instead enforce KILN_UI_ENTITY_SCREENS_WAITING).
     * INVALID_ARGUMENT: owner 0, target 0, screen 0, done or id NULL. REVOKED: a retired owner. Every answer but OK
     * leaves *id 0 (when id is not NULL) and never calls done. */
    KilnResult(KILN_CALL* request)(KilnOwner owner, KilnEntity target, uint32_t screen, KilnUiEntityScreenDoneFn done,
                                   void* user, uint64_t* id);
    /* OK: the owner's request `id` had not ended; done() gets CANCELLED after the next UI frame. A request the game
     * was asked already is not taken back: the screen stays as the game has it. NOT_FOUND: no such request of this
     * owner, or it has ended (its done() is coming or came). INVALID_ARGUMENT: owner or id 0. */
    KilnResult(KILN_CALL* cancel)(KilnOwner owner, uint64_t id);
    /* v2 (check header.size): sets the one link that asks the server (Kiln.Ui's network channel or its host's own server
     * world); NULL removes it. Not for mods: a second link replaces Kiln's. OK. */
    KilnResult(KILN_CALL* link)(KilnUiEntityScreenAskFn ask, void* user);
    /* v2: the server's answer to request `id`: why KILN_UI_ENTITY_SCREEN_WHY_NONE (yes: Kiln opens it) or a refusal
     * (the request ends NOT_OPENED with it and `reason`, UTF-8, NULL for the default words). A yes opens only within
     * KILN_UI_ENTITY_SCREENS_YES_MS of the question: a later one (or one the game cannot open in time) ends the request
     * NOT_OPENED with NOT_CONFIRMED. Any thread. OK; NOT_FOUND: no request waits for that answer (ended, cancelled, or
     * not asked). */
    KilnResult(KILN_CALL* answer)(uint64_t id, uint32_t why, const char* reason);
    /* v3 (check header.size): fills *out (out->size set first); schedules what a session needs, as status() does.
     * INVALID_ARGUMENT: out NULL or too small. */
    KilnResult(KILN_CALL* nav_status)(KilnUiEntityNavStatus* out);
    /* v3: a session over the screen `screen` (NPC_CRAFTING or STATION_CRAFTING) about `target`, with `nav`'s entries.
     * It waits for that screen (request() opens it; a screen already up counts) for KILN_UI_ENTITY_NAV_WAIT_FRAMES UI
     * frames, then the game draws its entries (SHOWN). OK: *session is its id (never 0) and events(user) gets its
     * events, ENDED last. UNAVAILABLE: not available here (nav_status says why) or a kind it is not available for.
     * BUFFER_TOO_SMALL: a session is open already (one for the whole client), or the mod's text budget is spent.
     * INVALID_ARGUMENT: owner 0, target 0, screen 0, events or session NULL, nav NULL or too small, a count of 0 or over
     * KILN_UI_ENTITY_NAV_MAX, selected not below count, a label NULL, empty, too long, not UTF-8 or the same as another.
     * REVOKED: a retired owner. Every answer but OK leaves *session 0 (when session is not NULL). */
    KilnResult(KILN_CALL* nav_begin)(KilnOwner owner, KilnEntity target, uint32_t screen, const KilnUiEntityNav* nav,
                                     KilnUiEntityNavEventFn events, void* user, uint64_t* session);
    /* v3: the owner's session `session` shows `nav`'s entries and selection from the next UI frame (a new language,
     * another set). OK; NOT_FOUND: no such open session of this owner; INVALID_ARGUMENT, BUFFER_TOO_SMALL: as
     * nav_begin. */
    KilnResult(KILN_CALL* nav_set)(KilnOwner owner, uint64_t session, const KilnUiEntityNav* nav);
    /* v3: request() for the owner's session `session`: when the game is asked, the session follows the screen to
     * `screen` (NPC_CRAFTING or STATION_CRAFTING) about `target` and stays the owner's; done() as request(). A request
     * the game does not open leaves the session as its screen is (a screen the game closed ends it CLOSED). OK: *id as
     * request(); NOT_FOUND: no such open session of this owner; the rest as request(). */
    KilnResult(KILN_CALL* nav_switch)(KilnOwner owner, uint64_t session, KilnEntity target, uint32_t screen,
                                      KilnUiEntityScreenDoneFn done, void* user, uint64_t* id);
    /* v3: ends the owner's session: the game's own bar is back at the next UI frame (the screen stays up), ENDED with
     * BY_MOD comes after it. OK; NOT_FOUND: no such open session of this owner. INVALID_ARGUMENT: owner or session 0. */
    KilnResult(KILN_CALL* nav_end)(KilnOwner owner, uint64_t session);
} KilnUiEntityScreensApi;
#ifdef __cplusplus
}
static_assert(sizeof(KilnUiEntityScreenStatus) == 208);
static_assert(offsetof(KilnUiEntityScreenStatus, screens) == 8);
static_assert(offsetof(KilnUiEntityScreenStatus, pending) == 12);
static_assert(offsetof(KilnUiEntityScreenStatus, reason) == 16);
static_assert(sizeof(KilnUiEntityScreenResult) == 224);
static_assert(offsetof(KilnUiEntityScreenResult, id) == 8);
static_assert(offsetof(KilnUiEntityScreenResult, target) == 16);
static_assert(offsetof(KilnUiEntityScreenResult, screen) == 20);
static_assert(offsetof(KilnUiEntityScreenResult, why) == 24);
static_assert(offsetof(KilnUiEntityScreenResult, flags) == 28);
static_assert(offsetof(KilnUiEntityScreenResult, reason) == 32);
static_assert(sizeof(KilnUiEntityNavStatus) == 208);
static_assert(offsetof(KilnUiEntityNavStatus, open) == 12);
static_assert(offsetof(KilnUiEntityNavStatus, reason) == 16);
static_assert(sizeof(KilnUiEntityNav) == 24);
static_assert(offsetof(KilnUiEntityNav, labels) == 16);
static_assert(sizeof(KilnUiEntityNavEvent) == 224);
static_assert(offsetof(KilnUiEntityNavEvent, session) == 8);
static_assert(offsetof(KilnUiEntityNavEvent, target) == 16);
static_assert(offsetof(KilnUiEntityNavEvent, screen) == 20);
static_assert(offsetof(KilnUiEntityNavEvent, selected) == 24);
static_assert(offsetof(KilnUiEntityNavEvent, why) == 28);
static_assert(offsetof(KilnUiEntityNavEvent, reason) == 32);
static_assert(sizeof(KilnUiEntityScreensApi) == 88);
static_assert(offsetof(KilnUiEntityScreensApi, status) == 8);
static_assert(offsetof(KilnUiEntityScreensApi, request) == 16);
static_assert(offsetof(KilnUiEntityScreensApi, cancel) == 24);
static_assert(offsetof(KilnUiEntityScreensApi, link) == 32);
static_assert(offsetof(KilnUiEntityScreensApi, answer) == 40);
static_assert(offsetof(KilnUiEntityScreensApi, nav_status) == 48);
static_assert(offsetof(KilnUiEntityScreensApi, nav_begin) == 56);
static_assert(offsetof(KilnUiEntityScreensApi, nav_set) == 64);
static_assert(offsetof(KilnUiEntityScreensApi, nav_switch) == 72);
static_assert(offsetof(KilnUiEntityScreensApi, nav_end) == 80);
#endif
#endif

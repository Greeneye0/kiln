/* SPDX-License-Identifier: MIT
 * kiln.ui.gamehud v1, client only, since 0.2.0-dev.32.13. Kiln's entries in the game's own HUD pieces, for Kiln.Ui's
 * GameHints and GameCompass, and (since 0.2.0-dev.33.1, appended: the table grew from 24 to 40 bytes, callers check
 * header.size) moving, hiding and scaling the game's HUD parts. Internal to Kiln: not a mod API (mods use
 * Kiln.Ui.GameHints, Kiln.Ui.GameCompass and, for the parts, Kiln.Ui.GameHud).
 * After Greeneye's MIT mods (GreeneyeDS / Greeneye0: Quick Deposit, The Worst Map Mod, Find) and, for the parts, EMF's HUD editor
 * (MIT, EMF contributors); docs/kiln/services/game-hud.md.
 *
 * Hints (sigdb feature ui.game_hints): entries in the game's key-hint bar, the row of key caps and controller glyphs
 * at the bottom of a menu screen. kiln-core puts the entries set with set_hints first in the bar of the screen with the
 * most game entries (a screen may draw a second, smaller bar: an item card's), each a copy of a shown game entry with
 * Kiln's label and Kiln's binding. The game draws the key cap or the controller glyph from the binding, as for its own
 * entries (its own device choice). Kiln writes the binding into the hint function's stack copy of the action's binding
 * record: the game's own bindings are never written. A bar with no shown game entry (nothing to copy) gets no entries.
 * At most KILN_UI_GAMEHUD_HINTS_MAX entries; a bar holds at most KILN_UI_GAMEHUD_BAR_MAX in all (game entries first
 * counted: Kiln's are left out where they do not fit).
 *
 * Compass (ui.game_compass): no hook. prepare reports the game compass's layout (Find's measurement, sigdb ui/compass.*)
 * on a build whose compass function resolved; Kiln.Ui draws its marks over the game's compass from it.
 *
 * HUD parts (sigdb features ui.game_hud_parts, and ui.game_hud_scale): kiln-core moves, hides and scales the
 * game's own HUD pieces, the parts below (vitals, buffs, hotbar, compass, ...), each the outermost named UI scope of one
 * piece of the HUD. The game passes a scope's name hash with every scope it opens; kiln-core finds the 14 parts by it and, at
 * the scope's close (the game takes the node's position there), adds the edit's offset to the layout node's position; a hidden
 * part is moved 20000 units up and left. With KILN_UI_GAMEHUD_PART_SCALE it also pushes a scale transform on the part's drawing
 * layer right after the scope opens and pops it right after it closes, so everything the part draws, text included, is scaled
 * about the point of its rectangle nearest a screen edge (or the centre). After EMF's HUD editor (MIT, EMF contributors).
 * Units are the game's UI units (a pixel of a 1920x1080 screen; the HUD's own space is reported by `parts`). set_part_edits
 * replaces the whole set of edits kiln-core keeps (one call from one mod's editor; the last call wins); parts returns what
 * the game laid out last, without the edits: with Kiln's own offset taken out, and for a part inside another part (buffs in
 * vitals, shroud in the compass) the outer part's offset too; an outer part's scale is a transform, not a layout number, so
 * it is nothing to take out. The rectangle is in the game's own layout space, not checked to be one screen space for all parts.
 * Fail safe: the hooks read one immutable copy of the edits (no lock, no allocation, no log line while the game draws), and
 * every read and write of the game's memory is guarded: a failed one turns the parts off (prepare then reports them off, one
 * kiln.log line), a transform stack that does not match turns scale off alone (moving and hiding go on). A pushed transform
 * is popped at the part's close whatever happens to the edits; a part whose close the hooks did not see by the end of the
 * game's UI frame is dropped there, and scale turns off (its transform can no longer be popped as pushed). No part is
 * touched while its edit is the default.
 *
 * Any thread for prepare, set_hints, parts and set_part_edits; the game's UI thread draws.
 */
#ifndef KILN_UI_GAMEHUD_H
#define KILN_UI_GAMEHUD_H
#include "../kiln_api.h"
#ifdef __cplusplus
extern "C" {
#endif
#define KILN_UI_GAMEHUD_SERVICE "kiln.ui.gamehud"
#define KILN_UI_GAMEHUD_VERSION 1u

#define KILN_UI_GAMEHUD_HINTS 1u    /* entries in the game's key-hint bar (ui.game_hints) */
#define KILN_UI_GAMEHUD_COMPASS 2u  /* the game compass's layout (ui.game_compass) */
#define KILN_UI_GAMEHUD_PARTS 4u       /* move and hide the game's HUD parts (ui.game_hud_parts) */
#define KILN_UI_GAMEHUD_PART_SCALE 8u  /* scale them too (ui.game_hud_scale); either kind installs the one set of taps */
#define KILN_UI_GAMEHUD_PLAY_HIDE 16u  /* hide the whole play display at PlayStateUi's outer opacity scope (ui.game_hud_play_hide) */

#define KILN_UI_GAMEHUD_HINTS_MAX 8u  /* Kiln's entries in a bar */
#define KILN_UI_GAMEHUD_BAR_MAX 24u   /* entries in a bar in all */
#define KILN_UI_GAMEHUD_LABEL 128u    /* bytes of one label */

/* The HUD parts' ids (KilnUiGameHudPart::id and KilnUiGameHudPartEdit::id), in this order; the name `parts` gives each is the
 * word after PART_ in lower case ("vitals"). */
#define KILN_UI_GAMEHUD_PART_VITALS 0u         /* health, mana and stamina */
#define KILN_UI_GAMEHUD_PART_BUFFS 1u          /* buffs and food */
#define KILN_UI_GAMEHUD_PART_HOTBAR 2u
#define KILN_UI_GAMEHUD_PART_COMPASS 3u
#define KILN_UI_GAMEHUD_PART_SHROUD 4u         /* the shroud timer and meters */
#define KILN_UI_GAMEHUD_PART_QUESTS 5u         /* the quest tracker */
#define KILN_UI_GAMEHUD_PART_OXYGEN 6u         /* oxygen and the glider */
#define KILN_UI_GAMEHUD_PART_LOOT 7u           /* the loot log */
#define KILN_UI_GAMEHUD_PART_BOSS 8u           /* the boss bar */
#define KILN_UI_GAMEHUD_PART_CROSSHAIR 9u
#define KILN_UI_GAMEHUD_PART_CHAT 10u
#define KILN_UI_GAMEHUD_PART_NOTIFICATIONS 11u
#define KILN_UI_GAMEHUD_PART_MULTITOOL 12u
#define KILN_UI_GAMEHUD_PART_STAMINA_RING 13u  /* the floating stamina ring drawn beside the player (floatingResourceWidgetRoot) */
#define KILN_UI_GAMEHUD_PART_COUNT 14u
/* The map edge is a separate hide-only row after the play scopes. */
#define KILN_UI_GAMEHUD_PART_MAP_EDGE 14u
#define KILN_UI_GAMEHUD_PART_SHROUD_MESSAGE 15u /* hide only, below the timer, since 1.0 */
#define KILN_UI_GAMEHUD_ITEM_CARD 1u

/* KilnUiGameHudPart::flags */
#define KILN_UI_GAMEHUD_PART_SEEN 1u    /* the game opened the part's scope since kiln-core hooked it */
#define KILN_UI_GAMEHUD_PART_DRAWN 2u   /* the part was drawn (its scope closed) in the latest completed UI frame */
#define KILN_UI_GAMEHUD_PART_EDITED 4u  /* an edit that moves, hides or scales it is set now (an outline alone is not) */
/* KilnUiGameHudPartEdit::flags */
#define KILN_UI_GAMEHUD_PART_HIDDEN 1u   /* not drawn: moved far off the screen (dx and dy still add to that) */
#define KILN_UI_GAMEHUD_PART_OUTLINE 2u  /* the game's own debug outline (a magenta frame) around the part */
/* the largest move in either direction, UI units; the scale is 0.5..2 */
#define KILN_UI_GAMEHUD_PART_MOVE_MAX 4000u

/* One entry. key: a Windows virtual-key code (kiln_ui.h's key codes; the mouse's middle and side buttons 0x04..0x06),
 * 0 = none; key_mods: KILN_UI_MOD_CTRL | SHIFT | ALT. pad: KILN_UI_VK_PAD_*, 0 = none; pad_mods: KILN_UI_MOD_PAD_*.
 * At least one of key and pad. A half the game cannot draw (a key it has no key cap for, the wheel, the left or right
 * mouse button, a controller button with more than three held) stays empty: the entry shows without a glyph on that
 * device. label: UTF-8, 1..KILN_UI_GAMEHUD_LABEL bytes (label_len), no NUL. */
typedef struct KilnUiGameHint {
    uint32_t key;
    uint32_t key_mods;
    uint32_t pad;
    uint32_t pad_mods;
    uint32_t label_len;
    uint32_t reserved;  /* 0 for the main bar, KILN_UI_GAMEHUD_ITEM_CARD to include the pointed item's hint rows */
    char label[KILN_UI_GAMEHUD_LABEL];
} KilnUiGameHint;

typedef struct KilnUiGameHudState {
    uint32_t size;      /* sizeof(KilnUiGameHudState): set by the caller */
    uint32_t ready;     /* KILN_UI_GAMEHUD_* on now: installed, not faulted */
    uint32_t hints;     /* entries set now */
    uint32_t reserved;
    uint64_t bars;      /* bars Kiln's entries were drawn in since the process started */
    /* KILN_UI_GAMEHUD_COMPASS: the game compass's icon centre (UI units from the top of the screen, horizontally at the
     * screen's centre), its scale (UI units per radian of bearing) and its ends (radians either side of the view's
     * heading); 0 while not ready. A UI unit is a pixel of a 1920x1080 screen. */
    float compass_y;
    float compass_units_per_radian;
    float compass_half_span;
    uint32_t reserved2;
} KilnUiGameHudState;

/* One HUD part as `parts` reports it. x, y, w, h: the part's rectangle in UI units as the game laid it out last (the
 * previous layout's, so one frame old), with Kiln's own move and hide, and those of the parts it sits inside, taken out
 * again; 0 until the part was drawn once.
 * Scale is not in it: it is the part's own size, the scale shows on screen. name: the part's id word, a static string. */
typedef struct KilnUiGameHudPart {
    uint32_t size;      /* sizeof(KilnUiGameHudPart): set by kiln-core */
    uint32_t id;        /* KILN_UI_GAMEHUD_PART_* */
    uint32_t flags;     /* KILN_UI_GAMEHUD_PART_SEEN | _DRAWN | _EDITED */
    uint32_t reserved;  /* 0 */
    float x, y, w, h;
    KilnStr name;
} KilnUiGameHudPart;

/* One edit. dx, dy: UI units added to the part's position (right, down), at most KILN_UI_GAMEHUD_PART_MOVE_MAX either way;
 * scale: 0.5..2, 1 = none (where scale is not ready it is accepted and applied as 1). A part with no edit is left alone. */
typedef struct KilnUiGameHudPartEdit {
    uint32_t id;        /* KILN_UI_GAMEHUD_PART_* */
    uint32_t flags;     /* KILN_UI_GAMEHUD_PART_HIDDEN | _OUTLINE */
    float dx, dy;
    float scale;
    uint32_t reserved;  /* 0 */
} KilnUiGameHudPartEdit;

typedef struct KilnUiGameHudApi {
    KilnServiceHeader header; /* { sizeof(KilnUiGameHudApi), KILN_UI_GAMEHUD_VERSION } */
    /* Installs what `kinds` (KILN_UI_GAMEHUD_*) need that is not in yet, once each (call it on the tick or UI thread: the
     * first hook briefly stops the game's other threads), and fills *out (out->size set first). A kind whose sigdb
     * feature did not resolve, whose row is held, or whose hook failed is not in out->ready (kiln.log says why, once).
     * UNAVAILABLE: a dedicated server. INVALID_ARGUMENT: out NULL or too small. */
    KilnResult(KILN_CALL* prepare)(uint32_t kinds, KilnUiGameHudState* out);
    /* The entries the bar shows from the next frame on, in order (count 0: none), replacing the last set. kiln-core keeps
     * its own copy. OK. UNAVAILABLE: hints are not ready. BUFFER_TOO_SMALL: more than KILN_UI_GAMEHUD_HINTS_MAX.
     * INVALID_ARGUMENT: hints NULL with a count, a label, a reserved field, no key and no pad, or modifiers without
     * their key or button. */
    KilnResult(KILN_CALL* set_hints)(const KilnUiGameHint* hints, uint32_t count);
    /* KILN_UI_GAMEHUD_PARTS: the original 13 parts, stamina ring if cap >= 14, then the map edge if cap >= 15,
     * and the separate Shroud warning on supported clients if cap >= 16.
     * Rows are written in id order (each out[i].size is
     * set by kiln-core), *count = how many were written, *space_w and *space_h (either may be NULL) = the size of the HUD's
     * space in UI units (1920 x 1080 until the game's play-HUD scope was measured). OK. UNAVAILABLE: parts are not ready.
     * INVALID_ARGUMENT: count NULL, or out NULL with a cap above 0. BUFFER_TOO_SMALL: cap below 13 (what fits was written). A 33.x caller with room for 13 gets its original set and OK. */
    KilnResult(KILN_CALL* parts)(KilnUiGameHudPart* out, uint32_t cap, uint32_t* count, float* space_w, float* space_h);
    /* The edits the game's HUD shows from the next frame, replacing the last set (count 0: none, every part as the game has
     * it). kiln-core keeps its own copy. OK. UNAVAILABLE: parts are not ready. INVALID_ARGUMENT, nothing kept: edits NULL
     * with a count, an id that is unknown or twice, a number that is not finite, a move past KILN_UI_GAMEHUD_PART_MOVE_MAX,
     * a scale outside 0.5..2, a reserved field that is not 0, a flag that is unknown. */
    KilnResult(KILN_CALL* set_part_edits)(const KilnUiGameHudPartEdit* edits, uint32_t count);
    /* --- since mod API 0.2.80 (table grew from 40 to 56 bytes; callers check header.size) --- */
    /* KILN_UI_GAMEHUD_PLAY_HIDE: sets whether the whole in-game play display is hidden (hide_game 0/1) and whether Kiln's
     * own play-time overlays are hidden too (hide_kiln_overlay 0/1). Only takes effect while the game is in play on the
     * InGame HUD screen: menus, dialogs, pause menu, chat and death screen always remain visible. OK. UNAVAILABLE:
     * play-hide is not ready (prepare(KILN_UI_GAMEHUD_PLAY_HIDE) failed or faulted). INVALID_ARGUMENT: a flag above 1. */
    KilnResult(KILN_CALL* set_play_hidden)(uint8_t hide_game, uint8_t hide_kiln_overlay);
    /* Reads the current play-display hide flags (any thread; either pointer may be NULL; both report 0 while play-hide is
     * not ready or faulted). Used by native Kiln overlays (markers, speech bubbles) when hide_kiln_overlay is set. */
    KilnResult(KILN_CALL* play_hidden)(uint8_t* out_game, uint8_t* out_kiln_overlay);
} KilnUiGameHudApi;
#ifdef __cplusplus
}
static_assert(sizeof(KilnUiGameHint) == 152);
static_assert(offsetof(KilnUiGameHint, label) == 24);
static_assert(sizeof(KilnUiGameHudState) == 40);
static_assert(offsetof(KilnUiGameHudState, bars) == 16);
static_assert(offsetof(KilnUiGameHudState, compass_y) == 24);
static_assert(sizeof(KilnUiGameHudPart) == 48);
static_assert(offsetof(KilnUiGameHudPart, x) == 16);
static_assert(offsetof(KilnUiGameHudPart, name) == 32);
static_assert(sizeof(KilnUiGameHudPartEdit) == 24);
static_assert(offsetof(KilnUiGameHudPartEdit, dx) == 8);
static_assert(offsetof(KilnUiGameHudPartEdit, scale) == 16);
static_assert(sizeof(KilnUiGameHudApi) == 56);
static_assert(offsetof(KilnUiGameHudApi, prepare) == 8);
static_assert(offsetof(KilnUiGameHudApi, set_hints) == 16);
static_assert(offsetof(KilnUiGameHudApi, parts) == 24);
static_assert(offsetof(KilnUiGameHudApi, set_part_edits) == 32);
static_assert(offsetof(KilnUiGameHudApi, set_play_hidden) == 40);
static_assert(offsetof(KilnUiGameHudApi, play_hidden) == 48);
#endif
#endif

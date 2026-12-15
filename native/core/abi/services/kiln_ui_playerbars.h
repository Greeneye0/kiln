/* SPDX-License-Identifier: MIT
 * kiln.ui.playerbars v1, client only, since 0.2.0-dev.32.37 (kiln#259); bar edits since 0.2.0-dev.33.5.
 *
 * The local player's own HUD bars: health, mana, stamina and the focus (special ability) bar. Every one is drawn by the
 * game's resource bar widget; this service records, for each of the four, the rectangle the widget laid the bar out in
 * (canvas units, and screen pixels through the UI frame's viewport and pixels-per-unit, as kiln.ui.enemybars does) at
 * the current resolution, UI scale and HUD layout, its value and max, and whether the game drew it in the latest
 * completed UI frame (a bar the HUD leaves out, or every bar while a menu hides the HUD, is not visible).
 *
 * Tick marks: the widget draws a tick every (bar width x tick fraction) when its tick fraction is above 0. The game
 * sets the mana bar's every frame (the selected spell's mana cost) and leaves health, stamina and focus at 0 (no ticks).
 * set_tick_spacing overrides one bar's spacing in the bar's own value units (ticks at every multiple of `spacing`;
 * 0 = no ticks); the override is written just before the game draws the bar and the game's own fraction is put back
 * right after, so nothing of the game's state changes. Overrides are per mod owner, the most recent one wins, and an
 * owner's go when it clears them or unloads. The widget steps across the bar in float increments of (width x fraction),
 * so a spacing that would draw more than KILN_UI_PLAYERBARS_MAX_TICKS ticks (spacing < max / MAX_TICKS) draws none
 * (tick_spacing 0 in the snapshot): a far finer step would stall the widget's loop and hang the UI thread.
 *
 * focus_full_cue: queues the HUD's own "focus full" event (the game posts it when focus reaches its max); the focus bar
 * consumes it in the next UI frame and plays its own focus-full sound. Presentation only: no game value changes. A
 * queued cue the HUD does not take within KILN_UI_PLAYERBARS_CUE_FRAMES UI frames (no HUD) is dropped.
 *
 * Shields (absorbs, since the shield-bars lane of 0.2.0-dev.32.37): a shield is drawn as a segment of its own colour on a
 * health bar right after the current health. Width is the amount over the bar's max, with a two-pixel minimum while
 * positive (1% before the HUD has a measured width). Snapshot amounts stay exact. When the shield does not fit
 * before the bar's end it sits at the end and covers the last of the health (the bar then reads "full, this much of it
 * shield"). set_own_shield is the local player's HUD health bar: the widget's own "rising" segment (bar +0x50 / +0xd5,
 * its end +0x7c, the fill +0x34 only on overflow) is set just for the draw and restored even on unwind. A private copy
 * of the style supplies the rising colour and its strength at +0x28. The shared style stays untouched. set_shield is an
 * entity's over-head bar (players, creatures): the game's over-head bar fill helper is called with Kiln's fill and trail
 * width and a copy of its colour block with the shield colour in the trail's slot; nothing of the game's is written.
 * Both are display only and need their own sigdb feature (ui.shield_bars, ui.shield_overhead); unknown builds draw none.
 * Colours are Kiln's 0xRRGGBBAA. At most KILN_UI_PLAYERBARS_MAX_SHIELDS entities have a shield at once.
 *
 * Bar edits (set_bar_edits, since 0.2.0-dev.33.5): the health, mana and
 * stamina bars can be moved, reordered, hidden and recoloured, the panel behind them tinted, and the status list (the
 * buffs and debuffs beside the food icons) made to grow upward. The focus bar is never touched. The method is EMF's HUD
 * editor (MIT, EMF contributors): a translation is pushed on the HUD's drawing layer around the game's call that draws the
 * bar (the same offset is added to the rectangle the widget returns, which the HUD's panel is laid out from, and which
 * `copy` then reports), the bar's colours are a private copy of the game's six-colour style block with the colours set
 * (the game's intensity and, unless a colour's alpha is given, its alpha are kept; the game's own block is never
 * written), and the panel's tint is replaced where the game passes it. Edits act only while the HUD's "vitalBars" scope is
 * open and only for those three bars. A shield on the health bar (set_own_shield) and a colour edit go through one private
 * copy of the style: while a shield is drawn its colour is the style's last (heal) colour. Two sigdb features, each off
 * alone: ui.player_bar_edits (move, order, hide, bar colours, status list) and ui.player_bar_panel (the panel's tint).
 * Owners and the merge: every owner has its own set (a call replaces that owner's set; count 0 with a NULL layout drops it; an
 * owner's set goes when the owner unloads; a dead owner gets KILN_ERR_REVOKED; at most KILN_UI_PLAYERBARS_MAX_EDIT_OWNERS mod
 * owners have a set, then KILN_ERR_BUFFER_TOO_SMALL; owner 0 always has room). A set holds only what its flags say (PLACE_SET, a colour's SET, ORDER_SET,
 * PANEL_COLOR_SET, STATUS_SET); the sets are merged per field (each bar's placement, each bar's five colours, the order, the
 * panel's colour, the status list's direction): owner 0 (Kiln itself: the player's saved layout, the HUD editor while it holds
 * the arrangement lease) wins where it has the field set, else the most recently set mod owner that has it, else the game's own.
 * So a mod's call never moves a bar the player has placed, and the mod's set takes over again when Kiln clears its own.
 * `copy` reports a bar's moved rectangle (where it is drawn) and KILN_UI_PLAYERBAR_SNAP_EDITED when an edit was applied to it
 * in the frame the rectangle is from. A bar the merged edits hide is not reported as visible: its row keeps the rectangle and
 * the flags (EDITED as then) of the last frame it was drawn in view; the hidden draws are not published.
 * Fail safe: the hooks read one immutable copy of the merged edits; a pushed translation is popped right after the bar's call
 * whatever happens, and a transform stack that does not match, or a failed read or write of the game's memory, turns the
 * edits off for the session (status.edits then reports it, one kiln.log line).
 *
 * Thread safety: API functions are safe from any thread; snapshots update on the game's UI thread.
 */
#ifndef KILN_UI_PLAYERBARS_H
#define KILN_UI_PLAYERBARS_H
#include "../kiln_api.h"
#ifdef __cplusplus
#include <cstddef>
extern "C" {
#endif

#define KILN_UI_PLAYERBARS_SERVICE "kiln.ui.playerbars"
#define KILN_UI_PLAYERBARS_VERSION 1u
#define KILN_UI_PLAYERBARS_REASON_MAX 160
#define KILN_UI_PLAYERBARS_CUE_FRAMES 120u
#define KILN_UI_PLAYERBARS_MAX_TICKS 512u /* the most ticks a mod's spacing draws across one bar */
#define KILN_UI_PLAYERBARS_MAX_SHIELDS 512u /* entities with an over-head shield at once */

/* The bars (KilnUiPlayerBarSnapshot.bar, set_tick_spacing's bar). */
#define KILN_UI_PLAYERBAR_HEALTH 0u
#define KILN_UI_PLAYERBAR_MANA 1u
#define KILN_UI_PLAYERBAR_STAMINA 2u
#define KILN_UI_PLAYERBAR_FOCUS 3u
#define KILN_UI_PLAYERBAR_COUNT 4u

/* KilnUiPlayerBarSnapshot.flags */
#define KILN_UI_PLAYERBAR_SNAP_VISIBLE (1u << 0)   /* drawn in the latest completed UI frame */
#define KILN_UI_PLAYERBAR_SNAP_SEEN (1u << 1)      /* drawn at least once since the client world started */
#define KILN_UI_PLAYERBAR_SNAP_SCREEN (1u << 2)    /* screen_* hold pixels (the frame's viewport was readable) */
#define KILN_UI_PLAYERBAR_SNAP_TICKS_SET (1u << 3) /* a mod's set_tick_spacing applies to this bar */
#define KILN_UI_PLAYERBAR_SNAP_SHIELD (1u << 4)    /* a shield segment was drawn on this bar (health only) */
#define KILN_UI_PLAYERBAR_SNAP_EDITED (1u << 5)    /* a move or colour edit was applied to this bar in the frame the rectangle is from */

/* KilnUiPlayerBarEdit.flags (since 0.2.0-dev.33.5) */
#define KILN_UI_PLAYERBAR_EDIT_HIDDEN (1u << 0)        /* the bar is not drawn where the HUD can show it */
#define KILN_UI_PLAYERBAR_EDIT_FILL_SET (1u << 1)      /* `fill` is used (the bar's filled part) */
#define KILN_UI_PLAYERBAR_EDIT_EMPTY_SET (1u << 2)     /* `empty` is used (the part not filled) */
#define KILN_UI_PLAYERBAR_EDIT_FILL_END_SET (1u << 3)  /* `fill_end` is used (the bright end of the fill) */
#define KILN_UI_PLAYERBAR_EDIT_DAMAGE_SET (1u << 4)    /* `damage` is used (the part that was just lost) */
#define KILN_UI_PLAYERBAR_EDIT_HEAL_SET (1u << 5)      /* `heal` is used (the part that was just gained) */
#define KILN_UI_PLAYERBAR_EDIT_PLACE_SET (1u << 6)     /* dx, dy and HIDDEN are this owner's word for the bar (without it they must be 0 / clear) */
#define KILN_UI_PLAYERBAR_EDIT_FLAGS_ALL 0x7fu
#define KILN_UI_PLAYERBAR_EDIT_MOVE_MAX 4000u           /* UI units, either way, as the HUD parts' */
#define KILN_UI_PLAYERBAR_EDIT_COUNT 3u                /* health, mana, stamina: the bars an edit can name */

/* KilnUiPlayerBarsLayout.flags (since 0.2.0-dev.33.5) */
#define KILN_UI_PLAYERBARS_LAYOUT_PANEL_COLOR_SET (1u << 0) /* `panel` is used */
#define KILN_UI_PLAYERBARS_LAYOUT_STATUS_UP (1u << 1)       /* the status list grows upward from the food icons' bottom edge */
#define KILN_UI_PLAYERBARS_LAYOUT_ORDER_SET (1u << 2)       /* `order` is used (without it order must be 0, 0, 0) */
#define KILN_UI_PLAYERBARS_LAYOUT_STATUS_SET (1u << 3)      /* the status list's direction is said: STATUS_UP on or off */
#define KILN_UI_PLAYERBARS_LAYOUT_FLAGS_ALL 0xfu
#define KILN_UI_PLAYERBARS_MAX_EDIT_OWNERS 32u              /* mod owners with a bar edit set at once (owner 0 always has room) */

/* KilnUiPlayerBarsStatus.edits (since 0.2.0-dev.33.5): what set_bar_edits works for now (installed, not faulted), in the low
 * byte; bits 8..15 (EDITS_OWNERS_SHIFT, EDITS_OWNERS_MASK) are the number of owners that have a set now */
#define KILN_UI_PLAYERBARS_EDITS_BARS (1u << 0)  /* move, order, hide, colours, status list (ui.player_bar_edits) */
#define KILN_UI_PLAYERBARS_EDITS_PANEL (1u << 1) /* the panel's tint (ui.player_bar_panel) */
#define KILN_UI_PLAYERBARS_EDITS_OWNERS_SHIFT 8u
#define KILN_UI_PLAYERBARS_EDITS_OWNERS_MASK 0xffu

/* KilnUiPlayerBarsStatus.shields */
#define KILN_UI_PLAYERBARS_SHIELD_OWN (1u << 0)      /* the local player's HUD health bar draws shields (ui.shield_bars) */
#define KILN_UI_PLAYERBARS_SHIELD_OVERHEAD (1u << 1) /* over-head bars draw shields (ui.shield_overhead) */

typedef struct KilnUiPlayerBarSnapshot {
    uint32_t size;
    uint32_t bar;   /* KILN_UI_PLAYERBAR_* */
    uint32_t flags; /* KILN_UI_PLAYERBAR_SNAP_* */
    int32_t value;  /* the bar's current value as the HUD drew it */
    int32_t max;    /* the bar's max as the HUD drew it */
    uint32_t reserved0;
    float canvas_x; /* the bar's root rectangle in canvas units: left, top, width, height */
    float canvas_y;
    float canvas_w;
    float canvas_h;
    float screen_x; /* the same rectangle in swapchain pixels (valid with KILN_UI_PLAYERBAR_SNAP_SCREEN) */
    float screen_y;
    float screen_w;
    float screen_h;
    float tick_spacing;      /* the spacing drawn, in value units (0 = no ticks) */
    float game_tick_spacing; /* the game's own spacing for this bar this frame, in value units (0 = no ticks) */
    uint64_t frame;          /* the UI frame the rectangle is from (0 = never drawn) */
    int32_t shield;          /* the shield drawn on this bar, health points (0 = none; health only) */
    uint32_t reserved1;
} KilnUiPlayerBarSnapshot;

typedef struct KilnUiPlayerBarsStatus {
    uint32_t size;
    uint32_t ready;
    uint32_t overrides; /* bars with a mod's tick spacing */
    uint32_t cue_ready; /* focus_full_cue can post (sigdb feature ui.focus_full_cue) */
    uint64_t frame;     /* the latest completed UI frame the service saw */
    char reason[KILN_UI_PLAYERBARS_REASON_MAX];
    uint32_t shields;   /* KILN_UI_PLAYERBARS_SHIELD_*: which bars draw shields */
    uint32_t edits;     /* KILN_UI_PLAYERBARS_EDITS_*: which edits work (0 until set_bar_edits installed them) */
} KilnUiPlayerBarsStatus;

/* One bar's edit (since 0.2.0-dev.33.5). bar: KILN_UI_PLAYERBAR_HEALTH, _MANA or _STAMINA. With PLACE_SET, dx and dy are UI units
 * added to the bar's position (right, down), finite and at most KILN_UI_PLAYERBAR_EDIT_MOVE_MAX either way, and HIDDEN says
 * whether the bar is hidden; without it dx and dy must be 0 and HIDDEN clear (INVALID_ARGUMENT). A colour is 0xRRGGBBAA and is used
 * only where its flag is set; an alpha of 0 keeps the game's alpha for that colour (the game blinks and fades the bars
 * through alpha and intensity), anything else replaces it. With `fill` set and `fill_end` not, the fill's end is the fill
 * lightened 40 percent toward white. */
typedef struct KilnUiPlayerBarEdit {
    uint32_t bar;
    uint32_t flags; /* KILN_UI_PLAYERBAR_EDIT_* */
    float dx;
    float dy;
    uint32_t fill;
    uint32_t empty;
    uint32_t fill_end;
    uint32_t damage;
    uint32_t heal;
} KilnUiPlayerBarEdit;

/* The bars together (since 0.2.0-dev.33.5). With ORDER_SET, order is the three bars from the top down, a permutation of 0, 1, 2
 * (without it order must be 0, 0, 0: INVALID_ARGUMENT otherwise); the bars are stacked from the top of the topmost bar the game drew, each next one below the last with the game's own gap, a hidden
 * bar leaving no hole (an order of 0, 1, 2 and no hidden bar changes nothing). panel: 0xRRGGBBAA, the tint of the panel behind
 * the bars (its alpha as for a bar colour), used with KILN_UI_PLAYERBARS_LAYOUT_PANEL_COLOR_SET (not read without it).
 * STATUS_SET says the status list's direction: with STATUS_UP it grows upward from the food icons' bottom edge, without it
 * it is the game's own (downward); STATUS_UP without STATUS_SET is INVALID_ARGUMENT. */
typedef struct KilnUiPlayerBarsLayout {
    uint8_t order[3];
    uint8_t flags; /* KILN_UI_PLAYERBARS_LAYOUT_* */
    uint32_t panel;
} KilnUiPlayerBarsLayout;

typedef struct KilnUiPlayerBarsApi {
    KilnServiceHeader header;
    /* Checks the sigdb feature ui.player_bars and installs the hooks on first use; status is filled either way. */
    KilnResult(KILN_CALL* prepare)(KilnUiPlayerBarsStatus* status);
    /* Copies the four bars, indexed by KILN_UI_PLAYERBAR_* (capacity rows at most); out_frame may be NULL. */
    KilnResult(KILN_CALL* copy)(KilnUiPlayerBarSnapshot* out, uint32_t capacity, uint32_t* out_count, uint64_t* out_frame);
    /* spacing >= 0 and finite, in the bar's value units; 0 = no ticks (also: finer than max / MAX_TICKS at draw time).
     * KILN_ERR_UNAVAILABLE when not prepared. */
    KilnResult(KILN_CALL* set_tick_spacing)(KilnOwner owner, uint32_t bar, float spacing);
    /* Drops this owner's spacing for the bar (the next most recent owner's, or the game's, applies). */
    KilnResult(KILN_CALL* clear_tick_spacing)(KilnOwner owner, uint32_t bar);
    /* The spacing set by a mod (*out_set 1) or 0 with *out_set 0. */
    KilnResult(KILN_CALL* get_tick_spacing)(uint32_t bar, float* out_spacing, uint32_t* out_set);
    /* Queues the HUD's own focus-full event for the next UI frame. KILN_ERR_UNAVAILABLE without ui.focus_full_cue. */
    KilnResult(KILN_CALL* focus_full_cue)(KilnOwner owner);
    /* The shield on the local player's own HUD health bar, health points (0 or less = none), colour 0xRRGGBBAA.
     * KILN_ERR_UNAVAILABLE when not prepared or ui.shield_bars is off (the value is kept either way). */
    KilnResult(KILN_CALL* set_own_shield)(int32_t amount, uint32_t rgba);
    /* The shield on an entity's over-head bar, health points (0 or less = none), colour 0xRRGGBBAA. KILN_ERR_BUFFER_TOO_SMALL
     * when KILN_UI_PLAYERBARS_MAX_SHIELDS other entities have one; KILN_ERR_INVALID_ARGUMENT for entity 0. */
    KilnResult(KILN_CALL* set_shield)(uint32_t entity, int32_t amount, uint32_t rgba);
    /* Drops every over-head shield and the own bar's (a world change). */
    KilnResult(KILN_CALL* clear_shields)(void);
    /* Since 0.2.0-dev.33.5 (callers check header.size). This owner's bar edits, from the next frame on, replacing the owner's last
     * set: `count` bar edits (at most one per bar) and optionally the layout (NULL: none). count 0 with a NULL layout drops the
     * owner's set; an owner's set also goes when the owner unloads. The owners' sets are merged per field, owner 0 first, then the
     * most recent mod (see above). The first call that sets any edit installs the hooks (call it on the tick or UI thread: the
     * first hook briefly stops the game's other threads); prepare then reports in status->edits what works. OK, also when only
     * part of what was asked can be done (check status->edits). UNAVAILABLE: not a client, or the bar edits cannot be installed on
     * this game build (status->reason names the feature that is off and why). REVOKED: the owner is not alive.
     * BUFFER_TOO_SMALL: KILN_UI_PLAYERBARS_MAX_EDIT_OWNERS other mod owners have a set (owner 0 always has room). INVALID_ARGUMENT, nothing kept: edits NULL
     * with a count, a count above 3, a bar that is not health, mana or stamina or is named twice, a flag that is unknown, a move
     * or hide without PLACE_SET, a dx or dy that is not finite or beyond the move limit, an order that is not a permutation of
     * 0, 1, 2 (or not 0, 0, 0 without ORDER_SET), STATUS_UP without STATUS_SET. */
    KilnResult(KILN_CALL* set_bar_edits)(KilnOwner owner, const KilnUiPlayerBarEdit* edits, uint32_t count,
                                         const KilnUiPlayerBarsLayout* layout);
} KilnUiPlayerBarsApi;

#ifdef __cplusplus
}

static_assert(sizeof(KilnUiPlayerBarSnapshot) == 80, "KilnUiPlayerBarSnapshot size");
static_assert(offsetof(KilnUiPlayerBarSnapshot, shield) == 72, "KilnUiPlayerBarSnapshot.shield");
static_assert(offsetof(KilnUiPlayerBarSnapshot, canvas_x) == 24, "KilnUiPlayerBarSnapshot.canvas_x");
static_assert(offsetof(KilnUiPlayerBarSnapshot, screen_x) == 40, "KilnUiPlayerBarSnapshot.screen_x");
static_assert(offsetof(KilnUiPlayerBarSnapshot, tick_spacing) == 56, "KilnUiPlayerBarSnapshot.tick_spacing");
static_assert(offsetof(KilnUiPlayerBarSnapshot, frame) == 64, "KilnUiPlayerBarSnapshot.frame");
static_assert(sizeof(KilnUiPlayerBarsStatus) == 32 + KILN_UI_PLAYERBARS_REASON_MAX, "KilnUiPlayerBarsStatus size");
static_assert(offsetof(KilnUiPlayerBarsStatus, shields) == 24 + KILN_UI_PLAYERBARS_REASON_MAX, "KilnUiPlayerBarsStatus.shields");
static_assert(offsetof(KilnUiPlayerBarsStatus, frame) == 16, "KilnUiPlayerBarsStatus.frame");
static_assert(offsetof(KilnUiPlayerBarsStatus, edits) == 28 + KILN_UI_PLAYERBARS_REASON_MAX, "KilnUiPlayerBarsStatus.edits");
static_assert(sizeof(KilnUiPlayerBarEdit) == 36, "KilnUiPlayerBarEdit size");
static_assert(offsetof(KilnUiPlayerBarEdit, dx) == 8, "KilnUiPlayerBarEdit.dx");
static_assert(offsetof(KilnUiPlayerBarEdit, fill) == 16, "KilnUiPlayerBarEdit.fill");
static_assert(offsetof(KilnUiPlayerBarEdit, heal) == 32, "KilnUiPlayerBarEdit.heal");
static_assert(sizeof(KilnUiPlayerBarsLayout) == 8, "KilnUiPlayerBarsLayout size");
static_assert(offsetof(KilnUiPlayerBarsLayout, flags) == 3, "KilnUiPlayerBarsLayout.flags");
static_assert(offsetof(KilnUiPlayerBarsLayout, panel) == 4, "KilnUiPlayerBarsLayout.panel");
static_assert(sizeof(KilnUiPlayerBarsApi) == sizeof(KilnServiceHeader) + 10 * sizeof(void*), "KilnUiPlayerBarsApi layout");
static_assert(offsetof(KilnUiPlayerBarsApi, set_bar_edits) == sizeof(KilnServiceHeader) + 9 * sizeof(void*), "KilnUiPlayerBarsApi.set_bar_edits");
#endif
#endif

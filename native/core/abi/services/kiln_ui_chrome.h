/* SPDX-License-Identifier: MIT
 * kiln.ui.chrome v1 (native/services/ui, client only; experimental since 0.2.0-dev.32.2, KILNX033): the game look's frame
 * around a window, and Kiln's notices as the approved design "Kiln in Embervale" draws them (plates 09 and 10). A table of
 * its own next to kiln.ui and kiln.ui.theme (whose tokens, scale, type, art and sounds it uses).
 *
 * - Windows (begin, end): an ImGui window in the game look's frame: the solid reading surface, the game's ornamented gold
 *   frame (menu.fancyBox.frameFull, read from the player's game at run time; a flat edge where it cannot be read), and a
 *   title row with Kiln's mark, a caption in capitals and a close button. Kiln.Ui draws the Ui.Window and Ui.Screen of the
 *   player's game look with it; a native plugin may draw its own windows with it. Plain ImGui drawn inside keeps working:
 *   it takes the look pushed around the window (kiln.ui's push_style, kiln.ui.theme's push_look).
 * - Notices (toasts): the transient stack at the left of the play view (icon, tone edge, caption, title and a wrapped
 *   body, entering in turn with the game's notice sound), the server notice at the top centre, stacks at the top corners.
 * - HUD lines (hud): a one-line box at one of nine anchors that clear the game's own HUD.
 * - The scale switch (set_options, scale_here): the game look's windows follow the game's UI scale (kiln.ui.theme's scale)
 *   or the display's DPI rule, as the player chose.
 * - The classic look (push_classic): the game look as it was before 0.2.0-dev.32.2 (the game's palette as ImGui's style at
 *   the DPI scale, no frame), which Kiln.Ui keeps for the windows of mods made for an older mod API. It is also the frame's
 *   base look (what a window that pushes nothing and drawing outside windows get), as before 0.2.0-dev.32.2.
 *
 * Positions follow the game's canvas (1920 x 1080 UI units, grown along the longer side) at kiln.ui.theme's scale. Every
 * function is safe to call when the overlay does not draw: it does nothing. Check header.size >= offsetof(KilnUiChromeApi,
 * member) + sizeof(void*) before calling a member added after v1's. Guide: docs/kiln/ui.md "Game-look foundation".
 */
#ifndef KILN_UI_CHROME_H
#define KILN_UI_CHROME_H
#include "../kiln_api.h"
#include "kiln_ui_values.h"  /* KilnUiRect */
#ifdef __cplusplus
extern "C" {
#endif

#define KILN_UI_CHROME_SERVICE "kiln.ui.chrome"
#define KILN_UI_CHROME_VERSION 1u

/* KilnUiChromeWindow.flags */
enum {
    KILN_UI_CHROME_TITLE_ROW = 1u,      /* the title row: the mark, the caption, the close button (CLOSE) */
    KILN_UI_CHROME_CLOSE = 2u,          /* the close button in the title row (begin answers CLOSED when it is pressed) */
    KILN_UI_CHROME_NO_FRAME = 4u,       /* no ornamented frame: the reading surface with a hairline edge */
    KILN_UI_CHROME_NO_MOTION = 8u,      /* no fade as the window appears (also with the player's reduced motion) */
    KILN_UI_CHROME_SILENT = 16u,        /* no open and close sounds (the player's sound switch applies anyway) */
};

/* begin's result bits */
enum {
    KILN_UI_CHROME_VISIBLE = 1u,        /* draw the window's contents (ImGui's Begin answered true) */
    KILN_UI_CHROME_CLOSED = 2u,         /* the close button was pressed this frame: the caller closes the window */
    KILN_UI_CHROME_APPEARING = 4u,      /* the window appears this frame (opened, or shown again) */
};

typedef struct KilnUiChromeWindow {
    uint32_t size;          /* sizeof(KilnUiChromeWindow) */
    uint32_t flags;         /* KILN_UI_CHROME_* */
    KilnStr caption;        /* the title row's caption, drawn in capitals; empty: none */
    KilnHandle mark;        /* a kiln.ui image for the title row's mark; 0: Kiln's own mark */
    uint32_t window_flags;  /* ImGuiWindowFlags as kiln.ui's begin takes them (no title bar and no collapse are added) */
    float panel_alpha;      /* the reading surface's opacity, 0..1 (0 or not finite: 1, solid) */
    KilnStr note;           /* since 0.2.0-dev.33.2 (was reserved: an older caller leaves it empty): a muted suffix after the caption, in the
                               caption's style and the muted token; empty: none. Only with the title row; cut with the caption */
} KilnUiChromeWindow;       /* 56 bytes */

/* Notice tones (KilnUiChromeToast.tone): Kiln.ToastKind's values */
enum {
    KILN_UI_CHROME_TONE_INFO = 0,
    KILN_UI_CHROME_TONE_OK = 1,
    KILN_UI_CHROME_TONE_WARN = 2,
    KILN_UI_CHROME_TONE_BAD = 3,
};

/* Where a notice shows (KilnUiChromeToast.place) */
enum {
    KILN_UI_PLACE_STACK = 0,            /* the transient stack at the left of the play view, growing up (the default) */
    KILN_UI_PLACE_TOP_CENTER = 1,       /* the server notice under the compass, growing down */
    KILN_UI_PLACE_TOP_LEFT = 2,         /* under the game's status bars at the left, growing down */
    KILN_UI_PLACE_TOP_RIGHT = 3,        /* under the game's minimap at the right, growing down */
    KILN_UI_PLACE_COUNT = 4,
};

/* KilnUiChromeToast.state, written by toasts */
enum {
    KILN_UI_TOAST_WAITING = 0,          /* staggered: it enters after the one before it */
    KILN_UI_TOAST_ENTERING = 1,
    KILN_UI_TOAST_SHOWN = 2,
    KILN_UI_TOAST_LEAVING = 3,
    KILN_UI_TOAST_DONE = 4,             /* gone: the caller drops it */
};

/* KilnUiChromeToast.flags (since 0.2.0-dev.32.11; 0 before: a toast as it always was) */
enum {
    KILN_UI_TOAST_DISMISS = 1u,         /* in: one the player clicks away: a small close mark at its top right; a left click
                                           on it sets KILN_UI_TOAST_CLICKED. The click is never taken: it reaches the game as
                                           every click does (no capture, no hover claim). Its hold_ms says how long it stays */
    KILN_UI_TOAST_CLICKED = 0x10000u,   /* out: a left click landed on this (KILN_UI_TOAST_DISMISS) toast this frame */
};

typedef struct KilnUiChromeToast {
    uint32_t size;          /* sizeof(KilnUiChromeToast) */
    uint32_t tone;          /* KILN_UI_CHROME_TONE_* */
    uint32_t place;         /* KILN_UI_PLACE_* */
    uint32_t state;         /* out: KILN_UI_TOAST_* */
    uint64_t id;            /* larger for a later notice: the order of the stacks, the entrance sound once */
    KilnStr caption;        /* the kind in words ("Information"; the server notice's "Server notice"), drawn in capitals */
    KilnStr title;          /* the message's first line, bold */
    KilnStr body;           /* the rest, wrapped (may be empty) */
    float age_ms;           /* since the caller added it */
    float hold_ms;          /* how long it stays after it entered */
    float delay_ms;         /* in/out: its stagger, set by toasts the first frame it sees the notice (< 0: not yet);
                               the caller keeps what toasts wrote */
    uint32_t flags;         /* in/out: KILN_UI_TOAST_* flags (since 0.2.0-dev.32.11; an older kiln.ui ignores them) */
    uint32_t reserved[2];
} KilnUiChromeToast;        /* 96 bytes */

/* hud anchors: Kiln.HudAnchor's values */
enum {
    KILN_UI_ANCHOR_TOP_LEFT = 0,
    KILN_UI_ANCHOR_TOP_CENTER = 1,
    KILN_UI_ANCHOR_TOP_RIGHT = 2,
    KILN_UI_ANCHOR_MIDDLE_LEFT = 3,
    KILN_UI_ANCHOR_CENTER = 4,
    KILN_UI_ANCHOR_MIDDLE_RIGHT = 5,
    KILN_UI_ANCHOR_BOTTOM_LEFT = 6,
    KILN_UI_ANCHOR_BOTTOM_CENTER = 7,
    KILN_UI_ANCHOR_BOTTOM_RIGHT = 8,
    KILN_UI_ANCHOR_COUNT = 9,
};

typedef struct KilnUiChromeLine {
    KilnStr text;
    uint32_t color;         /* 0xRRGGBBAA; 0: the ink token */
    uint32_t reserved;
    KilnHandle icon;        /* a kiln.ui image before the text, 23 units square, drawn as it is; 0: none */
    KilnStr value;          /* drawn bold after the text and a dot ("Cinderwatch · 84 m"), in the line's colour; empty: none */
} KilnUiChromeLine;         /* 48 bytes */

typedef struct KilnUiChromeOptions {
    uint32_t size;              /* sizeof(KilnUiChromeOptions) */
    uint32_t match_game_scale;  /* 1 (the default): the game look follows the game's UI scale (kiln.ui.theme's scale);
                                   0: the display's DPI rule, as Kiln's windows were drawn before 0.2.0-dev.32.2 */
    uint32_t reserved[6];
} KilnUiChromeOptions;          /* 32 bytes */

/* hud_layout: one shared group of HUD lines. Zero flags preserve the original skin and measured anchor. */
enum {
    KILN_UI_HUD_PLACED = 1u,   /* use the viewport anchor, offsets and multiplier below */
    KILN_UI_HUD_HIDDEN = 2u,   /* measure only, leaving no obstacle for toasts */
};
typedef struct KilnUiChromeHudLayout {
    uint32_t size;               /* sizeof(KilnUiChromeHudLayout) */
    uint32_t flags;              /* KILN_UI_HUD_* */
    uint32_t anchor;             /* KILN_UI_ANCHOR_* on the overlay, also the pivot on the box */
    float offset_x, offset_y;    /* right and down in the original look's units */
    float scale;                 /* positive multiplier, clamped to 0.5..2 before fitting to the display */
    KilnUiRect rect, original;   /* out: actual and unmodified bounds in overlay pixels */
    float applied_scale;         /* out: pixels per unit of the drawn group, including fitting */
    float base_scale;            /* out: pixels per unit of the original look */
} KilnUiChromeHudLayout;

typedef struct KilnUiChromeApi {
    KilnServiceHeader header; /* { sizeof(KilnUiChromeApi), KILN_UI_CHROME_VERSION } */

    /* begin: begins an ImGui window in the game look's frame at the scale of the look in effect (push KILN_UI_STYLE_PLAYER or
     *   GAME first for the game look's; the frame's base look is the classic one), and draws the title row. ImGui gets only
     *   the id of `name`: its "###" part, or "###" + name ("Ledger###x" and "###x" are one window; the caption is the
     *   title row's). Answers KILN_UI_CHROME_* bits.
     *   Call end after every begin, also when it was not VISIBLE, as ImGui's Begin and End. Inside a frame callback (0
     *   elsewhere). */
    uint32_t(KILN_CALL* begin)(KilnStr name, const KilnUiChromeWindow* window);
    /* end: the frame over the window, then ImGui's End. */
    void(KILN_CALL* end)(void);

    /* toasts: draws this frame's notices (`list` oldest first) at their places, newest nearest the place's edge; older
     *   ones that no longer fit wait out of sight. Writes each one's state and delay. Answers how many are still to show
     *   (not DONE). After hud in a frame (a place moves clear of a HUD box at its anchor). Inside a frame callback. */
    uint32_t(KILN_CALL* toasts)(KilnUiChromeToast* list, uint32_t count);
    /* hud: one box of `count` lines at a KILN_UI_ANCHOR_*: each its icon, text and bold value (a line with none of them is
     *   an empty line). Inside a frame callback. */
    void(KILN_CALL* hud)(uint32_t anchor, const KilnUiChromeLine* lines, uint32_t count);

    /* set_options: the player's choices (KilnUiChromeOptions). Kiln.Ui's call: refused for native plugins (UNAVAILABLE).
     *   Any thread. */
    KilnResult(KILN_CALL* set_options)(const KilnUiChromeOptions* options);
    /* scale_here: pixels per UI unit of the look in effect here (inside a frame callback: the look pushed now, else the
     *   frame's base look: the classic one at the display's DPI scale), which is what a window in that look is sized at; 0
     *   outside a frame. */
    float(KILN_CALL* scale_here)(void);
    /* push_classic: as kiln.ui's push_style, but KILN_UI_STYLE_GAME is the game look as it was before 0.2.0-dev.32.2 and
     *   KILN_UI_STYLE_PLAYER the player's look with it (the player's own theme or Kiln's look stay theirs). Popped with
     *   kiln.ui's pop_style. Inside a frame callback. */
    void(KILN_CALL* push_classic)(uint32_t style);

    /* Optional v1 suffix. As toasts, avoiding the visible panel rectangles in overlay pixels for just this call.
     *   The borrowed array is not retained. A column blocked from end to end can move sideways. If nothing fits,
     *   the newest notice remains visible. An empty list of panels has the original behavior. */
    uint32_t(KILN_CALL* toasts_avoiding)(KilnUiChromeToast* list, uint32_t count, const KilnUiRect* panels, uint32_t panel_count);
    /* As hud, measuring this frame's group and optionally placing it. The first argument identifies the original
     *   anchor even after a move. Clear the output fields before calling. A zero applied_scale means no measurement.
     *   A malformed placement leaves the original geometry in effect. Inside a frame callback. */
    void(KILN_CALL* hud_layout)(uint32_t anchor, const KilnUiChromeLine* lines, uint32_t count, KilnUiChromeHudLayout* layout);
} KilnUiChromeApi;

#ifdef __cplusplus
static_assert(sizeof(KilnUiChromeHudLayout) == 64, "KilnUiChromeHudLayout is 64 bytes");
static_assert(offsetof(KilnUiChromeHudLayout, rect) == 24, "KilnUiChromeHudLayout output offset");
static_assert(offsetof(KilnUiChromeApi, toasts_avoiding) == 64, "kiln.ui.chrome v1 prefix");
static_assert(sizeof(KilnUiChromeWindow) == 56, "KilnUiChromeWindow is 56 bytes");
static_assert(sizeof(KilnUiChromeToast) == 96, "KilnUiChromeToast is 96 bytes");
static_assert(offsetof(KilnUiChromeToast, flags) == 84, "KilnUiChromeToast.flags is where reserved[0] was");
static_assert(sizeof(KilnUiChromeLine) == 48, "KilnUiChromeLine is 48 bytes");
static_assert(sizeof(KilnUiChromeOptions) == 32, "KilnUiChromeOptions is 32 bytes");
#endif

#ifdef __cplusplus
}
#endif
#endif

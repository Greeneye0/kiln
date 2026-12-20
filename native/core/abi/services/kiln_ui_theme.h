/* SPDX-License-Identifier: MIT
 * kiln.ui.theme v1 (native/services/ui, client only; experimental since 0.2.0-dev.32.x, KILNX033): the foundation of
 * Kiln's game-look UI (the approved design "Kiln in Embervale"). A table of its own next to kiln.ui (whose tail other
 * work appends to). Kiln ships no game font, texture or sound: everything of the game's is read from the player's own
 * game files at run time, and where it cannot be read the UI stays usable (flat colours, the system font, silence).
 *
 * - Tokens (tokens, push_tokens): the design's colours, type styles, spacing and sizes (UI units), motion durations
 *   and easings as one object. Kiln's defaults; a mod may override them for what it draws (push_tokens until its pop),
 *   and the player's settings (set_player) give the text scale, reduced motion and sound.
 * - Look (push_look): the tokens applied to Dear ImGui's style for plain ImGui windows: colours, square corners,
 *   paddings and sizes at the UI scale, the game's UI font at the body size. Popped with pop.
 * - Scale (scale): the game's own pixels per UI unit (its 1920x1080 canvas and UI-scale setting), read each UI frame,
 *   times the player's Kiln size: one scale for every size of the game-look UI. Before the game's UI runs (or where it
 *   cannot be read) min(width / 1920, height / 1080) of the overlay.
 * - Type: the design's type scale as text styles of kiln.render's styled text (KILN_TEXT_STYLE_UI_*, kiln_render.h):
 *   the game's Harmonique Display Regular, Bold, Italic and Bold Italic at sizes in UI units, letter-spaced capitals.
 *   text draws one in a frame callback on a KILN_UI_LAYER_*; text_size measures it.
 * - Art (art, art_path): the game's UI textures by the field names of its UI configuration (keen::FbUiBundle, found
 *   through the game's reflection, never by fixed resource ids), decoded on a worker and uploaded as kiln.ui images,
 *   with the nine-slice border the configuration gives them. nine_slice draws one (or any kiln.ui image) as nine
 *   pieces, or stretched and tinted: most of the game's shapes are white masks a token colours.
 * - Sounds (sound): the game's own UI sound events (FbUiBundle.sounds.menu...) played on the Ui scene through
 *   kiln.audio (the player's UI volume applies); hover has the game's 1 s cooldown; the player can turn them off.
 *
 * Every function is safe to call when the overlay does not draw (drawing off, a server): it answers
 * KILN_ERR_UNAVAILABLE or does nothing. Check header.size >= offsetof(KilnUiThemeApi, member) + sizeof(void*) before
 * calling a member added after v1's. Guide: docs/kiln/ui.md "Game-look foundation (experimental)".
 */
#ifndef KILN_UI_THEME_H
#define KILN_UI_THEME_H
#include "../kiln_api.h"
#ifdef __cplusplus
extern "C" {
#endif

#define KILN_UI_THEME_SERVICE "kiln.ui.theme"
#define KILN_UI_THEME_VERSION 1u

/* ---- tokens ---- */

/* Colour tokens (KilnUiTokens.colors, 0xRRGGBBAA). The design's values: opaque reading surfaces, ivory type, gold
 * focus, ember for Kiln's own small marks. */
enum {
    KILN_UI_TOKEN_INK = 0,              /* names, actions, body text (#fffbec) */
    KILN_UI_TOKEN_SUB = 1,              /* descriptions, captions (#c0cdd5) */
    KILN_UI_TOKEN_MUTED = 2,            /* secondary metadata, idle tabs (#a8b2c2) */
    KILN_UI_TOKEN_PANEL = 3,            /* reading surface (#313146) */
    KILN_UI_TOKEN_PANEL_DARK = 4,       /* darker surface (#252531) */
    KILN_UI_TOKEN_LIST_TOP = 5,         /* a list's surface, top of its gradient (#2e3042) */
    KILN_UI_TOKEN_LIST_BOTTOM = 6,      /* ... bottom (#262b3a) */
    KILN_UI_TOKEN_FIELD = 7,            /* sunken controls: text fields, drop-downs (#202431) */
    KILN_UI_TOKEN_RAIL = 8,             /* scroll rails, the section rail (#1c202d) */
    KILN_UI_TOKEN_BAR = 9,              /* header and hint bar (#1b202d) */
    KILN_UI_TOKEN_EDGE = 10,            /* a panel's border (#565a69) */
    KILN_UI_TOKEN_FIELD_EDGE = 11,      /* a sunken control's border (#636575) */
    KILN_UI_TOKEN_RULE = 12,            /* separators, row lines (#5c5d6a) */
    KILN_UI_TOKEN_HOVER = 13,           /* a hovered row (#393e50) */
    KILN_UI_TOKEN_HOVER_CONTROL = 14,   /* a hovered control (#464756) */
    KILN_UI_TOKEN_SELECTED = 15,        /* a selected row's band (#424454) */
    KILN_UI_TOKEN_SELECTED_BAR = 16,    /* the selected row's left bar (#cfb481) */
    KILN_UI_TOKEN_TRIM = 17,            /* the frames' ornament gold (#ffcb8b) */
    KILN_UI_TOKEN_GOLD = 18,            /* the focus outline (#f5c558) */
    KILN_UI_TOKEN_TAB_RULE = 19,        /* the chosen tab's rule (#dfbd7c) */
    KILN_UI_TOKEN_FOCUS_FILL = 20,      /* a focused row's cream fill (#d6d5c6) */
    KILN_UI_TOKEN_FOCUS_INK = 21,       /* text on the focus fill (#222635) */
    KILN_UI_TOKEN_FOCUS_SUB = 22,       /* secondary text on the focus fill (#3d4550) */
    KILN_UI_TOKEN_EMBER = 23,           /* Kiln's signature, small origin marks only (#ed854a) */
    KILN_UI_TOKEN_OK = 24,              /* success (#a1d59d) */
    KILN_UI_TOKEN_INFO = 25,            /* information (#a7d5ed) */
    KILN_UI_TOKEN_WARN = 26,            /* warning (#ffe09b) */
    KILN_UI_TOKEN_BAD = 27,             /* failure (#ff9c99) */
    KILN_UI_TOKEN_PATTERN = 28,         /* the panels' ring pattern, faint (#515877 at about 10 %) */
    KILN_UI_TOKEN_BUTTON_LABEL = 29,    /* a button's label (#fff1ba) */
    KILN_UI_TOKEN_DESTRUCTIVE_LABEL = 30, /* a destructive button's label (#ffaeae) */
    KILN_UI_TOKEN_DESTRUCTIVE = 31,     /* the destructive tint (#ff6060) */
    KILN_UI_TOKEN_SCRIM = 32,           /* local dimming behind a confirmation (#111522, a166) */
    KILN_UI_TOKEN_TOOLTIP = 33,         /* tooltips and pop-ups (#191e2d) */
    KILN_UI_TOKEN_TOOLTIP_EDGE = 34,    /* their border (#ad9671) */
    KILN_UI_TOKEN_KEYCAP = 35,          /* a key cap (#dadbd6) */
    KILN_UI_TOKEN_KEYCAP_INK = 36,      /* its legend (#222634) */
    KILN_UI_TOKEN_KEYCAP_SHADE = 37,    /* its lower edge (#a7a9a9) */
    KILN_UI_TOKEN_CAPTION_GOLD = 38,    /* gold captions over a detail (#d9bc8a) */
    KILN_UI_TOKEN_SLIDER_FILL = 39,     /* a slider's filled track (#c9a86a) */
    KILN_UI_TOKEN_PLACEHOLDER = 40,     /* placeholder text (#adb6c3) */
    KILN_UI_TOKEN_DIVIDER = 41,         /* the divider rule's warm end (#84806e) */
    KILN_UI_TOKEN_TOAST = 42,           /* a toast's surface (#282d3d) */
    KILN_UI_TOKEN_TOAST_EDGE = 43,      /* its border (#74717a) */
    KILN_UI_TOKEN_BADGE = 44,           /* a state badge's ground (#292d39) */
    KILN_UI_TOKEN_SCROLL_THUMB = 45,    /* the flat scroll thumb when the game's art is missing (#a89772) */
    KILN_UI_TOKEN_COLOR_COUNT = 46,
};
#define KILN_UI_TOKEN_COLORS 48

/* Type faces (KilnUiTypeToken.face): the game's Harmonique Display */
enum {
    KILN_UI_FACE_REGULAR = 0,
    KILN_UI_FACE_BOLD = 1,
    KILN_UI_FACE_ITALIC = 2,
    KILN_UI_FACE_BOLD_ITALIC = 3,
};

/* A type style: KilnUiTokens.type[i] is kiln.render's text style KILN_TEXT_STYLE_UI_FIRST + i. */
typedef struct KilnUiTypeToken {
    float size;             /* UI units at text scale 1 */
    float tracking;         /* letter spacing, em (a fraction of the size) */
    float line_height;      /* line advance, times the size */
    uint8_t face;           /* KILN_UI_FACE_* */
    uint8_t uppercase;      /* 1: drawn in capitals */
    uint8_t color;          /* KILN_UI_TOKEN_* of its text */
    uint8_t reserved;
} KilnUiTypeToken;          /* 16 bytes */
#define KILN_UI_TYPE_STYLES 16

/* Metrics (KilnUiTokens.metrics), UI units (pixels at 1920x1080 and scale 1). */
enum {
    KILN_UI_METRIC_SPACE_1 = 0,         /* the spacing scale: 4 */
    KILN_UI_METRIC_SPACE_2 = 1,         /* 8 */
    KILN_UI_METRIC_SPACE_3 = 2,         /* 12 */
    KILN_UI_METRIC_SPACE_4 = 3,         /* 16 */
    KILN_UI_METRIC_SPACE_5 = 4,         /* 24 */
    KILN_UI_METRIC_SPACE_6 = 5,         /* 32 */
    KILN_UI_METRIC_PANEL_PADDING = 6,   /* a main panel's inner padding: 32 */
    KILN_UI_METRIC_GUTTER = 7,          /* between content panes: 22 */
    KILN_UI_METRIC_RAIL_GAP = 8,        /* after the section rail: 30 */
    KILN_UI_METRIC_OUTER_INSET = 9,     /* the full-screen shell's outer inset: 72 */
    KILN_UI_METRIC_SIDEBAR_WIDTH = 10,  /* the section rail: 254 */
    KILN_UI_METRIC_SIDEBAR_ROW = 11,    /* a rail row: 66 */
    KILN_UI_METRIC_LIBRARY_ROW = 12,    /* a library row: 82 */
    KILN_UI_METRIC_PROPERTY_ROW = 13,   /* a settings row: 78 */
    KILN_UI_METRIC_HEADER_HEIGHT = 14,  /* the shell's header: 112 */
    KILN_UI_METRIC_FOOTER_HEIGHT = 15,  /* the hint bar: 84 */
    KILN_UI_METRIC_CONTROL_HEIGHT = 16, /* a text field or drop-down: 47 */
    KILN_UI_METRIC_BUTTON_HEIGHT = 17,  /* a button: 49 */
    KILN_UI_METRIC_FOCUS_WIDTH = 18,    /* the focus outline: 2 */
    KILN_UI_METRIC_FOCUS_OFFSET = 19,   /* its gap to the control: 3 */
    KILN_UI_METRIC_KEYCAP_RADIUS = 20,  /* key caps: 3 (every other corner is square) */
    KILN_UI_METRIC_CORNER_RADIUS = 21,  /* controls and panels: 0 */
    KILN_UI_METRIC_SCROLL_MIN_THUMB = 22, /* the shortest scroll thumb: 36 */
    KILN_UI_METRIC_CUT_FADE = 23,       /* a scrolled list's fade at a cut edge: 17 */
    KILN_UI_METRIC_LIST_ICON = 24,      /* a mod's icon in lists: 56 */
    KILN_UI_METRIC_SCROLLBAR_WIDTH = 25,/* the textured scroll rail: 25 */
    KILN_UI_METRIC_FRAME_EDGE = 26,     /* the ornamented frame's drawn border: 35 */
    KILN_UI_METRIC_BUTTON_EDGE = 27,    /* a button's drawn end caps: 25 */
    KILN_UI_METRIC_SELECTED_BAR = 28,   /* a selected row's left bar: 3 */
    KILN_UI_METRIC_WORK_MAX_WIDTH = 29, /* the bounded work area on wide screens: 1992 */
    KILN_UI_METRIC_HAIRLINE = 30,       /* rules: 1 */
    KILN_UI_METRIC_COUNT = 31,
};
#define KILN_UI_METRICS 32

/* Motion (KilnUiTokens.motion): durations in milliseconds, travel in UI units. With KILN_UI_TOKENS_REDUCED_MOTION
 * animated changes are immediate (durations and travel 0; cooldowns stay). */
enum {
    KILN_UI_MOTION_OPEN_MS = 0,         /* the shell opens: 220, from 6 units below */
    KILN_UI_MOTION_CLOSE_MS = 1,        /* ... closes: 150, easing in */
    KILN_UI_MOTION_SECTION_MS = 2,      /* a section's content settles: 140, 6 units sideways */
    KILN_UI_MOTION_HOVER_MS = 3,        /* hover highlight: 100 */
    KILN_UI_MOTION_PRESS_MS = 4,        /* press: 70, 1 unit of travel */
    KILN_UI_MOTION_NOTICE_IN_MS = 5,    /* a notice enters: 160 */
    KILN_UI_MOTION_NOTICE_HOLD_MS = 6,  /* ... stays: 4800 */
    KILN_UI_MOTION_NOTICE_OUT_MS = 7,   /* ... fades out: 200 */
    KILN_UI_MOTION_HOVER_SOUND_MS = 8,  /* the hover sound's cooldown: 1000 */
    KILN_UI_MOTION_OPEN_TRAVEL = 9,     /* 6 units */
    KILN_UI_MOTION_SECTION_TRAVEL = 10, /* 6 units */
    KILN_UI_MOTION_PRESS_TRAVEL = 11,   /* 1 unit */
    KILN_UI_MOTION_NOTICE_TRAVEL = 12,  /* a notice leaving: 7 units up */
    KILN_UI_MOTION_COUNT = 13,
};
#define KILN_UI_MOTIONS 16

/* Easings (KilnUiTokens.easing): cubic-bezier(x1, y1, x2, y2), as CSS. */
enum {
    KILN_UI_EASE_STANDARD = 0,          /* entrances and section changes: (.2, .75, .22, 1) */
    KILN_UI_EASE_CLOSE = 1,             /* leaving: ease-in (.42, 0, 1, 1) */
    KILN_UI_EASE_LINEAR = 2,            /* (0, 0, 1, 1) */
    KILN_UI_EASE_PRESS = 3,             /* hover and press: ease (.25, .1, .25, 1) */
};
#define KILN_UI_EASINGS 4

/* KilnUiTokens.flags */
enum {
    KILN_UI_TOKENS_REDUCED_MOTION = 1u, /* the player turned animation off */
    KILN_UI_TOKENS_SOUNDS_OFF = 2u,     /* the player turned Kiln's UI sounds off */
    KILN_UI_TOKENS_OVERRIDDEN = 4u,     /* a push_tokens override is in effect (inside its frame callback) */
};

typedef struct KilnUiTokens {
    uint32_t size;          /* sizeof(KilnUiTokens) */
    uint32_t revision;      /* changes whenever the player's settings change */
    uint32_t colors[KILN_UI_TOKEN_COLORS];      /* KILN_UI_TOKEN_*, 0xRRGGBBAA */
    KilnUiTypeToken type[KILN_UI_TYPE_STYLES];  /* KILN_TEXT_STYLE_UI_FIRST + i */
    float metrics[KILN_UI_METRICS];             /* KILN_UI_METRIC_* */
    float motion[KILN_UI_MOTIONS];              /* KILN_UI_MOTION_* */
    float easing[KILN_UI_EASINGS][4];           /* KILN_UI_EASE_* */
    float text_scale;       /* the player's text-scale step (0.8, 1.0, 1.2 or 1.4): multiplies every type size */
    uint32_t flags;         /* KILN_UI_TOKENS_* */
    uint32_t reserved[6];
} KilnUiTokens;             /* 744 bytes */

/* push_tokens: the entries a mask bit names replace the tokens in effect (the others stay). */
typedef struct KilnUiTokenOverride {
    uint32_t size;          /* sizeof(KilnUiTokenOverride) */
    uint32_t type_mask;     /* bit i: type[i] */
    uint64_t color_mask;    /* bit i: colors[i] */
    uint32_t metric_mask;   /* bit i: metrics[i] */
    uint32_t motion_mask;   /* bit i: motion[i] */
    uint32_t colors[KILN_UI_TOKEN_COLORS];
    KilnUiTypeToken type[KILN_UI_TYPE_STYLES];
    float metrics[KILN_UI_METRICS];
    float motion[KILN_UI_MOTIONS];
} KilnUiTokenOverride;      /* 664 bytes */

/* set_player: the player's settings of Kiln's UI (Kiln.Ui's call). */
typedef struct KilnUiThemePlayer {
    uint32_t size;          /* sizeof(KilnUiThemePlayer) */
    float text_scale;       /* snapped to the nearest of 0.8, 1.0, 1.2, 1.4 (not finite: 1.0) */
    uint32_t sounds;        /* 1: Kiln's UI sounds play (the default), 0: off */
    uint32_t reduced_motion;/* 1: animated changes are immediate */
    uint32_t reserved[4];
} KilnUiThemePlayer;        /* 32 bytes */

/* ---- scale ---- */

/* KilnUiScale.source */
enum {
    KILN_UI_SCALE_DISPLAY = 0,  /* min(width / 1920, height / 1080) of the overlay: the game's UI was not read (yet) */
    KILN_UI_SCALE_GAME = 1,     /* the game's own canvas, read in a UI frame of the last second */
};

typedef struct KilnUiScale {
    uint32_t size;          /* sizeof(KilnUiScale) */
    uint32_t source;        /* KILN_UI_SCALE_* */
    float scale;            /* pixels per UI unit of Kiln's game-look UI: pixels_per_unit x player_scale */
    float pixels_per_unit;  /* the game's (or the display rule's) */
    float game_scale;       /* the game's UI-scale setting as a factor: pixels_per_unit / min(w / 1920, h / 1080) */
    float player_scale;     /* Kiln's own size setting (kiln.json ui.scale), 0.5..2 */
    float text_scale;       /* the player's text-scale step */
    float canvas_width, canvas_height;  /* the game's canvas, UI units (1920x1080, grown along the longer side) */
    float viewport_x, viewport_y, viewport_width, viewport_height;  /* where the canvas is drawn, pixels */
    uint32_t reserved;
    uint64_t ui_frame;      /* the game UI frame the metrics come from (0: the display rule) */
} KilnUiScale;              /* 64 bytes */

/* ---- the game's art ---- */

/* Kiln's names for the game's UI art (art). Each is a field of the game's UI configuration; art_path takes any other. */
enum {
    KILN_UI_ART_FRAME_FULL = 0,         /* menu.fancyBox.frameFull: the ornamented gold frame with corner rings */
    KILN_UI_ART_FRAME = 1,              /* menu.fancyBox.frame: gold lines at the top and bottom */
    KILN_UI_ART_FRAME_SIMPLE = 2,       /* menu.fancyBox.frameFullSimple: a thin gold frame */
    KILN_UI_ART_FRAME_MINIMAL = 3,      /* menu.fancyBox.frameTopMinimal: a minimal top and bottom rule */
    KILN_UI_ART_PANEL_SHAPE = 4,        /* menu.fancyBox.backgroundShape: a panel's body (white mask) */
    KILN_UI_ART_PANEL_SHAPE_FULL = 5,   /* menu.fancyBox.backgroundShapeFrameFull: the body under FRAME_FULL (mask) */
    KILN_UI_ART_PANEL_PATTERN = 6,      /* menu.fancyBox.backgroundPattern: the ring pattern (mask) */
    KILN_UI_ART_BUTTON = 7,             /* menu.button.standalone.background: the main action's stone */
    KILN_UI_ART_BUTTON_GLOW = 8,        /* ... .backGlow: its hover and focus glow (mask) */
    KILN_UI_ART_BUTTON_ORNAMENT = 9,    /* ... .ornament: its gold trim (mask, tinted TRIM) */
    KILN_UI_ART_BUTTON_DESTRUCTIVE = 10,/* ... .backgroundDestructive: the red stone */
    KILN_UI_ART_BUTTON_PLAIN = 11,      /* menu.button.standaloneSmall.background: the square-ended secondary stone */
    KILN_UI_ART_BUTTON_PLAIN_GLOW = 12, /* ... .backGlow */
    KILN_UI_ART_BUTTON_PLAIN_DESTRUCTIVE = 13, /* ... .backgroundDestructive */
    KILN_UI_ART_TOGGLE_ON = 14,         /* menu.toggle.toggleOn */
    KILN_UI_ART_TOGGLE_OFF = 15,        /* menu.toggle.toggleOff */
    KILN_UI_ART_TOGGLE_GLOW = 16,       /* menu.toggle.backGlow */
    KILN_UI_ART_SLIDER_KNOB = 17,       /* menu.button.sliderKnob */
    KILN_UI_ART_SLIDER_LINE = 18,       /* menu.settings.sliderWidgetVerticalLine */
    KILN_UI_ART_SCROLL_THUMB = 19,      /* menu.scrollbar.slider: the gold thumb */
    KILN_UI_ART_SCROLL_TRACK = 20,      /* menu.scrollbar.range: the dark rail with end caps */
    KILN_UI_ART_TAB_GLOW = 21,          /* menu.tabHighlight */
    KILN_UI_ART_TAB_BAND = 22,          /* menu.topTabBackground */
    KILN_UI_ART_ROW_BAND = 23,          /* preGame.mainMenuEntryHighlightBackground: the selected entry band (mask) */
    KILN_UI_ART_GRADIENT_RIGHT = 24,    /* primitives.gradients.alphaToRight (mask) */
    KILN_UI_ART_GRADIENT_BOTTOM = 25,   /* primitives.gradients.alphaToBottom (mask) */
    KILN_UI_ART_INNER_GLOW = 26,        /* primitives.boxInnerGlow (mask) */
    KILN_UI_ART_GLOW_SMALL = 27,        /* primitives.glowBoxSmall (mask) */
    KILN_UI_ART_GLOW_LARGE = 28,        /* primitives.glowBoxLarge (mask) */
    KILN_UI_ART_SEPARATOR = 29,         /* primitives.separatorLineHorizontal */
    KILN_UI_ART_SEPARATOR_LEFT = 30,    /* primitives.separatorLineHorizontalLeftHeavy */
    KILN_UI_ART_HAIRLINE = 31,          /* primitives.separatorLineHorizontalThinConstant */
    KILN_UI_ART_HAIRLINE_VERTICAL = 32, /* primitives.separatorLineVertical */
    KILN_UI_ART_ROUNDED_BOX = 33,       /* primitives.roundedBoxSmall: chips and key caps (mask) */
    KILN_UI_ART_ROUNDED_OUTLINE = 34,   /* primitives.roundedBoxSmallOutline (mask) */
    KILN_UI_ART_CIRCLE = 35,            /* primitives.circle (mask) */
    KILN_UI_ART_CIRCLE_OUTLINE = 36,    /* primitives.circleOutline (mask) */
    KILN_UI_ART_DIAMOND = 37,           /* primitives.diamond (mask) */
    KILN_UI_ART_TRIANGLE = 38,          /* primitives.triangle (mask) */
    KILN_UI_ART_SOFT_GLOW = 39,         /* primitives.circleSoftGlow (mask) */
    KILN_UI_ART_SLOT = 40,              /* itemSlot.backpack.shapeBase: an item slot (mask) */
    KILN_UI_ART_SLOT_OUTLINE = 41,      /* itemSlot.backpack.outline (mask) */
    KILN_UI_ART_CARD = 42,              /* menu.basicWidgetBackground: a card (mask) */
    KILN_UI_ART_CARD_OUTLINE = 43,      /* menu.basicWidgetHighlightOutline: a card's focus outline (mask) */
    KILN_UI_ART_HEADLINE = 44,          /* hud.headlineBackground: a screen title's band */
    KILN_UI_ART_PROGRESS_TRACK = 45,    /* menu.loadingBar.background */
    KILN_UI_ART_PROGRESS_BAR = 46,      /* menu.loadingBar.bar */
    KILN_UI_ART_HOLD_RING = 47,         /* inputAssets.holdProgressRange */
    KILN_UI_ART_HOLD_FILL = 48,         /* inputAssets.holdProgressFill */
    KILN_UI_ART_ATTENTION = 49,         /* itemSlot.properties.isNew: the attention marker */
    KILN_UI_ART_COUNT = 50,
};

/* KilnUiArt.state */
enum {
    KILN_UI_ART_MISSING = 0,    /* not in the game's data on this build (or no such field): draw the flat fallback */
    KILN_UI_ART_LOADING = 1,    /* being read and uploaded (the first frames after the first ask) */
    KILN_UI_ART_READY = 2,      /* `image` draws */
    KILN_UI_ART_FAILED = 3,     /* found but not decodable or not uploadable (kiln.log says why): the flat fallback */
};

typedef struct KilnUiArt {
    uint32_t size;          /* sizeof(KilnUiArt) */
    uint32_t state;         /* KILN_UI_ART_* */
    KilnHandle image;       /* READY: a kiln.ui image (kiln.ui's image, image_ex; kiln.render's image; nine_slice). Kiln
                               owns it for the session: never image_free it */
    uint32_t width, height; /* its pixels (READY) */
    float border[4];        /* the configuration's nine-slice border, left, top, right, bottom: fractions of the
                               texture; all 0 when the field is a plain texture */
    uint8_t guid[16];       /* the game's texture resource (keen::UiTextureResource), game byte order; 0 when MISSING */
} KilnUiArt;                /* 56 bytes */

/* KilnUiNineSlice.flags */
enum {
    KILN_UI_NINE_NO_CENTER = 1u,    /* only the border (a frame over something else) */
    KILN_UI_NINE_FLIP_X = 2u,       /* mirrored left to right */
    KILN_UI_NINE_FLIP_Y = 4u,       /* mirrored top to bottom */
    KILN_UI_NINE_STRETCH = 8u,      /* one piece, ignoring the border (also an art image's own) */
};

/* nine_slice: an image drawn in nine pieces over a rectangle. The four corners keep their shape, the edges stretch
 * along, the centre both ways. All four border fractions 0 (and no art border) draw the source stretched over the
 * rectangle in one piece: a tinted mask, a gradient, a glow. */
typedef struct KilnUiNineSlice {
    uint32_t size;          /* sizeof(KilnUiNineSlice) */
    uint32_t layer;         /* KILN_UI_LAYER_* (kiln_ui.h): the current window's list, behind or over every window */
    float x0, y0, x1, y1;   /* the rectangle, screen pixels */
    float border[4];        /* where the source is cut, left, top, right, bottom: fractions of the source rectangle;
                               all 0: the art's own border (art / art_path images), else one piece */
    float edge[4];          /* how thick each border is drawn, pixels; all 0: its source pixels times `scale`. Edges
                               wider or taller than the rectangle shrink together, keeping their proportions */
    float scale;            /* with edge all 0: drawn pixels per source pixel (0 = 1) */
    uint32_t tint;          /* 0xRRGGBBAA, multiplies the image: a white mask takes this colour (0 = white) */
    uint32_t flags;         /* KILN_UI_NINE_* */
    float u0, v0, u1, v1;   /* the source rectangle in the image, 0..1; all 0 = the whole image */
} KilnUiNineSlice;          /* 84 bytes */

/* ---- sounds: the game's own UI sound events (FbUiBundle.sounds.menu / .events) ---- */
enum {
    KILN_UI_SOUND_HOVER = 0,        /* mouseHover: the pointer reaches a control (1 s cooldown, the game's) */
    KILN_UI_SOUND_FOCUS = 1,        /* highlightChange: keyboard or pad focus moves */
    KILN_UI_SOUND_CLICK = 2,        /* mouseClickGeneric: a press */
    KILN_UI_SOUND_CONFIRM = 3,      /* entryTrigger: an activation, a confirmation */
    KILN_UI_SOUND_BACK = 4,         /* back: one level back */
    KILN_UI_SOUND_CANCEL = 5,       /* entryCancel */
    KILN_UI_SOUND_ERROR = 6,        /* entryTriggerFailed: denied input */
    KILN_UI_SOUND_OPEN = 7,         /* open: the shell or a window opens */
    KILN_UI_SOUND_CLOSE = 8,        /* close */
    KILN_UI_SOUND_TAB = 9,          /* tabChange: a section or tab changes */
    KILN_UI_SOUND_PANE = 10,        /* columnChange: focus enters a neighbouring pane, a record is selected */
    KILN_UI_SOUND_TOGGLE = 11,      /* settingWidgetToggle */
    KILN_UI_SOUND_SLIDER = 12,      /* sliderValueChange: a slider step */
    KILN_UI_SOUND_NOTICE = 13,      /* events.menuUpdateNotification: a notice */
    KILN_UI_SOUND_TEXT_ENTER = 14,  /* textEnter: a character typed with the pad */
    KILN_UI_SOUND_TEXT_DELETE = 15, /* textDelete */
    KILN_UI_SOUND_SIDE_IN = 16,     /* sideMenuFadeIn: a side panel slides in */
    KILN_UI_SOUND_SIDE_OUT = 17,    /* sideMenuFadeOut */
    KILN_UI_SOUND_COUNT = 18,
};

/* ---- the game's controller glyphs (pad_glyph): its own button pictures, per family ----
 * inputAssets.gamepadButtons.<family>.<button> of the UI configuration. Every button exists for every family (the d-pad and
 * stick pictures are shared). Buttons are named by position, as the game names them: FACE_BOTTOM is A on Xbox, Cross on
 * PlayStation. Kiln's hint actions map: confirm FACE_BOTTOM, back FACE_RIGHT, alternate FACE_LEFT, search FACE_TOP,
 * previous section SHOULDER_LEFT, next SHOULDER_RIGHT, the triggers TRIGGER_*, move DPAD (or LEFT_STICK), scroll
 * RIGHT_STICK (the plain right stick, as plate 12 draws it; RIGHT_STICK_VERTICAL stays available), menu MENU, view VIEW.
 * The families have the values of kiln_ui_widgets.h's KILN_UI_PAD_GLYPHS_XBOX / _PLAYSTATION / _SWITCH (the player's glyph
 * setting); CURRENT (0, that header's AUTO) is the family the hints draw now: the player's glyph setting. Kiln does not
 * detect the controller's family yet, so the setting's Automatic is Xbox. */
enum {
    KILN_UI_PAD_CURRENT = 0,        /* the family the hints draw now: the player's glyph setting (Automatic: Xbox) */
    KILN_UI_PAD_XBOX = 1,           /* xbox (= KILN_UI_PAD_GLYPHS_XBOX) */
    KILN_UI_PAD_PLAYSTATION = 2,    /* playstation (= KILN_UI_PAD_GLYPHS_PLAYSTATION) */
    KILN_UI_PAD_SWITCH = 3,         /* nintendoSwitch (= KILN_UI_PAD_GLYPHS_SWITCH) */
    KILN_UI_PAD_FAMILY_COUNT = 3,   /* the families: 1..3 */
};
enum {
    KILN_UI_PAD_FACE_BOTTOM = 0,    /* A / Cross */
    KILN_UI_PAD_FACE_RIGHT = 1,     /* B / Circle */
    KILN_UI_PAD_FACE_LEFT = 2,      /* X / Square */
    KILN_UI_PAD_FACE_TOP = 3,       /* Y / Triangle */
    KILN_UI_PAD_SHOULDER_LEFT = 4,  /* LB / L1 / L */
    KILN_UI_PAD_SHOULDER_RIGHT = 5, /* RB / R1 / R */
    KILN_UI_PAD_TRIGGER_LEFT = 6,   /* LT / L2 / ZL */
    KILN_UI_PAD_TRIGGER_RIGHT = 7,  /* RT / R2 / ZR */
    KILN_UI_PAD_VIEW = 8,           /* View / Create / Minus (systemLeft) */
    KILN_UI_PAD_MENU = 9,           /* Menu / Options / Plus (systemRight) */
    KILN_UI_PAD_DPAD = 10,
    KILN_UI_PAD_DPAD_UP = 11,
    KILN_UI_PAD_DPAD_DOWN = 12,
    KILN_UI_PAD_DPAD_LEFT = 13,
    KILN_UI_PAD_DPAD_RIGHT = 14,
    KILN_UI_PAD_DPAD_VERTICAL = 15,
    KILN_UI_PAD_DPAD_HORIZONTAL = 16,
    KILN_UI_PAD_LEFT_STICK = 17,
    KILN_UI_PAD_LEFT_STICK_PRESS = 18,
    KILN_UI_PAD_LEFT_STICK_VERTICAL = 19,
    KILN_UI_PAD_LEFT_STICK_HORIZONTAL = 20,
    KILN_UI_PAD_RIGHT_STICK = 21,
    KILN_UI_PAD_RIGHT_STICK_PRESS = 22,
    KILN_UI_PAD_RIGHT_STICK_VERTICAL = 23,
    KILN_UI_PAD_RIGHT_STICK_HORIZONTAL = 24,
    KILN_UI_PAD_BUTTON_COUNT = 25,
};

/* KilnUiThemeStatus */
typedef struct KilnUiThemeStatus {
    uint32_t size;          /* sizeof(KilnUiThemeStatus) */
    uint32_t data_state;    /* the game's UI configuration: 0 not asked yet, 1 reading, 2 read, 3 not available */
    uint32_t art_ready;     /* art fields READY */
    uint32_t art_missing;   /* ... MISSING or FAILED */
    uint32_t sounds_found;  /* KILN_UI_SOUND_* the configuration names */
    uint32_t sounds_played; /* played since start */
    uint32_t sounds_skipped;/* not played: off, cooldown, no kiln.audio, not found */
    uint32_t game_fonts;    /* bits KILN_UI_FACE_*: the game's faces in the overlay's font atlas */
    char note[96];          /* why the configuration is not available, else empty */
} KilnUiThemeStatus;        /* 128 bytes */

typedef struct KilnUiThemeApi {
    KilnServiceHeader header; /* { sizeof(KilnUiThemeApi), KILN_UI_THEME_VERSION } */

    /* tokens: the tokens in effect (set out->size first): in a frame callback the innermost push_tokens, else Kiln's
     *   with the player's settings. Any thread. INVALID_ARGUMENT: NULL or too small. */
    KilnResult(KILN_CALL* tokens)(KilnUiTokens* out);
    /* push_tokens: until the matching pop (or the end of the overlay frame: a push left open also applies to the frame
     *   callbacks after it, so always pop) the masked entries replace the tokens in effect. Inside a frame callback
     *   (WRONG_THREAD elsewhere). Depth 32. */
    KilnResult(KILN_CALL* push_tokens)(const KilnUiTokenOverride* override_);
    /* push_look: Dear ImGui's style from the tokens in effect at the UI scale (colours, square corners, paddings, the
     *   game's UI font at the body size and the text scale), for plain ImGui windows and widgets drawn until the
     *   matching pop. flags: 0. False (nothing to pop): outside a frame callback, no drawing. */
    bool(KILN_CALL* push_look)(uint32_t flags);
    /* pop: undoes the last push_tokens or push_look of this frame. A frame's leftovers are undone at its end. */
    void(KILN_CALL* pop)(void);
    /* set_player: the player's settings (KilnUiThemePlayer). Kiln.Ui's call: refused for native plugins
     *   (UNAVAILABLE). Any thread. */
    KilnResult(KILN_CALL* set_player)(const KilnUiThemePlayer* player);

    /* scale: the one UI scale (KilnUiScale; set out->size first). Any thread. */
    KilnResult(KILN_CALL* scale)(KilnUiScale* out);

    /* text: a KILN_TEXT_STYLE_* (kiln_render.h; the UI_* type styles and the game's own) at (x, y) screen pixels on a
     *   KILN_UI_LAYER_*; size_units <= 0: the style's size. flags: KILN_RENDER_TEXT_CENTER_X / CENTER_Y / RIGHT. Inside
     *   a frame callback. text_size: its width and height in pixels without drawing (0, 0 outside a frame). */
    KilnResult(KILN_CALL* text)(uint32_t style, float x, float y, KilnStr text, float size_units, uint32_t flags,
                                uint32_t layer);
    void(KILN_CALL* text_size)(uint32_t style, KilnStr text, float size_units, float* width, float* height);

    /* art: a KILN_UI_ART_* (set out->size first); art_path: any texture field of the game's UI configuration by its
     *   path ("menu.fancyBox.frameFull", "inputAssets.gamepadButtons.xbox.faceBottom"), a UiTexture or a
     *   UiNineSliceTexture; a path ending "#grey" is a desaturated copy (12 % saturation: the design's secondary stone).
     *   The first ask starts the read (LOADING). Any thread. Kiln remembers up to 4096 paths and looks up forgotten
     *   paths again. READY images keep their handles for the session. Kiln keeps up to 384 pictures loaded, unloading
     *   one unused for a while (blank until read again); while all are in use a new one is FAILED, retried when asked.
     *   NOT_FOUND: no such KILN_UI_ART_*. UNAVAILABLE: no drawing. */
    KilnResult(KILN_CALL* art)(uint32_t art, KilnUiArt* out);
    KilnResult(KILN_CALL* art_path)(KilnStr path, KilnUiArt* out);
    /* nine_slice: draws a kiln.ui image (KilnUiNineSlice). Inside a frame callback. Not uploaded yet: nothing drawn
     *   (KILN_OK). INVALID_ARGUMENT: NULL, size too small, a coordinate not finite. NOT_FOUND: no such image. */
    KilnResult(KILN_CALL* nine_slice)(KilnHandle image, const KilnUiNineSlice* draw);
    /* preload: starts reading the game's UI configuration, Kiln's art (KILN_UI_ART_*) and sounds now (the Kiln menu
     *   does at its first open), so the first frames have them. Any thread. */
    void(KILN_CALL* preload)(void);

    /* sound: plays a KILN_UI_SOUND_* on the game's Ui scene through kiln.audio. KILN_OK: queued (it starts after the
     *   game's next UI frame), or held back by its cooldown (hover: 1 s; focus and slider steps: one per 100 ms; typing:
     *   one per 60 ms), which is silent on purpose. UNAVAILABLE: the player turned them off, kiln.audio is not there, or
     *   the game's configuration does not name it (yet: the first ask starts the read). NOT_FOUND: no such
     *   KILN_UI_SOUND_*. Any thread. */
    KilnResult(KILN_CALL* sound)(uint32_t sound);

    /* status: what was read (KilnUiThemeStatus; set out->size first). Any thread. */
    KilnResult(KILN_CALL* status)(KilnUiThemeStatus* out);

    /* pad_glyph: the game's picture of a controller button (KILN_UI_PAD_FACE_BOTTOM...) for a family (KILN_UI_PAD_XBOX...,
     *   or KILN_UI_PAD_CURRENT for the family the hints draw now), as art answers. Pictures several fields share are loaded
     *   once. Any thread; allocates nothing once a glyph was asked for. NOT_FOUND: no such family or button. */
    KilnResult(KILN_CALL* pad_glyph)(uint32_t family, uint32_t button, KilnUiArt* out);
} KilnUiThemeApi;

#ifdef __cplusplus
static_assert(sizeof(KilnUiTypeToken) == 16, "KilnUiTypeToken is 16 bytes");
static_assert(sizeof(KilnUiTokens) == 744, "KilnUiTokens is 744 bytes");
static_assert(sizeof(KilnUiTokenOverride) == 664, "KilnUiTokenOverride is 664 bytes");
static_assert(sizeof(KilnUiThemePlayer) == 32, "KilnUiThemePlayer is 32 bytes");
static_assert(sizeof(KilnUiScale) == 64, "KilnUiScale is 64 bytes");
static_assert(sizeof(KilnUiArt) == 56, "KilnUiArt is 56 bytes");
static_assert(sizeof(KilnUiNineSlice) == 84, "KilnUiNineSlice is 84 bytes");
static_assert(sizeof(KilnUiThemeStatus) == 128, "KilnUiThemeStatus is 128 bytes");
#endif

#ifdef __cplusplus
}
#endif
#endif

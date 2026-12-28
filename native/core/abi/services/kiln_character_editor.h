/* SPDX-License-Identifier: MIT
 * kiln.character_editor v2 (client only, 0.2.0-dev.33.18, experimental KILNX037; v2, 0.2.0-dev.33.42: open, cancel_open):
 * Mod hooks, 3D draft preview, and native tabs/controls inside the game's own character creator and barber, and opening
 * the barber screen without the barber. v2 also: mods' character presets as tiles in the game's first tab.
 * Published by kiln-characters.dll on the client; unavailable on dedicated servers.
 *
 * Layout & ABI rules:
 *  - Every struct starts with uint32_t size (set by caller to sizeof).
 *  - All strings and arrays passed to set_tab / supply_image are copied before returning.
 *  - Owner retirement removes all tabs, previews, and uploaded images belonging to that owner.
 *  - Threads: status, state, set_tab, remove_tab, clear_owner, set_preview, set_draft, supply_image, release_image,
 *    poll_events, open, cancel_open, set_presets, mark_preset, draft_preset are safe from any thread. No caller callbacks run on the game's UI or render threads.
 */
#ifndef KILN_CHARACTER_EDITOR_H
#define KILN_CHARACTER_EDITOR_H

#include "../kiln_api.h"

#ifdef __cplusplus
extern "C" {
#endif

#define KILN_CHARACTER_EDITOR_SERVICE "kiln.character_editor"
#define KILN_CHARACTER_EDITOR_VERSION 2u /* v2 (0.2.0-dev.33.42) appends open to supply_png: check header.size */

#define KILN_CHAR_EDITOR_SETUP_BYTES 44u
#define KILN_CHAR_EDITOR_NAME_CAP 128u
#define KILN_CHAR_EDITOR_OPEN_FRAMES 30u /* minimum UI frames before either wait times out */
#define KILN_CHAR_EDITOR_MAX_MOD_TABS 6u /* free inline slots 10..15 in CustomizationPage's 16-slot stack array */

/* Active screen mode */
enum {
    KILN_CHAR_EDITOR_MODE_NONE = 0u,
    KILN_CHAR_EDITOR_MODE_BARBER = 1u,
    KILN_CHAR_EDITOR_MODE_CREATOR = 2u,
};

/* Tab visibility mode bitmask */
enum {
    KILN_CHAR_EDITOR_SHOW_CREATOR = 1u,
    KILN_CHAR_EDITOR_SHOW_BARBER = 2u,
    KILN_CHAR_EDITOR_SHOW_BOTH = 3u,
};

/* Camera framing requested by a mod tab */
enum {
    KILN_CHAR_EDITOR_CAM_DEFAULT = 0u,
    KILN_CHAR_EDITOR_CAM_FULL_BODY = 1u,
    KILN_CHAR_EDITOR_CAM_HEAD = 2u,
    KILN_CHAR_EDITOR_CAM_EYES = 3u,
};

/* Vanilla tab bar icon indices (0..9) */
enum {
    KILN_CHAR_EDITOR_ICON_BODY = 0u,
    KILN_CHAR_EDITOR_ICON_SKIN = 1u,
    KILN_CHAR_EDITOR_ICON_HAIR = 2u,
    KILN_CHAR_EDITOR_ICON_HAIR_COLOR = 3u,
    KILN_CHAR_EDITOR_ICON_BEARD = 4u,
    KILN_CHAR_EDITOR_ICON_BEARD_COLOR = 5u,
    KILN_CHAR_EDITOR_ICON_EYES = 6u,
    KILN_CHAR_EDITOR_ICON_EYEBROWS = 7u,
    KILN_CHAR_EDITOR_ICON_VOICE = 8u,
    KILN_CHAR_EDITOR_ICON_NAME = 9u,
};

/* Row widget kinds inside a mod tab */
enum {
    KILN_CHAR_EDITOR_ROW_LABEL = 1u,
    KILN_CHAR_EDITOR_ROW_SWATCHES = 2u,
    KILN_CHAR_EDITOR_ROW_TILES = 3u,
    KILN_CHAR_EDITOR_ROW_SLIDER = 4u,
    KILN_CHAR_EDITOR_ROW_TOGGLE = 5u,
    KILN_CHAR_EDITOR_ROW_BUTTON = 6u,
};

/* Row flags */
enum {
    KILN_CHAR_EDITOR_ROW_DISABLED = 1u,
    KILN_CHAR_EDITOR_ROW_SMALL = 2u,
};

/* Preview override layers (higher layer wins) */
enum {
    KILN_CHAR_EDITOR_PREVIEW_LAYER_VISUALS = 0u, /* Visuals.SetLocalPreview bridge (body slots) */
    KILN_CHAR_EDITOR_PREVIEW_LAYER_EDITOR = 1u,  /* CharacterEditor.SetPreview (auto-cleared on editor close) */
};

/* Preview override mask bits */
enum {
    KILN_CHAR_EDITOR_PREVIEW_LOOK = 1u << 0,           /* setup[44] replaces base CharacterSetup */
    KILN_CHAR_EDITOR_PREVIEW_SKIN_COLOR = 1u << 1,     /* skin_rgba (0xRRGGBBAA) */
    KILN_CHAR_EDITOR_PREVIEW_EYEBROW_COLOR = 1u << 2,  /* eyebrow_rgba (0xRRGGBBAA) */
    KILN_CHAR_EDITOR_PREVIEW_EYE_COLOR = 1u << 3,      /* eye_rgba (0xRRGGBBAA) */
    KILN_CHAR_EDITOR_PREVIEW_HAIR_ITEM = 1u << 4,      /* hair_item replaces hair slot item */
    KILN_CHAR_EDITOR_PREVIEW_HAIR_HIDE = 1u << 5,      /* hides hair slot */
    KILN_CHAR_EDITOR_PREVIEW_HAIR_COLOR_ID = 1u << 6,  /* hair_color_id (ColorPresetId) for gradient lookup */
    KILN_CHAR_EDITOR_PREVIEW_BEARD_ITEM = 1u << 7,     /* beard_item replaces beard slot item */
    KILN_CHAR_EDITOR_PREVIEW_BEARD_HIDE = 1u << 8,     /* hides beard slot */
    KILN_CHAR_EDITOR_PREVIEW_BEARD_COLOR_ID = 1u << 9, /* beard_color_id (ColorPresetId) for gradient lookup */
};

/* Availability bitmask in KilnCharEditorStatus.flags / KilnCharEditorState.available */
enum {
    KILN_CHAR_EDITOR_AVAIL_HOOKS = 1u << 0,
    KILN_CHAR_EDITOR_AVAIL_NATIVE_TABS = 1u << 1,
    KILN_CHAR_EDITOR_AVAIL_PREVIEW = 1u << 2,
    KILN_CHAR_EDITOR_AVAIL_IMAGES = 1u << 3, /* the native image pool exists: made when the first image is supplied */
    KILN_CHAR_EDITOR_AVAIL_OPEN = 16u, /* v2: open() can ask the game for the barber screen */
    KILN_CHAR_EDITOR_AVAIL_PRESETS = 32u, /* v2: set_presets() tiles are drawn, and every route of a pick is closed */
};

/* Event kinds polled via poll_events */
enum {
    KILN_CHAR_EDITOR_EV_NONE = 0u,
    KILN_CHAR_EDITOR_EV_OPENED = 1u, /* v2: row_id = the pick, for mark_preset */
    KILN_CHAR_EDITOR_EV_FINISHED = 2u,
    KILN_CHAR_EDITOR_EV_CANCELLED = 3u,
    KILN_CHAR_EDITOR_EV_ROW_ACTION = 4u,
    KILN_CHAR_EDITOR_EV_TAB_CHANGED = 5u,
    KILN_CHAR_EDITOR_EV_OPEN_RESULT = 6u, /* v2: the end of an open() request: owner, tab_id = its id, tab_index = OPEN_* */
    KILN_CHAR_EDITOR_EV_PRESET = 7u, /* v2: the player picked a set_presets() tile: tab_id = its key, or 0: one of the game's
                                        while mods' stand beside it. row_id = the pick, for mark_preset and draft_preset */
    KILN_CHAR_EDITOR_EV_RESET = 8u,  /* v2: the barber's Reset: the draft is the setup it opened with. row_id = the pick */
};

/* KilnCharEditorPresetTile.flags (v2) */
enum {
    KILN_CHAR_EDITOR_TILE_LOCKED = 1u,     /* drawn with the game's lock; a click does nothing */
    KILN_CHAR_EDITOR_TILE_BASE_KNOWN = 2u, /* the running game's data has base_preset, though its creator doesn't list it */
};

/* KilnCharacterEditorApi.mark_preset flags (v2) */
enum {
    KILN_CHAR_EDITOR_DRAFT_HAS_MORE = 1u, /* the draft has something the game's own fields don't show: the barber's Apply is on */
};

/* What became of an open() request (v2) */
enum {
    KILN_CHAR_EDITOR_OPEN_SHOWN = 0u,          /* the game draws the barber screen */
    KILN_CHAR_EDITOR_OPEN_NOT_IN_WORLD = 1u,   /* no world is played (main menu, loading), or it ended meanwhile */
    KILN_CHAR_EDITOR_OPEN_HUD_HIDDEN = 2u,     /* the game shows no HUD (the player hid it) */
    KILN_CHAR_EDITOR_OPEN_OTHER_SCREEN = 3u,   /* another of the game's screens stayed up, or the barber screen is up */
    KILN_CHAR_EDITOR_OPEN_NOT_SEEN = 4u,       /* the game was asked and did not draw the screen in time */
    KILN_CHAR_EDITOR_OPEN_BUSY = 5u,           /* another request is waiting */
    KILN_CHAR_EDITOR_OPEN_UNAVAILABLE = 6u,    /* this build or a refused or faulted hook: off for the session */
    KILN_CHAR_EDITOR_OPEN_MOD_UNLOADED = 64u, /* owner cleared or retired before the game was asked */
};

typedef struct KilnCharEditorStatus {
    uint32_t size;       /* sizeof(KilnCharEditorStatus) */
    uint32_t flags;      /* KILN_CHAR_EDITOR_AVAIL_* */
    uint32_t tab_count;  /* currently registered mod tabs */
    uint32_t mode;       /* active KILN_CHAR_EDITOR_MODE_* */
    uint64_t frames;     /* customization frames observed */
    char reason[160];    /* why native tabs are unavailable, or "" */
} KilnCharEditorStatus;  /* 184 bytes */

typedef struct KilnCharEditorState {
    uint32_t size;                                 /* sizeof(KilnCharEditorState) */
    uint32_t mode;                                 /* KILN_CHAR_EDITOR_MODE_* */
    uint32_t available;                            /* KILN_CHAR_EDITOR_AVAIL_* */
    uint32_t active_tab_index;                     /* 0..15 */
    uint64_t active_mod_tab_id;                    /* 0 if vanilla tab */
    KilnOwner active_mod_tab_owner;                /* 0 if vanilla tab */
    uint16_t slot;                                 /* creator save slot (0xFFFF if none) */
    uint16_t name_len;                             /* length in bytes of name */
    uint32_t has_guid;                             /* 1 when character_guid is valid */
    uint8_t character_guid[16];                    /* new character GUID in Creator */
    uint8_t draft_setup[KILN_CHAR_EDITOR_SETUP_BYTES]; /* live draft.B (44 bytes) */
    char name[KILN_CHAR_EDITOR_NAME_CAP];          /* UTF-8, NUL-terminated */
} KilnCharEditorState;                             /* 228 -> 232 bytes */

typedef struct KilnCharEditorItem {
    uint32_t size;       /* sizeof(KilnCharEditorItem) */
    uint32_t color_rgba; /* 0xRRGGBBAA swatch or tile fallback colour */
    uint64_t image_key;  /* 0 = none; else key supplied via supply_image */
    KilnStr label;       /* UTF-8, optional caption */
} KilnCharEditorItem;    /* 32 bytes */

typedef struct KilnCharEditorRow {
    uint32_t size;                   /* sizeof(KilnCharEditorRow) */
    uint32_t kind;                   /* KILN_CHAR_EDITOR_ROW_* */
    uint64_t row_id;                 /* caller-chosen stable row id */
    KilnStr label;                   /* UTF-8 label/header/button text */
    uint32_t color_rgba;             /* 0 = default; else 0xRRGGBBAA */
    uint32_t columns;                /* 0 = default (8 swatches, 4 tiles); drawn as 1..16 swatches, 1..10 tiles */
    float tile_aspect;               /* tile height, 1.0f = 72 px; 0 = 1.0f; clamped to 0.4..2.5 */
    int32_t selected_index;          /* -1 = none */
    float min_value;                 /* slider min */
    float max_value;                 /* slider max */
    float step;                      /* slider step (0 = continuous / 10 steps) */
    float value;                     /* slider current value */
    uint32_t checked;                /* toggle state (0/1) */
    uint32_t flags;                  /* KILN_CHAR_EDITOR_ROW_* flags */
    const KilnCharEditorItem* items; /* swatches/tiles items */
    uint32_t item_count;
    uint32_t reserved;
} KilnCharEditorRow;                 /* 88 bytes */

typedef struct KilnCharEditorTab {
    uint32_t size;                  /* sizeof(KilnCharEditorTab) */
    uint32_t modes;                 /* KILN_CHAR_EDITOR_SHOW_* */
    uint64_t tab_id;                /* caller-chosen stable tab id */
    KilnStr title;                  /* UTF-8 tab title */
    int32_t order;                  /* sort order among mod tabs */
    uint32_t icon;                  /* KILN_CHAR_EDITOR_ICON_* fallback */
    uint32_t camera;                /* KILN_CHAR_EDITOR_CAM_* */
    uint32_t reserved0;
    uint64_t icon_image_key;        /* 0 = use icon; else RGBA image key */
    const KilnCharEditorRow* rows;
    uint32_t row_count;
    uint32_t reserved1;
} KilnCharEditorTab;                /* 72 bytes */

typedef struct KilnCharEditorPreview {
    uint32_t size;                                 /* sizeof(KilnCharEditorPreview) */
    uint32_t flags;                                /* KILN_CHAR_EDITOR_PREVIEW_* */
    uint8_t setup[KILN_CHAR_EDITOR_SETUP_BYTES];   /* base CharacterSetup when PREVIEW_LOOK set */
    uint32_t skin_rgba;                            /* 0xRRGGBBAA */
    uint32_t eyebrow_rgba;                         /* 0xRRGGBBAA */
    uint32_t eye_rgba;                             /* 0xRRGGBBAA */
    uint32_t hair_item;                            /* item id for hair slot */
    uint32_t hair_color_id;                        /* ColorPresetId for hair gradient */
    uint32_t beard_item;                           /* item id for beard slot */
    uint32_t beard_color_id;                       /* ColorPresetId for beard gradient */
} KilnCharEditorPreview;                           /* 80 bytes */

typedef struct KilnCharEditorEvent {
    uint32_t size;                                 /* sizeof(KilnCharEditorEvent) */
    uint32_t kind;                                 /* KILN_CHAR_EDITOR_EV_* */
    uint32_t mode;                                 /* KILN_CHAR_EDITOR_MODE_* */
    uint32_t applied;                              /* FINISHED: 1 applied/created, 0 cancelled */
    KilnOwner owner;                               /* ROW_ACTION / TAB_CHANGED: tab owner; v2: OPENED / FINISHED / CANCELLED of a barber
                                                    screen open() opened, and OPEN_RESULT: who asked (else 0) */
    uint64_t tab_id;                               /* ROW_ACTION / TAB_CHANGED: mod tab id; v2: with an opener in owner, its open() id */
    uint64_t row_id;                               /* ROW_ACTION: mod row id */
    uint32_t tab_index;                            /* TAB_CHANGED: 0..15 */
    int32_t item_index;                            /* ROW_ACTION (swatch/tile): clicked index */
    uint32_t toggle_value;                         /* ROW_ACTION (toggle): new 0/1 state */
    float slider_value;                            /* ROW_ACTION (slider): new float value */
    uint16_t slot;                                 /* OPENED/FINISHED/CANCELLED: creator slot */
    uint16_t name_len;                             /* OPENED/FINISHED: name byte length */
    uint32_t has_guid;                             /* 1 when character_guid is valid */
    uint8_t character_guid[16];                    /* creator character GUID */
    uint8_t setup[KILN_CHAR_EDITOR_SETUP_BYTES];   /* OPENED/FINISHED/CANCELLED: CharacterSetup */
    char name[KILN_CHAR_EDITOR_NAME_CAP];          /* OPENED/FINISHED: UTF-8 name */
} KilnCharEditorEvent;                             /* 256 bytes */

/* v2: a mod's character preset as a tile of the game's first tab. base_preset is what the game reads and keeps. */
typedef struct KilnCharEditorPresetTile {
    uint32_t size;          /* sizeof(KilnCharEditorPresetTile) */
    uint32_t base_preset;   /* the game's preset it stands on (never an id the game doesn't know) */
    uint64_t key;           /* the caller's, never 0; never written to the game */
    uint32_t flags;         /* KILN_CHAR_EDITOR_TILE_* */
    uint32_t reserved;
    uint64_t image_key;     /* supply_image picture of the same owner; 0: the base's picture with the name on it */
    KilnStr name;           /* UTF-8 */
} KilnCharEditorPresetTile; /* 48 bytes */

typedef struct KilnCharacterEditorApi {
    KilnServiceHeader header; /* 0: sizeof(KilnCharacterEditorApi), KILN_CHARACTER_EDITOR_VERSION */
    KilnResult(KILN_CALL* status)(KilnCharEditorStatus* out);
    KilnResult(KILN_CALL* state)(KilnCharEditorState* out);
    KilnResult(KILN_CALL* set_tab)(KilnOwner owner, const KilnCharEditorTab* tab);
    KilnResult(KILN_CALL* remove_tab)(KilnOwner owner, uint64_t tab_id);
    KilnResult(KILN_CALL* clear_owner)(KilnOwner owner);
    KilnResult(KILN_CALL* set_preview)(KilnOwner owner, uint32_t layer, const KilnCharEditorPreview* preview);
    KilnResult(KILN_CALL* set_draft)(const uint8_t* setup44);
    KilnResult(KILN_CALL* supply_image)(KilnOwner owner, uint64_t key, uint32_t width, uint32_t height,
                                        const uint8_t* rgba8, uint32_t stride);
    KilnResult(KILN_CALL* release_image)(KilnOwner owner, uint64_t key);
    KilnResult(KILN_CALL* poll_events)(KilnCharEditorEvent* out, uint32_t cap, uint32_t* count);
    /* v2 (1.0). open: asks the game for its barber screen (HudScreenType CharacterCustomization) with the call the
     * barber's dialogue makes, in the next UI frame that shows the plain HUD. Kiln waits for the plain HUD, then for
     * the barber page. Each wait times out only after at least 30 UI frames and one second. KILN_OK:
     * *out_id is the request; its one OPEN_RESULT event says how it ended, after the OPENED event when it opened.
     * KILN_ERR_UNAVAILABLE: AVAIL_OPEN is off. KILN_ERR_REVOKED: the owner is unloading.
     * KILN_ERR_BUFFER_TOO_SMALL: the event queue cannot hold another result. No request was accepted.
     * cancel_open: takes back a request the game was not asked yet: no result event comes. KILN_ERR_NOT_FOUND: too late,
     * its result comes or came. If clear_owner or retirement took it back first, the result is OPEN_MOD_UNLOADED.
     * A screen that shows stays the game's. */
    KilnResult(KILN_CALL* open)(KilnOwner owner, uint64_t* out_id);
    KilnResult(KILN_CALL* cancel_open)(KilnOwner owner, uint64_t id);
    /* set_presets: the tiles after the game's own in its first tab, in this order; the list replaces the last one, whoever's.
     * A tab holds 64 with the game's: later ones are left out. KILN_ERR_UNAVAILABLE: AVAIL_PRESETS is off.
     * mark_preset: the tile that is the draft's preset (0: none), and DRAFT_* flags. draft_preset: set_draft for that pick.
     * Both name the pick they answer (an event's row_id, 0 before the first); KILN_ERR_NOT_FOUND: the player picked again. */
    KilnResult(KILN_CALL* set_presets)(KilnOwner owner, const KilnCharEditorPresetTile* tiles, uint32_t count);
    KilnResult(KILN_CALL* mark_preset)(uint64_t key, uint64_t pick, uint32_t flags);
    KilnResult(KILN_CALL* draft_preset)(const uint8_t* setup44, uint64_t pick);
    /* supply_png: supply_image from a PNG's bytes, cut to width : height around its middle, scaled to that size and made
     * opaque. Works in the call: use a worker. KILN_ERR_INVALID_ARGUMENT: no PNG that can be read, one over 16 MB or over
     * 1024 pixels on a side, or such a size asked for. KILN_ERR_BUFFER_TOO_SMALL: no room, as supply_image. */
    KilnResult(KILN_CALL* supply_png)(KilnOwner owner, uint64_t key, const void* png, uint64_t len, uint32_t width, uint32_t height);
} KilnCharacterEditorApi; /* 136 bytes (v1: 88) */

#ifdef __cplusplus
}
static_assert(sizeof(KilnCharEditorStatus) == 184, "KilnCharEditorStatus layout");
static_assert(sizeof(KilnCharEditorState) == 232, "KilnCharEditorState layout");
static_assert(sizeof(KilnCharEditorItem) == 32, "KilnCharEditorItem layout");
static_assert(sizeof(KilnCharEditorRow) == 88, "KilnCharEditorRow layout");
static_assert(sizeof(KilnCharEditorTab) == 72, "KilnCharEditorTab layout");
static_assert(sizeof(KilnCharEditorPreview) == 80, "KilnCharEditorPreview layout");
static_assert(sizeof(KilnCharEditorEvent) == 256, "KilnCharEditorEvent layout");
static_assert(sizeof(KilnCharEditorPresetTile) == 48, "KilnCharEditorPresetTile layout");
static_assert(sizeof(KilnCharacterEditorApi) == 136, "KilnCharacterEditorApi v2 layout");
#else
_Static_assert(sizeof(KilnCharEditorStatus) == 184, "KilnCharEditorStatus layout");
_Static_assert(sizeof(KilnCharEditorState) == 232, "KilnCharEditorState layout");
_Static_assert(sizeof(KilnCharEditorItem) == 32, "KilnCharEditorItem layout");
_Static_assert(sizeof(KilnCharEditorRow) == 88, "KilnCharEditorRow layout");
_Static_assert(sizeof(KilnCharEditorTab) == 72, "KilnCharEditorTab layout");
_Static_assert(sizeof(KilnCharEditorPreview) == 80, "KilnCharEditorPreview layout");
_Static_assert(sizeof(KilnCharEditorEvent) == 256, "KilnCharEditorEvent layout");
_Static_assert(sizeof(KilnCharEditorPresetTile) == 48, "KilnCharEditorPresetTile layout");
_Static_assert(sizeof(KilnCharacterEditorApi) == 136, "KilnCharacterEditorApi v2 layout");
#endif

#endif /* KILN_CHARACTER_EDITOR_H */

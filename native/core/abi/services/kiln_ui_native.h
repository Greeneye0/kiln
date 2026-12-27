/* SPDX-License-Identifier: MIT
 * kiln.ui.native v1 (kiln-ui.dll, client only, since Kiln 1.0): drawing inside the game's own immediate-mode UI.
 * Guide: docs/kiln/services/ui-native.md.
 *
 * After Greeneye's MIT mods (Copyright (c) 2026 Greeneye0: Air Time 1.0.3, Radiance 1.3.2, Deshrouded 1.0.7,
 * Find 1.2.27, Auto Loot 1.3.0, Worst Map 1.4.7).
 *
 * Model:
 *  - Zero cost when unused: registering this service table installs no hooks, reads no game memory and copies nothing
 *    per frame. A part's hook goes in lazily on the first pass or recorded list for that part, and comes out again
 *    when the last registration for that part leaves.
 *  - Passes: a mod registers a callback (`subscribe`) or a retained command list (`list_set`) in a chosen part of the
 *    game's UI (`KILN_UI_NATIVE_PART_*`), before or after the game's content (`KILN_UI_NATIVE_BEFORE` / `_AFTER`),
 *    ordered by `order` (lower first; ties broken by registration order across owners).
 *  - Threading: `subscribe`, `unsubscribe`, `list_set`, `list_update`, `list_remove`, `list_get`, `list_passes` and
 *    `status` are safe from any thread. Pass callbacks run on the game client's main thread (the UI thread). Every
 *    drawing and widget call (`begin_layer` .. `draw_key_hint`, `release_text_input`) must be called ONLY on that
 *    thread while inside an active pass callback: another thread receives `KILN_ERR_WRONG_THREAD`; a call outside an
 *    active pass on the UI thread receives `KILN_UI_NATIVE_ERR_OUTSIDE_PASS`.
 *  - Clean-up ("the game's own frame wins"):
 *    1. Every open scroll area, box, layer and draw-order override is tracked on an unwind stack and closed in LIFO
 *       order when the callback returns, throws, faults or retires its own owner.
 *    2. Before each pass, the UI owner's settings key-hint list count (capacity 16; overflow asserts
 *       SmallDynamicArray) is read, implicit additions removed after each row, and the count restored when the
 *       pass ends so mod widgets never fill the game's hint array.
 *    3. Text-field keyboard focus (edit flag +0x1988, on-screen keyboard +0x1989 via ui.closeKeyboard, and the UI
 *       owner's text-input byte ui/owner.text_input) is released cleanly on close, fault or owner retirement.
 *    4. A faulting callback is disabled after fault handling; other owners and the game's own frame continue intact.
 *  - Recorded lists (`list_set` / `list_update`): static UI commands replay directly in native C++ with zero managed
 *    callback per frame, sharing the same ordering, unwind and key-hint guards as callbacks.
 *  - Owner lifetime: every pass and recorded list belongs to a `KilnOwner`. Revoking an owner (even from inside its
 *    own callback) stops its remaining passes without deadlocking and unwinds everything the running callback opened.
 *
 * This table is append-only from v1 on: check `header.size` before calling a member added later than your build.
 */
#ifndef KILN_UI_NATIVE_H
#define KILN_UI_NATIVE_H

#include "../kiln_api.h"

#ifdef __cplusplus
extern "C" {
#endif

#define KILN_UI_NATIVE_SERVICE "kiln.ui.native"
#define KILN_UI_NATIVE_VERSION 1u

/* Service-specific KilnResult error codes (distinct from kiln_api.h 0..7). */
#define KILN_UI_NATIVE_ERR_OUTSIDE_PASS 100  /* draw/widget call made outside an active pass callback */
#define KILN_UI_NATIVE_ERR_NESTING 101       /* open widget/layer/scroll/order stack exceeded depth limit or underflow */
#define KILN_UI_NATIVE_ERR_HINTS_FULL 102    /* key-hint array reached capacity (16) */

/* Chosen parts of the game's own UI (KilnUiNativePass.part, subscribe/list_set `part`). */
enum {
    KILN_UI_NATIVE_PART_PLAY = 1u,           /* in-game play UI (ui.playStateUi) */
    KILN_UI_NATIVE_PART_SPATIAL_HUD = 2u,    /* world-space HUD markers (ui.spatialHud) */
    KILN_UI_NATIVE_PART_MAP = 3u,            /* world map canvas (ui.mapCanvasDraw) */
    KILN_UI_NATIVE_PART_MAP_FILTER = 4u,     /* world map filter panel (ui.mapFilterMenu) */
    KILN_UI_NATIVE_PART_SKILLS = 5u,         /* skill-tree page (skills.treePage) */
    KILN_UI_NATIVE_PART_TEXT_DIALOG = 6u,    /* text input dialog (ui.textInputDialog; AFTER = below button row) */
    KILN_UI_NATIVE_PART_MAIN_MENU = 7u,      /* main menu frame (ui.gameUiFrame in pregame) */
    KILN_UI_NATIVE_PART_LOADING = 8u,        /* loading screen frame (ui.gameUiFrame in loading) */
    KILN_UI_NATIVE_PART_AIRBORNE_HINTS = 9u, /* glide/airborne hints tooltip (ui.airborneHints#cancelHint) */
    KILN_UI_NATIVE_PART_COUNT = 9u,
};

/* Phase relative to the game's own content in that part. */
enum {
    KILN_UI_NATIVE_BEFORE = 0u,
    KILN_UI_NATIVE_AFTER = 1u,
};

/* KilnUiNativePass.flags */
enum {
    KILN_UI_NATIVE_PASS_DRAWING = 1u,      /* UI context is in the drawing pass (ctx.kind == ctx.kind_draw) */
    KILN_UI_NATIVE_PASS_TEXT_DIALOG = 2u,  /* inside a text input dialog */
};

/* Text alignment (matching the game's widget alignment word). */
enum {
    KILN_UI_NATIVE_ALIGN_LEFT = 0u,
    KILN_UI_NATIVE_ALIGN_CENTER = 1u,
    KILN_UI_NATIVE_ALIGN_RIGHT = 2u,
};

/* Button / slider / toggle flags. */
enum {
    KILN_UI_NATIVE_WIDGET_HIGHLIGHTED = 1u,
    KILN_UI_NATIVE_WIDGET_DISABLED = 2u,
};

/* Text field flags and returned event. */
enum {
    KILN_UI_NATIVE_TEXT_PASSWORD = 1u, /* mask characters (dialog mode) */
    KILN_UI_NATIVE_TEXT_INLINE = 2u,   /* inline field in current box (chat.textInputProcess) instead of modal dialog */
    KILN_UI_NATIVE_TEXT_RELEASE = 4u,  /* release keyboard focus after this frame */
};

enum {
    KILN_UI_NATIVE_TEXT_NONE = 0u,
    KILN_UI_NATIVE_TEXT_CANCELLED = 1u,
    KILN_UI_NATIVE_TEXT_CONFIRMED = 2u,
    KILN_UI_NATIVE_TEXT_CHANGED = 3u,
};

/* Draw order mode (KilnUiNativeDrawOrder.mode). */
enum {
    KILN_UI_NATIVE_ORDER_SUB_LAYER = 0u,    /* push game sub-layer byte via ui.subLayerPush/Pop */
    KILN_UI_NATIVE_ORDER_KEY = 1u,          /* set explicit 16-bit draw key on uiCtx + drawList with batch reset */
    KILN_UI_NATIVE_ORDER_UNDER_LAYER = 2u,  /* place just under a live named layer (e.g. "minimapHudLayer") */
};

/* KilnUiNativeStatus.flags */
enum {
    KILN_UI_NATIVE_STATUS_AVAILABLE = 1u,   /* client process with kiln.ui.native ready */
    KILN_UI_NATIVE_STATUS_HOOKED = 2u,      /* at least one part hook is currently active */
    KILN_UI_NATIVE_STATUS_HINT_GUARD = 4u,  /* UI owner key-hint count cleanup resolved (ui/hint.*) */
    KILN_UI_NATIVE_STATUS_DRAW_ORDER = 8u,  /* draw-key / sub-layer order override resolved */
    KILN_UI_NATIVE_STATUS_TEXT_FIELD = 16u, /* text dialog / edit state / closeKeyboard resolved */
    KILN_UI_NATIVE_STATUS_OPTION = 32u,     /* doSettingOptionWidget<bool> resolved */
};

/* Recorded command kinds (KilnUiNativeCmd.kind). */
enum {
    KILN_UI_NATIVE_CMD_BEGIN_LAYER = 1u,
    KILN_UI_NATIVE_CMD_END_LAYER = 2u,
    KILN_UI_NATIVE_CMD_BEGIN_BOX = 3u,
    KILN_UI_NATIVE_CMD_END_BOX = 4u,
    KILN_UI_NATIVE_CMD_RECT = 5u,
    KILN_UI_NATIVE_CMD_FANCY_BOX = 6u,
    KILN_UI_NATIVE_CMD_NINE_SLICE = 7u,
    KILN_UI_NATIVE_CMD_TEXT = 8u,
    KILN_UI_NATIVE_CMD_IMAGE = 9u,
    KILN_UI_NATIVE_CMD_IMAGE_REF = 10u,
    KILN_UI_NATIVE_CMD_PUSH_DRAW_ORDER = 11u,
    KILN_UI_NATIVE_CMD_POP_DRAW_ORDER = 12u,
    KILN_UI_NATIVE_CMD_KEY_HINT = 13u,
    KILN_UI_NATIVE_CMD_PICTURE = 14u, /* key = owned picture, resolved again each replay */
};

#define KILN_UI_NATIVE_MAX_NESTING 64u
#define KILN_UI_NATIVE_REASON_LEN 160u
#define KILN_UI_NATIVE_LAYER_NAME_LEN 64u

/* An existing 16-byte game UI image asset reference (UiImageReference / GUID bytes). */
typedef struct KilnUiNativeImageRef {
    uint8_t bytes[16];
} KilnUiNativeImageRef;

/* Typed reads of the current keen::FbUiBundle. The path names embedded fields only. */
enum {
    KILN_UI_NATIVE_STYLE = 1,
    KILN_UI_NATIVE_COLOR = 2,
    KILN_UI_NATIVE_METRIC = 3,
    KILN_UI_NATIVE_SIZE = 4,
    KILN_UI_NATIVE_IMAGE = 5,
};
typedef struct KilnUiNativeBundleValue {
    uint32_t style;             /* opaque style token for text, valid for this client process */
    uint32_t rgba;              /* style or colour, packed 0xAABBGGRR */
    float x, y;                 /* metric in x, size in x and y */
    KilnUiNativeImageRef image; /* image reference, copied */
} KilnUiNativeBundleValue;

/* Active pass metadata handed to a callback on the client main (UI) thread. */
typedef struct KilnUiNativePass {
    uint32_t size;          /* sizeof(KilnUiNativePass) = 48 */
    uint32_t part;          /* KILN_UI_NATIVE_PART_* */
    uint32_t phase;         /* KILN_UI_NATIVE_BEFORE / _AFTER */
    uint32_t flags;         /* KILN_UI_NATIVE_PASS_* */
    uint64_t frame;         /* UI frame number */
    uint64_t handle;        /* handle of this registration */
    float canvas_width;     /* UI canvas width in UI units (e.g. 1920) */
    float canvas_height;    /* UI canvas height in UI units (e.g. 1080) */
    float pixels_per_unit;  /* display pixels per UI unit, 0 if unknown */
    uint32_t reserved;      /* 0 */
} KilnUiNativePass;

/* Styling options for draw_text (all zero except size gives left-aligned white text at alpha 1). */
typedef struct KilnUiNativeTextStyle {
    uint32_t size;       /* sizeof(KilnUiNativeTextStyle) = 24 */
    uint32_t rgba;       /* packed 0xAABBGGRR; 0 uses default opaque white */
    float alpha;         /* 0..1 opacity multiplier; <= 0 with rgba == 0 defaults to 1.0f */
    uint32_t align;      /* KILN_UI_NATIVE_ALIGN_* */
    uint32_t variant;    /* game label mode (0 normal, 3 bold value) */
    uint32_t flags;      /* 0 for the usual label or a read_bundle style token */
} KilnUiNativeTextStyle;

/* Descriptor for draw_text_field. */
typedef struct KilnUiNativeTextField {
    uint32_t size;            /* sizeof(KilnUiNativeTextField) = 80 */
    uint32_t flags;           /* KILN_UI_NATIVE_TEXT_* */
    float x, y, width, height;/* box rect (inline mode) or width (dialog mode: width > 0) */
    uint32_t max_chars;       /* maximum byte length accepted (clamped to buf_cap) */
    uint32_t reserved;        /* 0 */
    KilnStr title;            /* dialog title or inline field label */
    KilnStr confirm_label;    /* dialog confirm button label (empty = default) */
    KilnStr cancel_label;     /* dialog cancel button label (empty = default) */
} KilnUiNativeTextField;

/* Descriptor for push_draw_order. */
typedef struct KilnUiNativeDrawOrder {
    uint32_t size;        /* sizeof(KilnUiNativeDrawOrder) = 32 */
    uint32_t mode;        /* KILN_UI_NATIVE_ORDER_* */
    uint16_t draw_key;    /* KILN_UI_NATIVE_ORDER_KEY: 16-bit key ((layer << 8) | sub) */
    uint8_t sub_layer;    /* KILN_UI_NATIVE_ORDER_SUB_LAYER: byte passed to ui.subLayerPush */
    uint8_t reserved0;    /* 0 */
    uint32_t window_id;   /* KILN_UI_NATIVE_ORDER_UNDER_LAYER: UI window id (0 if none) */
    KilnStr target_layer; /* KILN_UI_NATIVE_ORDER_UNDER_LAYER: UTF-8 layer name (e.g. "minimapHudLayer") */
} KilnUiNativeDrawOrder;

/* One command in a recorded (retained) draw list: replayed purely in native C++ per frame. */
typedef struct KilnUiNativeCmd {
    uint32_t size;                 /* sizeof(KilnUiNativeCmd) = 112 */
    uint32_t kind;                 /* KILN_UI_NATIVE_CMD_* */
    float x, y, width, height;     /* geometry in UI units */
    uint32_t rgba;                 /* packed 0xAABBGGRR */
    float brightness;              /* brightness / alpha multiplier */
    uint32_t style;                /* fancyBox style, text align, draw-order mode, or vk (key hint) */
    uint32_t flags;                /* extra flags, text variant, layer order, or mods (key hint) */
    uint32_t image_id;             /* image id (CMD_IMAGE) or a style token (CMD_TEXT) */
    uint16_t draw_key;             /* explicit draw key (CMD_PUSH_DRAW_ORDER) */
    uint8_t sub_layer;             /* sub-layer byte / full_screen / divider_before */
    uint8_t reserved0;             /* 0 */
    uint64_t key;                  /* widget key (CMD_BEGIN_BOX) or window_id (CMD_PUSH_DRAW_ORDER) */
    KilnUiNativeImageRef image_ref;/* 16-byte game image reference (CMD_IMAGE_REF / CMD_NINE_SLICE) */
    float borders[4];              /* nine-slice borders (CMD_NINE_SLICE) or UVs {u0,v0,u1,v1} (CMD_IMAGE_REF) */
    KilnStr text;                  /* UTF-8 text: layer name, label text, target layer name, or hint label */
    uint64_t reserved1;            /* 0 */
} KilnUiNativeCmd;

/* Read-back record of one registered pass or recorded list (`list_passes`). */
typedef struct KilnUiNativePassInfo {
    uint32_t size;        /* sizeof(KilnUiNativePassInfo) = 48 */
    uint32_t part;        /* KILN_UI_NATIVE_PART_* */
    uint32_t phase;       /* KILN_UI_NATIVE_BEFORE / _AFTER */
    int32_t order;        /* sort key (lower first) */
    uint64_t handle;      /* registration handle */
    uint64_t owner;       /* owning KilnOwner */
    uint32_t is_list;     /* 0 = callback pass, 1 = recorded list */
    uint32_t cmd_count;   /* commands in recorded list (0 for callback pass) */
    uint32_t disabled;    /* 1 = disabled after fault */
    uint32_t reserved;    /* 0 */
} KilnUiNativePassInfo;

/* Live status and timing diagnostics (`status`). */
typedef struct KilnUiNativeStatus {
    uint32_t size;               /* sizeof(KilnUiNativeStatus) = 240 */
    uint32_t flags;              /* KILN_UI_NATIVE_STATUS_* */
    uint32_t active_passes;      /* registered callback passes */
    uint32_t active_lists;       /* registered recorded lists */
    uint32_t hooked_parts;       /* bitmask (1u << part) of parts currently hooked */
    uint32_t reserved;           /* 0 */
    uint64_t callback_runs;      /* total callback pass executions */
    uint64_t list_replays;       /* total recorded-list replays */
    uint64_t callback_ns_total;  /* cumulative nanoseconds inside callback passes */
    uint64_t list_ns_total;      /* cumulative nanoseconds inside recorded-list replays */
    uint64_t faults;             /* callbacks caught by fault/exception guard */
    uint64_t auto_closed;        /* unclosed widgets/layers/scrolls/draw-orders cleaned up by Kiln */
    uint64_t hints_restored;     /* passes where Kiln removed mod-added key hints */
    char reason[KILN_UI_NATIVE_REASON_LEN]; /* plain-words reason if unavailable or degraded, NUL-terminated */
} KilnUiNativeStatus;

/* Pass callback (game client's main / UI thread). */
typedef void(KILN_CALL* KilnUiNativeDrawFn)(const KilnUiNativePass* pass, void* user);
/* Optional destructor called once a pass or list is removed and no invocation is in flight. */
typedef void(KILN_CALL* KilnUiNativeReleaseFn)(void* user);

typedef struct KilnUiNativeApi {
    KilnServiceHeader header; /* size = sizeof(KilnUiNativeApi), version = KILN_UI_NATIVE_VERSION */

    /* ---- lifecycle & registration (any thread) ---- */
    KilnResult(KILN_CALL* status)(KilnUiNativeStatus* out);
    KilnResult(KILN_CALL* subscribe)(KilnOwner owner, uint32_t part, uint32_t phase, int32_t order,
                                     KilnUiNativeDrawFn fn, void* user, KilnUiNativeReleaseFn release,
                                     KilnHandle* out_handle);
    KilnResult(KILN_CALL* unsubscribe)(KilnHandle handle);
    KilnResult(KILN_CALL* list_passes)(KilnOwner filter_owner, KilnUiNativePassInfo* out, uint32_t cap,
                                       uint32_t* out_count);

    /* ---- recorded draw lists (any thread; zero callback per frame) ---- */
    KilnResult(KILN_CALL* list_set)(KilnOwner owner, uint32_t part, uint32_t phase, int32_t order,
                                    const KilnUiNativeCmd* cmds, uint32_t cmd_count, KilnHandle* out_handle);
    KilnResult(KILN_CALL* list_update)(KilnHandle handle, const KilnUiNativeCmd* cmds, uint32_t cmd_count);
    KilnResult(KILN_CALL* list_remove)(KilnHandle handle);
    KilnResult(KILN_CALL* list_count)(KilnHandle handle, uint32_t* out_count);

    /* ---- drawing & widgets (client main / UI thread, inside an active pass callback ONLY) ---- */
    KilnResult(KILN_CALL* begin_layer)(KilnStr name, uint8_t full_screen, uint32_t layer_order);
    KilnResult(KILN_CALL* end_layer)(void);
    KilnResult(KILN_CALL* begin_box)(float x, float y, float width, float height, uint64_t key, float out_rect[4]);
    KilnResult(KILN_CALL* end_box)(void);
    KilnResult(KILN_CALL* draw_rect)(float x, float y, float width, float height, uint32_t rgba, float brightness);
    KilnResult(KILN_CALL* draw_fancy_box)(float x, float y, float width, float height, uint32_t style, float alpha);
    KilnResult(KILN_CALL* draw_nine_slice)(float x, float y, float width, float height,
                                           const KilnUiNativeImageRef* ref, const float borders[4], uint32_t rgba,
                                           float brightness);
    KilnResult(KILN_CALL* draw_text)(float x, float y, float width, float height, KilnStr text,
                                     const KilnUiNativeTextStyle* style);
    KilnResult(KILN_CALL* draw_image)(float x, float y, float width, float height, uint32_t image_id, uint32_t rgba,
                                      float brightness);
    KilnResult(KILN_CALL* draw_image_ref)(float x, float y, float width, float height,
                                          const KilnUiNativeImageRef* ref, const float uv_rect[4], uint32_t rgba,
                                          float brightness);
    KilnResult(KILN_CALL* resolve_image)(const KilnUiNativeImageRef* ref, uint32_t* out_image_id);
    KilnResult(KILN_CALL* draw_button)(float x, float y, float width, float height, KilnStr label, uint32_t flags,
                                       uint8_t* out_clicked);
    KilnResult(KILN_CALL* draw_slider)(float x, float y, float width, float height, KilnStr label, float min_value,
                                       float max_value, float* in_out_value, int32_t* in_out_state, uint32_t flags,
                                       uint8_t* out_changed);
    KilnResult(KILN_CALL* draw_toggle)(float x, float y, float width, float height, KilnStr label, KilnStr off_label,
                                       KilnStr on_label, uint8_t* in_out_value, uint32_t flags, uint8_t* out_changed);
    KilnResult(KILN_CALL* draw_text_field)(const KilnUiNativeTextField* field, char* buf, size_t buf_cap,
                                           size_t* in_out_len, uint32_t* out_event);
    KilnResult(KILN_CALL* set_text_field_value)(KilnStr text);
    KilnResult(KILN_CALL* release_text_input)(void);
    /* in_out_offset seeds new state and receives the current offset before this call returns. */
    KilnResult(KILN_CALL* begin_scroll)(uint64_t state_key, float x, float y, float width, float height,
                                        float scroll_speed, float* in_out_offset);
    KilnResult(KILN_CALL* end_scroll)(void);
    KilnResult(KILN_CALL* push_draw_order)(const KilnUiNativeDrawOrder* order);
    KilnResult(KILN_CALL* pop_draw_order)(void);
    KilnResult(KILN_CALL* draw_key_hint)(uint32_t vk, uint32_t mods, KilnStr label, uint8_t divider_before);
    /* v1 tail. Tightly packed RGBA8, 1..4096 each axis. All except draw_picture are any-thread.
     * The overlay call makes an independent kiln.ui image, freed by image_free. */
    KilnResult(KILN_CALL* picture_create)(KilnOwner owner, uint32_t w, uint32_t h, const uint8_t* rgba, size_t bytes, KilnHandle* out);
    KilnResult(KILN_CALL* picture_update)(KilnOwner owner, KilnHandle picture, const uint8_t* rgba, size_t bytes);
    KilnResult(KILN_CALL* picture_release)(KilnOwner owner, KilnHandle picture);
    KilnHandle(KILN_CALL* picture_overlay)(KilnOwner owner, KilnHandle picture);
    KilnResult(KILN_CALL* draw_picture)(float x, float y, float w, float h, KilnHandle picture, uint32_t rgba, float brightness);
    /* Appended in 1.0. Only during a draw pass on the client main thread. Missing or wrong type returns unavailable. */
    KilnResult(KILN_CALL* read_bundle)(uint32_t kind, KilnStr path, KilnUiNativeBundleValue* out);
    /* Same pass, width and style as draw_text. Borrows UTF-8 for this call. Returns width and height in UI units. */
    KilnResult(KILN_CALL* measure_text)(KilnStr text, float width, const KilnUiNativeTextStyle* style, float out_size[2]);
} KilnUiNativeApi;

#ifdef __cplusplus
}
#define KILN_UN_ASSERT static_assert
#else
#define KILN_UN_ASSERT _Static_assert
#endif

KILN_UN_ASSERT(sizeof(KilnUiNativeImageRef) == 16, "KilnUiNativeImageRef v1");
KILN_UN_ASSERT(sizeof(KilnUiNativePass) == 48 && offsetof(KilnUiNativePass, frame) == 16 &&
                   offsetof(KilnUiNativePass, handle) == 24 && offsetof(KilnUiNativePass, canvas_width) == 32,
               "KilnUiNativePass v1");
KILN_UN_ASSERT(sizeof(KilnUiNativeTextStyle) == 24 && offsetof(KilnUiNativeTextStyle, align) == 12,
               "KilnUiNativeTextStyle v1");
KILN_UN_ASSERT(sizeof(KilnUiNativeTextField) == 80 && offsetof(KilnUiNativeTextField, title) == 32 &&
                   offsetof(KilnUiNativeTextField, confirm_label) == 48 &&
                   offsetof(KilnUiNativeTextField, cancel_label) == 64,
               "KilnUiNativeTextField v1");
KILN_UN_ASSERT(sizeof(KilnUiNativeDrawOrder) == 32 && offsetof(KilnUiNativeDrawOrder, target_layer) == 16,
               "KilnUiNativeDrawOrder v1");
KILN_UN_ASSERT(sizeof(KilnUiNativeCmd) == 112 && offsetof(KilnUiNativeCmd, key) == 48 &&
                   offsetof(KilnUiNativeCmd, image_ref) == 56 && offsetof(KilnUiNativeCmd, borders) == 72 &&
                   offsetof(KilnUiNativeCmd, text) == 88,
               "KilnUiNativeCmd v1");
KILN_UN_ASSERT(sizeof(KilnUiNativePassInfo) == 48 && offsetof(KilnUiNativePassInfo, handle) == 16 &&
                   offsetof(KilnUiNativePassInfo, owner) == 24 && offsetof(KilnUiNativePassInfo, is_list) == 32,
               "KilnUiNativePassInfo v1");
KILN_UN_ASSERT(sizeof(KilnUiNativeStatus) == 240 && offsetof(KilnUiNativeStatus, callback_runs) == 24 &&
                   offsetof(KilnUiNativeStatus, reason) == 80,
               "KilnUiNativeStatus v1");
KILN_UN_ASSERT(sizeof(KilnUiNativeBundleValue) == 32, "KilnUiNativeBundleValue v1");
KILN_UN_ASSERT(offsetof(KilnUiNativeApi, picture_create) == 248 &&
               offsetof(KilnUiNativeApi, read_bundle) == 288 && offsetof(KilnUiNativeApi, measure_text) == 296 &&
               sizeof(KilnUiNativeApi) == 304, "KilnUiNativeApi v1");

#undef KILN_UN_ASSERT
#endif /* KILN_UI_NATIVE_H */

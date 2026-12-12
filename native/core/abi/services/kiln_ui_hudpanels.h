/* SPDX-License-Identifier: MIT
 * kiln.ui.hudpanels v1, client only, since 0.2.0-dev.32.38. A native mod draws its own panel, using the same
 * profile layout and arrangement session as Kiln.Ui's Hud.Panel. This service draws nothing and requests no frames.
 * Use kiln.ui.subscribe_frame with your owner, and kiln.render.acquire_frames while needed. Unsubscribe before unload.
 * A dedicated server has no table. Registration returns KILN_ERR_UNAVAILABLE while the managed layout provider
 * is starting (retry on a later frame), if it is absent, or if the overlay stops drawing. Existing handles
 * can still be released after drawing stops. All strings are UTF-8, copied on registration, without embedded NUL.
 */
#ifndef KILN_UI_HUDPANELS_H
#define KILN_UI_HUDPANELS_H
#include "../kiln_api.h"
#ifdef __cplusplus
extern "C" {
#endif

#define KILN_UI_HUDPANELS_SERVICE "kiln.ui.hudpanels"
#define KILN_UI_HUDPANELS_VERSION 1u

enum {
    KILN_HUD_PANEL_CANVAS_1080 = 1u, /* dimensions and offsets in viewport-height / 1080 units instead of UI pixels */
    KILN_HUD_PANEL_FIXED = 2u,       /* the editor cannot change the scale. Fitting to the viewport still applies */
    KILN_HUD_PANEL_PLAY_ONLY = 4u,   /* hidden while a game screen covers the world */
    KILN_HUD_PANEL_PIVOT_X = 8u,
    KILN_HUD_PANEL_PIVOT_Y = 16u,
};

typedef struct KilnHudPanelOptions {
    uint32_t size;     /* sizeof(KilnHudPanelOptions). Zero initialize all unused fields */
    uint32_t flags;    /* KILN_HUD_PANEL_* above */
    uint32_t anchor;   /* kiln_ui_chrome.h KILN_UI_ANCHOR_*: 0..8 in row order from top left to bottom right */
    float width, height;    /* positive authored dimensions */
    float offset_x, offset_y; /* right, down from the anchor */
    float pivot_x, pivot_y;   /* 0..1 with the corresponding PIVOT flag, otherwise follows the anchor */
    float min_scale, max_scale; /* 0 selects the respective default (0.5, 2). Positive, min <= max */
    KilnStr title;           /* optional nonblank editor label (same limits as id), defaults to id */
} KilnHudPanelOptions;

enum {
    KILN_HUD_PANEL_VISIBLE = 1u,   /* draw normal content */
    KILN_HUD_PANEL_ARRANGING = 2u, /* arrangement active, the owner may draw its own sample */
};

typedef struct KilnHudPanelLayout {
    uint32_t size;  /* set sizeof(KilnHudPanelLayout) before calling read */
    uint32_t flags; /* VISIBLE, ARRANGING */
    uint64_t frame; /* the calling KilnUiFrame.frame */
    float x, y, width, height; /* top left and size in screen pixels */
    float scale; /* multiply authored sizes by this to get pixels */
} KilnHudPanelLayout;

typedef struct KilnUiHudPanelsApi {
    KilnServiceHeader header;
    /* Any thread. The first options win until release or owner retirement. Repeated registration with the same
     * owner and case-sensitive id returns the same handle. Use a stable nonblank owner name (up to 249 UTF-16
     * units) and panel id (up to 256), both without control characters. The profile key uses the owner name
     * prefixed with "native:". A second live owner cannot take over the same named panel. */
    KilnResult(KILN_CALL* register_panel)(KilnOwner owner, KilnStr id, const KilnHudPanelOptions* options, KilnHandle* out);
    /* Any thread. Declare whether the panel has content (1 or 0, default 1). Takes effect on the next read, even in the same frame. */
    KilnResult(KILN_CALL* set_visible)(KilnOwner owner, KilnHandle handle, uint32_t visible);
    /* Only in this owner's kiln.ui frame callback. Read *out only on KILN_OK. A panel added after the current
     * frame's layout pass is unavailable until the next frame. No previous frame is returned. */
    KilnResult(KILN_CALL* read)(KilnOwner owner, KilnHandle handle, KilnHudPanelLayout* out);
    /* Any thread. Drops the live panel, retaining the applied profile layout. The owner's retirement does this too. */
    KilnResult(KILN_CALL* release)(KilnOwner owner, KilnHandle handle);
} KilnUiHudPanelsApi;

#ifdef __cplusplus
}
static_assert(sizeof(KilnHudPanelOptions) == 64 && offsetof(KilnHudPanelOptions, title) == 48);
static_assert(sizeof(KilnHudPanelLayout) == 40 && offsetof(KilnHudPanelLayout, frame) == 8);
static_assert(sizeof(KilnUiHudPanelsApi) == 40 && offsetof(KilnUiHudPanelsApi, read) == 24);
#endif
#endif

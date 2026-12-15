// SPDX-License-Identifier: MIT
// gate: binder hosted (kiln-emf: a private service table; it writes no game memory)
// kiln.emf.canvas v1: the canvases of EMF's canvas_set / canvas_draw for Kiln.Ui's drawer (managed, services/Kiln.Ui/
// EmfCanvases.cs holds the matching `internal struct Table`, `Head` and `Item`). Private to the two sides, like
// kiln.emf.settings (settings_service.h) and kiln.emf.hud (hud_service.h): not in core/abi/services and not in include/emf.
// Kiln.Ui finds it with Services.Get<Table>("kiln.emf.canvas", 1) and checks header.size and header.version; kiln-emf
// registers it in kiln_plugin_main. Without it (an older kiln-emf, or none) Kiln.Ui draws nothing of the canvases; the MAP
// command is not carried here at all: kiln-emf has the game draw it through kiln.map's canvases (canvas_host.cpp).
//
// What a snapshot is. Every canvas of every mod, in the order the store has them, as a head and its drawing items, already
// resolved to flat shapes in CANVAS UNITS (0, 0 the canvas's top left .. w, h): rectangles, circles, lines, triangles, text
// and pictures. FOG commands are expanded into rectangle items with the unexplored share as their alpha (cells of whole
// 8 m fog pixels, at most 72 across); MARKERS commands into the dots EMF drew for the markers flagged EMF_MARKER_MINIMAP.
// Both are in the items at the moment of the call and change without the mod calling again, so a head with
// KILN_EMF_CANVAS_REFRESH says: read again, at least twice a second. A picture that is not loaded yet is left out and sets it too.
// A hidden canvas is a head alone: no items, no refresh; showing it again moves the generation.
//
// Every function may be called from any thread. The canvases are behind the store's own lock (an immutable view per
// change), the fog copy, the markers' mirror and the picture table behind theirs; snapshot holds none of them across a call
// into another service. generation() is a lock-free read.
#pragma once
#include <stdint.h>

#include "kiln_api.h"

#define KILN_EMF_CANVAS_SERVICE "kiln.emf.canvas"
#define KILN_EMF_CANVAS_VERSION 1u

#define KILN_EMF_CANVAS_MAX 32u         /* canvases at most (EMF's limit) */
#define KILN_EMF_CANVAS_REFRESH_MS 500u /* how often a head with REFRESH is read again */

/* KilnEmfCanvasHead.flags */
enum {
    KILN_EMF_CANVAS_REFRESH = 1u, /* the items change without a new list (fog, markers, a picture on its way) */
    KILN_EMF_CANVAS_HAS_MAP = 2u, /* the list has a MAP command: after_map says where the items drawn over the map begin */
};
/* KilnEmfCanvasItem.kind */
enum {
    KILN_EMF_ITEM_RECT_FILL = 1u,   /* a[0..3] x, y, w, h */
    KILN_EMF_ITEM_RECT_LINE = 2u,   /* a[0..3] x, y, w, h; a[4] line width (canvas units) */
    KILN_EMF_ITEM_CIRCLE_FILL = 3u, /* a[0..2] cx, cy, r */
    KILN_EMF_ITEM_CIRCLE_LINE = 4u, /* a[0..2] cx, cy, r; a[3] line width */
    KILN_EMF_ITEM_LINE = 5u,        /* a[0..3] x1, y1, x2, y2; a[4] width (the drawer draws at least one pixel) */
    KILN_EMF_ITEM_TRI = 6u,         /* a[0..5] three points, filled */
    KILN_EMF_ITEM_TEXT = 7u,        /* a[0..1] x, y (the text's centre); a[2] size (units); text_offset, text_length */
    KILN_EMF_ITEM_IMAGE = 8u,       /* image: the kiln.ui image handle; a[0..3] x, y, w, h; a[4..7] u0, v0, u1, v1; a[8] turn, degrees */
};

/* KilnEmfCanvasItem.flags */
enum {
    KILN_EMF_ITEM_ROUND = 1u, /* it reaches over the edge of a round canvas: cut it at the circle inscribed in the rectangle */
};

/* One canvas, 40 bytes. corner, shape, x, y, w, h are EmfCanvas's (EMF_CANVAS_*; x, y, w, h in units of a 1080-pixel-high
 * screen). canvas names it for map_ready: never 0, the same for as long as the canvas lives, never another's (a canvas
 * removed and set again has a new one). Its items are items[first_item .. first_item + item_count); a hidden canvas has
 * none. The drawer starts at first_item + after_map while the game draws this canvas's map (map_ready), else at first_item:
 * what a list puts before its last MAP is under the game's map. */
typedef struct KilnEmfCanvasHead {
    uint8_t corner, shape, hidden, flags; /* KILN_EMF_CANVAS_* */
    float x, y, w, h;
    uint32_t first_item, item_count, after_map, canvas, reserved;
} KilnEmfCanvasHead;

/* One drawing item, 64 bytes. rgba 0xRRGGBBAA. Text bytes are UTF-8 at text[text_offset .. +text_length), no NUL. */
typedef struct KilnEmfCanvasItem {
    uint32_t kind; /* KILN_EMF_ITEM_* */
    uint32_t rgba;
    uint64_t image;
    float a[9];
    uint32_t text_offset, text_length, flags; /* KILN_EMF_ITEM_ROUND */
} KilnEmfCanvasItem;

/* The caller's buffers and what came back. Set size = sizeof(KilnEmfCanvasSnapshot) and the pointers and capacities (a
 * capacity of 0 may come with a null pointer: then only the counts are asked). */
typedef struct KilnEmfCanvasSnapshot {
    uint32_t size;
    uint32_t generation; /* out: the generation of the store before it was read (the next change makes generation() differ) */
    KilnEmfCanvasHead* heads;
    uint32_t head_capacity, head_count; /* head_count out */
    KilnEmfCanvasItem* items;
    uint32_t item_capacity, item_count; /* item_count out */
    char* text;
    uint32_t text_capacity, text_used; /* text_used out */
} KilnEmfCanvasSnapshot;

typedef struct KilnEmfCanvasApi {
    KilnServiceHeader header; /* { sizeof(KilnEmfCanvasApi), KILN_EMF_CANVAS_VERSION } */

    /* Goes up whenever a canvas is set, changed or removed or a list changes (a set or draw that changes nothing leaves
     * it), and when the client world stops while there are canvases (their fog and markers were that world's). It starts
     * at 0. A lock-free read: the UI tick may call it every frame. */
    uint32_t(KILN_CALL* generation)(void);

    /* Copies the canvases, their items and the text into the caller's buffers, in EMF's order. Fills head_count, item_count
     * and text_used with the sizes this snapshot needs. KILN_ERR_BUFFER_TOO_SMALL: a capacity is below what is needed
     * (the counts say how much; nothing else is written; the canvases may have changed by the next call, so ask with room
     * to spare). KILN_ERR_INVALID_ARGUMENT: io null, io->size below sizeof(KilnEmfCanvasSnapshot), or a null pointer
     * with a capacity. A dedicated server has no canvases: KILN_OK and zero counts. */
    KilnResult(KILN_CALL* snapshot)(KilnEmfCanvasSnapshot* io);

    /* 1 while the game draws the map of this canvas (KilnEmfCanvasHead.canvas): kiln.map's canvas_info of it says DRAWN in
     * its last UI frame. 0 for every other answer: no MAP in the list, hidden, not drawn
     * yet, kiln.map without canvases, no such canvas. EMF's rule: what a list puts before its last MAP is under the map,
     * so the drawer draws it only when this is 0. Asked for each canvas on its own: another canvas's map covers nothing here. */
    uint32_t(KILN_CALL* map_ready)(uint32_t canvas);
} KilnEmfCanvasApi;

#ifdef __cplusplus
static_assert(sizeof(KilnEmfCanvasHead) == 40 && sizeof(KilnEmfCanvasItem) == 64, "kiln.emf.canvas v1 layouts");
#endif

namespace kemf {
const KilnEmfCanvasApi* canvas_service();  // canvas_host.cpp
}

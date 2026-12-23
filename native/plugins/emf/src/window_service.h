// SPDX-License-Identifier: MIT
// gate: binder hosted (kiln-emf: a private service table; it writes no game memory)
// kiln.emf.window v1: a mod window that asked for the game's look (kiln#417), for Kiln.Ui's drawer (managed, services/
// Kiln.Ui/EmfWindows.cs holds the matching `internal struct Table`, `Item` and `Snapshot`). Private to the two sides, like
// kiln.emf.canvas (canvas_service.h) and kiln.emf.hud (hud_service.h): not in core/abi/services and not in include/emf.
// Kiln.Ui finds it with Services.Get<Table>("kiln.emf.window", 1) and checks header.size and header.version; kiln-emf
// registers it in kiln_plugin_main.
//
// Who owns what. kiln-emf owns the window (api_windows.cpp): one at a time, refused while a wheel is open, its CLOSED
// with the reason, its events on the window's world thread, its lines in kiln.log. The consumer only draws it and hands
// back what the player did (`event`).
//
// The consumer rule, as kiln.emf.hud's. kiln-emf draws every window itself, the plain way, unless a consumer holds a
// claim. `claim(1)` holds it for KILN_EMF_WINDOW_CLAIM_MS from the call (kiln-emf's own clock); the consumer repeats it
// before that runs out, as long as it can draw. `claim(0)` gives it up at once. While a claim holds, a window whose look
// is the game's is left to the consumer (`open` in the snapshot) and kiln-emf takes neither the mouse nor the keyboard
// for it; a claim that runs out gives the window back to kiln-emf from its next frame. A plain window is never the
// consumer's: the snapshot says open = 0 for it.
//
// Every function may be called from any thread. The window is behind one mutex that snapshot and event take; neither
// holds it across a call into a mod. generation() is a lock-free read.
#pragma once
#include <stdint.h>

#include "kiln_api.h"

#define KILN_EMF_WINDOW_SERVICE "kiln.emf.window"
#define KILN_EMF_WINDOW_VERSION 1u

#define KILN_EMF_WINDOW_CLAIM_MS 5000u /* how long a claim holds without being renewed */
#define KILN_EMF_WINDOW_MAX_ITEMS 528u /* 256 rows, 256 detail rows, 16 actions: a buffer of this many always fits */

/* KilnEmfWindowItem.flags: EMF_UI_SAME_LINE 0x01 .. EMF_UI_LOCKED 0x20 as the mod gave them, and */
#define KILN_EMF_WINDOW_ITEM_INPUT 0x100u /* a text box: `text` is what it holds, `hint` its placeholder, `max` its characters */

/* KilnEmfWindowItem.pane */
enum {
    KILN_EMF_WINDOW_PANE_ROWS = 0u,   /* the left pane, a list */
    KILN_EMF_WINDOW_PANE_DETAIL = 1u, /* the right pane */
    KILN_EMF_WINDOW_PANE_ACTIONS = 2u, /* buttons pinned to the bottom of the right pane (of the one pane without a detail) */
};
/* event kinds: EMF_UI_CLICK 1, EMF_UI_RIGHT_CLICK 2, EMF_UI_CLOSED 3 (the player closed it), and */
#define KILN_EMF_WINDOW_EVENT_INPUT 4u /* a text box's text was confirmed */

/* A string of the snapshot: `length` bytes of UTF-8 at text + offset, without a NUL; length 0 = none. */
typedef struct KilnEmfWindowText {
    uint32_t offset;
    uint32_t length;
} KilnEmfWindowText;

/* One widget, 96 bytes. type is EMF_UI_TEXT 0 .. EMF_UI_IMAGE 7. value: a bar's 0..1000. icon: a picture for `image`
 * below (0 none). height: a picture's text lines (0 = 6). */
typedef struct KilnEmfWindowItem {
    uint32_t type;
    uint32_t flags;
    uint32_t count;
    uint32_t value;
    uint32_t rgba;
    uint32_t icon;
    uint32_t fps;
    uint32_t max;
    float height;
    uint32_t pane;
    KilnEmfWindowText key, text, tooltip, subtitle, trailing, badge, hint;
} KilnEmfWindowItem;

/* in: size, items/item_capacity, text/text_capacity. out: everything else. */
typedef struct KilnEmfWindowSnapshot {
    uint32_t size;       /* sizeof(KilnEmfWindowSnapshot) */
    uint32_t generation; /* of exactly this content */
    uint32_t open;       /* 1: a window in the game's look is open and the consumer's claim holds; else 0 and no items */
    uint32_t serial;     /* which opening this is (never 0 for an open one): `event` wants it back */
    uint32_t close_vk;   /* the mod's close key (a virtual-key code), 0 none; Esc always closes */
    uint32_t reserved;
    KilnEmfWindowText id, title, counter;
    KilnEmfWindowItem* items;
    uint32_t item_capacity;
    uint32_t item_count; /* the rows first, then the detail rows, then the actions */
    char* text;
    uint32_t text_capacity;
    uint32_t text_used;
} KilnEmfWindowSnapshot;

typedef struct KilnEmfWindowApi {
    KilnServiceHeader header; /* { sizeof(KilnEmfWindowApi), KILN_EMF_WINDOW_VERSION } */

    /* Goes up whenever a window opens, changes or closes, and when the claim's state changes what `open` says. It starts
     * at 0. A lock-free read: the UI tick may call it every frame. */
    uint32_t(KILN_CALL* generation)(void);

    /* Fills *io. KILN_ERR_BUFFER_TOO_SMALL: item_count and text_used say what is needed, nothing else is filled; buffers
     * of KILN_EMF_WINDOW_MAX_ITEMS items and 1 MiB of text always fit. KILN_ERR_INVALID_ARGUMENT: io null, its size
     * too small, or a capacity without its buffer. */
    KilnResult(KILN_CALL* snapshot)(KilnEmfWindowSnapshot* io);

    /* The consumer can draw (see the consumer rule above). */
    void(KILN_CALL* claim)(uint32_t on);

    /* What the player did in the window with this serial. kind EMF_UI_CLICK or EMF_UI_RIGHT_CLICK: `key` names a button,
     * row, slot or picture that is not disabled. KILN_EMF_WINDOW_EVENT_INPUT: `key` names a text box and `text` is its
     * confirmed text (cut to the box's characters). EMF_UI_CLOSED: the player closed it (key and text unused); the mod
     * gets CLOSED, reason by the player. KILN_ERR_NOT_FOUND: no such open window or widget (the window changed or
     * closed meanwhile): nothing happens. The mod's callback runs later, on the window's world thread. */
    KilnResult(KILN_CALL* event)(uint32_t serial, uint32_t kind, KilnStr key, KilnStr text);

    /* A picture's frame: the kiln.ui image handle of frame (frame % frames) and the picture's size in pixels; answers
     * how many frames it has, 0 when there is none (yet: a portrait still being drawn). The handle stays kiln-emf's. */
    uint32_t(KILN_CALL* image)(uint32_t icon, uint32_t frame, uint64_t* out_handle, uint32_t* out_width, uint32_t* out_height);
} KilnEmfWindowApi;

namespace kemf {
// kiln-game-value: not a game value: the private kiln.emf.window v1 layouts shared by kiln-emf and Kiln.Ui.
static_assert(sizeof(KilnEmfWindowItem) == 96 && sizeof(KilnEmfWindowText) == 8 && sizeof(KilnEmfWindowSnapshot) == 80 &&
                  sizeof(KilnEmfWindowApi) == 48,
              "kiln.emf.window v1 layouts");
const KilnEmfWindowApi* window_service();  // api_windows.cpp
}

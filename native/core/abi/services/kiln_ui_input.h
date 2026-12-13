/* SPDX-License-Identifier: MIT
 * kiln.ui.input v1 (native/services/ui, client only; since 0.2.0-dev.31.13, mod API 0.2.22): input a plugin owns from
 * its press to its release, and a read-only view of the game controllers. A table of its own next to kiln.ui (whose
 * tail other work appends to). Guide: docs/kiln/ui.md "Owning a press until its release"; the rules:
 * native/services/ui/input_own.h; evidence: docs/re/input-ownership.md.
 *
 * Owning a press (subscribe_owned). kiln.ui hands an owning subscriber each new press of its sources first, before
 * kiln.ui's other key subscribers (subscribe_key, subscribe_key_ex), Kiln.Ui's key bindings and the pointer subscribers
 * (subscribe_pointer_press), and after the Kiln menu's own key and Escape. Owning subscribers are asked in the order they
 * subscribed; the first that answers KILN_UI_OWN_TAKE owns that press:
 *   - nobody else gets that press, its repeats or its release (not the game, another owner, a key subscriber or a key
 *     binding). The owner gets them: KILN_UI_OWNED_REPEAT (keyboard keys) and KILN_UI_OWNED_RELEASE, which ends it.
 *   - the game never sees the press go down, so it never sees the release either: the window message and the raw input
 *     record (or the record's flag, through the game's GetRawInputData import) of the press, its repeats and its release
 *     are kept from it; a mouse button stays out of the held-button bits (MK_*) of the game's mouse messages while held;
 *     a controller's button reads as not pressed (a trigger as not pulled) until its release.
 *   - stuck-press guard: when the game sees the press go down after all (a raw mouse record that holds other input and
 *     kiln.ui could not hook the game's GetRawInputData import; Alt+F4, which always reaches the game), the owner keeps
 *     ownership but the release and repeats reach the game too (KILN_UI_OWNED_LEAKED on them), so the game never holds
 *     a button.
 *   - ownership ends without the release (KILN_UI_OWNED_END, `end` says why): the game window lost the focus (the release
 *     will go to another window; one that comes back later reaches the game, which never saw the press, so nothing is
 *     held; a controller's press is not ended by a focus loss: XInput does not follow the focus, its release still comes
 *     and is the owner's), the client world started or stopped, or the input went down again without its release
 *     (lost). After a world change, an unsubscribe or a disown the press is nobody's: its repeats and release reach
 *     nobody and are still kept from the game. Unsubscribe and disown make no callback.
 * A subscriber that passes (KILN_UI_OWN_PASS) saw the press and gets nothing more of it: the next owner, then Kiln's
 * other handlers, are asked as if it had not been. The wheel cannot be owned (a notch has no release): only key
 * subscribers get it (KILN_UI_KEYS_MOUSE).
 * The left and right buttons (KILN_UI_OWN_POINTER) come as kiln.ui's pointer presses do: over the game's own view, while
 * Kiln does not capture input and the cursor is not over a Kiln panel; their release comes wherever the cursor is then.
 * The other sources come also while Kiln captures input (captured 1) and while a Kiln text field has the keyboard
 * (text_input 1), as key subscribers get them. A controller's buttons are XInput's (an Xbox pad, or any pad Steam Input
 * presents as one); the game reads other pads through DirectInput, which kiln.ui does not see (docs/re/input-ownership.md).
 *
 * Threads: keyboard and mouse callbacks run on the game window's thread inside Kiln's window procedure, controller ones
 * on the thread the game polls the controller from, KILN_UI_OWNED_END for a world change on the game's UI thread. Decide
 * at once: no waiting, no game calls. A structured exception in fn removes the subscription (logged); its presses become
 * nobody's.
 *
 * Controllers (pad_state): what the game's last XInputGetState poll of controller 0..3 returned, before kiln.ui hid a kept
 * or owned button from it, normalized: sticks -1..1 with XInput's dead zones taken out (left 7849, right 8689 of 32767,
 * radially; 0 inside), triggers 0..1, above 0 from XInput's threshold (a pull of 30 of 255, when a trigger counts as
 * pressed). Read only: it never changes what the game reads.
 * Any thread.
 *
 * Rumble (rumble_play .. set_game_rumble, since 0.2.0-dev.32.37, mod API 0.2.56; kiln#251): the controllers' two motors,
 * driven through XInputSetState of the XInput library the game polls, called at its export (so a hook there, Steam
 * Input's or another loader's, gets it as it gets the game's polls: a Steam Input pad presented as an Xbox pad rumbles).
 * Enshrouded on PC never calls XInputSetState itself (docs/re/pad-rumble.md). Each rumble_play is one effect: both motors
 * at the strengths asked (0..1), for duration_ms (0: until rumble_stop), optionally fading to 0 over that time
 * (KILN_UI_RUMBLE_FADE). Effects on one controller mix: each motor runs at the strongest effect's value. When the last
 * effect on a controller ends, its motors go to 0. Effects belong to their owner: rumble_stop_owner ends them, and so
 * does the core revoking the owner (a mod unloading). The motors also stop while the game window is not the foreground
 * application (and follow the effects again when it is), when the game window is destroyed, when Kiln shuts down, and
 * when the game crashes with a motor running (a chained unhandled-exception filter). No call waits for the controller:
 * kiln.ui.input writes on a thread-pool thread, in order (rumble_state shows what was written last). A pad the game
 * reads through DirectInput (a PlayStation pad without Steam Input) has no XInput motors: nothing reaches it.
 * set_game_rumble is the player's "Controller rumble" setting (Kiln.Ui's call; the game's own vibration sounds driven
 * into the motors by Kiln.Audio, docs/kiln/services/audio.md); game_rumble reads it. Any thread.
 *
 * Wired DualSense (since 0.2.0-dev.33: ui.pad_rumble.usb, ui.pad_touch; kiln#271): a Sony DualSense or DualSense Edge on
 * USB, which the game reads through DirectInput (so XInput never sees it), is a controller slot of its own: rumble on that
 * slot goes to it (HID output report 0x02, 48 bytes; nothing else is ever written to it) and its touchpad's samples come
 * through touch_read. Kiln opens it nonexclusively (the game keeps reading it) when the first rumble or touch call needs
 * it, on a game client with its window only, and never opens anything else: a DualSense over Bluetooth is named
 * (KILN_UI_PAD_SLOT_BLUETOOTH) and never opened or written (its report 0x31 would switch the controller's mode and the game
 * would lose it), another Sony controller is KILN_UI_PAD_SLOT_UNSUPPORTED, other devices are never opened. Slots: a slot a
 * connected XInput controller has is XInput's; each DualSense takes the lowest free slot in its device path's order and
 * keeps it while plugged in, unless an XInput controller arrives there (it moves). While Steam's overlay is in the game and
 * an XInput controller is connected, Steam Input may be presenting a DualSense as that controller: Kiln then leaves every
 * DualSense to Steam (KILN_UI_PAD_SLOT_OCCUPIED), so no controller is driven twice. The touchpad: its click and its first
 * contact's X (0 left .. 1 right) are what the controller's report is known to carry; its Y and a second contact are not
 * confirmed yet, so samples have no Y and one contact (KilnUiTouchStatus.contacts). A sample is published for each change;
 * while the game window is not in front none are, and when it loses the front, at a world change, at an unplug or a
 * failed read Kiln publishes a release (KILN_UI_TOUCH_RESET). Clicks held through focus, world or reader changes
 * stay up until released. A new history starts after a scan no longer sees that USB device.
 *
 * Readers check header.size against the end of each slot they call; the table is append-only. */
#ifndef KILN_UI_INPUT_H
#define KILN_UI_INPUT_H
#include "../kiln_api.h"
#ifdef __cplusplus
extern "C" {
#endif

#define KILN_UI_INPUT_SERVICE "kiln.ui.input"
#define KILN_UI_INPUT_VERSION 1u

/* subscribe_owned sources (any combination, at least one) */
enum {
    KILN_UI_OWN_KEYS = 1u,    /* keyboard keys (KilnUiKey.vk 0x07..0xFF) */
    KILN_UI_OWN_MOUSE = 2u,   /* the middle and side mouse buttons (0x04, 0x05, 0x06) */
    KILN_UI_OWN_POINTER = 4u, /* the left and right mouse buttons (0x01, 0x02) over the game's own view */
    KILN_UI_OWN_PAD = 8u,     /* a game controller's buttons and triggers (KILN_UI_VK_PAD_*, kiln_ui.h) */
};

/* KilnUiOwnedInput.kind */
enum {
    KILN_UI_OWNED_PRESS = 1u,   /* a new press, offered: answer KILN_UI_OWN_TAKE to own it */
    KILN_UI_OWNED_REPEAT = 2u,  /* the auto-repeat of a keyboard key you own */
    KILN_UI_OWNED_RELEASE = 3u, /* the release of a press you own; ownership ends */
    KILN_UI_OWNED_END = 4u,     /* ownership ended without the release: `end` */
};

/* KilnUiOwnedInput.end */
enum {
    KILN_UI_OWNED_END_NONE = 0u,
    KILN_UI_OWNED_END_FOCUS = 1u, /* the game window lost the keyboard focus */
    KILN_UI_OWNED_END_WORLD = 2u, /* the client world started or stopped (kiln.client generation) */
    KILN_UI_OWNED_END_LOST = 3u,  /* the input went down again before its release reached Kiln */
};

/* KilnUiOwnedInput.flags */
enum { KILN_UI_OWNED_LEAKED = 1u /* the game saw this press go down after all: its repeats and release reach it too */ };

/* the answer to KILN_UI_OWNED_PRESS (other kinds: ignored) */
enum { KILN_UI_OWN_PASS = 0u, KILN_UI_OWN_TAKE = 1u };

typedef struct KilnUiOwnedInput {
    uint32_t size;          /* sizeof(KilnUiOwnedInput) */
    uint32_t kind;          /* KILN_UI_OWNED_* */
    uint32_t source;        /* one KILN_UI_OWN_* bit */
    uint32_t vk;            /* KilnUiKey.vk: a key's virtual key, 0x01 left, 0x02 right, 0x04..0x06 the middle and side
                               buttons, KILN_UI_VK_PAD_* a controller's button */
    uint32_t scan;          /* a keyboard key's scan code (extended 0x100), 0 otherwise */
    uint32_t mods;          /* KILN_UI_MOD_* held now; a controller's: KILN_UI_MOD_PAD_* */
    uint32_t controller;    /* a controller's XInput user index 0..3; 0 otherwise */
    uint32_t end;           /* KILN_UI_OWNED_END_* (kind END), 0 otherwise */
    uint32_t time;          /* the window message's time (GetMessageTime); 0 for a controller and for END */
    uint32_t flags;         /* KILN_UI_OWNED_* flags */
    float x, y;             /* the pointer: the cursor in the window's client pixels at the press and the release */
    float client_width;     /* the pointer: the client area's size in pixels */
    float client_height;
    uint8_t text_input;     /* a Kiln text field has the keyboard */
    uint8_t captured;       /* Kiln captures input right now */
    uint8_t reserved[6];
} KilnUiOwnedInput;         /* 64 bytes */
typedef uint32_t(KILN_CALL* KilnUiOwnedFn)(const KilnUiOwnedInput* input, void* user);

/* pad_state */
typedef struct KilnUiPadState {
    uint32_t size;          /* set by the caller: sizeof(KilnUiPadState) */
    uint32_t controller;    /* 0..3 */
    uint8_t connected;      /* the game's last poll of it succeeded */
    uint8_t reserved0[3];
    uint32_t buttons;       /* held: bit (code - KILN_UI_VK_PAD_UP) of each KILN_UI_VK_PAD_* (LT bit 16, RT bit 17, from a
                               pull of 30) */
    uint32_t owned;         /* the buttons a subscribe_owned subscriber owns now (the same bits) */
    uint32_t hidden;        /* the buttons hidden from the game now: owned, nobody's, or kept by a key subscriber */
    float left_x, left_y;   /* -1..1 (up and right positive), the dead zone taken out */
    float right_x, right_y;
    float left_trigger;     /* 0..1 */
    float right_trigger;
    int16_t raw_left_x, raw_left_y, raw_right_x, raw_right_y; /* XInput's values */
    uint8_t raw_left_trigger, raw_right_trigger;
    uint8_t reserved1[2];
    uint32_t packet;        /* XInput's dwPacketNumber */
    uint64_t poll_ms;       /* GetTickCount64 at the game's last poll; 0: never polled */
    uint64_t polls;         /* the game's polls of this controller since kiln.ui started */
    uint32_t reserved2[2];
} KilnUiPadState;           /* 88 bytes */

/* rumble_play: KilnUiRumble.controller, the controller the player last moved (a stick off centre, a button, a trigger) */
#define KILN_UI_PAD_ACTIVE 0xFFFFFFFFu

/* KilnUiRumble.flags */
enum { KILN_UI_RUMBLE_FADE = 1u /* both motors fall linearly from the strengths asked to 0 over duration_ms (> 0) */ };

/* rumble_play */
typedef struct KilnUiRumble {
    uint32_t size;          /* sizeof(KilnUiRumble) */
    uint32_t controller;    /* 0..3, or KILN_UI_PAD_ACTIVE (0 when no controller moved yet) */
    float low;              /* the low-frequency motor (the left, heavy one), 0..1 (clamped) */
    float high;             /* the high-frequency motor (the right, light one), 0..1 (clamped) */
    uint32_t duration_ms;   /* how long; 0: until rumble_stop (not with KILN_UI_RUMBLE_FADE) */
    uint32_t flags;         /* KILN_UI_RUMBLE_* */
} KilnUiRumble;             /* 24 bytes */

/* rumble_state */
typedef struct KilnUiRumbleState {
    uint32_t size;          /* set by the caller: sizeof(KilnUiRumbleState) */
    uint32_t controller;    /* 0..3 */
    float low, high;        /* the motors as Kiln last set them (0 when idle) */
    uint32_t effects;       /* effects playing on this controller now */
    uint32_t last_result;   /* XInputSetState's last answer for it (0 ERROR_SUCCESS, 1167 ERROR_DEVICE_NOT_CONNECTED);
                               0xFFFFFFFF: never called */
    uint64_t sets;          /* XInputSetState calls Kiln made for this controller (and, since 0.2.0-dev.33, writes to the
                               DualSense there: last_result is then the write's answer) */
    /* ---- since 0.2.0-dev.33: filled when size >= 40 (a 32-byte caller is still served) ---- */
    uint32_t backend;       /* KILN_UI_PAD_BACKEND_*: where this controller's rumble goes now */
    uint32_t slot;          /* KILN_UI_PAD_SLOT_*: what Kiln knows of the controller slot */
} KilnUiRumbleState;        /* 40 bytes (32 before 0.2.0-dev.33) */
#define KILN_UI_RUMBLE_STATE_V1_SIZE 32u

/* KilnUiRumbleState.backend, KilnUiTouchStatus.backend (since 0.2.0-dev.33) */
enum {
    KILN_UI_PAD_BACKEND_NONE = 0u,          /* nothing reaches a controller there */
    KILN_UI_PAD_BACKEND_XINPUT = 1u,        /* XInputSetState (an Xbox controller, or one Steam Input presents as one) */
    KILN_UI_PAD_BACKEND_DUALSENSE_USB = 2u, /* Kiln's wired DualSense backend */
};

/* KilnUiRumbleState.slot, KilnUiTouchStatus.slot: what is at a controller slot (since 0.2.0-dev.33) */
enum {
    KILN_UI_PAD_SLOT_ABSENT = 0u,       /* no controller Kiln knows of (none, or none polled yet) */
    KILN_UI_PAD_SLOT_READY = 1u,        /* served by `backend` */
    KILN_UI_PAD_SLOT_OCCUPIED = 2u,     /* touch: an XInput controller is there (no touchpad Kiln reads); a DualSense left to
                                           Steam Input */
    KILN_UI_PAD_SLOT_UNSUPPORTED = 3u,  /* a Sony controller Kiln does not drive (not a DualSense or DualSense Edge, or its
                                           reports are not the USB ones) */
    KILN_UI_PAD_SLOT_BLUETOOTH = 4u,    /* a DualSense over Bluetooth: never opened, never written */
    KILN_UI_PAD_SLOT_DISCONNECTED = 5u, /* the DualSense here was unplugged or its reads failed */
};

/* touch_status */
typedef struct KilnUiTouchStatus {
    uint32_t size;          /* set by the caller: sizeof(KilnUiTouchStatus) */
    uint32_t controller;    /* 0..3 */
    uint32_t backend;       /* KILN_UI_PAD_BACKEND_DUALSENSE_USB when samples come; XINPUT: an XInput controller is there */
    uint32_t slot;          /* KILN_UI_PAD_SLOT_* (READY: samples come) */
    uint32_t contacts;      /* contacts each sample fills: 1 (the first; the second is not confirmed yet); 0 not READY */
    uint32_t flags;         /* reserved, zero */
    uint64_t samples;       /* samples published for this controller since Kiln started */
} KilnUiTouchStatus;        /* 32 bytes */

/* one contact of a touch sample */
typedef struct KilnUiTouchContact {
    uint8_t id;             /* its place in the controller's report: 0 the first */
    uint8_t active;         /* a finger is on the pad */
    uint8_t reserved[2];    /* zero */
    float x;                /* 0 (the left edge) .. 1 (the right edge); a lifted finger keeps its last x */
    uint32_t reserved2;     /* zero */
} KilnUiTouchContact;       /* 12 bytes */

/* KilnUiTouchSample.flags */
enum {
    KILN_UI_TOUCH_RESET = 1u, /* a release Kiln made: the game window lost the front, the world changed, the controller was
                                 unplugged or failed */
    KILN_UI_TOUCH_GAP = 2u,   /* samples between `after` and this one were dropped (read at least once a frame) */
};

/* touch_read */
typedef struct KilnUiTouchSample {
    uint32_t size;          /* sizeof(KilnUiTouchSample), set by kiln.ui.input */
    uint32_t controller;    /* 0..3 */
    uint64_t seq;           /* rising across controllers, never 0: pass the last one read as `after` */
    uint64_t time_ms;       /* GetTickCount64 when the controller's report was read */
    uint8_t clicked;        /* the pad is pressed down */
    uint8_t click_down;     /* ... and went down in this sample */
    uint8_t click_up;       /* it came up in this sample */
    uint8_t contacts;       /* entries of contact[] filled (1) */
    uint32_t flags;         /* KILN_UI_TOUCH_* */
    KilnUiTouchContact contact[1];
    uint8_t reserved[12];   /* zero */
} KilnUiTouchSample;        /* 56 bytes */

typedef struct KilnUiInputApi {
    KilnServiceHeader header; /* KILN_UI_INPUT_VERSION; append-only */
    /* fn(input) for every new press of `sources` (KILN_UI_OWN_*), and the repeats, release and end of the presses it
     * takes (above). INVALID_ARGUMENT: no fn, no source or an unknown bit. KILN_ERR_REVOKED: the owner retired; its
     * subscriptions are canceled and its presses become nobody's without a callback. Retirement does not wait for calls
     * already admitted: unsubscribe before revoking the owner and unloading to drain them. Any thread. */
    KilnResult(KILN_CALL* subscribe_owned)(KilnOwner owner, uint32_t sources, KilnUiOwnedFn fn, void* user, KilnHandle* out);
    /* Ends a subscription (KILN_OK: a call in flight has ended; from inside a kiln.ui callback it may answer
     * KILN_ERR_WRONG_THREAD: the subscription is off, retry from elsewhere to wait). Its presses become nobody's, without
     * a callback. NOT_FOUND: not a subscribe_owned handle. */
    KilnResult(KILN_CALL* unsubscribe)(KilnHandle subscription);
    /* Gives up the subscription's press of `vk` on `controller` (vk 0: every press it owns) without a callback: its
     * repeats and release reach nobody and stay kept from the game. Inside the KILN_UI_OWNED_PRESS call of a press it
     * gives that press up too, as soon as the answer takes it (an overlay that closes on the press). Returns how many it
     * gave up. Any thread, also inside the callback. */
    uint32_t(KILN_CALL* disown)(KilnHandle subscription, uint32_t vk, uint32_t controller);
    /* The subscription owns the press of `vk` on `controller` now. Any thread. */
    bool(KILN_CALL* owns)(KilnHandle subscription, uint32_t vk, uint32_t controller);
    /* Controller 0..3 as the game's last poll read it (above; set out->size first). UNAVAILABLE: kiln.ui never saw the
     * game load XInput (out->connected 0). INVALID_ARGUMENT: NULL, size too small or controller > 3. Any thread. */
    KilnResult(KILN_CALL* pad_state)(uint32_t controller, KilnUiPadState* out);

    /* ---- since 0.2.0-dev.32.37 (mod API 0.2.56): rumble (above); check header.size ---- */
    /* Starts an effect; *out its handle. INVALID_ARGUMENT: NULL, size too small, controller not 0..3 or ACTIVE, a
     * strength not a number, FADE with duration 0, an unknown flag. UNAVAILABLE: no XInput library is loaded (or it has
     * no XInputSetState) and no wired DualSense is served (since 0.2.0-dev.33), or not a game client.
     * KILN_ERR_REVOKED: the owner retired. Any thread. */
    KilnResult(KILN_CALL* rumble_play)(KilnOwner owner, const KilnUiRumble* rumble, KilnHandle* out);
    /* Ends an effect at once (the motors follow the other effects on its controller, or stop). NOT_FOUND: not a playing
     * effect (it ended, was stopped, or its owner's went). Any thread. */
    KilnResult(KILN_CALL* rumble_stop)(KilnHandle effect);
    /* Ends every effect of `owner`; returns how many. Any thread. */
    uint32_t(KILN_CALL* rumble_stop_owner)(KilnOwner owner);
    /* Controller 0..3's motors (set out->size first: 32, or 40 for backend and slot since 0.2.0-dev.33). UNAVAILABLE: no
     * XInput library and no wired DualSense served (the rest is still filled). INVALID_ARGUMENT: NULL, size under 32,
     * controller > 3. Any thread. */
    KilnResult(KILN_CALL* rumble_state)(uint32_t controller, KilnUiRumbleState* out);
    /* The player's "Controller rumble" setting: on (1) or off (0), and its strength 0..2 (1: as the game's sounds ask).
     * Kiln.Ui's call. INVALID_ARGUMENT: strength not a number. Any thread. */
    KilnResult(KILN_CALL* set_game_rumble)(uint32_t on, float strength);
    /* The setting: 1 on, 0 off (the default: Enshrouded has rumble off on PC); *strength (may be NULL) its strength. */
    uint32_t(KILN_CALL* game_rumble)(float* strength);

    /* ---- since 0.2.0-dev.33 (ui.pad_rumble.usb, ui.pad_touch; kiln#271): the wired DualSense (above); check
     * header.size ---- */
    /* Controller 0..3's touchpad (set out->size first). KILN_OK also when no touchpad is there (out->slot says why).
     * UNAVAILABLE: no DualSense backend here (not a game client with its window, no hid.dll). INVALID_ARGUMENT: NULL, size
     * too small, controller > 3. Any thread. */
    KilnResult(KILN_CALL* touch_status)(uint32_t controller, KilnUiTouchStatus* out);
    /* The touch samples after `after` (0: every one kept), oldest first, at most `cap` into `out` (an array of `item_size`
     * bytes each, item_size >= sizeof(KilnUiTouchSample)); *written how many. 256 are kept: read every frame. Kiln.Ui
     * reads them on the game's UI thread for PadInput.OnTouchpad. INVALID_ARGUMENT: written NULL, out NULL with cap > 0,
     * item_size too small. Before the first client window the history is empty (OK, *written 0).
     * UNAVAILABLE on backend failure or shutdown (*written 0). Any thread. */
    KilnResult(KILN_CALL* touch_read)(uint64_t after, KilnUiTouchSample* out, uint32_t item_size, uint32_t cap,
                                      uint32_t* written);
} KilnUiInputApi;

#ifdef __cplusplus
}
#endif
#endif

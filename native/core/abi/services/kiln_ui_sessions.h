/* SPDX-License-Identifier: MIT
 * kiln.ui.sessions, client only, since 1.0. No game hooks until first use. See docs/kiln/modding/client-reads.md.
 * Slots carry the game's storage byte (local 0, cloud 1) and one-based index. Never pass a list position as a slot. */
#pragma once
#include "../kiln_api.h"

#define KILN_UI_SESSIONS_SERVICE "kiln.ui.sessions"
#define KILN_UI_SESSIONS_VERSION 1u

enum {
    KILN_MENU_UNAVAILABLE, KILN_MENU_IDLE, KILN_MENU_PENDING, KILN_MENU_STARTED, KILN_MENU_CANCELLED,
    KILN_MENU_BUSY, KILN_MENU_IN_WORLD, KILN_MENU_NOT_READY, KILN_MENU_INVALID, KILN_MENU_CHANGED,
    KILN_MENU_GAME_ERROR, KILN_MENU_TOO_LATE, KILN_MENU_UNLOADED, KILN_MENU_WRONG_THREAD,
    KILN_MENU_ACCESS_UNAVAILABLE
};
enum { KILN_MENU_BEFORE_PLAY = 1, KILN_MENU_TILE = 2, KILN_MENU_FRAME = 3 };
enum { KILN_MENU_OFFLINE = 0, KILN_MENU_HOSTED = 2 };
enum {
    KILN_ACCESS_OFFLINE, KILN_ACCESS_INVITE_ONLY, KILN_ACCESS_FRIENDS, KILN_ACCESS_PUBLIC,
    KILN_ACCESS_UNKNOWN = 255
};

typedef struct KilnMenuSlot {
    uint16_t slot;
    uint16_t length;
    char name[256];
} KilnMenuSlot;

typedef struct KilnMenuState {
    uint32_t size;
    uint8_t ready, busy, result, game_error;
    uint16_t world, character; /* last own game, zero if unknown */
    uint8_t mode, worlds, characters, reserved;
    char server[64]; /* nul terminated endpoint, empty if unknown */
    KilnMenuSlot* slots; /* optional caller buffer of 52 records */ /* worlds first, then characters, both storage areas */
    uint8_t access, last_access; /* KILN_ACCESS_* observed on the menu and at the last successful hosted start */
} KilnMenuState;

typedef void(KILN_CALL* KilnMenuAction)(KilnHandle entry);
typedef struct KilnMenuItem {
    uint32_t size, location;
    int32_t order;
    uint32_t slide; /* zero based lore image, falls back to the game's tile image */
    KilnHandle picture; /* optional kiln.ui.native picture, same owner */
    KilnStr title, description;
    KilnMenuAction run;
} KilnMenuItem;

typedef struct KilnUiSessionsApi {
    KilnServiceHeader header;
    /* Any thread. The first read starts observation for owner. No saved password or password field. */
    KilnResult(KILN_CALL* read)(KilnOwner owner, KilnMenuState* out);
    /* The three actions return KILN_MENU_* directly. Join borrows UTF-8 for this call alone, from a menu callback.
     * Start queues a selection, cancel stops only the caller's pending work before the game takes it. */
    uint32_t(KILN_CALL* join)(KilnOwner owner, KilnStr address, KilnStr password);
    uint32_t(KILN_CALL* start)(KilnOwner owner, uint16_t world, uint16_t character, uint8_t mode);
    uint32_t(KILN_CALL* cancel)(KilnOwner owner);
    /* Copies texts. run is called on the client main thread while the menu can take commands. */
    KilnResult(KILN_CALL* add)(KilnOwner owner, const KilnMenuItem* item, KilnHandle* out);
    KilnResult(KILN_CALL* remove)(KilnOwner owner, KilnHandle entry);
    /* UNKNOWN keeps the player's choice, or Friends if Offline. Offline starts ignore access. */
    uint32_t(KILN_CALL* start_with_access)(KilnOwner owner, uint16_t world, uint16_t character, uint8_t mode, uint8_t access);
} KilnUiSessionsApi;

/* SPDX-License-Identifier: MIT */
/*
 * kiln.internal.buff_room v1 (since 0.2.0-dev.33.38): a player's effects past the game's 16 Buff rows. Published by
 * kiln-content.dll (buff_room.cpp) in every process. Kiln-internal: shared only by Kiln services of the same build
 * (kiln.players, kiln.creatures) and, through them, by Kiln's managed assemblies.
 *
 * The game keeps 16 Buff rows in a player's BuffContainer. In a world this process runs (a dedicated server, a host),
 * those 16 stay the window the game and every client see, and Kiln keeps up to 112 more rows per player in its own
 * memory (the bank): index 16..127. A row is { effect entity, buff type id, the game's state word }. Each effect has
 * exactly one row, in the window or in the bank, and keeps its own effect entity wherever its row is. Rows move between
 * the two only in the game's own buff cleanup; an index names where a row is now and is no identity across steps.
 *
 * No pointer into either store crosses this table: everything is copied. `player` is the player's entity id.
 *
 * Threads: rows(), budget() and contains() on the server world's thread with no sim step running (Pre/Post), where the
 * game's own container may be read too. take_refusals() on any thread.
 *
 * Results are KilnResult codes. KILN_ERR_INVALID_ARGUMENT: a null output pointer, a null list with a capacity, or a
 * short `size` in the struct passed in. KILN_ERR_UNAVAILABLE: the room is not active here (rows(), contains()).
 * KILN_ERR_NOT_FOUND: no player of that entity id in a world this process runs. KILN_ERR_WRONG_THREAD: another thread.
 */
#ifndef KILN_BUFF_ROOM_H
#define KILN_BUFF_ROOM_H

#include "../kiln_api.h"

#ifdef __cplusplus
extern "C" {
#endif

#define KILN_BUFF_ROOM_SERVICE "kiln.internal.buff_room"
#define KILN_BUFF_ROOM_VERSION 1u

#define KILN_BUFF_ROOM_WINDOW 16u    /* the game's own Buff rows: index 0..15 */
#define KILN_BUFF_ROOM_BANK 112u     /* Kiln's rows per player: index 16..127 */
#define KILN_BUFF_ROOM_CAPACITY 128u /* both together */
#define KILN_BUFF_ROOM_SAVED 16u     /* saved Buff effects a character file holds */

/* KilnBuffRoomBudget.reason: why `active` is 0. 0 when the room is active. */
enum {
    KILN_BUFF_ROOM_REASON_NONE = 0,
    KILN_BUFF_ROOM_REASON_CONFIG = 1,    /* "expandedRoom": false in kiln/config/content.json */
    KILN_BUFF_ROOM_REASON_BUILD = 2,     /* this game build has no verified entry for what the room needs */
    KILN_BUFF_ROOM_REASON_HOOK = 3,      /* a game hook could not be installed */
    KILN_BUFF_ROOM_REASON_WORLD = 4,     /* this process does not run that player's world (a joined client) */
    KILN_BUFF_ROOM_REASON_DATA = 5,      /* the effects' definitions cannot be read: which may leave the window is unknown */
    KILN_BUFF_ROOM_REASON_MEMORY = 6,    /* the memory for the room could not be reserved */
    KILN_BUFF_ROOM_REASON_NOT_READY = 7, /* not decided yet (no world, or the player is not known yet) */
};

/* KilnBuffRoomRefusal.what */
enum {
    KILN_BUFF_ROOM_REFUSED_FULL = 1,      /* every row of the player is taken: a new effect got none */
    KILN_BUFF_ROOM_REFUSED_WINDOW = 2,    /* the window is full of rows that have to stay in it: a player's own game can
                                             refuse an item although the server still has room. `type` and `item` are 0 */
    KILN_BUFF_ROOM_REFUSED_SAVED = 3,     /* more than 16 saved effects: those past 16 end when the player leaves. `type`
                                             is the first one left out, `item` is 0 */
};

typedef struct KilnBuffRoomRow {
    uint32_t entity; /* the effect's entity id */
    uint32_t type;   /* the BuffType's id */
    uint32_t state;  /* the game's word at +8 of the row (its first byte is set while the effect waits for removal) */
    uint32_t index;  /* 16..127 */
} KilnBuffRoomRow;

typedef struct KilnBuffRoomBudget {
    uint32_t size;        /* set to sizeof(KilnBuffRoomBudget) before calling */
    uint32_t active;      /* 1: this player's effects can go past 16 */
    uint32_t reason;      /* KILN_BUFF_ROOM_REASON_* */
    uint32_t capacity;    /* 128 while active, 16 otherwise */
    uint32_t used;        /* window_used + bank_used */
    uint32_t window_used; /* the game's rows with an effect */
    uint32_t bank_used;   /* Kiln's rows with an effect */
    uint32_t saved;       /* effects among `used` that a save writes (their definition says isSaved) */
    uint32_t saved_over;  /* saved - 16 when positive: these end when the player leaves */
} KilnBuffRoomBudget;

typedef struct KilnBuffRoomRefusal {
    uint64_t step;   /* the server world's step (KilnTickInfo.step) */
    uint32_t player; /* the player's entity id */
    uint32_t item;   /* the used item's id, 0 when not known */
    uint32_t type;   /* the requested BuffType's id */
    uint32_t what;   /* KILN_BUFF_ROOM_REFUSED_* */
} KilnBuffRoomRefusal;

typedef struct KilnBuffRoomV1 {
    uint32_t size, version; /* { sizeof(KilnBuffRoomV1), KILN_BUFF_ROOM_VERSION }, as KilnServiceHeader */
    /* The player's bank rows that hold an effect, in index order, pending removals included. *count = how many there
     * are; count-only with cap 0 (out may be null); a short buffer is filled with the first cap and *count still says
     * the whole count (KILN_OK). */
    int32_t (*rows)(uint32_t player, KilnBuffRoomRow* out, uint32_t cap, uint32_t* count);
    /* Also with 16: active 0 and the reason (KILN_OK). */
    int32_t (*budget)(uint32_t player, KilnBuffRoomBudget* out);
    /* 1 when a bank row of the player holds this type and does not wait for its removal, 0 when not, negative never:
     * on any failure 0. The window is not looked at. */
    int32_t (*contains)(uint32_t player, uint32_t type);
    /* Takes (and drops) up to cap refusals, oldest first; *count = how many were written. The ring holds the newest
     * 64: what nobody takes is overwritten. */
    int32_t (*take_refusals)(KilnBuffRoomRefusal* out, uint32_t cap, uint32_t* count);
} KilnBuffRoomV1;

#ifdef __cplusplus
}
static_assert(sizeof(KilnBuffRoomRow) == 16, "kiln_buff_room.h: KilnBuffRoomRow v1 size");
static_assert(sizeof(KilnBuffRoomBudget) == 36, "kiln_buff_room.h: KilnBuffRoomBudget v1 size");
static_assert(sizeof(KilnBuffRoomRefusal) == 24, "kiln_buff_room.h: KilnBuffRoomRefusal v1 size");
static_assert(offsetof(KilnBuffRoomV1, rows) == 8, "kiln_buff_room.h: v1 layout");
static_assert(sizeof(KilnBuffRoomV1) == 8 + 4 * sizeof(void*), "kiln_buff_room.h: v1 size");
#endif
#endif

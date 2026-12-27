/* SPDX-License-Identifier: MIT
 * kiln.places.client v1 (native/services/items, client only; since 1.0, mod API 1.0.0): the player's graves and the flame
 * altars, from the lists the game's own map reads on this client (read only). Guide: docs/kiln/modding/client-reads.md.
 *
 * Every call reads the game's memory at once, on the client world's thread (the game's main
 * thread). A client without a world, or a layout that no longer holds, answers "unknown" (KILN_ERR_NOT_FOUND), never
 * "none". */
#ifndef KILN_CLIENT_PLACES_H
#define KILN_CLIENT_PLACES_H
#include "../kiln_api.h"

#define KILN_CLIENT_PLACES_SERVICE "kiln.places.client"
#define KILN_CLIENT_PLACES_VERSION 1u

enum { KILN_CLIENT_PLACE_PREFERRED_SPAWN = 1u }; /* an altar: the player's preferred spawn altar */

typedef struct KilnClientPlace {
    uint32_t size;    /* set in out[0] to sizeof(KilnClientPlace) before a call */
    uint32_t entity;  /* an altar's entity; 0 for a grave */
    uint32_t flags;   /* KILN_CLIENT_PLACE_* */
    uint32_t reserved;
    double x, y, z;   /* world metres */
} KilnClientPlace; /* 40 bytes */

typedef struct KilnClientPlacesApi {
    KilnServiceHeader header; /* { sizeof(KilnClientPlacesApi), KILN_CLIENT_PLACES_VERSION } */
    /* Every grave the client's map has, *count how many (KILN_ERR_BUFFER_TOO_SMALL when capacity is less: the first
     * capacity are filled). KILN_ERR_NOT_FOUND: unknown. KILN_ERR_UNAVAILABLE: a dedicated server, or a game build not
     * measured. KILN_ERR_WRONG_THREAD: not the client world's thread. */
    KilnResult(KILN_CALL* graves)(KilnClientPlace* out, uint32_t capacity, uint32_t* count);
    /* Every flame altar the client's altar list has, results as graves(). */
    KilnResult(KILN_CALL* altars)(KilnClientPlace* out, uint32_t capacity, uint32_t* count);
    /* The quest the player has set as tracked in the journal (the one the game's map follows), as the game keeps its id;
     * *quest = 0: none. KILN_ERR_NOT_FOUND: unknown (no client world). KILN_ERR_UNAVAILABLE: a dedicated server, or not
     * measured on this game build (sigdb places.client.quest, on its own: graves and altars work without it).
     * KILN_ERR_WRONG_THREAD: not the client world's thread. */
    KilnResult(KILN_CALL* tracked_quest)(uint32_t* quest);
    /* Since 1.0 (check header.size). The game's rename window, once per play UI pass until *open is zero.
     * With open NULL, only check the altar, permission and availability, on the client thread. */
    KilnResult(KILN_CALL* altar_rename)(KilnEntity altar, const char* name, uint32_t length, uint8_t* open);
} KilnClientPlacesApi;

#endif

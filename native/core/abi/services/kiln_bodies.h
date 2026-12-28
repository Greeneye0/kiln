/* SPDX-License-Identifier: MIT
 * kiln.bodies v1 (since 1.0): room for the bodies the game animates (players, creatures, villagers), and what is in it.
 *
 * Each world keeps its animated bodies in one store of a fixed size: 44 MiB in the server's world (a dedicated server's or
 * a hosting player's), 25 MiB in what a player sees, 16 MiB in a player's prediction, with 2,048, 2,048 and 8 places. A body
 * takes its poses, its nodes' data and its node map from it, more with every state in its animation graph. In a full store
 * the game stops animating the body that asked.
 *
 * When a mod brings player states or an animation graph, or a limits registry value asks (limits.animatedBodyMemory,
 * limits.animatedBodies), Kiln adds memory to a store the moment it is full, as long as the machine has some to spare.
 * Nothing is reserved ahead. When nothing asks, Kiln leaves the stores alone and does not look at them (KILN_BODIES_GAME).
 * Registered by kiln.build. Append-only table: check header.size before calling members added after v1. */
#ifndef KILN_BODIES_H
#define KILN_BODIES_H
#include "../kiln_api.h"
#ifdef __cplusplus
extern "C" {
#endif

#define KILN_BODIES_SERVICE "kiln.bodies"
#define KILN_BODIES_VERSION 1u

/* state() */
enum {
    KILN_BODIES_GAME = 0, /* nothing asks for more room: the game's own stores, unread */
    KILN_BODIES_ON = 1,   /* a store made from now on grows when it is full */
    KILN_BODIES_OFF = 2,  /* off by kiln/config/build.json, or this game build is not known: why() says it */
};

/* One world's store. */
typedef struct KilnBodiesStore {
    uint32_t size;          /* set by the caller: sizeof(KilnBodiesStore) */
    uint32_t open;          /* 1: this process has that world's store now; 0: every field below is 0 */
    uint32_t bodies;        /* places taken */
    uint32_t places;        /* places there are */
    uint32_t added_pieces;  /* pieces of memory Kiln added */
    uint32_t refused;       /* requests that got nothing, since the store was made: each left a body still */
    uint64_t game_bytes;    /* the game's own size of it */
    uint64_t room_bytes;    /* its size now */
    uint64_t used_bytes;    /* the places' own records included (4,048 bytes a place) */
    uint64_t peak_bytes;    /* the most that was in use */
    uint64_t asked_bytes;   /* limits.animatedBodyMemory; 0: nothing asked */
    uint64_t spare_bytes;   /* what the machine has to spare for more pieces now */
} KilnBodiesStore;          /* 72 bytes */

/* The bodies on one animation graph. */
typedef struct KilnBodiesKind {
    uint32_t size;          /* set by the caller in the first element: sizeof(KilnBodiesKind) */
    uint32_t count;
    uint64_t bytes;         /* all of them together, beside their places */
    uint64_t largest_bytes; /* the largest one */
    uint8_t graph[16];      /* the animation graph's GUID, game byte order */
} KilnBodiesKind;           /* 40 bytes */

typedef struct KilnBodiesApi {
    KilnServiceHeader header; /* { sizeof(KilnBodiesApi), KILN_BODIES_VERSION } */
    int32_t(KILN_CALL* state)(void);
    /* In plain words why the state is KILN_BODIES_OFF, "" otherwise. KILN_ERR_BUFFER_TOO_SMALL sets *out_len. Any thread. */
    KilnResult(KILN_CALL* why)(char* out, size_t capacity, size_t* out_len);
    /* world: KILN_WORLD_SERVER, KILN_WORLD_PREDICTION or KILN_WORLD_CLIENT. Any thread. */
    KilnResult(KILN_CALL* store)(uint32_t world, KilnBodiesStore* out);
    /* The bodies of that world by animation graph, the largest share first. *out_count is how many graphs there are, also when
     * `capacity` holds fewer (the first ones are written). It reads every taken place: ask now and then, not each frame.
     * KILN_ERR_NOT_FOUND: no such store open here. Any thread. */
    KilnResult(KILN_CALL* kinds)(uint32_t world, KilnBodiesKind* out, uint32_t capacity, uint32_t* out_count);
    /* JSON: [{"mod","what","graph"}], which mods' states and graphs asked. Any thread. */
    KilnResult(KILN_CALL* sources_json)(char* out, size_t capacity, size_t* out_len);

    /* ---- Kiln's own services ---- */
    /* A mod's states or animation graph are served: stores made from now on may grow. `what` in plain words ("12 player states"),
     * empty to take that mod's entry for this graph out again. Any thread. */
    KilnResult(KILN_CALL* want)(KilnStr mod, KilnStr what, const uint8_t graph[16]);
    /* What the limits registry asks for in this process; 0 is "nothing". Before the first world. */
    KilnResult(KILN_CALL* ask)(uint64_t bytes, uint32_t places);
} KilnBodiesApi;

#ifdef __cplusplus
}
static_assert(sizeof(KilnBodiesStore) == 72 && offsetof(KilnBodiesStore, game_bytes) == 24 && offsetof(KilnBodiesStore, spare_bytes) == 64,
              "KilnBodiesStore layout");
static_assert(sizeof(KilnBodiesKind) == 40 && offsetof(KilnBodiesKind, graph) == 24, "KilnBodiesKind layout");
static_assert(offsetof(KilnBodiesApi, state) == 8 && offsetof(KilnBodiesApi, ask) == 56 && sizeof(KilnBodiesApi) == 64,
              "KilnBodiesApi v1 layout (x64)");
#else
_Static_assert(sizeof(KilnBodiesStore) == 72 && sizeof(KilnBodiesKind) == 40 && sizeof(KilnBodiesApi) == 64, "kiln.bodies v1 layout (x64)");
#endif
#endif /* KILN_BODIES_H */

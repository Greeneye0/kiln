/* SPDX-License-Identifier: MIT
 * kiln.client.build_cursor v1 (since 0.2.0-dev.32.16): a session-scoped target for the game's own building cursor. While
 * a mod's session has a target, the game's building input (the hammer's shapes, a held prop, any placeable item) uses
 * that world position and surface normal instead of what its cursor query found under the crosshair, so a piece can be
 * placed in the air at a distance the mod chooses. The game client builds its ghost, its own checks and the cursor it
 * sends from that target exactly as it does from a real hit; the server judges the placement as always (reach, zone,
 * fog, occupied area, materials, permission). Nothing new is trusted: a target beyond what the server allows is refused
 * there, as a player's own cursor would be.
 * docs/kiln/services/client-build-cursor.md; the game side: docs/re/client.md, "The building cursor's query".
 *
 *  - One session for the whole client. begin answers KILN_BUILD_CURSOR_ERR_BUSY while one is active.
 *  - A session belongs to the live client world (KilnClientState.client_session) it began in. It ends, with the reason
 *    status gives: end() (the mod's reason: CLOSED, GAME_MENU, DEATH), the client world's STOPPING or another world
 *    (WORLD), its owner's revocation (UNLOADED), or a faulting write (FAULT). Nothing of it is applied after that.
 *  - set gives the target (KILN_BUILD_CURSOR_TARGET_SET) or takes it away (flags 0, or a NULL target): without a target
 *    the game's own hit is used, the session stays.
 *  - The target is written over the game's cursor query result by a kiln.hooks mid link that goes in at the first begin
 *    of the process (a game without a mod that uses it never has the hook). An install refused because some thread
 *    could not be checked answers that begin KILN_ERR_UNAVAILABLE and lets a later begin try again, three attempts in
 *    all; any other failure is final for the process (the row turns faulted).
 *  - The capability row client.build_cursor says whether it works here: the game client, kiln.client.build_cursor
 *    started, the sigdb feature client.build_cursor_query resolved on this build, not safe idle, the hook not failed.
 *    Off: begin and set answer KILN_ERR_UNAVAILABLE.
 * Threads: any thread for every member; none waits for the game. The link runs where the game runs its cursor program
 * (the client step) and only copies.
 */
#ifndef KILN_CLIENT_BUILD_CURSOR_H
#define KILN_CLIENT_BUILD_CURSOR_H
#include "../kiln_api.h"
#ifdef __cplusplus
extern "C" {
#endif

#define KILN_CLIENT_BUILD_CURSOR_SERVICE "kiln.client.build_cursor"
#define KILN_CLIENT_BUILD_CURSOR_VERSION 1u

#define KILN_BUILD_CURSOR_ERR_BUSY 200  /* begin: a session (of any owner) is active */
#define KILN_BUILD_CURSOR_ERR_STALE 201 /* begin: no client world is live; set/end/status: not the caller's active session */

/* KilnBuildCursorTarget.flags */
enum {
    KILN_BUILD_CURSOR_TARGET_SET = 1u << 0, /* position and normal are the target; without it the game's own hit is used */
    /* Since 0.2.0-dev.32.38, with SET only. Supply the hovered voxel material in reserved (0..255, 0 = none).
     * Without MATERIAL, a valid game hit at the exact target keeps its material. For other targets, since 0.2.0-dev.33
     * Kiln reads the terrain material (1..127) from the live client voxel world (older hosts report 0), falling back
     * to 0 when no terrain lies within 0.375 m along -normal (air, the top of a tall prop), the first matter there is
     * a building block, the tile is not loaded, or the voxel grid is unavailable. */
    KILN_BUILD_CURSOR_TARGET_MATERIAL = 1u << 1,
};

/* KilnBuildCursorStatus.state */
enum {
    KILN_BUILD_CURSOR_STATE_UNKNOWN = 0, /* not a session of this owner (or never begun) */
    KILN_BUILD_CURSOR_STATE_ACTIVE = 1,
    KILN_BUILD_CURSOR_STATE_ENDED = 2,   /* end_reason says why */
};

/* Why a session ended (KilnBuildCursorStatus.end_reason; end()'s reason takes CLOSED, GAME_MENU or DEATH). */
enum {
    KILN_BUILD_CURSOR_END_NONE = 0,
    KILN_BUILD_CURSOR_END_CLOSED = 1,    /* the mod ended it */
    KILN_BUILD_CURSOR_END_GAME_MENU = 2, /* the mod's layer ended it: a game screen opened over play */
    KILN_BUILD_CURSOR_END_DEATH = 3,     /* the mod's layer ended it: the local player died */
    KILN_BUILD_CURSOR_END_WORLD = 4,     /* the client world it began in stopped, or another one is live */
    KILN_BUILD_CURSOR_END_UNLOADED = 5,  /* its owner was revoked (the mod unloaded) */
    KILN_BUILD_CURSOR_END_FAULT = 6,     /* writing the target into the game's result faulted */
};

typedef struct KilnBuildCursorTarget {
    uint32_t size;        /* set by the caller: sizeof(KilnBuildCursorTarget) */
    uint32_t flags;       /* KILN_BUILD_CURSOR_TARGET_* */
    double position[3];   /* world metres (x, y up, z); each strictly inside +-2^31 (the game's 32.32 fixed point) */
    float normal[3];      /* the surface normal the placement stands on, unit length within 1e-2 (Kiln writes it normalised) */
    uint32_t reserved;    /* hovered material with KILN_BUILD_CURSOR_TARGET_MATERIAL, otherwise 0 */
} KilnBuildCursorTarget;

typedef struct KilnBuildCursorStatus {
    uint32_t size;           /* set by the caller: sizeof(KilnBuildCursorStatus) */
    uint32_t state;          /* KILN_BUILD_CURSOR_STATE_* */
    uint32_t end_reason;     /* KILN_BUILD_CURSOR_END_* (NONE while active) */
    uint32_t client_session; /* the client world session it belongs to */
    uint32_t has_target;     /* 1: a target is set */
    uint32_t reserved;
    uint64_t applied;        /* the game's cursor steps that took the target */
} KilnBuildCursorStatus;

typedef struct KilnClientBuildCursorApi {
    KilnServiceHeader header; /* { sizeof(KilnClientBuildCursorApi), KILN_CLIENT_BUILD_CURSOR_VERSION } */
    /* Begins the client's session for `owner` in the live client world: *out_session (never 0). KILN_ERR_INVALID_ARGUMENT
     * (owner 0, out NULL), KILN_ERR_REVOKED, KILN_ERR_UNAVAILABLE (the row is off, or the first install was refused:
     * try again later), KILN_BUILD_CURSOR_ERR_STALE (no client world is live), KILN_BUILD_CURSOR_ERR_BUSY. */
    KilnResult(KILN_CALL* begin)(KilnOwner owner, uint64_t* out_session);
    /* Sets or clears the target of the caller's active session. KILN_ERR_INVALID_ARGUMENT (owner 0, a short record,
     * an unknown flag, invalid material or reserved bits, a position not finite or outside the fixed-point range, a normal
     * not unit length), KILN_ERR_REVOKED, KILN_ERR_UNAVAILABLE, KILN_BUILD_CURSOR_ERR_STALE (wrong owner, session or world).
     * Older v1 implementations refuse MATERIAL with KILN_ERR_INVALID_ARGUMENT and leave the previous target unchanged. */
    KilnResult(KILN_CALL* set)(KilnOwner owner, uint64_t session, const KilnBuildCursorTarget* target);
    /* Ends the caller's active session with `reason` (CLOSED, GAME_MENU or DEATH; another value is CLOSED).
     * KILN_ERR_INVALID_ARGUMENT (owner 0), KILN_BUILD_CURSOR_ERR_STALE (not the caller's active session). */
    KilnResult(KILN_CALL* end)(KilnOwner owner, uint64_t session, uint32_t reason);
    /* The caller's session, active or ended (the newest ended one is kept): a copy. KILN_ERR_INVALID_ARGUMENT (owner 0,
     * out NULL or short). Another owner's or an older session answers state UNKNOWN. */
    KilnResult(KILN_CALL* status)(KilnOwner owner, uint64_t session, KilnBuildCursorStatus* out);
} KilnClientBuildCursorApi;

#ifdef __cplusplus
}
#endif
#ifdef __cplusplus
static_assert(sizeof(KilnBuildCursorTarget) == 48, "KilnBuildCursorTarget is 48 bytes");
static_assert(offsetof(KilnBuildCursorTarget, position) == 8 && offsetof(KilnBuildCursorTarget, normal) == 32,
              "KilnBuildCursorTarget layout");
static_assert(sizeof(KilnBuildCursorStatus) == 32, "KilnBuildCursorStatus is 32 bytes");
static_assert(sizeof(KilnClientBuildCursorApi) == 40, "KilnClientBuildCursorApi is 40 bytes");
#else
_Static_assert(sizeof(KilnBuildCursorTarget) == 48, "KilnBuildCursorTarget is 48 bytes");
_Static_assert(offsetof(KilnBuildCursorTarget, position) == 8 && offsetof(KilnBuildCursorTarget, normal) == 32,
               "KilnBuildCursorTarget layout");
_Static_assert(sizeof(KilnBuildCursorStatus) == 32, "KilnBuildCursorStatus is 32 bytes");
_Static_assert(sizeof(KilnClientBuildCursorApi) == 40, "KilnClientBuildCursorApi is 40 bytes");
#endif
#endif

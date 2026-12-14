/* SPDX-License-Identifier: MIT
 * kiln.gameplay.grapple v1 (0.2.0-dev.33.3; registered by kiln-gameplay): a say in the Grounding Hook's pull-target eligibility.
 * docs/kiln/services/blast-and-grapple.md ("Grapple eligibility"; the game side: "Grapple selector evidence").
 *
 * The game picks the hook target of each player once per step in its program player_update_hookshot_targeting: on the
 * authority (a dedicated server, a host's server world) for every player, and on a game client for its own player (the
 * prediction that shows the prompt; on a host both worlds run it). For every candidate anchor it asks one predicate,
 * which answers for a pull-target anchor (the game's PullTarget kind) by the player's skills: one skill for a flying
 * enemy, another otherwise. Only then do range, line of sight, the discovery memory and the offer write run.
 *
 *  - Kiln's link sits on that predicate's call (sigdb feature gameplay.grapple_pull_check, sigdb/symbols/server.d/
 *    grapple.json; one file for both exes). It goes in at the first decider a process sets (a process with no decider
 *    never has it). An install refused because some thread could not be checked answers KILN_ERR_UNAVAILABLE and lets a
 *    later set try again; any other failure is final for the process (status says why).
 *  - For a pull-target candidate only, with a decider set, the link asks the game's predicate itself (Original), then
 *    every decider in the order they were set; the last ACCEPT or REJECT wins, ORIGINAL keeps the answer before it. It
 *    then gives the game's predicate a type that answers that: ACCEPT = the type the predicate always accepts, REJECT =
 *    a type it always refuses. Nothing else changes: range, line of sight, the prompt, the pull, swing, input and
 *    stamina rules all still run on the original route. Every other anchor kind is never asked about.
 *  - This native table handles local callbacks only. Kiln.Gameplay registers one composite decider and checks
 *    peer readiness before dispatching managed subscriptions. A native decider must supply its own matching.
 *  - The record is call-local (the decider's thread's stack); the decider must not read the world (it runs inside the
 *    game's program on a worker thread) and must not keep the pointer.
 *  - A decider that faults is removed (logged); the whole candidate keeps the game's answer.
 * Threads: set_decider, clear and status on any thread. A decider runs on the game's worker thread of the program, any
 * number of them at once.
 */
#ifndef KILN_GRAPPLE_H
#define KILN_GRAPPLE_H

#include "../kiln_api.h"

#ifdef __cplusplus
extern "C" {
#endif

#define KILN_GAMEPLAY_GRAPPLE_SERVICE "kiln.gameplay.grapple"
#define KILN_GAMEPLAY_GRAPPLE_VERSION 1u
#define KILN_GAMEPLAY_GRAPPLE_ERR_BUSY 200     /* clear: removed, but a call was still inside it after the bounded wait */

/* A decider's answer. */
#define KILN_GRAPPLE_ORIGINAL 0u /* no say: the answer before this decider stays */
#define KILN_GRAPPLE_ACCEPT 1u   /* the candidate may be pulled (the game's other checks still run) */
#define KILN_GRAPPLE_REJECT 2u   /* the candidate may not be pulled */

#define KILN_GRAPPLE_ABORT 3u    /* a composite decider caught a fault: stop asking and keep the game's answer */

/* KilnGameplayGrappleStatus.state */
#define KILN_GRAPPLE_STATE_UNBOUND 0u   /* the sigdb feature does not resolve on this build, or kiln.hooks lacks checked mid installation */
#define KILN_GRAPPLE_STATE_READY 1u     /* resolved; the link goes in at the first decider */
#define KILN_GRAPPLE_STATE_INSTALLED 2u /* the link is in */
#define KILN_GRAPPLE_STATE_FAILED 3u    /* the install failed for this process */

typedef struct KilnGrappleCandidate {
    uint32_t size;          /* sizeof(KilnGrappleCandidate) */
    KilnEntity player;      /* the player the game picks a target for (unknown ids skip dispatch) */
    KilnEntity target;      /* the candidate's root actor; the anchor itself when it has none. A server-sent entity has
                             * the server's id in a client world too. */
    KilnEntity anchor;      /* the anchor entity the game found (a client's own anchor entity may be client-local) */
    uint8_t original;       /* 1: the game's own predicate accepts it (its skill rule) */
    uint8_t flying_enemy;   /* 1: the root is an enemy with the game's Flying behaviour (the fact the game's rule uses) */
    uint8_t reserved0, reserved1;
} KilnGrappleCandidate;

/* Returns KILN_GRAPPLE_ORIGINAL, _ACCEPT, _REJECT or _ABORT (anything else counts as ORIGINAL). */
typedef uint32_t(KILN_CALL* KilnGrappleDecideFn)(const KilnGrappleCandidate* candidate, void* user);

typedef struct KilnGameplayGrappleStatus {
    uint32_t size;      /* set by the caller: sizeof(KilnGameplayGrappleStatus) */
    uint32_t state;     /* KILN_GRAPPLE_STATE_* */
    uint32_t deciders;  /* deciders set now */
    uint32_t reserved;
    uint64_t asked;     /* pull-target candidates the deciders were asked about since boot */
    uint64_t accepted;  /* of those, accepted by a decider against the game's answer */
    uint64_t rejected;  /* of those, rejected by a decider against the game's answer */
    uint64_t faults;    /* deciders removed for a fault */
    char reason[256];   /* why the state is what it is (UTF-8, NUL-terminated) */
} KilnGameplayGrappleStatus;

typedef struct KilnGameplayGrappleApi {
    KilnServiceHeader header; /* { sizeof(KilnGameplayGrappleApi), KILN_GAMEPLAY_GRAPPLE_VERSION } */
    /* Adds `fn` (owner-scoped; asked after every decider set before it). Installs the link at the first one.
     * KILN_ERR_INVALID_ARGUMENT (owner 0, fn NULL), KILN_ERR_REVOKED, KILN_ERR_UNAVAILABLE (unbound or failed, or the
     * first install was refused: try again later).
     * *out (may be NULL) is the handle for clear. */
    KilnResult(KILN_CALL* set_decider)(KilnOwner owner, KilnGrappleDecideFn fn, void* user, KilnHandle* out);
    /* Removes a decider. Waits a bounded time (a few milliseconds) for calls inside it to return; returns
     * KILN_GAMEPLAY_GRAPPLE_ERR_BUSY when one still is (it is removed: no new call reaches it). KILN_ERR_NOT_FOUND (no such handle). */
    KilnResult(KILN_CALL* clear)(KilnHandle handle);
    /* A copy of the state and counters. KILN_ERR_INVALID_ARGUMENT (out NULL or short). */
    KilnResult(KILN_CALL* status)(KilnGameplayGrappleStatus* out);
} KilnGameplayGrappleApi;

#ifdef __cplusplus
}
static_assert(sizeof(KilnGrappleCandidate) == 20, "KilnGrappleCandidate is 20 bytes");
static_assert(sizeof(KilnGameplayGrappleStatus) == 304, "KilnGameplayGrappleStatus is 304 bytes");
static_assert(sizeof(KilnGameplayGrappleApi) == 32, "KilnGameplayGrappleApi is 32 bytes");
#else
_Static_assert(sizeof(KilnGrappleCandidate) == 20, "KilnGrappleCandidate is 20 bytes");
_Static_assert(sizeof(KilnGameplayGrappleStatus) == 304, "KilnGameplayGrappleStatus is 304 bytes");
_Static_assert(sizeof(KilnGameplayGrappleApi) == 32, "KilnGameplayGrappleApi is 32 bytes");
#endif

#endif

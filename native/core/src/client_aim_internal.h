/* SPDX-License-Identifier: MIT
 * Kiln-internal (NOT core/abi, NOT kiln-abi, NOT the SDK): checked with the build stamp, never an ABI promise.
 *
 * kiln.internal.client.aim v1: the local player's input camera (keen::ecs::ClientPlayerInput.data.camera, the game's own
 * aim: what the client's input message sends the server and the prediction world copies) carried at kiln.client's one
 * local input observation (client_input.h). kiln.camera's AimToo (docs/kiln/services/camera.md) is its one user.
 *  - Resolved only through the services' KilnApi (the core's kiln.internal. name rule, api.cpp); nobody publishes the name.
 *  - ready(why): 1 when this build has the observation point, the local player and the input camera's layout (sigdb
 *    client.input_observation, client.game_input_sites, client.local_player, render.camera). Also needs the copy guard.
 *  - bind(why): installs the message guard and observation links once (shared with building, skill and game
 *    input). KILN_OK: bound. KILN_ERR_UNAVAILABLE with *why otherwise, both for a refusal a later call may retry
 *    (threads that could not be checked) and for a final failure; any thread.
 *  - publish(pose): offer the selected local player's input a pose (position and rotation only:
 *    distance, fovY, aspect, near and far stay the game's). Replaces any pending pose. Eligible: the visit's session is
 *    pose->session and the visit is before pose->valid_until_ns (the process's steady clock). KILN_ERR_UNAVAILABLE before
 *    bind() succeeded; KILN_ERR_INVALID_ARGUMENT for a pose without size, session or generation or with a rotation that
 *    is not finite or has no length. Any thread; never waits for the input writer (the writer's side only tries the lock).
 *  - clear(generation): ends the pose of that generation (0: any). The next visit gives the record the game's own camera
 *    back when, and only when, it still holds exactly Kiln's last bytes (the writer skipped its camera stores); a record
 *    anyone else changed meanwhile is left as found.
 *  - stats(out): counters and generations at InputMessageCopy. Only matching bytes there confirm the writer's step.
 * Nothing here judges a mod: who may ask for aim is kiln.camera's (its lease, consent and capability rows).
 */
#pragma once
#include <cstddef>
#include <cstdint>

#include "kiln_api.h"

#define KILN_CLIENT_AIM_INTERNAL_SERVICE "kiln.internal.client.aim"
#define KILN_CLIENT_AIM_INTERNAL_VERSION 1u

extern "C" {

typedef struct KilnClientAimPose {
    uint32_t size;           /* sizeof(KilnClientAimPose) */
    uint32_t session;        /* the client session the pose was shown in; a visit of another session never carries it */
    uint64_t generation;     /* the publisher's tag (kiln.camera: its plan's generation), nonzero; clear() names it */
    int64_t position[3];     /* keen WorldPosition: 32.32 fixed point, as the input camera stores it */
    float rotation[4];       /* quaternion x y z w */
    int64_t valid_until_ns;  /* steady clock (QueryPerformanceCounter): no visit at or after this carries it */
} KilnClientAimPose;

typedef struct KilnClientAimStats {
    uint32_t size;       /* sizeof(KilnClientAimStats), set by the caller */
    uint32_t reserved;
    uint64_t visits;     /* the selected player's visits while a pose was pending or Kiln's bytes were in a record */
    uint64_t written;    /* inputs that carried a published pose */
    uint64_t restored;   /* records given the game's own camera back (they still held exactly Kiln's bytes) */
    uint64_t left;       /* records whose camera was no longer Kiln's at the restore: left as found */
    uint64_t stale;      /* pending poses dropped unwritten: past valid_until_ns or of another session */
    uint64_t faults;     /* guarded reads, writes or restores that faulted */
    uint64_t skipped;    /* visits that found the mailbox busy (a publish in progress) */
    uint64_t last_generation; /* the generation the newest written input carried, 0 = none yet */
    uint64_t confirmed_generation; /* matching bytes at InputMessageCopy for that writer step */
    uint64_t failed_generation;    /* a guarded copy fault or a competing write before the message */
} KilnClientAimStats;

typedef struct KilnClientAimInternalApi {
    KilnServiceHeader header; /* { sizeof(KilnClientAimInternalApi), KILN_CLIENT_AIM_INTERNAL_VERSION } */
    uint32_t(KILN_CALL* ready)(const char** why);
    KilnResult(KILN_CALL* bind)(const char** why);
    KilnResult(KILN_CALL* publish)(const KilnClientAimPose* pose);
    void(KILN_CALL* clear)(uint64_t generation);
    void(KILN_CALL* stats)(KilnClientAimStats* out);
} KilnClientAimInternalApi;

}  // extern "C"

static_assert(sizeof(KilnClientAimPose) == 64 && offsetof(KilnClientAimPose, position) == 16 &&
                  offsetof(KilnClientAimPose, rotation) == 40 && offsetof(KilnClientAimPose, valid_until_ns) == 56,
              "kiln.internal.client.aim v1 pose (Kiln-internal; checked with the build stamp, not an ABI promise)");
static_assert(sizeof(KilnClientAimInternalApi) == 48 && offsetof(KilnClientAimInternalApi, stats) == 40,
              "kiln.internal.client.aim v1 (Kiln-internal; checked with the build stamp, not an ABI promise)");

namespace kiln::client_aim {
const KilnClientAimInternalApi* internal_table();  // services/client.cpp; resolved by api.cpp's services view only
}  // namespace kiln::client_aim

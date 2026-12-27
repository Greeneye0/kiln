/* SPDX-License-Identifier: MIT
 * kiln.camera v1 (since 0.2.17): camera overrides as leases. docs/kiln/services/camera.md.
 *
 * Three endpoints, each with its own lease domain:
 *  - SERVER_MODE: the server locks a player's stock camera mode for a time. It reaches vanilla clients. Server world.
 *  - LOCAL_VISUAL: a visual camera for the local player of this client (a path, a follow profile, a lens, a
 *    shake). With VISUAL_ONLY the player's input camera and aim are never moved; with AIM_TOO the pose a frame showed
 *    goes on to the local player's input camera as well (camera.local_aim). Client world.
 *  - REMOTE_VISUAL: the same visual request, sent by the server to a player whose client runs Kiln, through the
 *    transport bridge (bind_transport). Server world.
 *
 * A request is accepted (KILN_OK, a lease id at once) and decided later: `done` runs once on the owning world's next
 * Pre or a later one, never inside apply/update/end, and only while the owner lives. One lease wins per endpoint and
 * player; the same owner applying again is refused ALREADY_OWNED (use update), another owner wins only with a higher
 * priority, and then the old lease's ENDED(SUPERSEDED) comes before the new APPLIED. A successful change queues one
 * KilnCameraChange for every subscriber, after that operation's `done`, in operation order.
 *
 * Immediate returns never call `done`: KILN_ERR_INVALID_ARGUMENT (a malformed request, or owner 0 in apply, update or
 * end: a lease belongs to a real owner, one that can retire), KILN_ERR_WRONG_THREAD (not
 * the endpoint's world thread), KILN_ERR_UNAVAILABLE (a part's capability is off), KILN_ERR_NOT_FOUND (the endpoint's
 * world is not running), KILN_ERR_BUFFER_TOO_SMALL (KILN_CAMERA_MAX_PENDING operations wait already: ask again
 * later), KILN_ERR_REVOKED (the owner is gone). A refusal by the game or by the rules above arrives through `done`
 * with ok = 0 and a KILN_CAMERA_REASON_* code.
 *
 * Threads: apply/update/end on the endpoint's world thread (SERVER_MODE and REMOTE_VISUAL: the server tick thread;
 * LOCAL_VISUAL: the client world's thread). `done` and KilnCameraChanged run in that world's Pre, with one exception:
 * when the world stops, what is still open is finished with WORLD_STOPPED on the thread that destroys the world. A
 * callback therefore never touches game memory for a WORLD_STOPPED end or a STALE_WORLD refusal. No callback of this
 * table is ever called from the render thread. Strings in a result or change are borrowed for the callback.
 *
 * No game pointer crosses this table. The table grows only at its end; check header.size before a later slot.
 * Since 1.0 (no version bump): lease_info and leases_of (at 88 and 96) read a live lease back.
 */
#ifndef KILN_CAMERA_H
#define KILN_CAMERA_H
#include "../kiln_api.h"
#ifdef __cplusplus
extern "C" {
#endif

#define KILN_CAMERA_SERVICE "kiln.camera"
#define KILN_CAMERA_VERSION 1u

typedef uint64_t KilnCameraLease; /* 0 = none. Never reused in a process */

/* KilnCameraRequest.endpoint */
enum { KILN_CAMERA_SERVER_MODE = 1, KILN_CAMERA_LOCAL_VISUAL = 2, KILN_CAMERA_REMOTE_VISUAL = 3 };
/* KilnCameraRequest.parts. MODE stands alone; PATH and PROFILE exclude each other; LENS and SHAKE combine freely. */
enum { KILN_CAMERA_MODE = 1, KILN_CAMERA_PATH = 2, KILN_CAMERA_PROFILE = 4, KILN_CAMERA_SHAKE = 8, KILN_CAMERA_LENS = 16, KILN_CAMERA_CLIP = 32,
       KILN_CAMERA_CUT_ABOVE = 64, KILN_CAMERA_DETAIL_CENTRE = 128, KILN_CAMERA_DETAIL_RADIUS = 256,
       KILN_CAMERA_CUT_SLOPE = 512 };
/* KilnCameraRequest.input_policy. MODE needs STOCK_MODE (AIM_TOO there is refused KILN_CAMERA_REASON_INPUT_POLICY: the
 * stock mode moves the game's own aim already). A visual request takes VISUAL_ONLY (the input camera stays the game's)
 * or AIM_TOO (since 1.0: the position and rotation a confirmed frame showed become the local player's input camera,
 * requiring KILN_CAMERA_CAP_LOCAL_AIM on the player's client; without what only sways the picture: a tilt's lean, a
 * profile's tremble and a kick's push). For a pose, APPLIED and UPDATED also require matching
 * bytes in the local input at that step's InputMessageCopy. A lens alone needs only frame confirmation. Neither
 * confirms transmission, server acceptance, prediction or a hit. */
enum { KILN_CAMERA_VISUAL_ONLY = 0, KILN_CAMERA_STOCK_MODE = 1, KILN_CAMERA_AIM_TOO = 2 };
/* KilnCameraRequest.lens_source */
enum { KILN_CAMERA_LENS_NONE = 0, KILN_CAMERA_LENS_CONSTANT = 1, KILN_CAMERA_LENS_KEYS = 2 };
/* KilnCameraProfile.rotation_mode */
enum { KILN_CAMERA_FREE_ORBIT = 0, KILN_CAMERA_FOLLOW_HEADING = 1, KILN_CAMERA_FIXED_WORLD = 2 };
/* KilnCameraProfile.collision_policy. NONE: the camera goes where the profile puts it, through rock too. CLOSER (since
 * 0.2.0-dev.33.28): it never stands in terrain or a building; where it is tight it comes closer to the point it turns
 * around (KilnCameraRequest.closer). A client without KILN_CAMERA_CAP_LOCAL_CLOSER shows the profile as with NONE. */
enum { KILN_CAMERA_COLLISION_NONE = 0, KILN_CAMERA_COLLISION_CLOSER = 1 };
/* KilnCameraRequest.transition_override (MODE) */
enum { KILN_CAMERA_TRANSITION_NONE = 0, KILN_CAMERA_TRANSITION_BLINK = 1, KILN_CAMERA_TRANSITION_LERP = 2 };
/* update(): timing */
enum { KILN_CAMERA_PRESERVE_TIMELINE = 0, KILN_CAMERA_RESTART_TIMELINE = 1 };
/* KilnCameraChange.kind */
enum { KILN_CAMERA_APPLIED = 1, KILN_CAMERA_UPDATED = 2, KILN_CAMERA_ENDED = 3 };
/* KilnCameraChange.end_reason */
enum {
    KILN_CAMERA_END_NONE = 0,
    KILN_CAMERA_END_RELEASED = 1,
    KILN_CAMERA_END_EXPIRED = 2,
    KILN_CAMERA_END_TARGET_LOST = 3,
    KILN_CAMERA_END_PLAYER_LEFT = 4,
    KILN_CAMERA_END_WORLD_STOPPED = 5,
    KILN_CAMERA_END_SUPERSEDED = 6,
    KILN_CAMERA_END_CAPABILITY_LOST = 7,
    KILN_CAMERA_END_OWNER_RETIRED = 8,
    KILN_CAMERA_END_PEER_DISCONNECTED = 9,
    KILN_CAMERA_END_AUTHORITY_TIMEOUT = 10,
    KILN_CAMERA_END_SAFETY_REJECTED = 11,
    KILN_CAMERA_END_TRANSPORT_TIMEOUT = 12,
    KILN_CAMERA_END_CANCELLED_BEFORE_APPLY = 13
};
/* KilnCameraResult.reason_code, KilnCameraChange.reason_code, get_visual's out_reason. Stable: decide by the code,
 * never by the text. */
enum {
    KILN_CAMERA_REASON_NONE = 0,
    KILN_CAMERA_REASON_BUSY = 1,
    KILN_CAMERA_REASON_ALREADY_OWNED = 2,
    KILN_CAMERA_REASON_UNKNOWN_LEASE = 3,
    KILN_CAMERA_REASON_FOREIGN_OWNER = 4,
    KILN_CAMERA_REASON_WRONG_ENDPOINT = 5,
    KILN_CAMERA_REASON_INPUT_POLICY = 6,
    KILN_CAMERA_REASON_REQUIRES_KILN_CLIENT = 7,
    KILN_CAMERA_REASON_PEER_UNAVAILABLE = 8,
    KILN_CAMERA_REASON_NEGOTIATION = 9,
    KILN_CAMERA_REASON_TARGET_UNAVAILABLE = 10,
    KILN_CAMERA_REASON_NO_CAMERA_FRAME = 11,
    KILN_CAMERA_REASON_STALE_WORLD = 12,
    KILN_CAMERA_REASON_EXPIRED_UPDATE = 13,
    KILN_CAMERA_REASON_COLLISION = 14,
    KILN_CAMERA_REASON_TRANSPORT_TIMEOUT = 15,
    KILN_CAMERA_REASON_MALFORMED_REMOTE = 16,
    KILN_CAMERA_REASON_RESOURCE_BUSY = 17,
    KILN_CAMERA_REASON_FRAME_FAULT = 18,
    KILN_CAMERA_REASON_SNAPSHOT_BUSY = 19,
    KILN_CAMERA_REASON_SNAPSHOT_STALE = 20,
    KILN_CAMERA_REASON_BOUNDS = 21,
    KILN_CAMERA_REASON_RATE_LIMIT = 22,
    KILN_CAMERA_REASON_LEASE_KIND = 23,
    KILN_CAMERA_REASON_CANCELLED = 24,
    KILN_CAMERA_REASON_CLIENT_CAPABILITY = 25,
    KILN_CAMERA_REASON_INSUFFICIENT_LIFETIME = 26,
    KILN_CAMERA_REASON_BODY_TOO_LARGE = 27
};
/* KilnCameraResult.commit_scope: what an ok result proves. SERVER_STATE: the server's state holds the value (a
 * vanilla client sends no acknowledgement). CLIENT_FRAME: a frame of that client was drawn with it. */
enum { KILN_CAMERA_COMMIT_NONE = 0, KILN_CAMERA_COMMIT_SERVER_STATE = 1, KILN_CAMERA_COMMIT_CLIENT_FRAME = 2 };
/* KilnCameraResult.flags. MAY_HAVE_APPLIED: not confirmed, but a frame may have shown it (end the lease).
 * ALREADY_ENDED: end() of a lease of yours that had ended; no second ENDED follows. */
enum { KILN_CAMERA_MAY_HAVE_APPLIED = 1, KILN_CAMERA_ALREADY_ENDED = 2 };

/* capabilities(): one bit per row camera.<name> (docs/kiln/services/caps.md). */
#define KILN_CAMERA_CAP_SERVER_MODE       (UINT64_C(1) << 0)
#define KILN_CAMERA_CAP_LOCAL_POSE        (UINT64_C(1) << 1)
#define KILN_CAMERA_CAP_LOCAL_FOV         (UINT64_C(1) << 2)
#define KILN_CAMERA_CAP_LOCAL_PROFILE     (UINT64_C(1) << 3)
#define KILN_CAMERA_CAP_LOCAL_SHAKE       (UINT64_C(1) << 4)
#define KILN_CAMERA_CAP_RENDERED_SNAPSHOT (UINT64_C(1) << 5)
#define KILN_CAMERA_CAP_REMOTE            (UINT64_C(1) << 6)
#define KILN_CAMERA_CAP_RESOURCE_PROFILE  (UINT64_C(1) << 7) /* reserved: never set by v1 */
#define KILN_CAMERA_CAP_LOCAL_AIM         (UINT64_C(1) << 8) /* AIM_TOO: the shown pose to the input camera (since 1.0) */
#define KILN_CAMERA_CAP_LOCAL_CLOSER      (UINT64_C(1) << 9) /* COLLISION_CLOSER (since 0.2.0-dev.33.28) */
#define KILN_CAMERA_CAP_LOCAL_MOTION      (UINT64_C(1) << 10) /* KilnCameraRequest.motion (since 0.2.0-dev.33.28) */
#define KILN_CAMERA_CAP_LOCAL_KICK        (UINT64_C(1) << 11) /* kick() (since 0.2.0-dev.33.28) */
#define KILN_CAMERA_CAP_LOCAL_CUT        (UINT64_C(1) << 13) /* local horizontal cut (since 1.0) */
#define KILN_CAMERA_CAP_LOCAL_DETAIL     (UINT64_C(1) << 14) /* brick and terrain focus together (since 1.0) */
#define KILN_CAMERA_CAP_LOCAL_TILT        (UINT64_C(1) << 12) /* KilnCameraRequest.tilt and the rows' tremble (since 0.2.0-dev.33.28) */

#define KILN_CAMERA_MAX_KEYS 256u
#define KILN_CAMERA_MAX_DURATION_MS 120000u
#define KILN_CAMERA_MAX_PENDING 64u
#define KILN_CAMERA_MAX_KICKS 16u /* that run at the same time on one player's camera */

/* Position in world metres, rotation as a unit quaternion (x, y, z, w); +Z is forward, +Y up. */
typedef struct KilnCameraPose {
    double position[3];
    float rotation[4];
} KilnCameraPose;

typedef struct KilnCameraKey {
    uint32_t at_ms, reserved;
    KilnCameraPose pose;
    float fov_y_degrees; /* LENS_KEYS only; otherwise exactly 0 */
    uint32_t reserved2;
} KilnCameraKey;

typedef struct KilnCameraProfile {
    uint32_t size, follow_entity, rotation_mode, collision_policy;
    /* follow_entity 0: the local player. distance: metres from the pivot, absolute (not added to the game's own
     * distance, not scaled with the target). offset_local: metres in the target's axes; offset_world_y: metres up. */
    float distance, offset_local[3], offset_world_y, rotation[4];
    /* rotation. FREE_ORBIT: identity (the view keeps the game's orbit). FOLLOW_HEADING: an offset on the target's
     * upright heading (yaw only). FIXED_WORLD: the world orientation. */
} KilnCameraProfile;

typedef struct KilnCameraShake {
    float amplitude_metres, frequency_hz;
    uint32_t falloff_ms, seed; /* translation only, in the camera's axes; fades over the last falloff_ms */
} KilnCameraShake;

/* COLLISION_CLOSER: a ball of ball_metres goes from the point the camera turns around toward its place, and the camera
 * stops where it touches. in_ms: how long coming closer takes (a camera that would stand in rock is out of it in the same
 * frame); out_ms: how long going back takes, softly. least_metres: not nearer than this, unless the place there is in rock
 * too. Finite, 0 or more. */
typedef struct KilnCameraCloser {
    float ball_metres, least_metres;
    uint32_t in_ms, out_ms;
} KilnCameraCloser;
/* what a request that says nothing gets */
#define KILN_CAMERA_CLOSER_BALL_METRES 0.3f
#define KILN_CAMERA_CLOSER_LEAST_METRES 1.5f
#define KILN_CAMERA_CLOSER_IN_MS 50u
#define KILN_CAMERA_CLOSER_OUT_MS 600u

/* PROFILE: what the camera makes of its target's own movement, all of it worked out on the player's client in every frame.
 * All zero: nothing. The speed is the target's in all three directions, as this client sees it move (metres a second).
 *   speed_rows: how much distance (metres) and field of view (degrees) is added at a speed; straight lines between the rows,
 *     the first row's values below it and the last one's above. Speeds rise strictly from 0 or more. The distance never goes
 *     below 0 and the lens stays inside 1 to 179 degrees. Added degrees need KILN_CAMERA_CAP_LOCAL_FOV.
 *   speed_rows' tremble_metres: how far the camera trembles at that speed, in its own axes (never further), tremble_hz times a
 *     second. Needs KILN_CAMERA_CAP_LOCAL_TILT.
 *   lead: the point the camera turns around moves by the target's velocity times lead_seconds, at most lead_most_metres. The
 *     direction of the view does not change.
 * *_ease_ms: after about that long a change has arrived (95 % of it), softly at both ends. Finite numbers; the most, the
 * tremble and the ease 0 or more. */
#define KILN_CAMERA_MAX_SPEED_ROWS 16u
typedef struct KilnCameraSpeedRow {
    float speed, metres, degrees, tremble_metres;
} KilnCameraSpeedRow;
typedef struct KilnCameraMotion {
    uint32_t speed_row_count, speed_ease_ms; /* 0 to KILN_CAMERA_MAX_SPEED_ROWS rows */
    float lead_seconds, lead_most_metres;
    uint32_t lead_ease_ms;
    float tremble_hz; /* 0 or more */
    KilnCameraSpeedRow speed_rows[16];
} KilnCameraMotion;

/* PROFILE: the picture leans into its target's turns: degrees_per_turn_rate degrees for each degree a second its heading
 * turns (seen from above), at most most_degrees. Only the heading counts, never the target's own lean, roll or loop. Seen from
 * the side it leans less, from the front the other way round: always to the inside of the turn. The direction of the view does
 * not change. All zero: nothing. Needs KILN_CAMERA_CAP_LOCAL_TILT. */
typedef struct KilnCameraTilt {
    float degrees_per_turn_rate, most_degrees;
    uint32_t ease_ms, reserved; /* 0 */
} KilnCameraTilt;

/* kick(): a push that is over by itself, added to the view in the camera's own axes (+X, +Y up, +Z forward): metres after
 * rise_ms, back at 0 fall_ms later, softly at both ends. */
typedef struct KilnCameraKick {
    uint32_t size; /* sizeof(KilnCameraKick) */
    float metres[3];
    uint32_t rise_ms, fall_ms; /* together 1 to KILN_CAMERA_MAX_DURATION_MS */
} KilnCameraKick;

/* Grows at its end only: `size` is what the caller knows, at least KILN_CAMERA_REQUEST_V1_BYTES. */
#define KILN_CAMERA_REQUEST_V1_BYTES 128u
typedef struct KilnCameraRequest {
    uint32_t size, parts, endpoint, player_entity; /* player 0: LOCAL_VISUAL's local player; else required */
    uint32_t input_policy, duration_ms, blend_in_ms, blend_out_ms; /* duration 1..KILN_CAMERA_MAX_DURATION_MS */
    int32_t priority; /* -1000..1000 */
    uint32_t lens_source;
    float fov_y_degrees; /* LENS_CONSTANT: 1..179; otherwise 0 */
    uint8_t camera_id, transition_override, reserved[2]; /* MODE: stock camera id 0..45, KILN_CAMERA_TRANSITION_* */
    KilnCameraProfile profile;
    KilnCameraShake shake;
    uint32_t key_count;
    const KilnCameraKey* keys; /* PATH: 1..KILN_CAMERA_MAX_KEYS, copied before the call returns; otherwise NULL, 0 */
    /* ---- since 0.2.0-dev.33.28 (a smaller `size`: the KILN_CAMERA_CLOSER_* numbers) ---- */
    KilnCameraCloser closer; /* PROFILE with COLLISION_CLOSER */
    KilnCameraMotion motion; /* PROFILE */
    KilnCameraTilt tilt;     /* PROFILE */
    /* Since 1.0. CLIP requires LOCAL_VISUAL and finite 0 < near_plane < far_plane, metres.
     * Applies for every frame of this lease, independently of the field of view. */
    float near_plane, far_plane;
    /* Since 1.0, LOCAL_VISUAL only. CUT_ABOVE replaces the near plane above this world Y.
     * DETAIL_CENTRE moves both terrain foci. DETAIL_RADIUS requires a centre and positive metres. */
    float cut_above, detail_radius;
    double detail_centre[3];
    /* CUT_SLOPE requires CUT_ABOVE. The cut passes through (cut_point_x, cut_above, cut_point_z)
     * and rises cut_rise_x metres per metre east and cut_rise_z per metre south. Omit for a level cut. */
    double cut_point_x, cut_point_z;
    float cut_rise_x, cut_rise_z;
} KilnCameraRequest;

typedef struct KilnCameraResult {
    uint32_t size, ok, reason_code, commit_scope, flags, endpoint, player_entity, local_generation;
    KilnCameraLease lease;
    uint64_t revision, frame;
    KilnStr reason; /* words for a log; borrowed for the callback */
} KilnCameraResult;

typedef struct KilnCameraChange {
    uint32_t size, kind, endpoint, player_entity, local_generation, end_reason, reason_code, reserved;
    KilnCameraLease lease;
    uint64_t revision, frame;
    KilnStr reason; /* borrowed for the callback */
} KilnCameraChange;

/* The camera a frame was drawn with (get_visual). Values only. Grows at its end only: get_visual fills what `size` covers,
 * at least KILN_CAMERA_VISUAL_V1_BYTES. */
#define KILN_CAMERA_VISUAL_V1_BYTES 96u
typedef struct KilnCameraVisual {
    uint32_t size, valid, local_generation, reserved;
    uint64_t frame, target_sample_step, captured_monotonic_ns;
    KilnCameraPose pose;
    float fov_y_radians, aspect, near_plane, far_plane;
    /* ---- since 0.2.0-dev.33.28 ---- */
    float held_closer_metres; /* COLLISION_CLOSER: how much nearer than its profile asks rock holds the camera; 0: not held */
    float target_speed;       /* PROFILE: how fast its target flies, as the camera sees it (m/s, all three directions) */
    float target_turn_rate;   /* PROFILE: how fast its heading turns, as the camera sees it (degrees a second; positive: toward
                                 its own +X) */
    float tilt_degrees;       /* how far KilnCameraTilt leans the picture (the same sign) */
    float kick_metres[3];     /* what kicks add now, in the camera's axes */
    uint32_t reserved2;
} KilnCameraVisual;

/* KilnCameraLeaseInfo.state (lease_info, since 1.0) */
enum { KILN_CAMERA_LEASE_PENDING = 1, KILN_CAMERA_LEASE_ACTIVE = 2, KILN_CAMERA_LEASE_ENDING = 3 };
/* KilnCameraLeaseInfo.flags (since 1.0) */
enum { KILN_CAMERA_LEASE_UPDATE_PENDING = 1 };

/* One live lease read back (lease_info, since 1.0). Values only: read again for a newer state.
 * state PENDING: accepted, its apply not decided yet (`done` still waits); ACTIVE: applied, in force; ENDING: end() was
 * called and the camera is being let go (a blend out). */
#define KILN_CAMERA_LEASE_INFO_V1_BYTES 496u
#define KILN_CAMERA_LEASE_INFO_CLIP_BYTES 504u
typedef struct KilnCameraLeaseInfo {
    uint32_t size;             /* set to sizeof(KilnCameraLeaseInfo) before the call; left as it is */
    uint32_t state;            /* KILN_CAMERA_LEASE_* */
    uint32_t endpoint;         /* KILN_CAMERA_SERVER_MODE, ... */
    uint32_t player_entity;    /* LOCAL_VISUAL: the local player it was admitted for */
    uint32_t local_generation; /* the epoch of the lease's world */
    uint32_t flags;            /* KILN_CAMERA_LEASE_UPDATE_PENDING: an update of it waits; request and revision are the older ones */
    KilnOwner owner;           /* who holds it (a mod's owner; the bridge's own for a server's visual shown on this client) */
    KilnCameraLease lease;
    uint64_t revision;         /* the revision in force; 0 while PENDING */
    uint32_t elapsed_ms;       /* the lease's clock as this process saw it: from the commit of its first revision, or of its
                                * last RESTART_TIMELINE update; 0 while PENDING */
    uint32_t reserved;         /* 0 */
    KilnCameraRequest request; /* the whole request in force, as the service keeps it (checked, quaternions normalized, what no
                                * part reads zeroed); PENDING: the one asked. request.key_count is the full count; request.keys
                                * points to the caller's `keys` when they were copied, else NULL. */
} KilnCameraLeaseInfo;

typedef void(KILN_CALL* KilnCameraDone)(const KilnCameraResult* result, void* user);
typedef void(KILN_CALL* KilnCameraChanged)(const KilnCameraChange* change, void* user);

/* The transport bridge of REMOTE_VISUAL (framework-private: Kiln.Camera binds it; a mod does not).
 * submit: op 1 apply, 2 update keeping the timeline, 3 update restarting it, 4 end (request NULL). KILN_OK means
 * accepted, not applied: `done` follows on a server Pre, never inside submit. The bridge copies the request before it
 * returns. caps: the part bits the player's client offered; any thread. retire: the author is gone; server tick. */
typedef struct KilnCameraTransport {
    KilnServiceHeader header;
    KilnResult(KILN_CALL* submit)(KilnOwner author, uint32_t op, KilnCameraLease lease, uint64_t revision,
                                  const KilnCameraRequest* request, KilnCameraDone done, void* user);
    KilnResult(KILN_CALL* caps)(KilnEntity player, uint64_t* mask);
    void(KILN_CALL* retire)(KilnOwner author);
    /* ---- since 0.2.0-dev.33.28 ---- */
    /* kick() for a lease this bridge carries: sent and forgotten, no answer follows. *out_reason as kick(). Server tick. */
    KilnResult(KILN_CALL* kick)(KilnOwner author, KilnCameraLease lease, const KilnCameraKick* kick, uint32_t* out_reason);
} KilnCameraTransport;

typedef struct KilnCameraApi {
    KilnServiceHeader header; /* { sizeof(KilnCameraApi), KILN_CAMERA_VERSION } */

    /* Which KILN_CAMERA_CAP_* work for `endpoint` (KILN_CAMERA_SERVER_MODE, ...). A bit says the capability exists,
     * not that a player or a frame is there now. REMOTE_VISUAL with a player: the bits that player's client offered.
     * Any thread. KILN_ERR_INVALID_ARGUMENT: no such endpoint, or mask is NULL. */
    KilnResult(KILN_CALL* capabilities)(uint32_t endpoint, KilnEntity player, uint64_t* mask);

    /* A new lease. See the head of this file for the answer and the threads. */
    KilnResult(KILN_CALL* apply)(KilnOwner owner, const KilnCameraRequest* request, KilnCameraLease* out_lease,
                                 KilnCameraDone done, void* user);

    /* Replaces the lease's whole request (not a merge). The endpoint, the player and the kind (MODE or visual) stay.
     * timing: KILN_CAMERA_PRESERVE_TIMELINE or KILN_CAMERA_RESTART_TIMELINE. A refused update keeps the old revision. */
    KilnResult(KILN_CALL* update)(KilnOwner owner, KilnCameraLease lease, uint32_t timing,
                                  const KilnCameraRequest* request, KilnCameraDone done, void* user);

    /* Ends a lease of `owner`. Works while a capability is off. Work of the lease that still waits is cancelled first
     * (its `done`: KILN_CAMERA_REASON_CANCELLED). `done` and ENDED come when the release has happened. */
    KilnResult(KILN_CALL* end)(KilnOwner owner, KilnCameraLease lease, KilnCameraDone done, void* user);

    /* Every change of every lease. Any thread. unsubscribe stops future calls and does not wait for a running one. */
    KilnResult(KILN_CALL* subscribe)(KilnOwner owner, KilnCameraChanged fn, void* user, KilnHandle* out);
    KilnResult(KILN_CALL* unsubscribe)(KilnHandle handle);

    /* The camera of the newest frame. Any thread; never waits. KILN_OK with out->valid 0 and *out_reason
     * NO_CAMERA_FRAME, SNAPSHOT_BUSY or SNAPSHOT_STALE when there is none to give. KILN_ERR_UNAVAILABLE: the row
     * camera.rendered_snapshot is off. */
    KilnResult(KILN_CALL* get_visual)(KilnCameraVisual* out, uint32_t* out_reason);

    /* Framework-private: one bridge at a time; the table is copied. unbind after the bridge drained its work. */
    KilnResult(KILN_CALL* bind_transport)(KilnOwner bridge_owner, const KilnCameraTransport* table);
    KilnResult(KILN_CALL* unbind_transport)(KilnOwner bridge_owner);
    /* The client ended a remote lease by itself. Checked against the bridge, the lease and its revision. */
    KilnResult(KILN_CALL* transport_ended)(KilnOwner bridge_owner, KilnCameraLease lease, uint64_t revision,
                                           uint32_t end_reason, uint32_t reason_code, KilnStr reason);

    /* ---- since 1.0 (appended; check header.size >= offsetof(KilnCameraApi, leases_of) + sizeof(void*)) ----
     * The reads of apply, update and end: any owner's lease, any thread. Each takes the lease model's lock only and calls
     * nothing (no backend, no callback). A lease whose owner is retiring is not live from the moment it retires, also
     * before its world's next Pre ends it.
     * lease_info: one live lease. Copies up to key_capacity path keys into `keys`. KILN_ERR_NOT_FOUND: no live lease (never
     *   made, refused, ended, its world stopped, or its owner retiring). KILN_ERR_BUFFER_TOO_SMALL: the request has more keys
     *   than key_capacity (out is filled, out->request.keys NULL). KILN_ERR_INVALID_ARGUMENT: out NULL, out->size too small,
     *   or keys NULL with key_capacity > 0.
     * leases_of: the live leases of one camera (endpoint and player; LOCAL_VISUAL ignores the player): the one in force
     *   (ACTIVE or ENDING) first, then the one waiting to replace it (PENDING); at most 2 in this version. *out_count is the
     *   full count; up to capacity are copied. KILN_ERR_INVALID_ARGUMENT: no such endpoint, player 0 for SERVER_MODE or
     *   REMOTE_VISUAL, out_count NULL, or out NULL with capacity > 0. */
    KilnResult(KILN_CALL* lease_info)(KilnCameraLease lease, KilnCameraLeaseInfo* out, KilnCameraKey* keys, uint32_t key_capacity);
    KilnResult(KILN_CALL* leases_of)(uint32_t endpoint, KilnEntity player, KilnCameraLease* out, uint32_t capacity, uint32_t* out_count);

    /* ---- since 0.2.0-dev.33.28 (check header.size >= sizeof(KilnCameraApi)) ---- */
    /* Pushes the view of a visual lease of `owner` once. The lease, its request and its clock stay as they are; kicks add up.
     * Threads as update. KILN_OK with *out_reason 0: it runs (LOCAL_VISUAL) or was sent (REMOTE_VISUAL: nothing says whether a
     * frame showed it). KILN_OK with a reason: nothing happens (UNKNOWN_LEASE, FOREIGN_OWNER, LEASE_KIND for a mode lock, BUSY:
     * KILN_CAMERA_MAX_KICKS run, CLIENT_CAPABILITY: that player's Kiln does not know it, RATE_LIMIT, PEER_UNAVAILABLE).
     * KILN_ERR_INVALID_ARGUMENT: a number that is not finite or beyond the world, or no time. */
    KilnResult(KILN_CALL* kick)(KilnOwner owner, KilnCameraLease lease, const KilnCameraKick* kick, uint32_t* out_reason);
} KilnCameraApi;

#ifdef __cplusplus
}
#endif
#endif /* KILN_CAMERA_H */

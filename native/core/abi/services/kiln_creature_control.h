/* SPDX-License-Identifier: MIT
 * kiln.creature_control v1: the one broker that owns a controlled creature body's movement (since 0.2.0-dev.28).
 * A controlled body is a game creature driven by Kiln instead of its own AI: a pet that follows, a mount, a vehicle, a
 * Kiln.Blocks NPC brain. The game's steering program overwrites a creature's movement input every step while the body
 * has a SteeringAgent, and its AI keeps deciding while it is on; so a feed that writes ActorInput needs both gone first.
 * The broker is the only code that does that for a body: it holds its own AI-off layer (kiln.creatures ai_switch),
 * snapshots the body's SteeringAgent (80 bytes) at a world-job barrier, removes it through its own serial world program,
 * verifies the removal, and only then grants the lease. When the last lease ends it zeroes the input for 3 steps, puts
 * the saved SteeringAgent back with queryId and both velocity vectors zeroed, and releases its AI layer.
 * Clients (pets, mounts, vehicles, Kiln.Blocks brains; managed code through Kiln.CreatureControl) ask for a lease, wait
 * for Active, write input only while can_drive says so, and release.
 *
 * Lease life: acquire_control is admission only (Pending). After the component transition is verified the lease is
 * Active and has a new transition_sequence; can_drive(lease, key, transition_sequence) is the only authority to write,
 * checked right before every write (a cached answer grants nothing). Release revokes at once (can_drive false), then
 * restores, then reports Released. Terminal leases stay queryable for 10 minutes of simulation time.
 *
 * Body key: (world_epoch, body_generation, entity). world_epoch is the core's server-world session number
 * (KilnSessionInfo.sessions[KILN_WORLD_SERVER], zero-extended): a hosting client's own worlds never change it.
 * body_generation is issued by the first bind_body of a body, never 0, never reused. Bodies are non-player entities in
 * the engine's counter range [1024, 0x7fffffff] of the running server world.
 *
 * Threads: bind_body, acquire_control, release_control, notices, body_retired, next_request and release_body run on
 * the server tick thread (Pre or Post; KILN_ERR_WRONG_THREAD otherwise). query_control and can_drive read published
 * snapshots and may be called from any thread, including a world program on a game worker. quarantine and root_policy
 * are native any-thread calls that never touch the game. Nothing runs on a joined client (no server world there).
 *
 * Records are POD, copied on every call (Windows x64, pack 8): body key 24 bytes, request 48, state 248. Every input
 * `size` must be set; reserved fields must be 0. No engine pointer or caller buffer is kept.
 * Contract and evidence: docs/kiln/services/creature-control.md. The table only grows at the end; check header.size. */
#ifndef KILN_CREATURE_CONTROL_H
#define KILN_CREATURE_CONTROL_H
#include "../kiln_api.h"
#ifdef __cplusplus
extern "C" {
#endif

#define KILN_CREATURE_CONTROL_SERVICE "kiln.creature_control"
#define KILN_CREATURE_CONTROL_VERSION 1u

/* KilnControlRequest.role, KilnControlState.requested_role / effective_role. Priority:
 * Quarantine > Ridden > Vehicle > PetCombat > PetFollow = PetStay = EngineGuard (the "base" group: one base lease per
 * body). Input roles (PetFollow, PetStay, Ridden, Vehicle) remove SteeringAgent and keep the broker's AI-off layer;
 * AI-on roles (PetCombat, EngineGuard) keep or restore SteeringAgent and release the broker's layer. Quarantine is the
 * broker's own internal policy and is never requested. */
enum {
    KILN_CONTROL_ROLE_NONE = 0,
    KILN_CONTROL_ROLE_PET_FOLLOW = 1,
    KILN_CONTROL_ROLE_PET_COMBAT = 2,
    KILN_CONTROL_ROLE_RIDDEN = 3,
    KILN_CONTROL_ROLE_QUARANTINE = 4,
    KILN_CONTROL_ROLE_VEHICLE = 5,
    KILN_CONTROL_ROLE_PET_STAY = 6,
    KILN_CONTROL_ROLE_ENGINE_GUARD = 7,
};

/* KilnControlState.lease_state. Pending and Preempted never grant authority; Released and Failed are terminal. */
enum {
    KILN_CONTROL_PENDING = 0,
    KILN_CONTROL_ACTIVE = 1,
    KILN_CONTROL_PREEMPTED = 2,
    KILN_CONTROL_RELEASED = 3,
    KILN_CONTROL_FAILED = 4,
};

/* KilnControlState.result: why the lease is in its state. The reason text says more; it starts with a stable word
 * ("Capacity", "ExternalController", "RequestConflict", "Quiescence", "BodyNotReady", "Replaced", ...). */
enum {
    KILN_CONTROL_RESULT_NONE = 0,
    KILN_CONTROL_RESULT_GRANTED = 1,
    KILN_CONTROL_RESULT_RELEASED = 2,
    KILN_CONTROL_RESULT_PREEMPTED = 3,
    KILN_CONTROL_RESULT_CANCELED = 4,
    KILN_CONTROL_RESULT_BUSY = 5,
    KILN_CONTROL_RESULT_TIMED_OUT = 6,
    KILN_CONTROL_RESULT_BODY_GONE = 7,
    KILN_CONTROL_RESULT_WORLD_ENDED = 8,
    KILN_CONTROL_RESULT_CAPABILITY_OFF = 9,
    KILN_CONTROL_RESULT_OWNER_UNLOADED = 10,
    KILN_CONTROL_RESULT_RESTORE_FAILED = 11,
    KILN_CONTROL_RESULT_RETIRED = 12,
    KILN_CONTROL_RESULT_EXPIRED_HANDLE = 13,
    KILN_CONTROL_RESULT_AI_INHIBITED = 14,
};

/* KilnControlState.changed_mask: what the broker has changed on the body now. */
enum {
    KILN_CONTROL_CHANGED_STEERING = 1u << 0,         /* SteeringAgent removed by the broker */
    KILN_CONTROL_CHANGED_AI_LAYER = 1u << 1,         /* the broker's AI-off layer is held */
    KILN_CONTROL_CHANGED_VEHICLE_BEHAVIOR = 1u << 2, /* DynamicEnemy01BehaviorState removed for a Vehicle (never restored) */
};

/* bind_body baseline_kind */
enum {
    KILN_CONTROL_BASELINE_ENEMY = 0,          /* a game creature with its AI and SteeringAgent (refused without one) */
    KILN_CONTROL_BASELINE_EXPLICIT_NO_AI = 1, /* a body defined without AI (vehicles): an absent SteeringAgent is its baseline */
};

/* quarantine cause. 1-4 latch a semantic down for a guarded pet; 5-9 only revoke and deny for teardown. */
enum {
    KILN_CONTROL_CAUSE_NATIVE_LETHAL = 1,
    KILN_CONTROL_CAUSE_PROTECTION_LOST = 2,
    KILN_CONTROL_CAUSE_CONTROL_FAILURE = 3,
    KILN_CONTROL_CAUSE_BODY_LOST = 4,
    KILN_CONTROL_CAUSE_DISMISS = 5,
    KILN_CONTROL_CAUSE_RELEASE = 6,
    KILN_CONTROL_CAUSE_OWNER_LEFT = 7,
    KILN_CONTROL_CAUSE_PREVIEW_ABORT = 8,
    KILN_CONTROL_CAUSE_WORLD_END = 9,
};

/* Ceilings of v1 (refused before allocation when full). */
#define KILN_CONTROL_MAX_BODIES 256u
#define KILN_CONTROL_MAX_LEASES 1024u      /* nonterminal leases */
#define KILN_CONTROL_MAX_TOMBSTONES 65536u /* retired-root deny entries per world epoch */
#define KILN_CONTROL_REQUEST_QUEUE 1024u
#define KILN_CONTROL_NOTICE_QUEUE 1024u    /* per owner */

typedef struct KilnControlBodyKey {
    uint64_t world_epoch;     /* the server world's session number; 0 = none */
    uint64_t body_generation; /* issued by bind_body; 0 = none */
    KilnEntity entity;
    uint32_t reserved;        /* 0 */
} KilnControlBodyKey;

typedef struct KilnControlRequest {
    uint32_t size;            /* sizeof(KilnControlRequest) */
    uint32_t role;            /* KILN_CONTROL_ROLE_*, not None or Quarantine */
    KilnControlBodyKey body;  /* from bind_body */
    uint64_t request_id;      /* nonzero, from next_request; monotonic per owner. The same id with the same payload
                                 returns the same lease (also a terminal one); with another payload: RequestConflict */
    uint32_t flags;           /* 0 in v1 (bit 0 is for Kiln's own services) */
    uint32_t reserved;        /* 0 */
} KilnControlRequest;

typedef struct KilnControlState {
    uint32_t size;            /* in: sizeof(KilnControlState); out: as filled */
    uint32_t lease_state;     /* KILN_CONTROL_PENDING .. _FAILED */
    uint32_t result;          /* KILN_CONTROL_RESULT_* */
    uint32_t requested_role;  /* the role this lease asked for */
    uint32_t effective_role;  /* the role that wins the body now; 0 while a transition is not verified */
    uint32_t changed_mask;    /* KILN_CONTROL_CHANGED_* */
    KilnControlBodyKey body;
    KilnHandle lease;         /* 0 for a refused admission */
    KilnHandle winning_lease; /* the body's Active winner; 0 while none */
    uint64_t request_id;
    uint64_t transition_sequence; /* the body's sequence when this lease last became Active (0 before) */
    uint64_t notice_sequence;     /* the owner's notice counter when this state was published */
    char reason[160];         /* UTF-8, NUL-terminated */
} KilnControlState;

/* Input on the world X/Z plane. Gait selectors are Kiln values; body speed comes from its own movement definition. */
enum {
    KILN_GROUND_WALK = 0,
    KILN_GROUND_RUN = 1,
    KILN_GROUND_SPRINT = 2,
};

enum {
    KILN_GROUND_QUEUED = 0,
    KILN_GROUND_UNAVAILABLE = 1,
    KILN_GROUND_NO_AUTHORITY = 2,
    KILN_GROUND_UNSUPPORTED_BODY = 3,
    KILN_GROUND_JUMP_UNAVAILABLE = 4,
};

typedef struct KilnGroundDriveCommand {
    uint32_t size; /* sizeof(KilnGroundDriveCommand) */
    uint32_t gait;
    KilnControlBodyKey body;
    KilnHandle lease;
    uint64_t transition_sequence;
    float move_x, move_z; /* finite; clamped to unit length */
    float look_x, look_z; /* finite; zero keeps the previous look direction */
    uint32_t jump;       /* 0 or 1: request one jump */
    uint32_t reserved;   /* 0 */
} KilnGroundDriveCommand;

typedef struct KilnMoverSpawnCommand {
    uint32_t size;
    uint32_t reserved;
    uint8_t template_id[16]; /* the mod's body template, GUID bytes in Windows order */
    KilnVec3 position;      /* world metres; pick a loaded, suitable position */
    float yaw_degrees;
    uint32_t reserved2;
} KilnMoverSpawnCommand;

/* Flight is bound to one verified input lease transition. Length fields are metres and time is seconds. */
typedef struct KilnFlightAuthority {
    KilnControlBodyKey body;
    KilnHandle lease;
    uint64_t transition_sequence;
} KilnFlightAuthority;

typedef struct KilnFlightProfile {
    uint32_t size;
    uint32_t mode;
    float horizontal_mps, climb_mps, acceleration_mps2, ceiling_metres;
    /* Required for momentum; a hover caller can pass the original 24-byte prefix. */
    float deceleration_mps2, turn_degrees_per_second;
} KilnFlightProfile;

enum {
    KILN_FLIGHT_HOVER = 0,
    KILN_FLIGHT_MOMENTUM = 1,
    KILN_FLIGHT_MOMENTUM_DEFAULTS = 2, /* Request mode only. All explicit limits must be zero. */
};

enum {
    KILN_FLIGHT_GROUNDED = 0, KILN_FLIGHT_TAKING_OFF = 1, KILN_FLIGHT_AIRBORNE = 2,
    KILN_FLIGHT_LANDING = 3, KILN_FLIGHT_TIMED_OUT = 4, KILN_FLIGHT_LOST_AUTHORITY = 5,
};

enum {
    KILN_FLIGHT_ACCEPTED = 0, KILN_FLIGHT_UNAVAILABLE = 1, KILN_FLIGHT_NO_AUTHORITY = 2,
    KILN_FLIGHT_UNSUPPORTED_BODY = 3, KILN_FLIGHT_NOT_READY = 4, KILN_FLIGHT_NOT_STARTED = 5,
    KILN_FLIGHT_LANDING_ABORTED = 6,
};

typedef struct KilnFlightCommand {
    uint32_t size, reserved;
    KilnFlightAuthority authority;
    float move_x, move_y, move_z;
    float look_x, look_y, look_z;
} KilnFlightCommand;

typedef struct KilnFlightState {
    uint32_t size, phase, result, reserved;
    uint64_t command_step;
    float velocity_x, velocity_y, velocity_z;
    float clearance_metres; /* -1 when the floor cannot be established */
} KilnFlightState;

typedef struct KilnCreatureControlApi {
    KilnServiceHeader header; /* { sizeof(KilnCreatureControlApi), KILN_CREATURE_CONTROL_VERSION } */

    /* One binding reference of `owner` to the body (idempotent per owner; other owners may share the key). The first
     * reference of any owner issues the key; while the body stays bound every bind returns the same key and never takes
     * a new snapshot. baseline_kind: KILN_CONTROL_BASELINE_*; retire_on_fatal must be 1 (the caller consents that an
     * irrecoverable restore failure retires the body). Reserves the body's retired-root deny entry.
     * KILN_ERR_INVALID_ARGUMENT: owner 0, out NULL, a bad kind, retire_on_fatal != 1, entity 0, a player or an id outside
     * the counter range. KILN_ERR_NOT_FOUND: no such entity in the server world. KILN_ERR_UNAVAILABLE: creature_control
     * is off, no server world runs here, or the body cannot be controlled (no Actor/ActorInput, or an Enemy body whose
     * SteeringAgent is already gone: ExternalController). KILN_ERR_BUFFER_TOO_SMALL: a ceiling (256 bodies, the
     * tombstone table). Tick thread. */
    KilnResult(KILN_CALL* bind_body)(KilnOwner owner, KilnEntity entity, uint32_t baseline_kind, uint32_t retire_on_fatal,
                                     KilnControlBodyKey* out);
    /* Admission. KILN_OK when a well-formed request was processed: read `out` (size set by the caller). A refusal is
     * lease_state Failed with lease 0 and a reason; an admission is a nonzero lease, Pending (or Preempted under a
     * higher lease). Neither grants authority. KILN_ERR_INVALID_ARGUMENT: bad sizes/fields, role None or Quarantine,
     * request_id 0, or RequestConflict (out says so). Tick thread. */
    KilnResult(KILN_CALL* acquire_control)(KilnOwner owner, const KilnControlRequest* request, KilnControlState* out);
    /* The complete state of a lease (any owner may read). A retained terminal lease returns its terminal state; an
     * unknown or expired nonzero handle returns Failed/ExpiredHandle. KILN_ERR_INVALID_ARGUMENT: lease 0, out NULL or
     * out->size too small. Any thread. */
    KilnResult(KILN_CALL* query_control)(KilnOwner owner, KilnHandle lease, KilnControlState* out);
    /* *out = 1 only while `lease` is the body's Active winner, belongs to `owner`, and key and transition_sequence
     * match; 0 otherwise (also for an unknown handle). Any thread; check it right before every write. */
    KilnResult(KILN_CALL* can_drive)(KilnOwner owner, KilnHandle lease, KilnControlBodyKey body, uint64_t transition_sequence,
                                     uint32_t* out);
    /* Releases the owner's lease: drive permission ends at once, then the body is restored when no lease is left, then
     * the lease is Released (Canceled when it was not Active). A retained terminal lease: KILN_OK, nothing changes.
     * KILN_ERR_NOT_FOUND: unknown/expired handle or another owner's lease. Tick thread. */
    KilnResult(KILN_CALL* release_control)(KilnOwner owner, KilnHandle lease);
    /* Takes up to `capacity` notices of the owner's leases, oldest first (each exactly a KilnControlState; out[i].size
     * is set by the broker). *needs_resync = 1 when notices were dropped since the last call (a gap in
     * notice_sequence): query every lease you hold. Notices are history: query before you act. Tick thread. */
    KilnResult(KILN_CALL* notices)(KilnOwner owner, KilnControlState* out, uint32_t capacity, uint32_t* written,
                                   uint32_t* needs_resync);
    /* Latches the body's quarantine (cause KILN_CONTROL_CAUSE_*): every lease loses authority at once and its root is
     * denied (root_policy) from now on. No game call, no callback. Any thread. */
    KilnResult(KILN_CALL* quarantine)(KilnControlBodyKey body, uint32_t cause);
    /* The owner destroyed the body: the broker checks it is gone at a job barrier, keeps its root denied for the world
     * epoch and drops its rows. KILN_ERR_INVALID_ARGUMENT while it is alive. Tick thread. */
    KilnResult(KILN_CALL* body_retired)(KilnOwner owner, KilnControlBodyKey body);
    /* 1: deny every outgoing effect of hits whose root is this entity (a quarantined or retired body of this epoch);
     * 0: no broker suppression. Native any thread; POD only. */
    uint32_t(KILN_CALL* root_policy)(uint64_t world_epoch, KilnEntity root_source);
    /* A new request id for the owner (unique, increasing; allocate just before acquire_control). Tick thread. */
    KilnResult(KILN_CALL* next_request)(KilnOwner owner, uint64_t* out);
    /* Drops the owner's binding reference. KILN_ERR_INVALID_ARGUMENT while the owner still holds a nonterminal lease
     * on the body; KILN_ERR_NOT_FOUND when the owner holds no reference. The binding goes when no reference, lease or
     * pin is left and the baseline is restored. Tick thread. */
    KilnResult(KILN_CALL* release_body)(KilnOwner owner, KilnControlBodyKey body);
    /* Queues a command under the caller's exact winning input lease. Tick thread. KILN_OK reports KILN_GROUND_* in
     * out; QUEUED acknowledges admission only. Latest accepted command per body wins until the next drive program
     * update. An unrefreshed command neutralizes movement at the following update while its lease still owns input.
     * The update rechecks authority before writing. A lost or resumed lease cannot replay the old transition. */
    KilnResult(KILN_CALL* drive_ground)(KilnOwner owner, const KilnGroundDriveCommand* command, uint32_t* out);
    /* Spawn and bind a transient ground mover as the owner's exclusive body, then request its Vehicle lease.
     * On KILN_OK, out is a Pending admission or a refusal with the reason. A spawned body that fails admission is
     * retired by the broker. The handle cannot be bound to an existing entity. Tick thread. */
    KilnResult(KILN_CALL* spawn_mover)(KilnOwner owner, const KilnMoverSpawnCommand* command, KilnControlState* out);

    /* Revoke authority now, retire the exact owned body at the next safe Pre. A wrong owner or stale key is
     * KILN_ERR_NOT_FOUND. A repeat while retirement is pending is harmless. Tick thread. */
    KilnResult(KILN_CALL* retire_mover)(KilnOwner owner, KilnControlBodyKey body);
    /* Flight operations are tick-thread only. The result field of each receipt is KILN_FLIGHT_*.
     * Starting captures a flight profile for the lease. Repeated calls inspect the same flight.
     * The driver submits per-step axes and look to the same authority. Motion expires after an unrefreshed step;
     * hover brakes within its profile. Inspect reports the current phase or lost authority. */
    /* A null profile selects declared hover and body defaults when creature_control.flight.profiles is available.
     * KILN_FLIGHT_MOMENTUM_DEFAULTS selects declared momentum and the same body defaults. */
    KilnResult(KILN_CALL* start_flight)(KilnOwner owner, const KilnFlightAuthority*, const KilnFlightProfile*, KilnFlightState*);
    KilnResult(KILN_CALL* drive_flight)(KilnOwner owner, const KilnFlightCommand*, uint32_t* result);
    KilnResult(KILN_CALL* inspect_flight)(KilnOwner owner, const KilnFlightAuthority*, KilnFlightState*);
    /* Fly down to a caller-selected supported surface within 3 m horizontally and 32 m below.
     * Retains the underlying lease through supported contact or bounded abort. */
    KilnResult(KILN_CALL* land_flight)(KilnOwner owner, const KilnFlightAuthority*, const KilnVec3* site, KilnFlightState*);
} KilnCreatureControlApi;

#ifdef __cplusplus
}
static_assert(sizeof(KilnControlBodyKey) == 24, "KilnControlBodyKey is 24 bytes");
static_assert(sizeof(KilnControlRequest) == 48, "KilnControlRequest is 48 bytes");
static_assert(sizeof(KilnControlState) == 248, "KilnControlState is 248 bytes");
static_assert(offsetof(KilnControlState, body) == 24 && offsetof(KilnControlState, lease) == 48 &&
                  offsetof(KilnControlState, request_id) == 64 && offsetof(KilnControlState, transition_sequence) == 72 &&
                  offsetof(KilnControlState, notice_sequence) == 80 && offsetof(KilnControlState, reason) == 88,
              "KilnControlState offsets");
static_assert(sizeof(KilnGroundDriveCommand) == 72 && offsetof(KilnGroundDriveCommand, move_x) == 48);
static_assert(sizeof(KilnMoverSpawnCommand) == 56 && offsetof(KilnMoverSpawnCommand, position) == 24);
static_assert(offsetof(KilnCreatureControlApi, drive_ground) == 96 && offsetof(KilnCreatureControlApi, spawn_mover) == 104 &&
              offsetof(KilnCreatureControlApi, retire_mover) == 112 && offsetof(KilnCreatureControlApi, start_flight) == 120 &&
              offsetof(KilnCreatureControlApi, inspect_flight) == 136 && offsetof(KilnCreatureControlApi, land_flight) == 144 &&
              sizeof(KilnCreatureControlApi) == 152);
static_assert(sizeof(KilnFlightAuthority) == 40 && offsetof(KilnFlightProfile, deceleration_mps2) == 24 && sizeof(KilnFlightProfile) == 32 &&
              sizeof(KilnFlightCommand) == 72 && sizeof(KilnFlightState) == 40);
#endif
#endif

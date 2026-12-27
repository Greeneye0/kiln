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
 * restores, then reports Released. Terminal leases stay queryable for 10 minutes of simulation time, less when a new
 * lease needs their place: when the table is full, the oldest terminal one of the owner that has the most goes.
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
    KILN_GROUND_PIVOT_UNAVAILABLE = 5, /* since 0.2.0-dev.33.28; only for a command with a pivot */
};

typedef struct KilnGroundDriveCommand {
    uint32_t size; /* sizeof(KilnGroundDriveCommand); 72 (without pivot) before 0.2.0-dev.33.28, still accepted */
    uint32_t gait;
    KilnControlBodyKey body;
    KilnHandle lease;
    uint64_t transition_sequence;
    float move_x, move_z; /* finite; clamped to unit length */
    float look_x, look_z; /* finite; zero keeps the previous look direction */
    uint32_t jump;       /* 0 or 1: request one jump */
    uint32_t reserved;   /* 0 */
    float pivot;         /* metres ahead of the origin between its feet (the z of KilnFlightVelocity.pivot): the point
                            this step's turn goes about; 0: the origin, as the game turns it. Must be finite. Kiln warns
                            outside the tested range of -16 to 16 metres. */
    uint32_t reserved2;  /* 0 */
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

/* Flight on a ridden creature, and on any flying lease (since 0.2.0-dev.33.28). The same answers as above, plus the ones below.
 * A later Kiln may add numbers: take a phase you don't know as "not on the ground", and a result, a refusal or a kind
 * of ground you don't know as a no. A flag, style or mode Kiln doesn't know is KILN_ERR_INVALID_ARGUMENT, never ignored.
 * These structs grow at their end; the ones inside another keep the size they have here. */

/* Only in KilnFlightReading.phase: off the ground without flying (knocked out of the air, or a touchdown over an edge).
 * inspect_flight goes on saying KILN_FLIGHT_LOST_AUTHORITY there. */
enum { KILN_FLIGHT_FALLING = 6 };

/* Only in KilnFlightReading.phase (since mod API 0.2.80): the server is not moving this body now (for example, no player is near
 * enough for its world area to be active). The flight stays in force and resumes when the server moves the body again.
 * ReadFlight reports KILN_FLIGHT_SUSPENDED with zero velocity and commanded velocity. Its result is
 * KILN_FLIGHT_NOT_READY for a flight Kiln controls, KILN_FLIGHT_NOT_STARTED for one it only watches.
 * For a flight Kiln controls, drive_flight_velocity keeps returning KILN_FLIGHT_ACCEPTED (storing the order for resume, compatible with
 * 0.2.0-dev.33.28-33.31 callers); inspect_flight keeps reporting the underlying phase. */
enum { KILN_FLIGHT_SUSPENDED = 7 };

enum { KILN_TAKE_OFF_LIFT = 0, KILN_TAKE_OFF_RUNNING = 1 };
/* DROP: the engine stops flying the body where it is, whatever is below it. */
enum { KILN_LAND_SETTLE = 0, KILN_LAND_RUNNING = 1, KILN_LAND_DROP = 2 };

/* What of an order counts beside its required fields: KilnFlightTakeOff.flags, KilnFlightVelocity.flags and
 * KilnFlightLanding.flags. */
enum {
    KILN_TAKE_OFF_PROFILE = 1u << 0, /* profile's limits are set, else the defaults for its mode */
    KILN_TAKE_OFF_BODY = 1u << 1,    /* body is set, else the creature flies with the shape it has on foot */
};
enum {
    KILN_FLIGHT_VELOCITY_ATTITUDE = 1u << 0, /* attitude is set, else the body levels out */
    KILN_FLIGHT_VELOCITY_PIVOT = 1u << 1,    /* only with ATTITUDE: pivot is set, else the body turns about its feet */
    KILN_FLIGHT_VELOCITY_PLACE = 1u << 2,    /* place and max_mps are set and count instead of the velocity */
    /* Stay on the ground (mod API 0.2.80): the velocity's x and z (with PLACE: the way to it over x and z) as ordered, the height
     * from the terrain and buildings under and ahead of the body; velocity_y and place.y are ignored. The body stays in
     * the engine's flying state. It stops at a drop, a wall or a slope too steep for it and deep water, and stands where
     * the ground can't be read. KilnFlightReading.walk says which. A core before mod API 0.2.80 answers KILN_ERR_INVALID_ARGUMENT. */
    KILN_FLIGHT_VELOCITY_ON_GROUND = 1u << 3,
};
enum { KILN_LAND_AT_SITE = 1u << 0 };            /* site is set, else right below */

/* KilnLandingCheck.refusal. Only OK is a yes; PENDING (also the value of an empty struct) means not looked at yet. */
enum {
    KILN_LANDING_PENDING = 0, KILN_LANDING_OK = 1, KILN_LANDING_NOT_FLYING = 2, KILN_LANDING_NO_GROUND = 3,
    KILN_LANDING_NOT_LOADED = 4, KILN_LANDING_TOO_FAR = 5, KILN_LANDING_UNEVEN = 6, KILN_LANDING_BLOCKED = 7,
    KILN_LANDING_WATER = 8, KILN_LANDING_UNAVAILABLE = 9, KILN_LANDING_NO_AUTHORITY = 10,
};

/* KilnLandingCheck.flags */
enum {
    KILN_LANDING_CHECK_SITE = 1u << 0,             /* site is set */
    KILN_LANDING_CHECK_WATER_NOT_CHECKED = 1u << 1, /* the host cannot read water here; the rest was checked */
};

/* KilnFlightReading.ground */
enum { KILN_FLIGHT_GROUND_UNKNOWN = 0, KILN_FLIGHT_GROUND_FOUND = 1, KILN_FLIGHT_GROUND_NONE = 2 };

/* KilnFlightReading.walk: what became of a KILN_FLIGHT_VELOCITY_ON_GROUND order in this step. */
enum {
    KILN_FLIGHT_WALK_NONE = 0,        /* no such order was carried out; also a core before mod API 0.2.80 */
    KILN_FLIGHT_WALK_ON_GROUND = 1,   /* it follows the ground */
    KILN_FLIGHT_WALK_COMING_DOWN = 2, /* still above the ground, on its way down to it; over deep water at its height */
    KILN_FLIGHT_WALK_LEDGE = 3,       /* stopped: the ground ahead falls away */
    KILN_FLIGHT_WALK_STEEP = 4,       /* stopped: a wall or a slope too steep ahead */
    KILN_FLIGHT_WALK_WATER = 5,       /* stopped: the water ahead is too deep */
    KILN_FLIGHT_WALK_UNKNOWN = 6,     /* stopped: the ground can't be read now */
};

/* KilnFlightReading.flags */
enum {
    KILN_FLIGHT_READING_VELOCITY_ORDER = 1u << 0, /* the last order was a velocity */
    KILN_FLIGHT_READING_PROFILE = 1u << 1,        /* mode and profile are set: a flight is in force */
    KILN_FLIGHT_READING_BODY = 1u << 2,           /* body is set: what this flight collides with in the air */
    KILN_FLIGHT_READING_CONTACT = 1u << 3,        /* contact is set: it hit something since the take-off */
    KILN_FLIGHT_READING_PIVOT = 1u << 4,          /* pivot is set: the last order's attitude turns the body about it */
    KILN_FLIGHT_READING_AHEAD = 1u << 5,          /* ahead, ahead_attitude and ahead_seconds are set */
    KILN_FLIGHT_READING_PLACE = 1u << 6,          /* place and max_mps are set: the last order named a place */
    /* On the way in, and then the only bit set: a look from outside, for code that follows other mods' flights. No
     * landing answer is prepared for it, and a body the engine flies isn't watched. */
    KILN_FLIGHT_READING_LOOK_ONLY = 1u << 31,
};

/* What a creature collides with while it flies: one capsule, in metres from the creature's origin between its feet, in its
 * own space (+X right, +Y up, +Z forward; not scaled with the creature). from and to are the ends of its axis, so it reaches
 * `radius` beyond them. It turns with the creature, nose and roll included, about the point the body turns about: the
 * origin, or KilnFlightVelocity.pivot. Values must be finite and the radius positive.
 * Kiln warns outside the tested range of 0.05 to 8 metres for the radius and -16 to 16 metres for each coordinate.
 * It counts from the first step in the air to the last under this flight. On the ground, and after the flight's end, the
 * creature has its usual shape again. Ground right below its feet holds a flying creature up whatever its body. */
typedef struct KilnFlightBody {
    float from[3], to[3];
    float radius;
    uint32_t reserved;
} KilnFlightBody;

/* KilnFlightContact.kind. UNKNOWN: the game does not say, or not on this build. A later Kiln may add numbers. */
enum {
    KILN_FLIGHT_CONTACT_UNKNOWN = 0,
    KILN_FLIGHT_CONTACT_TERRAIN = 1,  /* ground and rock */
    KILN_FLIGHT_CONTACT_BUILDING = 2, /* building blocks, a player's or the world's own */
    KILN_FLIGHT_CONTACT_PROP = 3,     /* an entity that doesn't move by itself */
    KILN_FLIGHT_CONTACT_CREATURE = 4,
    KILN_FLIGHT_CONTACT_PLAYER = 5,
};

/* KilnFlightContact.flags */
enum { KILN_FLIGHT_CONTACT_POSITION = 1u << 0 }; /* position is set */

/* The last thing a flying creature hit. A contact is a step in which the game stopped or turned the creature's movement at
 * something; a graze that costs less than a tenth of the step's way is none. Of several in one step the hardest counts. */
typedef struct KilnFlightContact {
    uint64_t step;     /* the server step it happened in */
    KilnVec3 position; /* where they touched, with KILN_FLIGHT_CONTACT_POSITION */
    KilnEntity entity; /* what it hit: 0 for terrain and building blocks, and with kind UNKNOWN */
    uint32_t kind, flags;
    float normal[3];   /* of the surface, away from it, length 1: y above 0 is a floor or slope, below 0 a ceiling */
    float before[3];   /* m/s: the velocity it came with */
    float after[3];    /* m/s: what the game left of it */
} KilnFlightContact;

typedef struct KilnFlightTakeOff {
    /* style KILN_TAKE_OFF_LIFT or _RUNNING; flags KILN_TAKE_OFF_PROFILE, without it the body's and the declared defaults
     * for profile.mode count. profile.mode is KILN_FLIGHT_HOVER or _MOMENTUM; _MOMENTUM_DEFAULTS is
     * KILN_ERR_INVALID_ARGUMENT here. With a profile, momentum takes its deceleration and turn rate from it, or the
     * declared ones when both are 0. */
    uint32_t size, style, flags, reserved;
    KilnFlightProfile profile; /* mode always counts */
    /* With KILN_TAKE_OFF_BODY. A flight in force keeps the body it has. Where a build can't take one
     * (creature_control.flight.body), the flight goes on without. A size that ends before it is accepted. */
    KilnFlightBody body;
} KilnFlightTakeOff;

typedef struct KilnFlightVelocity {
    uint32_t size, flags; /* KILN_FLIGHT_VELOCITY_* */
    KilnFlightAuthority authority;
    /* m/s in the world, finite. Passed on as they are, but for the sides of the world: there Kiln takes out the speed
     * that would carry the body's middle nearer than 1 m to one, because the game deletes a creature that leaves. */
    float velocity_x, velocity_y, velocity_z;
    float look_x, look_y, look_z;             /* zero keeps the facing */
    /* x, y, z, w: the body's whole rotation in the world (+Y up) for this step. Finite, with |length squared - 1| <=
     * 0.002, else KILN_ERR_INVALID_ARGUMENT; Kiln normalises it. No limit of Kiln's on the angle. A body tilts only in
     * the air, under this flight and before a landing's stop event. A step without an attitude takes nose and roll back
     * out by at most 90 degrees a second, facing kept, in the air and on the ground, also once the lease or the mod is
     * gone; for another speed give the attitude yourself until the body is level. Where Kiln can't tilt on a build, the
     * velocity order counts without it: read_flight's attitude says what the body does. */
    float attitude[4];
    /* A size that ends here is accepted. With KILN_FLIGHT_VELOCITY_PIVOT, which needs ATTITUDE: the point of the body that
     * stays where the velocity alone would take it while the body turns to `attitude`, in metres from the origin between
     * its feet, in the body's own space (+X right, +Y up, +Z forward; not scaled with the creature). Each coordinate must be
     * finite. Kiln warns outside the tested range of -16 to 16 metres. Kiln adds the feet's way around the point to the velocity of
     * the same step, so what the body collides with turns about it too. That part is in no velocity Kiln reads back. In a
     * step without an attitude the body levels out about its feet. */
    float pivot[3];
    uint32_t reserved;
    /* A size that ends here is accepted. With KILN_FLIGHT_VELOCITY_PLACE: where the point the order moves is to be once
     * the step that carries it out has moved the body: the origin between its feet, with a pivot the pivot. In world
     * metres. Kiln works the velocity out in that step from where the body is then, (place - there) / the step's length
     * (at most 0.05 s), so nothing of an earlier order is counted twice. velocity_x, y and z must be 0 with it, and
     * place finite, else KILN_ERR_INVALID_ARGUMENT. What is in the way stops the body as with any velocity. Without a next
     * order the flight mode goes on from the velocity the body had before that step, or that step's own if it was slower. */
    KilnVec3 place;
    float max_mps;      /* with PLACE: the greatest speed, a farther place is flown towards at this speed; 0: none, so a
                         * place that is old by now is reached in one step however far it is. Not negative and not NaN,
                         * else KILN_ERR_INVALID_ARGUMENT */
    uint32_t reserved2;
} KilnFlightVelocity;

typedef struct KilnFlightLanding {
    uint32_t size, style, flags, reserved; /* style KILN_LAND_*; flags KILN_LAND_AT_SITE */
    /* On the surface: at most 3 m to the side of the body and 32 m below it, and not where the side of the world stops
     * the body, else TOO_FAR. */
    KilnVec3 site;
} KilnFlightLanding;

typedef struct KilnLandingCheck {
    uint32_t size, refusal, flags, reserved; /* refusal KILN_LANDING_*; flags KILN_LANDING_CHECK_* */
    KilnVec3 site;                           /* the surface found, with KILN_LANDING_CHECK_SITE */
    uint64_t step;                           /* the server step the answer is from, 0 before the first look */
} KilnLandingCheck;

typedef struct KilnFlightReading {
    uint32_t size, phase, result, take_off; /* phase KILN_FLIGHT_*; result and take_off KILN_FLIGHT_* results */
    uint64_t step, command_step;            /* step 0: nothing was read; command_step 0: no order yet */
    /* m/s: what the body does, and what Kiln gave the engine in this step. That is a velocity order as it came, but for
     * the side of the world. The two differ for good where something is in the way. What only turns the body about a pivot
     * is in neither. */
    float velocity[3], commanded[3];
    float height;                           /* metres above the ground, -1 when unknown */
    uint32_t ground;                        /* KILN_FLIGHT_GROUND_* */
    uint32_t mode, flags;                   /* mode KILN_FLIGHT_HOVER or _MOMENTUM; flags KILN_FLIGHT_READING_* */
    KilnFlightProfile profile;              /* the limits in force; momentum: deceleration and turn rate too */
    KilnLandingCheck landing;               /* whether it could land right below */
    /* KILN_LANDING_*: why the last landing was broken off by itself. Set in the first reading that is AIRBORNE again,
     * until the next landing or take-off starts or the body is on the ground; PENDING (0) in every other case, also after
     * cancel_landing. A landing at a run that found no contact: NO_GROUND. */
    uint32_t landing_broken;
    uint32_t reserved;
    float attitude[4]; /* x, y, z, w: the body's whole rotation as measured; all zero when nothing was read */
    /* A size that ends here is accepted. Then the two below stay out, with their flags. */
    KilnFlightBody body;       /* with KILN_FLIGHT_READING_BODY */
    /* With KILN_FLIGHT_READING_CONTACT: the last one since the take-off. The first read of a flight that isn't LOOK_ONLY
     * starts the watch for it. */
    KilnFlightContact contact;
    /* A size that ends here is accepted. Then pivot stays out, with its flag. */
    float pivot[3];            /* with KILN_FLIGHT_READING_PIVOT: KilnFlightVelocity.pivot of the last order */
    uint32_t reserved2;
    /* A size that ends here is accepted. Then everything below stays out, with its flags. */
    /* With KILN_FLIGHT_READING_AHEAD: where the origin between the body's feet will be once the engine has moved the body
     * by what Kiln gave it in this step, which is where an order given now starts from: the position in this step plus that
     * velocity (with the feet's way around a pivot) over ahead_seconds. ahead_seconds is this step's length, at most
     * 0.05, and 0 where the body is held, because the server doesn't move it, or the step's movement has run. Not counted:
     * the ground, a wall or an action that moves the body by its clip. Set while Kiln moves the body in the air, not in the
     * step in which a landing hands it back to the engine. */
    KilnVec3 ahead;
    float ahead_attitude[4];   /* x, y, z, w: the rotation this step gives the body: the order's attitude, else the one it
                                * has now (the game's own turning towards look isn't counted); all zero: not read */
    float ahead_seconds;
    uint32_t reserved3;
    /* With KILN_FLIGHT_READING_PLACE: KilnFlightVelocity.place and max_mps of the last order, as given. */
    KilnVec3 place;
    float max_mps;
    uint32_t walk; /* KILN_FLIGHT_WALK_* (mod API 0.2.80); 0 from an older core */
} KilnFlightReading;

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
     * unknown nonzero handle, or a terminal one no longer retained, returns Failed/ExpiredHandle (a handle is never used
     * again: it never answers for another lease). KILN_ERR_INVALID_ARGUMENT: lease 0, out NULL or out->size too small.
     * Any thread. */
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
    /* Since 0.2.0-dev.33.28. Tick-thread only, like the flight operations above. */
    /* In every answer of the calls below, result (take_off, refusal) is set before anything else, to
     * KILN_FLIGHT_NOT_READY (KILN_LANDING_PENDING), also when the call returns an error: 0 is ACCEPTED. All of them say the
     * same for a lease of the owner's that is still Pending (nobody near the body, an action that runs), read_flight with
     * step 0: ask again with its Active state. */
    /* start_flight with a style: a lift from a stand, or over into flight at a run or from a jump (KILN_TAKE_OFF_*). Both
     * also start in deep water, where start_flight is NOT_READY. A body the engine flies already is taken over at its
     * speed. In the air it changes nothing, and another mode is NOT_READY. While a landing runs it breaks it off, whatever mode it names, and the flight goes on in its own mode and
     * limits: ACCEPTED. Once the engine has taken over the touchdown: NOT_READY, phase LANDING. */
    KilnResult(KILN_CALL* take_off)(KilnOwner owner, const KilnFlightAuthority*, const KilnFlightTakeOff*, KilnFlightState*);
    /* One server step at a velocity. The last order of a step wins, whichever drive it came through. */
    KilnResult(KILN_CALL* drive_flight_velocity)(KilnOwner owner, const KilnFlightVelocity*, uint32_t* result);
    /* The newest reading of the flight, prepared by the server each step: costs no query. A body the engine flies without
     * a flight of Kiln's, or after one that is over, is AIRBORNE with result NOT_STARTED. The landing answer is kept ready
     * from the first of these calls or take_off on; for a flight of start_flight it is PENDING at first. Set flags to 0,
     * or to KILN_FLIGHT_READING_LOOK_ONLY. */
    KilnResult(KILN_CALL* read_flight)(KilnOwner owner, const KilnFlightAuthority*, KilnFlightReading*);
    /* Whether a landing would be accepted now: right below (landing NULL), or as the landing says. */
    KilnResult(KILN_CALL* check_landing)(KilnOwner owner, const KilnFlightAuthority*, const KilnFlightLanding*, KilnLandingCheck*);
    /* Starts a landing, or says why not. A landing at a run (KILN_LAND_RUNNING) goes on under velocity orders until the
     * feet touch the ground, or until the body, ordered down, is held within 0.3 m of it for 10 steps. With RUNNING and
     * KILN_LAND_AT_SITE, check_landing reports on the site. land uses it only to check the distance, then checks
     * the ground one step ahead in the direction of travel. A drop
     * (KILN_LAND_DROP) asks nothing of the ground, takes no site and also takes over a landing that runs; the body then
     * stands, slides, falls or swims by the game's own rules. */
    KilnResult(KILN_CALL* land)(KilnOwner owner, const KilnFlightAuthority*, const KilnFlightLanding*, KilnLandingCheck*);
    /* Breaks a landing off; the body flies on. Once the engine has taken over the touchdown nothing happens: NOT_READY,
     * phase LANDING. */
    KilnResult(KILN_CALL* cancel_landing)(KilnOwner owner, const KilnFlightAuthority*, KilnFlightState*);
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
static_assert(sizeof(KilnGroundDriveCommand) == 80 && offsetof(KilnGroundDriveCommand, move_x) == 48 &&
              offsetof(KilnGroundDriveCommand, pivot) == 72);
static_assert(sizeof(KilnMoverSpawnCommand) == 56 && offsetof(KilnMoverSpawnCommand, position) == 24);
static_assert(offsetof(KilnCreatureControlApi, drive_ground) == 96 && offsetof(KilnCreatureControlApi, spawn_mover) == 104 &&
              offsetof(KilnCreatureControlApi, retire_mover) == 112 && offsetof(KilnCreatureControlApi, start_flight) == 120 &&
              offsetof(KilnCreatureControlApi, inspect_flight) == 136 && offsetof(KilnCreatureControlApi, land_flight) == 144 &&
              offsetof(KilnCreatureControlApi, take_off) == 152 && offsetof(KilnCreatureControlApi, drive_flight_velocity) == 160 &&
              offsetof(KilnCreatureControlApi, read_flight) == 168 && offsetof(KilnCreatureControlApi, check_landing) == 176 &&
              offsetof(KilnCreatureControlApi, land) == 184 && offsetof(KilnCreatureControlApi, cancel_landing) == 192 &&
              sizeof(KilnCreatureControlApi) == 200);
static_assert(sizeof(KilnFlightAuthority) == 40 && offsetof(KilnFlightProfile, deceleration_mps2) == 24 && sizeof(KilnFlightProfile) == 32 &&
              sizeof(KilnFlightCommand) == 72 && sizeof(KilnFlightState) == 40);
static_assert(sizeof(KilnFlightBody) == 32 && sizeof(KilnFlightContact) == 80 && offsetof(KilnFlightContact, position) == 8 &&
              offsetof(KilnFlightContact, entity) == 32 && offsetof(KilnFlightContact, normal) == 44);
static_assert(sizeof(KilnFlightTakeOff) == 80 && offsetof(KilnFlightTakeOff, profile) == 16 && offsetof(KilnFlightTakeOff, body) == 48 &&
              sizeof(KilnFlightVelocity) == 136 && offsetof(KilnFlightVelocity, pivot) == 88 &&
              offsetof(KilnFlightVelocity, place) == 104 && offsetof(KilnFlightVelocity, max_mps) == 128 &&
              offsetof(KilnFlightVelocity, authority) == 8 && offsetof(KilnFlightVelocity, velocity_x) == 48 &&
              offsetof(KilnFlightVelocity, attitude) == 72 && sizeof(KilnFlightLanding) == 40 && offsetof(KilnFlightLanding, site) == 16 &&
              sizeof(KilnLandingCheck) == 48 && offsetof(KilnLandingCheck, step) == 40 && sizeof(KilnFlightReading) == 384 &&
              offsetof(KilnFlightReading, step) == 16 && offsetof(KilnFlightReading, velocity) == 32 &&
              offsetof(KilnFlightReading, profile) == 72 && offsetof(KilnFlightReading, landing) == 104 &&
              offsetof(KilnFlightReading, landing_broken) == 152 && offsetof(KilnFlightReading, attitude) == 160 &&
              offsetof(KilnFlightReading, body) == 176 && offsetof(KilnFlightReading, contact) == 208 &&
              offsetof(KilnFlightReading, pivot) == 288 && offsetof(KilnFlightReading, ahead) == 304 &&
              offsetof(KilnFlightReading, ahead_attitude) == 328 && offsetof(KilnFlightReading, ahead_seconds) == 344 &&
              offsetof(KilnFlightReading, place) == 352 && offsetof(KilnFlightReading, max_mps) == 376);
#endif
#endif

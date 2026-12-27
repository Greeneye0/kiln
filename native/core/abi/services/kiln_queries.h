/* SPDX-License-Identifier: MIT
 * kiln.queries v1 (kiln-queries.dll): read-only questions about the server world, and (since 0.2.0-dev.32.17) the
 * game's own water writes for Kiln.Build ("water writes" below). Upcoming 0.2.47 also appends directional door control.
 *   ray_voxels   the first voxel surface (terrain or building voxels) on a segment. Not a physics ray: it does not see
 *                entity colliders, props or creatures.
 *   entities     the entities whose origin (CurrentTransform position) is inside a sphere or an axis-aligned box.
 *                Origin geometry only: not a collider overlap.
 *   path_*       the game's path search as an owner-scoped pull queue (below, "paths").
 *
 * Server world only: a dedicated server, or the server world of a game client that hosts. Nothing here reads a
 * client's rendering or prediction world.
 *
 * Results. A bad argument is KILN_ERR_INVALID_ARGUMENT, the wrong thread KILN_ERR_WRONG_THREAD, a capability that is
 * off KILN_ERR_UNAVAILABLE. Every other answer is KILN_OK with `ok` in the result: ok = 0 and a reason when the game
 * or the service refuses (reasons below), ok = 1 otherwise. A ray's ok = 1 with hit = 0 means the whole segment was
 * read and is clear; it is never the answer for data that is not loaded, outside the grid or over budget.
 * Reason strings are constants of the service, valid for the life of the process.
 *
 * Ray reasons: "FrameBudget" (ray_voxels_by over the mod's strict frame-read budget; the game is not called),
 * "WorldNotReady" (no server world, or before its first published step), "OutOfGrid" (an endpoint is
 * outside the realm's voxel grid; the game is not called), "NotLoaded" (voxel data on the segment is not loaded:
 * load the area with kiln.build and ask again in a later step), "BudgetExceeded" (the step's shared ray budget is
 * used up: ask again next step), "ReentrantQuery", "InvalidHit" (the game answered a hit that cannot be read).
 *
 * The ray budget is shared by every caller: 64 rays and 500 microseconds of ray time per published server step by
 * default (<config>/kiln.queries.json: {"format":1,"maxRaysPerStep":64,"maxRayMicrosecondsPerStep":500}; read once
 * at start). A refusal that makes no game call uses none of it.
 *
 * Threads: ray_voxels and entities on the tick thread (Pre, Post, a posted task).
 *          ray_voxels and path_submit also answer KILN_ERR_WRONG_THREAD, with reason "InsideProgram", from inside a
 *          Kiln world program's update, a wrap stage on a game program's slice or a kiln.types system_hook callback,
 *          on the world's own thread too (the world is mid-step there; kiln.world's in_program, since 0.2.0-dev.28):
 *          cast the ray or submit the request in a tick handler and hand the result in.
 * Capabilities: "kiln.queries" (this table), "queries.voxel_ray" (ray_voxels; a sigdb feature), "queries.water" (water;
 * a sigdb feature, since 0.2.0-dev.32.14), "queries.water_write" (water_add, water_remove, water_clear_box; a sigdb
 * feature, since 0.2.0-dev.32.17). Door control/persistence capabilities and direct KilnResult answers are documented below.
 * "queries.playable_bounds" (playable_bounds) and "queries.shroud" (shroud_sample): sigdb features (kiln#142 G2).
 */
#ifndef KILN_QUERIES_H
#define KILN_QUERIES_H
#include "../kiln_api.h"
#ifdef __cplusplus
extern "C" {
#endif

#define KILN_QUERIES_SERVICE "kiln.queries"
#define KILN_QUERIES_VERSION 1u

#define KILN_QUERY_RAY_MAX_LENGTH 256.0 /* metres */
#define KILN_QUERY_COLLIDER_MAX_EXTENT 256.0 /* metres: max radius or box half-extent for colliders_by */
#define KILN_QUERY_SHAPE_SPHERE 0u
#define KILN_QUERY_SHAPE_BOX 1u

typedef struct KilnQueryRayRequest {
    uint32_t size;  /* sizeof(KilnQueryRayRequest) */
    uint32_t realm; /* 0 = the overworld */
    KilnVec3 from, to; /* metres; the segment is longer than 0 and at most KILN_QUERY_RAY_MAX_LENGTH, also as floats */
} KilnQueryRayRequest;

typedef struct KilnQueryRayResult {
    uint32_t size; /* set by the caller: sizeof(KilnQueryRayResult) */
    uint32_t ok;
    KilnStr reason;    /* empty when ok */
    uint32_t hit;      /* 1: the fields below are the first voxel surface; 0 with ok: the segment is clear */
    uint32_t material; /* the game's material id of the voxel that was hit */
    uint16_t voxel;    /* the raw packed voxel */
    uint16_t reserved;
    KilnVec3 position; /* where the segment meets the voxel */
    double distance;   /* metres from `from` to `position` */
} KilnQueryRayResult;

typedef struct KilnQueryEntityRequest {
    uint32_t size;
    uint32_t shape; /* KILN_QUERY_SHAPE_*: closed sphere (radius) or closed box (half_extents) around center */
    KilnVec3 center, half_extents;
    double radius;
    KilnEntity exclude; /* 0 = none */
    uint32_t reserved;
} KilnQueryEntityRequest;

typedef struct KilnQueryEntityResult {
    uint32_t size;
    uint32_t ok;
    KilnStr reason;
    uint32_t written; /* ids written, nearest first (then by id) */
    uint32_t total;   /* ids that matched: more than written = the buffer was too small */
} KilnQueryEntityResult;

/* ---- paths (since 0.2.0-dev.28) ---------------------------------------------------------------------------------
 * The game's own path search between two points, as an owner-scoped pull queue. Nothing is moved; a result is a copy
 * of the route's points as they were at the step the game answered.
 *
 * A request belongs to `owner` (the caller's core owner: its lease) and names an `anchor` entity the game's query is
 * created for. The anchor is not moved and need not be alive; it must have a CurrentTransform and a SpawnTime
 * component (entities the game or kiln.spawn spawned into the world have one; saved entities, items and players may
 * not). The pair (entity id, SpawnTime) is its identity: an anchor that goes, or whose id comes to name another
 * entity, ends the request with OWNER_GONE.
 *
 * path_submit  tick thread. KILN_OK with ok = 1 and a token: the request is queued and the first update
 *              (CREATED -> QUEUED) waits in the owner's queue. KILN_OK with ok = 0: refused, nothing was queued; status
 *              and reason say why (IDENTITY_UNAVAILABLE; OUT_OF_GRID: an endpoint outside realm 0's voxel grid).
 *              QUEUE_FULL is retained for ABI compatibility, not a native request quota.
 *              KILN_ERR_INVALID_ARGUMENT: numbers not representable by the query (non-finite coordinates,
 *              clearance not representable in uint32 half metres, zero iterations). KILN_ERR_UNAVAILABLE: "queries.path" is off or there is
 *              no server world. KILN_ERR_REVOKED: the owner is gone or retired.
 * path_cancel  tick thread. KILN_OK: an own request that had no result yet ends CANCELLED (one terminal update).
 *              KILN_ERR_NOT_FOUND: unknown, another owner's, or already ended.
 * path_poll    any thread, one consumer per owner. Copies the oldest update and, for a terminal one, its points, and
 *              takes it out of the queue. KILN_ERR_NOT_FOUND: the queue is empty (*needed = 0).
 *              KILN_ERR_BUFFER_TOO_SMALL: *needed = the head's point count; nothing is taken. Works with no world.
 *              Legacy consumers retain their 4096-point contract: longer routes end TRUNCATED without points.
 *              path_poll_ex has no such fixed limit and can read the full result of either submission slot.
 * path_retire  any thread, no game call. The owner's queue is dropped and its requests end without a result; the
 *              game's queries are still destroyed by the service. Every later call for the owner is KILN_ERR_REVOKED.
 *
 * There is no implicit native deadline (Ex timeout_ms is caller selected). Each request yields at
 * most three updates: CREATED -> QUEUED, QUEUED -> SEARCHING (the game took the query), and one terminal.
 * Only walking routes are results: a route with any other move kind is UNSUPPORTED (its points are kept for
 * diagnosis). FOUND: the last point is within 1.5 m (XZ) and 3 m (Y) of `to`; PARTIAL: a walking route that ends
 * elsewhere. Capability: "queries.path" (a sigdb feature). */
typedef enum KilnQueryPathStatus {
    KQ_PENDING = 0, KQ_FOUND = 1, KQ_PARTIAL = 2, KQ_NO_PATH = 3, KQ_NO_START = 4, KQ_NO_TARGET = 5,
    KQ_ITERATION_LIMIT = 6, KQ_OUT_OF_MEMORY = 7, KQ_UNKNOWN = 8, KQ_CANCELLED = 9, KQ_OWNER_GONE = 10,
    KQ_TIMED_OUT = 11, KQ_TRUNCATED = 12, KQ_REFUSED = 13, KQ_UNSUPPORTED = 14, KQ_MALFORMED = 15,
    KQ_QUEUE_FULL = 16, KQ_IDENTITY_UNAVAILABLE = 17, KQ_OUT_OF_GRID = 18, KQ_WORLD_CLOSED = 19,
    KQ_OWNER_RETIRED = 20
} KilnQueryPathStatus;

typedef enum KilnQueryPathStage {
    KQS_CREATED = 0, KQS_QUEUED = 1, KQS_SEARCHING = 2, KQS_COMPLETED = 3, KQS_CANCELLED = 4, KQS_TIMED_OUT = 5
} KilnQueryPathStage;

#define KILN_QUERY_PATH_MAX_POINTS 4096u /* legacy poll contract only; Ex has no fixed point limit */
#define KILN_QUERY_PATH_MAX_DISTANCE 200.0 /* legacy constant; no longer enforced */
#define KILN_QUERY_PATH_NO_GAME_RESULT 0xffffffffu

typedef struct KilnQueryPathPoint { /* 32 bytes */
    KilnVec3 position;
    uint32_t raw_move; /* the game's PathMoveType of the step to this point: 0 = walk */
    uint32_t reserved;
} KilnQueryPathPoint;

typedef struct KilnQueryPathRequest { /* 80 bytes */
    uint32_t size;
    KilnEntity anchor;
    KilnVec3 from, to;
    double horizontal_space, vertical_space; /* free space the route needs, metres, as the game's query takes it */
    uint32_t max_iterations;                 /* the search's iteration limit, 1..UINT32_MAX */
    uint32_t closest_fallback;               /* 1: allow the closest target node; endpoint tolerance decides FOUND/PARTIAL */
} KilnQueryPathRequest;

typedef struct KilnQueryPathAdmission { /* 40 bytes */
    uint32_t size, ok;
    uint64_t request; /* the token; 0 when refused */
    uint32_t status;  /* KQ_PENDING when ok; else the refusal */
    uint32_t reserved;
    KilnStr reason;
} KilnQueryPathAdmission;

typedef struct KilnQueryPathUpdate { /* 88 bytes */
    uint32_t size;
    uint32_t before, after; /* KilnQueryPathStage */
    uint32_t status;        /* KQ_PENDING for a nonterminal update */
    uint64_t request, sequence;
    uint32_t generation;    /* the server session the request belongs to */
    KilnEntity anchor;
    uint32_t terminal, ok;
    uint32_t game_result;   /* the game's raw PathfindingResult, or KILN_QUERY_PATH_NO_GAME_RESULT */
    uint32_t reaches_target;
    uint32_t point_count, steps;
    double length;          /* metres along the points (FOUND and PARTIAL) */
    KilnStr reason;
} KilnQueryPathUpdate;

/* ---- water (since 0.2.0-dev.32.14) -------------------------------------------------------------------------------
 * The server's water simulation, read only: whether a point is under the water's surface, and how far the water
 * reaches above it. The question is the game's own in-water test (Town Portals 2.0.4 by GreeneyeDS, MIT, found it and
 * its level search), asked at `at` and, with max_rise above 0, up from there in 0.25 m steps to at.y + max_rise, the
 * last step halved eight times (about 1 mm, lower bound). The water writes are below (since 0.2.0-dev.32.17). */
#define KILN_QUERY_WATER_MAX_RISE 16.0        /* former rise limit in metres; no longer enforced */
#define KILN_QUERY_WATER_PROBES_PER_STEP 4096u /* no longer a limit: until 0.2.0-dev.32.17 the in-water tests per server
                                                  step, every caller together; Kiln counts none now (kept so code that
                                                  names it still builds) */

typedef struct KilnQueryWaterRequest { /* 40 bytes */
    uint32_t size;     /* sizeof(KilnQueryWaterRequest) */
    uint32_t reserved; /* 0 */
    KilnVec3 at;       /* metres, finite and within the game's coordinate range (2^31 m) */
    double max_rise;   /* 0: only whether `at` is under water; positive: also the depth above it (at.y + max_rise must fit the game coordinate range) */
} KilnQueryWaterRequest;

typedef struct KilnQueryWaterResult { /* 48 bytes */
    uint32_t size; /* set by the caller: sizeof(KilnQueryWaterResult) */
    uint32_t ok;
    KilnStr reason;    /* empty when ok */
    uint32_t wet;      /* 1: `at` is under the water's surface */
    uint32_t surface;  /* 1: the surface is within max_rise above `at` (depth is its height); 0 with wet and max_rise:
                          the water goes on above at.y + max_rise (depth = max_rise) */
    double depth;      /* metres from `at` up to the surface; 0 when dry or when max_rise is 0 */
    uint32_t probes;   /* in-water tests this answer took, saturated at UINT32_MAX */
    uint32_t reserved;
} KilnQueryWaterResult;

/* ---- water writes (since 0.2.0-dev.32.17) ------------------------------------------------------------------------
 * The game's own three water writes on the server's simulation: Add (the watering can's pour, a destroyed barrel's
 * spill), Remove (the can's and the pump's fill at open water) and ClearBox (the flame altar's "Remove water"). Kiln's
 * own: Kiln.Build's water edits call them after their base and zone rules; these calls apply no such rule and skip
 * the game's own protected-area and permission checks. Amounts are units of 1/256 of a 0.5 m cell (0.125 m3). Water
 * written here is the game's: it flows, drains into soil and is saved only where the game saves water (bases and Kiln's
 * save regions). Kiln puts no cap on a radius, an amount or a box and counts no calls a step: a large write is the
 * game's work (its fill grows with the radius cubed; when the game runs out of room, Add answers NO_MEMORY). Capability
 * "queries.water_write" (a sigdb feature). */
#define KILN_QUERY_WATER_UNITS_PER_CELL 256u
#define KILN_QUERY_WATER_F_SPHERE 1u           /* water_add: the game's sphere pour (the radius at most a sphere's that holds the units) */

/* KilnQueryWaterWriteResult.status */
#define KILN_QUERY_WATER_WRITE_DONE 0u       /* the game's call ran; units is what it added or removed (0 is possible) */
#define KILN_QUERY_WATER_WRITE_OUTSIDE 1u    /* outside the simulation's area: the game was not called */
#define KILN_QUERY_WATER_WRITE_NOT_LOADED 2u /* water_add: the point's water chunk is not active (the game asked for it),
                                                or the game's water is not running */
#define KILN_QUERY_WATER_WRITE_NO_MEMORY 3u  /* water_add: the game had no memory for the fill */
#define KILN_QUERY_WATER_WRITE_NOT_READY 4u  /* no server world, or the game has not updated its water in it yet */
#define KILN_QUERY_WATER_WRITE_BUDGET 5u     /* reserved, never returned: Kiln counts no write calls a step (the number
                                                stays so the codes after it keep theirs) */
#define KILN_QUERY_WATER_WRITE_FAULT 6u      /* the game's call faulted or answered a code Kiln does not know: the water
                                                may have changed in part; queries.water_write is off for the process */

typedef struct KilnQueryWaterWriteRequest { /* 48 bytes */
    uint32_t size;     /* sizeof(KilnQueryWaterWriteRequest) */
    uint32_t flags;    /* water_add: 0 or KILN_QUERY_WATER_F_SPHERE; water_remove: 0 */
    KilnVec3 at;       /* metres, finite and within the game's coordinate range (2^31 m) */
    double radius;     /* metres: above 0 and finite as a float (the game takes an f32) */
    uint32_t units;    /* at least 1; water_add at most INT32_MAX (the game reports what it added as an i32) */
    uint32_t reserved; /* 0 */
} KilnQueryWaterWriteRequest;

typedef struct KilnQueryWaterBoxRequest { /* 56 bytes */
    uint32_t size;     /* sizeof(KilnQueryWaterBoxRequest) */
    uint32_t reserved; /* 0 */
    KilnVec3 min, max; /* metres, finite and within the game's coordinate range; min <= max on each axis; any size
                          (clamped to the simulation's area) */
} KilnQueryWaterBoxRequest;

typedef struct KilnQueryWaterWriteResult { /* 80 bytes */
    uint32_t size;     /* set by the caller: sizeof(KilnQueryWaterWriteResult) */
    uint32_t ok;       /* 1: status is KILN_QUERY_WATER_WRITE_DONE */
    uint32_t status;   /* KILN_QUERY_WATER_WRITE_* */
    uint32_t units;    /* water_add: units the game added; water_remove: units it removed; else 0 */
    KilnStr reason;    /* empty when ok, else "Outside", "NotLoaded", "OutOfMemory", "WorldNotReady", "Faulted" */
    KilnVec3 min, max; /* water_clear_box with DONE: the box clamped to the simulation's area, what the game cleared */
} KilnQueryWaterWriteResult;

/* Extended paths (0.2.47). Old records/slots remain unchanged. All moves are mechanisms of the game's path grid.
 * No request-count, distance, clearance or result-point quota. Memory/coordinate representation and the game's
 * own search memory still bound an answer. timeout_ms is the caller's deadline (0: none), not a service policy.
 * as_entity 0: defaults; otherwise read that creature's live template profile on the tick thread. Guard needs an
 * enemy profile. DynamicPathFinder/PathWalker absent: UNAVAILABLE, not a fallback to ordinary walking. */
#define KILN_PATH_WALK 0x01u
#define KILN_PATH_JUMP_UP 0x04u
#define KILN_PATH_JUMP_DOWN 0x08u
#define KILN_PATH_JUMP_ACROSS 0x10u
#define KILN_PATH_DOOR 0x20u
#define KILN_PATH_SWIM 0x40u
#define KILN_PATH_PROFILE_CALM 0u
#define KILN_PATH_PROFILE_GUARD 1u
#define KILN_PATH_EXCLUDE_CLOSED_DOORS 1u
#define KILN_PATH_CREATE_ONCE 4u /* command-buffer refusal is terminal instead of retried */
#define KILN_PATH_ANCHOR_EXISTENCE 2u /* opt into EMF/game entity-id ownership: no SpawnTime required, id reuse not distinguished */

typedef struct KilnQueryPathRequestEx {
    uint32_t size, flags;
    KilnQueryPathRequest path;
    KilnEntity as_entity;
    uint32_t as_state, moves, timeout_ms;
    uint8_t jump_up, jump_down;
    uint8_t reserved[6];
} KilnQueryPathRequestEx;

typedef struct KilnQueryPathPlan {
    uint32_t size;
    KilnEntity entity;
    uint32_t state, moves;
    uint8_t jump_up, jump_down;
    uint8_t reserved[6];
    double horizontal_space, vertical_space;
    char display_name[128]; /* never empty: localized creature name, catalog, else readable derived name */
} KilnQueryPathPlan;

typedef struct KilnQueryPathAdmissionEx {
    uint32_t size, reserved;
    KilnQueryPathAdmission admission;
    KilnQueryPathPlan plan;
} KilnQueryPathAdmissionEx;

typedef struct KilnQueryPathStep {
    KilnVec3 position;
    uint32_t move; /* 0 walk, 2 up, 3 down, 4 across, 5 door, 6 swim */
    KilnEntity door; /* 0 unless the game's per-point door list names one for this door step */
    char display_name[32]; /* never empty: readable move name */
} KilnQueryPathStep;

/* Directional doors (upcoming mod API 0.2.47). State is observed now; writes queue for the next door program.
 * State bits: CLOSED or OPEN, optionally LOCKED (a service hold) and LOGIC (a switch owns it).
 * Display name is always nonempty: the localized/catalog template name when available, else "Door <id>". */
enum { KILN_DOOR_CLOSED=1u, KILN_DOOR_OPEN=2u, KILN_DOOR_LOCKED=0x10u, KILN_DOOR_LOGIC=0x20u };
typedef struct KilnQueryDoor {
    uint32_t size;
    KilnEntity entity;
    uint32_t state;
    uint8_t side; /* 0 closed, 1 front, 2 back */
    uint8_t reserved[3];
    KilnVec3 position;
    char display_name[128];
} KilnQueryDoor;

/* ---- the playable area and the shroud (kiln#142 G2) ---------------------------------------------------------------
 * Two read-only answers for kiln-emf's ground_at (EMF's checks of a map teleport's landing). The sites are EMF's
 * (matenm and the EMF contributors, MIT; sigdb/symbols/server.d/queries-ground.json).
 * playable_bounds: the scene's reset box as the game last set it. The game sends a player who leaves its x/z sides
 *   back to their altar; max.y is its top. Kiln copies box 0 from the game's own setter (an observer hook), so it is
 *   known only after the game set it while kiln.queries was loaded; it is forgotten when the server world stops.
 *   "Box 0" is the source's worldMin/worldMax; the further boxes the game adds (the scene's marked playable areas) and
 *   which realm or world the setter served are not read.
 * shroud_sample: the game's own shroud sampler at a point (FogSample): whether the fog there is loaded, and the 18
 *   weights the game classifies a place by, with the server world's progress level (a fog level above it is deadly).
 *   Kiln gives the game's numbers; it does not classify them. */
#define KILN_QUERY_SHROUD_WEIGHTS 18u /* [0] no fog, [1] to [16] fog levels 0 to 15, [17] removed fog */

typedef struct KilnQueryPlayableBounds { /* 88 bytes */
    uint32_t size;      /* set by the caller: sizeof(KilnQueryPlayableBounds) */
    uint32_t ok;        /* 1: min, max and the margins are the box; 0: reason */
    KilnStr reason;     /* ok = 0: "NotSet" (the game has not set its reset box since kiln.queries hooked the setter, or
                           the server world that had it stopped), "WorldNotReady" (no server world) */
    uint32_t sets;      /* how many times the game set its reset box in this process (saturated at UINT32_MAX) */
    uint32_t reserved;  /* 0 */
    KilnVec3 min, max;  /* box 0 in metres (the game's 32.32 fixed point converted) */
    float margin_horizontal, margin_vertical; /* the source's margins (keen::SceneResetPlayersOutOfBounds), as the
                                                 game gave them; not applied to min and max */
} KilnQueryPlayableBounds;

typedef struct KilnQueryShroudRequest { /* 32 bytes */
    uint32_t size;     /* sizeof(KilnQueryShroudRequest) */
    uint32_t reserved; /* 0 */
    KilnVec3 at;       /* metres; finite, and inside the game's 32.32 coordinate range */
} KilnQueryShroudRequest;

typedef struct KilnQueryShroudResult { /* 104 bytes */
    uint32_t size;     /* set by the caller: sizeof(KilnQueryShroudResult) */
    uint32_t ok;       /* 1: loaded, progress and weights are the game's answer; 0: reason */
    KilnStr reason;
    uint32_t loaded;   /* 1: the fog at `at` is loaded and `weights` is its sample; 0: the game says it is not loaded
                          yet (weights 0; ask again in a later step) */
    uint32_t progress; /* the server world's progress level (keen::ecs::ServerProgressSystem.progressLevel) */
    float weights[KILN_QUERY_SHROUD_WEIGHTS];
} KilnQueryShroudResult;

/* ---- streaming cell coverage (since 0.2.0-dev.33.3, api-geometry) ---------------------------------------------------------
 * coverage: whether every scene (256 m) and terrain (128 m) streaming cell a box touches is loaded in the server world
 * now (queries.collider_residency's reading, one probe per terrain cell). Its answer is about cells, never about what
 * is in them. A caller that needs "nothing is there" across a region asks this beside its own query.
 */
typedef struct KilnQueryCoverage { /* 32 bytes */
    uint32_t size;     /* set by the caller: sizeof(KilnQueryCoverage) */
    uint32_t resident; /* 1: every cell of the box is loaded on this step */
    uint32_t cells;    /* terrain cells probed (up to the first one that is not resident) */
    uint32_t reserved;
    KilnStr reason;    /* empty when resident: "NotResident" (a cell is not proven loaded), "ResidencyUnverified" (no
                          qualified reading on this build), "OutOfGrid", "RealmUnavailable", "WorldNotReady",
                          "WorldChanged", "TooLarge" (more than KILN_QUERY_COVERAGE_MAX_CELLS) */
} KilnQueryCoverage;
#define KILN_QUERY_COVERAGE_MAX_CELLS 6400u /* 80 x 80 terrain cells in the entire overworld */

/* ---- water lakes (since 0.2.0-dev.33.7; queries.water_lakes) -----------------------------------------------------
 * Live lakes tracked by WaterSimulationServer (sim_state lake array). Lakes are created at runtime from loaded water
 * chunks. Kiln creates no save region. Water moved by the game can still persist in existing save regions.
 * Heights are stored in 1/256-cell simulation units and converted to world metres with the simulation's origin and cell
 * size. Tick thread, between two server water updates (the same gate as water and water writes). */
#define KILN_QUERY_WATER_LAKE_DONE 0u
#define KILN_QUERY_WATER_LAKE_NOT_FOUND 1u
#define KILN_QUERY_WATER_LAKE_NOT_READY 2u
#define KILN_QUERY_WATER_LAKE_BUDGET 3u
#define KILN_QUERY_WATER_LAKE_FAULT 4u
#define KILN_QUERY_WATER_LAKE_BUSY 5u
#define KILN_QUERY_WATER_LAKE_AMBIGUOUS 6u

#define KILN_QUERY_WATER_LAKE_F_KEEP 1u /* keep the lake at surface_y; 0 releases keep-level */

typedef struct KilnQueryWaterLake { /* 88 bytes */
    uint32_t size;                  /* sizeof(KilnQueryWaterLake) */
    uint32_t id;                    /* simulation lake id (u16 in-game; 0 unused) */
    uint32_t column_count;          /* columns currently in this lake */
    uint32_t keep_level;            /* 1: LakeCalc actively keeps surfaceHeightToKeep; 0: free lake */
    uint32_t average_surface_units; /* current average surface in simulation 1/256-cell units */
    uint32_t keep_height_units;     /* target surfaceHeightToKeep in simulation 1/256-cell units */
    double average_surface_y;       /* average_surface_units converted to world metres */
    double keep_height_y;           /* keep_height_units converted to world metres */
    KilnVec3 min, max;              /* world-metre AABB of the lake's cell bounds */
} KilnQueryWaterLake;

typedef struct KilnQueryWaterLakesResult { /* 40 bytes */
    uint32_t size;     /* set by the caller: sizeof(KilnQueryWaterLakesResult) */
    uint32_t ok;       /* 1: status is KILN_QUERY_WATER_LAKE_DONE */
    uint32_t status;   /* KILN_QUERY_WATER_LAKE_* */
    uint32_t written;  /* entries written to out */
    uint32_t total;    /* live lakes in the simulation (more than written: buffer was smaller) */
    uint32_t reserved; /* 0 */
    KilnStr reason;    /* empty when ok */
} KilnQueryWaterLakesResult;

typedef struct KilnQueryWaterLakeSetRequest { /* 24 bytes */
    uint32_t size;     /* sizeof(KilnQueryWaterLakeSetRequest) */
    uint32_t id;       /* lake id from water_lakes (1..UINT16_MAX) */
    uint32_t flags;    /* KILN_QUERY_WATER_LAKE_F_KEEP or 0 */
    uint32_t reserved; /* 0 */
    double surface_y;  /* world metres (used when KILN_QUERY_WATER_LAKE_F_KEEP is set) */
} KilnQueryWaterLakeSetRequest;

typedef struct KilnQueryWaterLakeSetResult { /* 120 bytes */
    uint32_t size;           /* set by the caller: sizeof(KilnQueryWaterLakeSetResult) */
    uint32_t ok;             /* 1: status is KILN_QUERY_WATER_LAKE_DONE */
    uint32_t status;         /* KILN_QUERY_WATER_LAKE_* */
    uint32_t reserved;       /* 0 */
    KilnStr reason;          /* empty when ok */
    KilnQueryWaterLake lake; /* updated lake record when ok */
} KilnQueryWaterLakeSetResult;

/* ---- the ray budget's use (since mod API 0.2.80; ray_usage) ------------------------------------------------------------------
 * Every ray shares one bucket a published server step (its Pre, its Post and the tasks drained before the next step is
 * published), first come first served: maxRaysPerStep rays and maxRayMicrosecondsPerStep of the game's ray time
 * (kiln.json "queries"). ray_usage says what each owner got from the last finished step's bucket. */
typedef struct KilnQueryRayUse { /* 32 bytes */
    uint32_t size;        /* sizeof(KilnQueryRayUse), written by the service */
    uint32_t rays;        /* admitted: the game was asked */
    uint32_t refused;     /* refused "BudgetExceeded"; not "FrameBudget", which is the mod's own frame-read limit (kiln.gate) */
    uint32_t reserved;    /* 0 */
    KilnOwner owner;      /* the asking owner (ray_voxels_by's); 0: rays asked without one (ray_voxels: Kiln's own) */
    uint64_t nanoseconds; /* the game's ray time of its admitted rays, as the bucket counts it */
} KilnQueryRayUse;

typedef struct KilnQueryRayUsage { /* 64 bytes */
    uint32_t size;             /* in: sizeof(KilnQueryRayUsage) */
    uint32_t ok;               /* 1: the fields below are the answer; 0: see reason */
    KilnStr reason;            /* "WorldNotReady" when ok = 0; empty when ok */
    uint64_t step;             /* the finished step read; 0: this server world has none yet (its first step) */
    uint32_t rays;             /* the bucket's admitted rays */
    uint32_t refused;          /* the bucket's "BudgetExceeded" refusals (no "FrameBudget": see KilnQueryRayUse) */
    uint64_t nanoseconds;      /* the bucket's ray time */
    uint32_t max_rays;         /* the limits in force now */
    uint32_t max_microseconds;
    uint32_t owners;           /* owners that asked in that step (admitted or refused) */
    uint32_t written;          /* of them, copied into `uses`: the first min(owners, capacity), in the order they first asked */
} KilnQueryRayUsage;

typedef struct KilnQueriesApi {
    KilnServiceHeader header; /* { sizeof(KilnQueriesApi) = 248 (216 before mod API 0.2.80, 240 before 1.0, 200 before 0.2.0-dev.33.7, 192 before 0.2.0-dev.33.3, 176 before dev.33, 160 before kiln#142 G2, 104 before 0.2.47, 80 before
                                 0.2.0-dev.32.17, 72 before 0.2.0-dev.32.14, 56 before 0.2.0-dev.32), KILN_QUERIES_VERSION } */
    KilnResult(KILN_CALL* ray_voxels)(const KilnQueryRayRequest* request, KilnQueryRayResult* out);
    KilnResult(KILN_CALL* entities)(const KilnQueryEntityRequest* request, KilnEntity* out, uint32_t capacity,
                                    KilnQueryEntityResult* result);
    KilnResult(KILN_CALL* path_submit)(KilnOwner owner, const KilnQueryPathRequest* request,
                                       KilnQueryPathAdmission* out);
    KilnResult(KILN_CALL* path_cancel)(KilnOwner owner, uint64_t request);
    KilnResult(KILN_CALL* path_poll)(KilnOwner owner, KilnQueryPathUpdate* update, KilnQueryPathPoint* points,
                                     uint32_t capacity, uint32_t* needed);
    KilnResult(KILN_CALL* path_retire)(KilnOwner owner);
    /* ---- since 0.2.0-dev.32 (the Gate, lane G10). Check header.size before calling them. ----
     * ray_voxels and entities for the asking mod's KilnOwner: the same calls, threads and results; what the query read
     * of the world is counted against that owner's frame-read budget (kiln.gate, docs/kiln/services/gate.md "Per-frame
     * state"): a ray as one read, an entity query as one read per entity origin it read. Over a strict budget (the
     * operator's kiln.json "gate": {"frameBudget": {"hard": true}}) the answer is ok = 0 with reason "FrameBudget": a ray
     * makes no game call, an entity query gives no ids. Owner 0: counted for nobody (as the calls above). */
    KilnResult(KILN_CALL* ray_voxels_by)(KilnOwner owner, const KilnQueryRayRequest* request, KilnQueryRayResult* out);
    KilnResult(KILN_CALL* entities_by)(KilnOwner owner, const KilnQueryEntityRequest* request, KilnEntity* out, uint32_t capacity,
                                       KilnQueryEntityResult* result);
    /* ---- since 0.2.0-dev.32.14. Check header.size before calling it. ----
     * water: tick thread. KILN_OK with ok = 1: wet, surface and depth are the answer. KILN_OK with ok = 0 and a reason:
     * nothing is known. "WorldNotReady": no server world, or the game has not updated its water in it yet.
     * "OtherThread": the game updates its water on another thread than this one, so a read here could race it (a
     * hosting game client may; ask from the server's own thread). "BudgetExceeded": no longer answered since
     * 0.2.0-dev.32.17 (Kiln counts no in-water tests; an older Kiln meant "ask next step"). "FrameBudget": over
     * `owner`'s strict frame-read budget (one read a call, as ray_voxels_by; owner 0 counts for nobody).
     * KILN_ERR_INVALID_ARGUMENT: a request or result NULL or short, `at` not finite or out of range, max_rise negative or non-finite,
     * at.y + max_rise out of range, reserved not 0.
     * KILN_ERR_WRONG_THREAD: not the tick thread; with reason "InsideProgram" inside a Kiln world program's update, a
     * wrap stage or a system hook (the world is mid-step). KILN_ERR_UNAVAILABLE: "queries.water" is off (not on this
     * build, or the game's test faulted: off for the process). */
    KilnResult(KILN_CALL* water)(KilnOwner owner, const KilnQueryWaterRequest* request, KilnQueryWaterResult* out);
    /* ---- since 0.2.0-dev.32.17. Check header.size before calling them. ----
     * Water writes (above): tick thread, under the same gate as water (the tick thread must be the thread the game
     * updates its water on, between two updates). KILN_OK: status says what happened (ok = 1 only for DONE); the
     * refusals NOT_READY and OUTSIDE make no game call. KILN_ERR_INVALID_ARGUMENT: a request or result NULL or short, a
     * number not finite or out of range (above), reserved or an unknown flag set, a box's min above its max.
     * KILN_ERR_WRONG_THREAD: not the tick thread; reason "InsideProgram" inside a Kiln
     * world program's update, a wrap stage, a system hook or the game's update; reason "OtherThread" when the game
     * updates its water on another thread. KILN_ERR_UNAVAILABLE: "queries.water_write" is off (not on this build, or a
     * write faulted earlier in this process).
     * water_add: the game's Add at `at`: a breadth-first fill over the connected columns within `radius` horizontally;
     *   a solid target cell is tried one cell up. NOT_LOADED: the point's chunk is not active (the game asked for it:
     *   ask again a few steps later), or the game's water is not running (the game answers both with one code).
     * water_remove: the game's Remove at `at` (one cell lower too when nothing was there). Its units are 0 also when the
     *   chunk is not active (the game then asks for it): the game's answer does not tell the two apart.
     * water_clear_box: the game's ClearBox on the box clamped to the simulation's area (min and max in the result);
     *   chunks that are not active are cleared too. OUTSIDE: the box and the area do not meet. */
    KilnResult(KILN_CALL* water_add)(KilnOwner owner, const KilnQueryWaterWriteRequest* request, KilnQueryWaterWriteResult* out);
    KilnResult(KILN_CALL* water_remove)(KilnOwner owner, const KilnQueryWaterWriteRequest* request, KilnQueryWaterWriteResult* out);
    KilnResult(KILN_CALL* water_clear_box)(KilnOwner owner, const KilnQueryWaterBoxRequest* request, KilnQueryWaterWriteResult* out);
    /* Tick thread, between steps. Same admission/cancel/retire contract and owner queues as path_submit.
     * Ex requests accept every supported traversal and return their used planning facts. Unavailable profiles or
     * layouts refuse with a reason; never silently downgrade. Check header.size. */
    KilnResult(KILN_CALL* path_submit_ex)(KilnOwner owner, const KilnQueryPathRequestEx* request, KilnQueryPathAdmissionEx* out);
    /* Any thread, one consumer per owner. Copies one update and, for a terminal, the plan and steps. BUFFER_TOO_SMALL
     * writes *needed but consumes nothing. plan.size/update.size must be set. Strings are in the copied records. */
    KilnResult(KILN_CALL* path_poll_ex)(KilnOwner owner, KilnQueryPathUpdate* update, KilnQueryPathPlan* plan,
                                       KilnQueryPathStep* steps, uint32_t capacity, uint32_t* needed);

    /* Door state/set/lock: server tick thread, outside programs. Bind/release: any thread (bookkeeping only). Native door program uses declared tracked write slots.
     * door_bind establishes an owner-scoped stable namespace for lock persistence, once at load (also before worlds).
     * Nonempty control-free UTF-8 key; another live owner cannot bind the same key. No owner-count/door-count cap.
     * door_state: NOT_FOUND for no directional door, UNAVAILABLE for missing reflected fields or world.
     * door_set: open 0/1, side 0/default-back, 1/front, 2/back. Logic-driven or already-so: INVALID_ARGUMENT.
     * door_lock: a bound owner holds/unholds the current door state and disables its E prompt. Multiple owners compose;
     * unlocking releases only that owner's hold. A set changes every hold's state. A logic door refuses new holds/sets,
     * but existing holds can be unlocked. Locks persist by namespace, world GUID and position in the config directory;
     * restore begins after bind and the world's qualified saves identity is known. Pending I/O: UNAVAILABLE, retry.
     * No game pointers escape. Releasing an owner restores prompts on the next program pass and retires the namespace
     * in this process, retaining its saved locks for its next load. WRONG_THREAD inside programs/off tick.
     * Capabilities: queries.door_control and queries.door_persistence; errors log the missing prerequisite. */
    KilnResult(KILN_CALL* door_bind)(KilnOwner owner, KilnStr persistence_key);
    KilnResult(KILN_CALL* door_state)(KilnEntity entity, KilnQueryDoor* out);
    KilnResult(KILN_CALL* door_set)(KilnOwner owner, KilnEntity entity, uint32_t open, uint32_t side);
    KilnResult(KILN_CALL* door_lock)(KilnOwner owner, KilnEntity entity, uint32_t locked);
    KilnResult(KILN_CALL* door_release_owner)(KilnOwner owner);
    /* ---- kiln#142 G2. Check header.size before calling them. ----
     * playable_bounds: any thread (a copy of what the game's setter last gave). KILN_OK with ok = 1: the box; ok = 0:
     * reason (above). KILN_ERR_INVALID_ARGUMENT: out NULL or short. KILN_ERR_UNAVAILABLE: "queries.playable_bounds" is
     * off (not on this build: the setter, its captures or kiln.types' keen::SceneResetPlayersOutOfBounds missing or
     * disagreeing, or its hook did not go in).
     * shroud_sample: tick thread, between steps (as ray_voxels). KILN_OK with ok = 1: loaded, progress and weights.
     * KILN_OK with ok = 0: "WorldNotReady" (no server world, or before its first published step), "NoFog" (the server
     * world has no FogQuery, FogVoxelMapping or ServerProgressSystem singleton, or no fog world yet), "FrameBudget"
     * (over `owner`'s strict frame-read budget: one read a call, as water; owner 0 counts for nobody; the game is not
     * asked). KILN_ERR_INVALID_ARGUMENT: a request or result NULL or short, `at` not finite or out of range, reserved
     * not 0. KILN_ERR_WRONG_THREAD: not the tick thread; reason "InsideProgram" inside a Kiln world program's update, a
     * wrap stage or a system hook. KILN_ERR_UNAVAILABLE: "queries.shroud" is off (not on this build, a FogQuery whose
     * mapping is not the world's FogVoxelMapping, or the game's sampler faulted: off for the process). */
    KilnResult(KILN_CALL* playable_bounds)(KilnQueryPlayableBounds* out);
    KilnResult(KILN_CALL* shroud_sample)(KilnOwner owner, const KilnQueryShroudRequest* request, KilnQueryShroudResult* out);

    /* ---- since dev.33. Check header.size before calling them. ---- */

    /* Since dev.33. A bounded overworld placement origin check, between world steps. request->shape is BOX and
     * request->exclude is 0. Up to 9 IDs in excluded. Nonempty exclusions are refused with EntityLifetimeUnverified
     * unless the build has a qualified entity lifetime stamp (queries.placement_exclusions).
     * Visited origins are charged against `owner`'s Gate frame-read budget (strict mode refuses with "FrameBudget";
     * owner 0 is counted for nobody, used by Kiln's own rider-recovery safety queries).
     * A successful result has total 0 or 1 (whether a nonexcluded origin is in the box) and written 0.
     * No partial success on an unreadable origin, a scan limit or a per-step budget refusal. */
    KilnResult(KILN_CALL* placement_origins_by)(KilnOwner owner, const KilnQueryEntityRequest* request,
                                                const KilnEntity* excluded, uint32_t count, KilnQueryEntityResult* result);
    /* Checked overworld body volume. checks bit 0 requests all intersecting voxel cells and bit 1 the live collider
     * volume. Charged as one read against `owner`'s Gate frame-read budget (strict mode refuses with "FrameBudget";
     * owner 0 is counted for nobody, used by Kiln's own rider-recovery safety queries). An incomplete query never
     * reports empty. ok+total=1 proves a blocking contact; ok+total=0 proves the requested checks completed on the
     * same tick. written reports the subset of checks that passed, even on partial results. Exclusions have the
     * same lifetime qualification as placement_origins_by. Since 0.2.0-dev.33.37 bit 1 leaves out what the game has under
     * an excluded entity too (a creature's hit shapes, what a body holds), unless it has a MovementCollider. */
    KilnResult(KILN_CALL* placement_volume_by)(KilnOwner owner, uint32_t realm, const KilnQueryEntityRequest* box,
                                               const KilnEntity* excluded, uint32_t count, uint32_t checks,
                                               KilnQueryEntityResult* result);

    /* ---- since 0.2.0-dev.33.3 at offset 192 (check header.size; api-geometry). ---- */

    /* Tick thread, between steps (as ray_voxels). The closed box [min, max] in metres (finite, min <= max). KILN_OK with
     * resident = 1, or resident = 0 and reason. KILN_ERR_INVALID_ARGUMENT: NULL, short, not finite or inverted.
     * KILN_ERR_WRONG_THREAD: not the tick thread; reason "InsideProgram" inside a Kiln world program's update. */
    KilnResult(KILN_CALL* coverage)(uint32_t realm, const KilnVec3* min, const KilnVec3* max, KilnQueryCoverage* out);

    /* ---- since 0.2.0-dev.33.7 at offset 200 (check header.size; queries.water_lakes). ----
     * water_lakes: tick thread, between server water updates when no water worker job is queued or active. Copies up to
     *   `capacity` live lakes into `out` and sets result->total to the count of live lakes (capacity 0 queries the count;
     *   out may be NULL only when capacity is 0). Charged as one read against `owner`'s Gate frame-read budget (owner 0
     *   counts for nobody).
     * water_lake_set: tick thread, between server water updates when no water worker job is queued or active and no lake
     *   calculation is suspended. Sets or releases keep-level on the live lake matching request->id: setting updates enabled
     *   linked KeepLakeLevel dispensers without re-enabling disabled ones; releasing pauses and unlinks linked KeepLakeLevel
     *   dispensers before clearing keep-level. Use a fresh id in the same server tick. No save regions or history. The server
     *   can later replace a lake. BUSY means retry after a new snapshot, AMBIGUOUS means more than one live record has that
     *   id. A fault disables this feature for the process. Charged as one read against the same budget.
     *   Native callers must check base and zone permissions before changing the simulation. */
    KilnResult(KILN_CALL* water_lakes)(KilnOwner owner, KilnQueryWaterLake* out, uint32_t capacity,
                                       KilnQueryWaterLakesResult* result);
    KilnResult(KILN_CALL* water_lake_set)(KilnOwner owner, const KilnQueryWaterLakeSetRequest* request,
                                          KilnQueryWaterLakeSetResult* out);

    /* ---- since mod API 0.2.80 at offset 216 (check header.size). ----
     * ray_usage: tick thread. The last finished step's ray bucket (the step published before the one now), whether or not
     * a ray asked in it: its totals, the limits, and per owner what it got, copied into `uses` (up to `capacity`; 0 asks
     * the count, and `uses` may be NULL then). KILN_OK with ok = 0 and reason "WorldNotReady": no server world, or its
     * first step has not been published yet. Counts nothing, asks the game nothing, and works with queries.voxel_ray off.
     * KILN_ERR_INVALID_ARGUMENT: `out` NULL or short, or `uses` NULL with a capacity. KILN_ERR_WRONG_THREAD: not the
     * tick thread. */
    KilnResult(KILN_CALL* ray_usage)(KilnQueryRayUsage* out, KilnQueryRayUse* uses, uint32_t capacity);

    /* ---- since 1.0 at offset 224 (check header.size). ----
     * colliders_by: tick thread. Broad-phase overlap against registered entity colliders in the server world
     * (ecs::ColliderSystem via qualified/queries.collider_volume), bounded by the overlapping set rather than scanning
     * every loaded entity. Supports KILN_QUERY_SHAPE_BOX (exact box overlap against registered colliders, each half
     * extent 0..KILN_QUERY_COLLIDER_MAX_EXTENT) and KILN_QUERY_SHAPE_SPHERE (broad-phase query on the enclosing box
     * filtered to entities whose origin lies within radius, 0..KILN_QUERY_COLLIDER_MAX_EXTENT). World/terrain contacts
     * (entity 0) and request->exclude are omitted; multi-collider entities appear once, sorted nearest origin first.
     * Charges the asking mod's frame-read budget by the overlapping entities examined (minimum 1).
     * KILN_ERR_INVALID_ARGUMENT: bad pointers/sizes/shape, non-finite numbers, negative extent/radius, or > 256 m.
     * KILN_ERR_WRONG_THREAD: not on the tick thread, or mid-step inside a program (reason "InsideProgram").
     * KILN_ERR_UNAVAILABLE: queries.collider_volume or world.entities is off, or the game query faulted.
     * KILN_OK with ok = 0: "WorldNotReady", "FrameBudget", or an engine query refusal reason. */
    KilnResult(KILN_CALL* colliders_by)(KilnOwner owner, const KilnQueryEntityRequest* request,
                                        KilnEntity* ids, uint32_t capacity, KilnQueryEntityResult* out);
    /* ---- since mod API 0.2.80. Check header.size before calling it. ----
     * As entities_by, of the entities that also have the per-entity component `component`, a name as kiln.world's find
     * takes it ("X" is "keen::ecs::X"). Kiln starts from kiln.world's find of that component and reads the position of
     * those entities only, not of every entity with a transform; the answer is entities_by's with the others left out.
     * A component the world does not know: ok = 1 and nothing. The positions read are charged to `owner`.
     * KILN_ERR_INVALID_ARGUMENT: also an empty component; else as entities. */
    KilnResult(KILN_CALL* entities_with_by)(KilnOwner owner, KilnStr component, const KilnQueryEntityRequest* request,
                                            KilnEntity* out, uint32_t capacity, KilnQueryEntityResult* result);
    /* Since 1.0, for Kiln.Quests. On the server tick thread, game != NULL reads the original
     * removed set (one 0/1 per patch). Otherwise replace this session's complete overlay, count
     * zero releases it. KILN_WORLD_SERVER includes the host's player, KILN_WORLD_CLIENT is for
     * a joined game. The 256 Shroud kinds fit in a byte. Check header.size before use. */
    KilnResult(KILN_CALL* shroud_patches)(uint32_t kind, uint32_t session, const uint32_t* patches,
                                        const uint8_t* cleared, uint32_t count, uint8_t* game);
} KilnQueriesApi;

/* ---- the world's own cells: the ground under a point, and how far a ball or a box is free (since 0.2.0-dev.33.28) -------
 * kiln.queries.cells v1: a second table of kiln-queries.dll, registered in dedicated servers and game clients alike.
 * Both calls read a world's own half-metre cells through the game's voxel reader (sigdb build/VoxelGridReady,
 * build/VoxelGridRead, under the engine's own reader locks): terrain and building blocks, never creatures, players, props
 * or placed objects, and not water. Terrain goes smoothly between cells; a building's block is full. Nothing is written
 * and nothing is streamed in.
 *
 * `world`: KILN_WORLD_SERVER (the server world: the tick thread, between steps; elsewhere KILN_ERR_WRONG_THREAD, in a
 * program with reason "InsideProgram") or KILN_WORLD_CLIENT (the world the player's game draws, also on a joined client:
 * any thread, also inside a wrap stage on a client program). Any other value: KILN_ERR_INVALID_ARGUMENT.
 *
 * ground: how high the ground is at or under `from`, at most max_down metres down. A building's block is a flat floor at
 *   its top face, and only in the point's own column. found = 1: y is the height (inside = 1: `from` itself is in the
 *   ground, and y is from.y: ask from higher up); found = 0: nothing within max_down.
 * cast: how far a ball or a box is free on the straight way from `from` to `to` (its middle). hit = 1: something is in the
 *   way and the shape is free for `distance` metres of `length`, its middle then at `stop`; inside = 1: it starts in
 *   something (distance 0). hit = 0: free all the way (distance = length).
 *
 * KILN_OK with ok = 0: "WorldNotReady" (that world is not there), "NotLoaded" (the game has not loaded the ground there;
 *   cast: distance says how far it was seen to be free), "OutOfGrid". KILN_ERR_INVALID_ARGUMENT: a
 *   request or result NULL or short, a number not finite or out of range, reserved not 0. KILN_ERR_UNAVAILABLE:
 *   "queries.cells" is off (not on this build, or a read faulted: off for the process).
 * Cost: cells are kept in blocks of 8x8x8 (4 m) for a quarter of a second, so questions close together ask the game once.
 */
#define KILN_QUERIES_CELLS_SERVICE "kiln.queries.cells"
#define KILN_QUERIES_CELLS_VERSION 1u
#define KILN_QUERY_SHAPE_BALL 0u
#define KILN_QUERY_SHAPE_BOX 1u
#define KILN_QUERY_CAST_MAX_LENGTH 64.0 /* metres */
#define KILN_QUERY_CAST_MAX_HALF 4.0    /* metres: a ball's radius, a box's half sides */

typedef struct KilnQueryGroundRequest { /* 40 bytes */
    uint32_t size;   /* sizeof(KilnQueryGroundRequest) */
    uint32_t world;  /* KILN_WORLD_SERVER or KILN_WORLD_CLIENT */
    KilnVec3 from;   /* metres, finite and within the game's coordinate range (2^31 m) */
    double max_down; /* metres: above 0, at most KILN_QUERY_RAY_MAX_LENGTH */
} KilnQueryGroundRequest;

typedef struct KilnQueryGroundResult { /* 48 bytes */
    uint32_t size; /* set by the caller: sizeof(KilnQueryGroundResult) */
    uint32_t ok;
    KilnStr reason;  /* empty when ok */
    uint32_t found;  /* 1: y is the ground's height */
    uint32_t inside; /* 1: `from` is in the ground */
    double y;        /* metres */
    uint16_t voxel;  /* found: the raw packed voxel of the ground's cell (material in the low byte, 128 and up: a
                        building's block; fill in the high byte) */
    uint16_t reserved;
    uint32_t reserved2;
} KilnQueryGroundResult;

typedef struct KilnQueryCastRequest { /* 96 bytes */
    uint32_t size;  /* sizeof(KilnQueryCastRequest) */
    uint32_t world; /* KILN_WORLD_SERVER or KILN_WORLD_CLIENT */
    KilnVec3 from;  /* where the shape's middle starts */
    KilnVec3 to;    /* where it is headed: at most KILN_QUERY_CAST_MAX_LENGTH from `from` */
    uint32_t shape; /* KILN_QUERY_SHAPE_BALL or KILN_QUERY_SHAPE_BOX */
    uint32_t reserved;     /* 0 */
    KilnVec3 half;         /* a ball: x is its radius (y, z 0); a box: its half sides. 0 (a line) to KILN_QUERY_CAST_MAX_HALF */
    double yaw_degrees;    /* a box, about the vertical: 0 its z side along +Z, 90 along +X. A ball: 0 */
} KilnQueryCastRequest;

typedef struct KilnQueryCastResult { /* 72 bytes */
    uint32_t size; /* set by the caller: sizeof(KilnQueryCastResult) */
    uint32_t ok;
    KilnStr reason;  /* empty when ok */
    uint32_t hit;    /* 1: something is in the way */
    uint32_t inside; /* 1: the shape starts in something */
    double distance; /* metres the shape is free from `from` */
    double length;   /* metres from `from` to `to` */
    KilnVec3 stop;   /* the shape's middle after `distance` */
} KilnQueryCastResult;

#define KILN_QUERY_BOX_MAX_SIDE 128u /* cells along one side of box(): 64 m */

typedef struct KilnQueryBoxRequest { /* 48 bytes */
    uint32_t size;     /* sizeof(KilnQueryBoxRequest) */
    uint32_t world;    /* KILN_WORLD_SERVER or KILN_WORLD_CLIENT */
    KilnVec3 from;     /* metres: any point of the first cell, the box's low corner */
    uint32_t cells[3]; /* how many cells along x, y, z: 1 to KILN_QUERY_BOX_MAX_SIDE */
    uint32_t reserved; /* 0 */
} KilnQueryBoxRequest;

typedef struct KilnQueryBoxResult { /* 56 bytes */
    uint32_t size; /* set by the caller: sizeof(KilnQueryBoxResult) */
    uint32_t ok;
    KilnStr reason;  /* empty when ok */
    KilnVec3 origin; /* metres: the low corner of the first cell */
    double cell;     /* metres along one side of a cell */
} KilnQueryBoxResult;

typedef struct KilnQueriesCellsApi {
    KilnServiceHeader header; /* { sizeof(KilnQueriesCellsApi), KILN_QUERIES_CELLS_VERSION } */
    /* `owner`: the asking mod's KilnOwner, 0: none. Not charged to a budget. */
    KilnResult(KILN_CALL* ground)(KilnOwner owner, const KilnQueryGroundRequest* request, KilnQueryGroundResult* out);
    KilnResult(KILN_CALL* cast)(KilnOwner owner, const KilnQueryCastRequest* request, KilnQueryCastResult* out);
    /* Since 1.0 (check header.size). The packed cells of a box as they are now, cells[0]*cells[1]*cells[2] of them into
     * `cells`, x first, then y, then z (material in the low byte, 128 and up a building's block; fill in the high byte).
     * All or nothing: ok = 0 "NotLoaded" when the game has not loaded one of them, and `cells` is then not to be used.
     * cells NULL with capacity 0: only whether they are all loaded. KILN_ERR_BUFFER_TOO_SMALL: capacity is less than
     * the box holds. Not cached; the cost grows with the box. */
    KilnResult(KILN_CALL* box)(KilnOwner owner, const KilnQueryBoxRequest* request, uint16_t* cells, uint32_t capacity,
                               KilnQueryBoxResult* out);
} KilnQueriesCellsApi;

#ifdef __cplusplus
}
#endif
#endif

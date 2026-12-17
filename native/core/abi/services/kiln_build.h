/* SPDX-License-Identifier: MIT
 * kiln.build v1: change the world the way the game itself saves and replicates it, so vanilla clients see the result.
 *   1. Voxels: read cells (terrain and building blocks are the same 0.5 m voxel grid), write exact cells through the
 *      engine's own block writer and store commit (the sink every building and terraforming kernel of the game ends
 *      in: saved with the world, replicated to every client), and shape edits built on that (dig, add a material,
 *      flatten, smooth, paint, replace in a box, sphere or cylinder).
 *   2. Props: place entities with the components the game's own building helper gives a placed prop (CurrentTransform,
 *      DisableRandomLootOnDestroy, UsedItem = the item dismantling gives back), list and remove them.
 *   3. Voxels from task threads (since 0.2.0-dev.30.3, at the end of the table): the voxel grid's geometry
 *      (grid_for_session), from any thread but a world's own, under the engine's own write gate between frames. Nothing
 *      here keeps Kiln save regions; see "Voxels from task threads" above the table.
 * Schematics (.kschem), the paste journal, PlaceOnce and the commands live in the managed layer (Kiln.Build).
 * Evidence and engine notes: docs/re/build.md. Usage: docs/kiln/services/build.md.
 *
 * Threads: every function that touches the world runs on the tick thread (Pre/Post or a posted task) and returns
 * KILN_ERR_WRONG_THREAD elsewhere, except the task-thread members at the end of the table; status and the cell math
 * helpers are thread-safe. Managed mods always call from the tick thread.
 *
 * Cells. A KilnVoxel is the engine's own u16: low byte = material (0 = air), high byte = fill 0..255 (255 = solid;
 * partial values place the surface inside the cell). Arrays of cells are x fastest, then y, then z:
 * index = (z * dims[1] + y) * dims[0] + x. Cell (i, j, k) covers world metres
 * [origin + (i, j, k) * cell_size, origin + (i + 1, j + 1, k + 1) * cell_size) (KilnBuildGrid). The engine commits
 * whole 8x8x8 blocks: a write of any box is widened to whole blocks by reading the cells around it first (they are
 * written back unchanged).
 *
 * Persistence. The game itself saves voxel edits only inside player-base build zones (its save writes one terrain blob
 * per base zone; everything else regrows at the next restart). Kiln keeps the chunks its writes touch in its own save
 * regions, which it appends to the game's region list, so the game's save writes them too (see keep/release).
 *
 * Ownership. Voxels have no owner in the engine. Every Kiln edit names an actor (the player it acts for, 0 = Kiln
 * itself) and an origin (mod id) for events and journals; neither is written into the world. Kiln's edits never pass
 * the game's building programs, so kiln.gameplay's protection zones do not apply to them unless the caller sets
 * KILN_BUILD_F_RESPECT_ZONES (then the actor is checked like a player building there). To protect player bases from
 * mistakes, an edit that touches a player base's build zone (the game's BuildZoneSystem base list) is refused unless
 * KILN_BUILD_F_IN_BASES is set, and props
 * that would found a base (templates with BaseIdComponent: flame altars) are refused unless KILN_BUILD_F_ALLOW_ALTARS.
 * The table only grows at the end; check header.size before using a field added later. */
#ifndef KILN_BUILD_H
#define KILN_BUILD_H
#include "../kiln_api.h"
#include "kiln_spawn.h"
#ifdef __cplusplus
extern "C" {
#endif

#define KILN_BUILD_SERVICE "kiln.build"
#define KILN_BUILD_VERSION 1u

typedef uint16_t KilnVoxel;
#define KILN_VOXEL_MATERIAL(v) ((uint8_t)((v) & 0xFFu))
#define KILN_VOXEL_FILL(v) ((uint8_t)(((v) >> 8) & 0xFFu))
#define KILN_VOXEL_MAKE(material, fill) ((KilnVoxel)((((unsigned)(fill) & 0xFFu) << 8) | ((unsigned)(material) & 0xFFu)))
#define KILN_VOXEL_AIR ((KilnVoxel)0)

/* Write / shape / prop flags */
enum {
    KILN_BUILD_F_RESPECT_ZONES = 1u << 0, /* refuse when a kiln.gameplay zone denies `actor` building/terraforming there */
    KILN_BUILD_F_IN_BASES = 1u << 1,      /* allow touching a flame altar's build zone (player bases) */
    KILN_BUILD_F_ALLOW_ALTARS = 1u << 2,  /* props: allow templates with BaseIdComponent (they found a base) */
    KILN_BUILD_F_UNLOADED = 1u << 3,      /* write even where the voxel tiles are not streamed in (not recommended) */
    KILN_BUILD_F_DRY_RUN = 1u << 4,       /* compute and report, write nothing */
    KILN_BUILD_F_TRANSIENT = 1u << 5,     /* gone after the next restart: no Kiln save region, and where the game's save
                                             writes the cells anyway (a base, a chunk another edit keeps) Kiln puts the
                                             earlier cells back at the next start (journal: kiln/data/kiln.build/transient).
                                             Not with KILN_BUILD_F_UNLOADED (INVALID_ARGUMENT); UNAVAILABLE when the
                                             journal is full or cannot be written, or the world's id is unknown */
    KILN_BUILD_F_GAME_SAVE = 1u << 6,     /* write and shape: the game's own rule, no Kiln save region: the game saves
                                             the cells inside base build zones (and in a chunk another edit keeps),
                                             elsewhere they regrow at the next restart (as ShroudForge's
                                             runtime.world.voxel.write and the game's own tools). Needs no
                                             save-region hook; cells of the transient journal it sets are taken out of it as
                                             a kept write's are. Since 0.2.0-dev.31.18 (an older kiln.build ignores the bit and
                                             keeps the chunks). Not with KILN_BUILD_F_TRANSIENT (INVALID_ARGUMENT) */
};

/* KilnBuildResult.flags */
enum {
    KILN_BUILD_R_CHANGED = 1u << 0,   /* at least one cell differed and was written */
    KILN_BUILD_R_VERIFIED = 1u << 1,  /* the cells read back equal to what was written */
    KILN_BUILD_R_ZONE = 1u << 2,      /* refused: a protection zone (zone = its id) */
    KILN_BUILD_R_BASE = 1u << 3,      /* refused: the box touches a player base (no KILN_BUILD_F_IN_BASES) */
    KILN_BUILD_R_NOT_LOADED = 1u << 4,/* refused: voxel tiles of the box are not streamed in */
    KILN_BUILD_R_DRY_RUN = 1u << 5,
    KILN_BUILD_R_KEPT = 1u << 6,      /* the touched chunks are in Kiln's save regions (the game saves them) */
};

typedef struct KilnBuildGrid {
    uint32_t size;          /* in: sizeof(KilnBuildGrid) */
    uint32_t level;         /* the engine's edit level (6 on svn 1285601) */
    double cell_size;       /* metres per cell edge (0.5) */
    KilnVec3 origin;        /* world position of cell (0, 0, 0)'s low corner */
    int32_t cells_min[3];   /* valid cells: [cells_min, cells_max) per axis (y has no engine bound; Kiln uses 0..8192) */
    int32_t cells_max[3];
    uint32_t tile_cells[2]; /* streaming tile size in cells (x, z) */
    uint32_t tiles[2];      /* tile counts (x, z) */
    uint32_t block;         /* commit granularity in cells (8) */
    uint32_t reserved;
} KilnBuildGrid;

typedef struct KilnBuildResult {
    uint32_t size;            /* in: sizeof(KilnBuildResult) */
    uint32_t flags;           /* KILN_BUILD_R_* */
    uint64_t cells_changed;   /* cells whose value changed */
    uint32_t blocks_written;  /* 8x8x8 blocks committed */
    uint32_t zone;            /* KILN_BUILD_R_ZONE: the denying zone */
    int32_t box_origin[3];    /* the cell box the edit covered (before widening to blocks) */
    uint32_t box_dims[3];
    double milliseconds;      /* time inside the engine's writer */
} KilnBuildResult;

typedef struct KilnBuildWrite {
    uint32_t size;          /* in: sizeof(KilnBuildWrite) */
    uint32_t flags;         /* KILN_BUILD_F_* */
    int32_t origin[3];      /* cell coordinates of the box's low corner */
    uint32_t dims[3];       /* box size in cells (each 1..4096; at most 2^22 cells) */
    const KilnVoxel* cells; /* dims[0]*dims[1]*dims[2] cells, x fastest */
    const uint8_t* mask;    /* optional, same layout: 0 = keep the world's cell there */
    KilnEntity actor;       /* who the edit is for (0 = Kiln); zone checks with RESPECT_ZONES */
    uint32_t reserved;
    KilnStr origin_mod;     /* mod id, for events */
} KilnBuildWrite;

/* Shape edits */
enum {
    KILN_BUILD_OP_DIG = 1,     /* remove: cells inside become air (fill falls off smoothly at the boundary) */
    KILN_BUILD_OP_ADD = 2,     /* add `material`: cells inside get fill 255, the boundary partial */
    KILN_BUILD_OP_FLATTEN = 3, /* inside the shape's x/z footprint: solid (material, or the column's own) up to
                                  level_y, air above; the shape's y extent limits how far it digs/fills */
    KILN_BUILD_OP_SMOOTH = 4,  /* blur the fill field inside (3x3x3, `strength` 0..1 per pass, `passes` 1..8) */
    KILN_BUILD_OP_PAINT = 5,   /* change the material of non-air cells inside, keep their fill */
    KILN_BUILD_OP_REPLACE = 6, /* cells of material `from_material` inside become `material` (fill kept) */
};
enum {
    KILN_BUILD_SHAPE_BOX = 1,      /* center + half extents */
    KILN_BUILD_SHAPE_SPHERE = 2,   /* center + radius (half.x) */
    KILN_BUILD_SHAPE_CYLINDER = 3, /* vertical: center + radius (half.x) + half height (half.y) */
};

typedef struct KilnBuildShape {
    uint32_t size;         /* in: sizeof(KilnBuildShape) */
    uint32_t flags;        /* KILN_BUILD_F_* */
    uint32_t op;           /* KILN_BUILD_OP_* */
    uint32_t shape;        /* KILN_BUILD_SHAPE_* */
    KilnVec3 center;       /* metres */
    KilnVec3 half;         /* metres: box half extents; sphere radius in x; cylinder radius in x, half height in y */
    double level_y;        /* FLATTEN: surface height (metres); NaN = center.y */
    float strength;        /* SMOOTH: 0..1 */
    uint32_t passes;       /* SMOOTH: 1..8 */
    uint8_t material;      /* ADD / PAINT / REPLACE / FLATTEN fill material (0 = FLATTEN keeps each column's) */
    uint8_t from_material; /* REPLACE */
    uint8_t reserved[2];
    KilnEntity actor;
    KilnStr origin_mod;
} KilnBuildShape;

/* Props */
typedef struct KilnBuildProp {
    uint32_t size;          /* in: sizeof(KilnBuildProp) */
    uint32_t flags;         /* KILN_BUILD_F_* */
    KilnGuid template_guid; /* used when not all zero */
    KilnStr template_name;  /* else: a template name (kiln.spawn lookup), or an item debug name whose placedEntity is
                               the template (e.g. "Prop_Storage_24_T1_Box" or the item that places it) */
    KilnVec3 position;      /* metres, exact */
    float rotation[4];      /* quaternion x, y, z, w (all zero = identity) */
    uint32_t item_id;       /* UsedItem: what dismantling gives back. 0 = the item that places the template, when
                               known; ~0u = none */
    KilnEntity actor;
    KilnStr origin_mod;
    /* Since 0.2.0-dev.32.17, read when size covers it (a request of offsetof(KilnBuildProp, scale) bytes is the older
     * record). The prop's absolute uniform scale, the one prop_info reads back; 0 = the template's own scale, untouched
     * (a template may have its own, as 1.4). Uniform because the game builds a prop's collider once, when the prop is
     * made, from the scale's x alone (its INIT programs static_collider / static_collider_client), and its own
     * scale_init sets x, y and z from one float (ScaleComponent.uniformScale, which Kiln sets too when the prop has
     * one). Finite and above 0, else KILN_ERR_INVALID_ARGUMENT (no upper limit: a huge scale is the caller's to judge);
     * a value needs the kiln.caps row build.prop_scale (else KILN_ERR_UNAVAILABLE). The game's save keeps no scale:
     * the prop loads at its template's own after a restart. */
    float scale;
    uint32_t reserved;      /* 0, else KILN_ERR_INVALID_ARGUMENT */
} KilnBuildProp;

typedef struct KilnBuildPropInfo {
    uint32_t size;          /* in: sizeof(KilnBuildPropInfo) */
    KilnEntity entity;
    KilnGuid template_guid;
    KilnVec3 position;
    float rotation[4];
    float scale[3];
    uint32_t item_id;       /* its UsedItem, 0 = none */
    uint32_t kind;          /* KILN_TEMPLATE_* (kiln.spawn's) */
    uint32_t flags;         /* KILN_BUILD_PROP_* */
    char name[128];         /* template name */
} KilnBuildPropInfo;

/* KilnBuildPropInfo.flags */
enum {
    KILN_BUILD_PROP_PLACED = 1u << 0,   /* has UsedItem: a building prop (placed by a player or by Kiln) */
    KILN_BUILD_PROP_ALTAR = 1u << 1,    /* has BaseIdComponent (flame altar) */
    KILN_BUILD_PROP_SAVED = 1u << 2,    /* its template is saved by the game (no DoNotSave) */
};

/* props_in_box filters */
enum {
    KILN_BUILD_PROPS_PLACED = 1u << 0,  /* only building props (UsedItem) */
    KILN_BUILD_PROPS_SAVED = 1u << 1,   /* only templates the game saves */
    KILN_BUILD_PROPS_ALL = 1u << 2,     /* every entity with a transform (creatures and players excluded) */
};

/* Player bases: the game's own base build zones (BuildZoneSystem, rebuilt by the server every step) */
typedef struct KilnBuildBase {
    uint32_t size;      /* in: sizeof(KilnBuildBase) */
    KilnEntity altar;   /* the flame altar that owns the zone */
    KilnVec3 center;    /* centre of the build zone (metres) */
    KilnVec3 half;      /* half its size */
    uint32_t abandoned;
    uint32_t reserved;
} KilnBuildBase;

/* KilnBuildZoneQuery.result (since 0.2.0-dev.32.17) */
enum {
    KILN_BUILD_ZONE_LENIENT = 1u << 0, /* no_build box crosses one of the world's no-build zones (the game's
                                          CursorFlag lenient no-build, 0x10, where its cursor settings do not waive it) */
    KILN_BUILD_ZONE_STRICT = 1u << 1,  /* no_build box crosses a no-build zone around NPCs (strict no-build, 0x20) */
    KILN_BUILD_ZONE_OUTSIDE = 1u << 2, /* a corner of bounds lies outside the world's playable area (0x2) */
};

/* The game's own placement-zone checks for a box, as its build cursor runs them before it places an item (since
 * 0.2.0-dev.32.17, zone_query): the no-build zones (its dynamic and no-build zone lists, with the zone kinds the cursor
 * checks for a placed item, sigdb build/cursor.no_build_kinds; terraforming tools check fewer) and the playable area.
 * The caller computes the boxes the cursor would and applies the item's own settings: bounds is the item's placement
 * box (equipment.placementAABBmin/max at the position and rotation), no_build that box grown by the item's
 * equipment.placementNoBuildZones shapes; equipment.checkInhibitBuild says which bits refuse (None: neither, Lenient:
 * STRICT, Strict: both). */
typedef struct KilnBuildZoneQuery {
    uint32_t size;          /* in: sizeof(KilnBuildZoneQuery) */
    uint32_t result;        /* out: KILN_BUILD_ZONE_*; 0 = every check passed */
    KilnVec3 no_build_min;  /* in: the box tested against the no-build zones (metres, min <= max) */
    KilnVec3 no_build_max;
    KilnVec3 bounds_min;    /* in: both corners must lie in the playable area (metres, min <= max) */
    KilnVec3 bounds_max;
} KilnBuildZoneQuery;

typedef struct KilnBuildStatus {
    uint32_t size;          /* in: sizeof(KilnBuildStatus) */
    uint8_t read;           /* 1: voxel reads work on this build */
    uint8_t write;          /* 1: voxel writes work */
    uint8_t props;          /* 1: prop placement works */
    uint8_t world;          /* 1: the server world runs and the voxel world was found */
    uint64_t reads, writes, cells_read, cells_written, blocks_written, props_placed, props_removed, refused;
    char detail[160];       /* why something is off; NUL-terminated */
    uint8_t persist;        /* 1: Kiln's save regions are hooked into the game's save */
    uint8_t reserved[7];
    uint64_t kept_chunks;   /* 16 m chunks in Kiln's save regions */
    uint64_t saves_seen;    /* world saves whose region list Kiln extended */
    uint64_t boxes_added;   /* region boxes appended over all saves */
} KilnBuildStatus;

/* One 16 m chunk of Kiln's save regions (kept_chunks, since 0.2.0-dev.33.2). */
typedef struct KilnBuildKeptChunk {
    int32_t chunk[3];  /* chunk coordinates: the chunk's cells are [32 * chunk, 32 * chunk + 32) on each axis (16 m at the
                          0.5 m cell size; kiln.build's grid says the cell size) */
    uint32_t flags;    /* KILN_BUILD_KEPT_* */
} KilnBuildKeptChunk;
enum {
    /* The game's own region list was read at the last world save since this world loaded, so KILN_BUILD_KEPT_IN_BASE says
     * something. Without it nothing is known about bases yet (no save ran, or its list could not be read). */
    KILN_BUILD_KEPT_BASE_KNOWN = 1u << 0,
    /* Valid with BASE_KNOWN: the game's own entries of that save (the bases' zones) save this chunk whole, so Kiln adds no
     * box (and no Flame Altar) for it; without it Kiln's boxes save it. The list of a later save may differ (a base that
     * moved, shrank or went). */
    KILN_BUILD_KEPT_IN_BASE = 1u << 1,
};

/* ======================================================================= Voxels from task threads ====== */
/* Since 0.2.0-dev.30.3 (the version stays 1): check header.size for each member and the kiln.caps row
 * build.voxel_grid_tasks (it says why not). These members read the SERVER world's voxel grid (a dedicated server, or a
 * client while it hosts) from any thread but a world's own, the way the game's own systems see it between frames: the
 * caller passes its own KilnOwner (the engine gate's busy latch is per owner) and names the server world session it
 * expects (kiln.world's game_world_session(KILN_WORLD_SERVER)), Kiln takes the
 * engine's own write gate without waiting (kiln.internal.engine), copies what it needs twice and compares, releases the
 * gate and checks the session again. Nothing waits, posts work to a tick or keeps Kiln save regions.
 * Results (the KILN_ECS_ERR_* codes are kiln_world.h's; include it to name them):
 *   KILN_OK                    done
 *   KILN_ERR_INVALID_ARGUMENT  a NULL or short record, owner 0, expected_session 0, an id that is empty, has a NUL or is
 *                              over 15 bytes
 *   KILN_ERR_NOT_FOUND         no grid of that id (the only one is "voxel")
 *   KILN_ERR_UNAVAILABLE       off on this build (build.voxel_grid_tasks says why), no server world in this process, not
 *                              the local authority (a client joined to another machine's world), or the server world is
 *                              stopping
 *   KILN_ECS_ERR_STALE         expected_session is not the live server world session, or it changed during the call
 *   KILN_ECS_ERR_BUSY          the engine holds its gate (every frame does), another Kiln thread holds it, this owner's
 *                              busy refusal earlier in the same server step, a call from the server tick, or the voxel
 *                              world is not ready yet (starting, streaming, or it moved between the two copies): try
 *                              again later
 *   KILN_ECS_ERR_UNREADABLE    a copy of the voxel world faulted */
typedef struct KilnBuildGridSpec {
    uint32_t size;         /* in: sizeof(KilnBuildGridSpec) */
    uint32_t reserved;
    char id[16];           /* the grid's id, NUL-terminated: "voxel" */
    double origin[3];      /* world position (metres) of cell (0, 0, 0)'s low corner */
    double cell_size[3];   /* metres per cell edge, per axis (0.5) */
    uint64_t maximum[3];   /* cells per axis, [0, maximum): x and z the streaming grid's extent (20480 on the current
                              builds), y 2^31 - 8 (the engine has no y bound; KilnBuildGrid's 8192 is Kiln's own) */
} KilnBuildGridSpec;

/* Block queries and controlled breaking. Since 0.2.0-dev.30.6. All three rows are server tick only.
 * Provenance compares with the shipped world, NOT ownership: a ruin rebuilt with the same material is Natural.
 * A building's fill byte is paint, so fill=0 is still a building. Metadata/damage -1 means unknown.
 * Missing qualified engine seams refuse; no unrestricted editing fallback. */
enum { KILN_BUILD_BLOCK_AIR = 0, KILN_BUILD_BLOCK_TERRAIN = 1, KILN_BUILD_BLOCK_BUILDING = 2 };
enum { KILN_BUILD_PROVENANCE_UNKNOWN = -1, KILN_BUILD_PROVENANCE_PLAYER = 0, KILN_BUILD_PROVENANCE_NATURAL = 1 };
enum {
    KILN_BUILD_BLOCK_NONE = 0, KILN_BUILD_BLOCK_SYMBOL_MISSING = 1,
    KILN_BUILD_BLOCK_WRONG_SIDE = 4, KILN_BUILD_BLOCK_OFFLINE = 8, KILN_BUILD_BLOCK_NO_SESSION = 9,
    KILN_BUILD_BLOCK_INVALID = 16, KILN_BUILD_BLOCK_WRONG_THREAD = 17, KILN_BUILD_BLOCK_NOT_LOADED = 18,
    KILN_BUILD_BLOCK_ZONE = 19, KILN_BUILD_BLOCK_BASE = 20, KILN_BUILD_BLOCK_FAULTED = 21,
    KILN_BUILD_BLOCK_UNVERIFIED = 22,
    KILN_BUILD_BLOCK_DAMAGE_MAP_FULL = 24, /* retry after terrain damage expires; not an engine fault */
    KILN_BUILD_BLOCK_DROP_FAILED = 25 /* cells verified removed, but not all loot pickups spawned; never retry the edit */
};
enum { KILN_BUILD_FIND_PLAYER_TERRAIN = 1u, KILN_BUILD_FIND_TERRAIN = 2u };
typedef struct KilnBuildBlockInfo {
    uint32_t size, refusal;       /* in: sizeof record; out: KILN_BUILD_BLOCK_* refusal */
    uint32_t kind, material, fill; /* material: raw voxel id, 128..255 for buildings; fill: raw high byte */
    int32_t provenance;          /* KILN_BUILD_PROVENANCE_*; Unknown when baked cells cannot be read */
    int32_t hardness, health, damage; /* hardness 0..4, 5 Unbreakable; health points; damage 0..255 or -1 */
    uint32_t reserved;
    KilnVec3 center;             /* centre of the cell in world metres */
} KilnBuildBlockInfo;
enum {
    KILN_BUILD_BREAK_INSTANT = 1u, KILN_BUILD_BREAK_DROPS = 2u,
    KILN_BUILD_BREAK_WORLD = 4u,  /* include natural and unknown-provenance BUILDINGS only */
    KILN_BUILD_BREAK_TERRAIN = 8u, /* include player-placed terrain only; natural/unknown terrain always spared */
    KILN_BUILD_BREAK_PROTECTED_SPHERE = 16u /* sphere selection, with building radius shrunk off protected cells */
};
enum {
    KILN_BUILD_BREAK_R_MAY_HAVE_CHANGED = 1u, /* damage mutator/writer entered: partial changes possible; no rollback */
    KILN_BUILD_BREAK_R_VERIFIED = 2u         /* removed is verified by readback; otherwise it is a lower bound */
};
typedef struct KilnBuildBreak {
    uint32_t size, flags;       /* KILN_BUILD_BREAK_*; unknown bits refused */
    int32_t origin[3];
    uint32_t dims[3];           /* loaded exact cell box, at most 4096 cells total */
    int32_t damage[5];          /* 0..100000 by hardness; all zero = T4 pickaxe: 100,100,95,60,50 */
    uint32_t reserved;
    uint8_t materials[32];      /* bitset of RAW voxel ids; all zero = all breakable materials */
    const uint8_t* selection;   /* optional byte per cell: zero leaves it alone (x fastest, then y, z) */
    KilnEntity actor;
    uint32_t build_flags;       /* KILN_BUILD_F_* except UNLOADED/ALLOW_ALTARS; usual zone/base/persistence rules */
    KilnStr origin_mod;
    double terrain_health_scale; /* material-health multiplier for accumulated terrain hits; 0 defaults to 1; (0,1e6] */
    double terrain_heal_seconds; /* forget terrain damage after this inactivity; 0 defaults to 20; (0,86400] */
    KilnVec3 sphere_center;      /* PROTECTED_SPHERE: metres; selection clips to the original sphere */
    double sphere_radius;       /* >0; protection scan must fit 4096 cells, including sphere_margin */
    double sphere_margin;       /* >=0; scan radius+margin, shrink building radius to nearest protected centre-margin */
    double sphere_minimum;      /* >=0; skip buildings if shrunk radius is below this; terrain uses original sphere */
} KilnBuildBreak;
typedef struct KilnBuildBreakResult {
    uint32_t size, refusal, flags, reserved;
    uint64_t considered, damaged, removed, dropped;
    uint64_t protected_cells, unknown_cells, unbreakable_cells, excluded_cells;
    KilnBuildResult write;      /* underlying writer report; cells_changed may be PLANNED on a failed write */
} KilnBuildBreakResult;

/* ==================================================================== Prepared block writes (write_blocks) ====== */
/* Since 0.2.0-dev.32.18 (the version stays 1; check header.size and the kiln.caps row build.patches). The caller hands
 * whole commit blocks (KilnBuildGrid.block cells per edge, each block at a multiple of it), each with its new cells and,
 * per cell, whether to leave it, write it, or write it only while the world still holds an expected value (a cell
 * compare-and-write: a mismatched cell is left as it is and counted in cells_kept if it differs from the new value;
 * the rest of its block is still written). One call, per block in order: read the block, set its cells, commit the block once
 * when a cell changed (the store commit write uses), read it back. Kiln save regions are kept once for the call.
 * write's rules: zones (RESPECT_ZONES, `actor`) and player bases (unless IN_BASES) are checked on each block's changed
 * cells before anything commits, and a refusal writes nothing; TRANSIENT and GAME_SAVE as for write. Without UNLOADED
 * the call stops at the first block whose streaming tiles are not loaded. A compare-and-write always needs loaded
 * tiles. When a block needs tiles, the call asks for them (as ready does) and reports the blocks before it as done
 * with KILN_BUILD_R_NOT_LOADED: call again for the rest in a later step.
 * Results:
 *   KILN_OK                    `done` blocks were done (all of them unless KILN_BUILD_R_NOT_LOADED)
 *   KILN_ERR_INVALID_ARGUMENT  a short record, edge not the grid's block, an origin off the block grid, out of write's
 *                              bounds or given twice, a NULL array the call needs, a mode above EXPECT, DRY_RUN, a
 *                              reserved field not 0, TRANSIENT with UNLOADED or GAME_SAVE
 *   KILN_ERR_WRONG_THREAD      not the tick thread
 *   KILN_ERR_UNAVAILABLE       writes are off, no server world runs, the save-region hook is missing for a kept write,
 *                              or the transient journal refused (status.detail says why); nothing was written
 *   KILN_ERR_REVOKED           a zone or a base refused block `at` (flags ZONE or BASE, zone = the zone or altar);
 *                              nothing was written
 *   KILN_ERR_INTERNAL          a read, commit or save-region registration faulted. A commit fault disables writes and
 *                              sets `at` to the faulted block (which may be partly committed; its `before` is filled).
 *                              Otherwise `at` is UINT32_MAX. The first `done` blocks have before/after filled. */
enum {
    KILN_BUILD_CELL_LEAVE = 0,  /* not written, not compared: the world's cell stays */
    KILN_BUILD_CELL_WRITE = 1,  /* written */
    KILN_BUILD_CELL_EXPECT = 2, /* written only while the world holds `expected` there; otherwise left (cells_kept) */
};
typedef struct KilnBuildBlockWrite {
    uint32_t size;             /* in: sizeof(KilnBuildBlockWrite) */
    uint32_t flags;            /* KILN_BUILD_F_* (not DRY_RUN) */
    uint32_t edge;             /* cells per block edge: KilnBuildGrid.block */
    uint32_t count;            /* blocks; 0 is a call that does nothing */
    const int32_t* origins;    /* count * 3: each block's low corner (cell coordinates, multiples of edge), distinct */
    const KilnVoxel* cells;    /* count * edge^3, block after block, each x fastest: the new values */
    const uint8_t* modes;      /* optional, same layout: KILN_BUILD_CELL_*; NULL = every cell WRITE (EXPECT when
                                  `expected` is given) */
    const KilnVoxel* expected; /* same layout; needed when a cell's mode is EXPECT, else may be NULL */
    KilnVoxel* before;         /* optional out, same layout: each block the call read, as it read it */
    KilnVoxel* after;          /* optional out, same layout: each done block as read back after its commit (as read
                                  before if unchanged, or as written if the read-back failed) */
    KilnEntity actor;          /* who the edit is for (0 = Kiln); zone checks with RESPECT_ZONES */
    uint32_t reserved;         /* 0 */
    KilnStr origin_mod;        /* mod id, for events */
} KilnBuildBlockWrite;
typedef struct KilnBuildBlockResult {
    uint32_t size;           /* in: sizeof(KilnBuildBlockResult) */
    uint32_t flags;          /* KILN_BUILD_R_*: CHANGED, VERIFIED (every committed block read back as set; also set
                                when none was committed), ZONE, BASE, NOT_LOADED (stopped at a block not loaded), KEPT */
    uint32_t done;           /* blocks done, the first ones in order: committed, or nothing in them to change */
    uint32_t blocks_written; /* blocks committed */
    uint64_t cells_changed;  /* cells changed in done blocks (planned if read-back failed; 0 on a refusal) */
    uint64_t cells_kept;     /* EXPECT cells left because the world held another value (not already the new one) */
    uint32_t zone;           /* ZONE: the denying zone; BASE: the base's flame altar */
    uint32_t at;             /* REVOKED: the first block refused; INTERNAL: the block whose commit faulted (UINT32_MAX:
                                none); otherwise `done` */
    double milliseconds;     /* time inside the engine's writer */
} KilnBuildBlockResult;

/* ---- Prop extents (since 0.2.0-dev.33.3, api-geometry; capabilities build.prop_model_bounds,
 * build.props_overlap). A prop is a top-level entity with all loaded entities whose parent chain reaches it (its parts).
 * Its model extent is the closed world box (metres, +Y up) enclosing every part's model box: the eight corners of
 * keen::RenderModel.boundingBox (kiln.internal.model_ref) moved by that part's own CurrentTransform (scale per axis, then
 * rotation, then position). Unknown is never empty: a part whose model or placement is not
 * known leaves the extent unknown (flags without KILN_BUILD_GEO_MODEL, model_reason says why); a prop known to draw no
 * model has KILN_BUILD_GEO_MODEL_NONE instead. ---- */
enum {
    KILN_BUILD_EXTENT_MODEL = 1u,     /* the parts' model boxes */
    KILN_BUILD_EXTENT_COLLIDER = 2u,  /* authored collider shapes at current poses, independent of physics registration */
};

/* KilnBuildPropGeometry.flags */
enum {
    KILN_BUILD_GEO_MODEL = 1u << 0,          /* model_min/max: the complete model extent */
    KILN_BUILD_GEO_COLLIDER = 1u << 1,       /* the complete authored collider extent */
    KILN_BUILD_GEO_VISIBLE_KNOWN = 1u << 2,  /* KILN_BUILD_GEO_VISIBLE is known */
    KILN_BUILD_GEO_VISIBLE = 1u << 3,        /* some part draws known geometry and is known not hidden (Hide.isHidden) */
    KILN_BUILD_GEO_MATCH_MODEL = 1u << 4,    /* props_overlapping: the model extent meets the box */
    KILN_BUILD_GEO_MATCH_COLLIDER = 1u << 5, /* props_overlapping: the collider extent meets the box */
    KILN_BUILD_GEO_MODEL_NONE = 1u << 6,     /* known: no part has a model (no extent, not unknown) */
    KILN_BUILD_GEO_COLLIDER_NONE = 1u << 7,  /* known: no part has a collider shape */
};

/* KilnBuildPropGeometry.model_reason (0 when that extent is known) */
enum {
    KILN_BUILD_GEO_REASON_NONE = 0,
    KILN_BUILD_GEO_REASON_NO_MODEL_DATA = 1, /* this process has no RenderModel resources (a dedicated server) */
    KILN_BUILD_GEO_REASON_LAYOUT = 2,        /* kiln.types lacks the RenderModel layout, or the bytes disagree */
    KILN_BUILD_GEO_REASON_NOT_READY = 3,     /* kiln.gamedata / kiln.assets / kiln.types not ready yet */
    KILN_BUILD_GEO_REASON_MODEL_MISSING = 4, /* a part names a model that is no resident RenderModel here */
    KILN_BUILD_GEO_REASON_UNPLACED = 5,      /* a part with a model has no readable CurrentTransform */
    KILN_BUILD_GEO_REASON_RESOLVER = 6,      /* kiln.internal.model_ref is not loaded (kiln.visuals) */
    KILN_BUILD_GEO_REASON_BAD_POSE = 7,      /* a part's transform or box is not finite */
    KILN_BUILD_GEO_REASON_PARTS = 8,         /* a part changed incarnation or its parent chain could not be followed */
    KILN_BUILD_GEO_REASON_UNQUALIFIED = 9,   /* no qualified reading of this extent on this build */
    KILN_BUILD_GEO_REASON_COLLIDER = 10,     /* invalid or unsupported shape, mode, slot or template */
};

typedef struct KilnBuildPropGeometry {
    uint32_t size;               /* in: sizeof(KilnBuildPropGeometry) = 288 */
    uint32_t flags;              /* KILN_BUILD_GEO_* */
    KilnBuildPropInfo prop;      /* as prop_info; prop.size is set to sizeof(KilnBuildPropInfo) */
    /* One extent per reply. The original field names and stride stay unchanged.
     * For COLLIDER queries these slots hold the collider corners and its reason.
     * Model and visibility bits are then clear. */
    double model_min[3], model_max[3];
    uint32_t model_reason;       /* KILN_BUILD_GEO_REASON_* */
    uint32_t parts;              /* the entity and its loaded descendants that were measured */
    uint32_t incarnation;        /* the entity's server-storage incarnation (world.entity_incarnation), 0 = unknown */
} KilnBuildPropGeometry;

typedef struct KilnBuildOverlapQuery {
    uint32_t size;      /* sizeof(KilnBuildOverlapQuery) = 64 */
    uint32_t extent;    /* KILN_BUILD_EXTENT_* */
    uint32_t filter;    /* KILN_BUILD_PROPS_* (as props_in_box) */
    uint32_t reserved;  /* 0 */
    KilnVec3 min, max;  /* the closed box, metres; min <= max on every axis (a point is allowed) */
} KilnBuildOverlapQuery;

/* KilnBuildOverlapResult.incomplete: why complete is 0 (any number of bits) */
enum {
    KILN_BUILD_OVERLAP_MODEL_UNKNOWN = 1u << 0,    /* some candidate's model extent is unknown */
    KILN_BUILD_OVERLAP_COLLIDER_UNKNOWN = 1u << 1, /* some candidate's authored collider extent is unknown */
    KILN_BUILD_OVERLAP_UNLOADED = 1u << 2,         /* a scene or terrain cell of the box is not loaded now */
    KILN_BUILD_OVERLAP_UNPROVED = 1u << 3,         /* residency could not be checked (queries.collider_residency off,
                                                      kiln.queries missing, out of the world grid or not between steps) */
    KILN_BUILD_OVERLAP_FILTER = 1u << 5,           /* a candidate's save flags could not be checked */
    KILN_BUILD_OVERLAP_PARTS = 1u << 4,            /* an entity's parent chain could not be followed */
};

typedef struct KilnBuildOverlapResult {
    uint32_t size;       /* in: sizeof(KilnBuildOverlapResult) = 24 */
    uint32_t complete;   /* 1: all loaded candidates decided and the requested cells resident, never proof of clearance */
    uint32_t incomplete; /* KILN_BUILD_OVERLAP_* (0 when complete) */
    uint32_t scanned;    /* top-level candidates examined */
    uint32_t count;      /* matches; more than capacity = KILN_ERR_BUFFER_TOO_SMALL (ask again with count) */
    uint32_t undecided;  /* candidates whose requested extents could neither match nor be ruled out */
} KilnBuildOverlapResult;

/* ---- Live Solid VoxelStore dynamic-expansion telemetry (since 0.2.0-dev.33.10, voxel_store_stats).
 * Any thread: read-only snapshot used by Kiln.Network admission/handshake and diagnostics. ---- */
typedef struct KilnBuildVoxelStoreStats {
    uint32_t size;                  /* in: sizeof(KilnBuildVoxelStoreStats) = 120 */
    uint32_t dynamic_enabled;       /* 1 if dynamic Solid VoxelStore expansion is installed and active */
    uint32_t server_chunks;         /* live chunk count in server Solid VoxelStore */
    uint32_t server_pool_count;     /* 0 = none, 1 = primary 38 MiB only, >1 = dynamically expanded */
    uint32_t server_pending_mips;   /* queued coarse-mip rebuild keys on server Solid VoxelStore */
    uint32_t client_chunks;         /* live chunk count in client Solid VoxelStore */
    uint32_t client_pool_count;     /* 0 = none, 1 = primary 38 MiB only, >1 = dynamically expanded */
    uint32_t client_pending_mips;   /* queued coarse-mip rebuild keys on client Solid VoxelStore */
    uint64_t server_used_payload;   /* server stats[0]: sum of tlsf_block_size(ptr) */
    uint64_t server_true_physical;  /* server stats[0] + liveAllocCount*8 + 0x1988 + poolCount*0x10 */
    uint64_t server_capacity_bytes; /* server stats[10]: primary + all added dynamic pools */
    uint64_t client_used_payload;   /* client stats[0] */
    uint64_t client_true_physical;  /* client true physical occupancy (including TLSF headers) */
    uint64_t client_capacity_bytes; /* client stats[10]: primary + all added dynamic pools */
    uint64_t os_safe_headroom;      /* current OS safe memory headroom in bytes */
    uint64_t configured_max_bytes;  /* 0 = uncapped; else voxelStoreMaxMiB << 20 */
    uint64_t os_total_phys;         /* total physical RAM reported by OS (0 if unavailable) */
    uint64_t os_avail_phys;         /* available physical RAM reported by OS (0 if unavailable) */
    uint32_t server_active;         /* 1 if a live server Solid VoxelStore is currently tracked */
    uint32_t client_active;         /* 1 if a live client Solid VoxelStore is currently tracked */
} KilnBuildVoxelStoreStats;

/* Damage follows the game's mining setting: floor(255*damage[hardness]/health) per hit, healing after 20 seconds;
 * cracks and drops require their qualified engine seams. INSTANT still spares Unbreakable. Drops use each material's
 * reflected item/rate, with fractional volume per owner and server session (legacy calls use the service owner).
 * Building cells contribute 1; terrain contributes fill/255. Drops spawn at the protected sphere's centre or box centre
 * only after exact verified success. Any requested unavailable mode refuses ALL before mutation. A pickup failure returns
 * UNAVAILABLE/DROP_FAILED with verified removal and actual delivered item counts; later breaks remain enabled.
 * No compensation: once the writer starts, errors may leave committed blocks. Never retry a DROP_FAILED edit.
 * Normal policy preflight refuses the complete box, not a best-effort subset. */
typedef struct KilnBuildApi {
    KilnServiceHeader header; /* { sizeof(KilnBuildApi), KILN_BUILD_VERSION } */

    /* any thread */
    KilnResult(KILN_CALL* status)(KilnBuildStatus* out);

    /* ---- voxels (tick) ---- */
    /* Grid geometry. UNAVAILABLE before the world runs. */
    KilnResult(KILN_CALL* grid)(KilnBuildGrid* out);
    /* KILN_OK when every streaming tile under the box is loaded. Otherwise asks the game for the missing tiles (a
     * dedicated server streams only around players and bases; asked tiles arrive within a few seconds) and returns
     * UNAVAILABLE: call again in a later step. write/shape refuse (KILN_BUILD_R_NOT_LOADED) and ask the same way. */
    KilnResult(KILN_CALL* ready)(const int32_t origin[3], const uint32_t dims[3]);
    /* Reads cells (capacity in cells). NOT_FOUND-free: cells outside the grid read as the engine returns them (below
     * y = 0 solid). UNAVAILABLE when a tile is not loaded (the cells are still filled). */
    KilnResult(KILN_CALL* read)(const int32_t origin[3], const uint32_t dims[3], KilnVoxel* out, size_t capacity);
    /* Writes cells through the engine's writer; *result reports what changed and whether it read back equal. */
    KilnResult(KILN_CALL* write)(const KilnBuildWrite* write, KilnBuildResult* result);
    /* The cell box a shape edit touches (for journals: read it before calling shape). */
    KilnResult(KILN_CALL* shape_box)(const KilnBuildShape* shape, int32_t origin[3], uint32_t dims[3]);
    /* Runs a shape edit (read box, compute, write). */
    KilnResult(KILN_CALL* shape)(const KilnBuildShape* shape, KilnBuildResult* result);

    /* ---- props (tick) ---- */
    /* Places a prop. Since 0.2.0-dev.32.17 at KilnBuildProp.scale when it is not 0 (absolute; row build.prop_scale). */
    KilnResult(KILN_CALL* prop_place)(const KilnBuildProp* prop, KilnEntity* out);
    /* Destroys a prop (any non-player entity that is not a creature or villager). */
    KilnResult(KILN_CALL* prop_remove)(KilnEntity entity);
    /* Entities whose position lies in [min, max] (metres), filtered (KILN_BUILD_PROPS_*), nearest to the box centre
     * first. *count = all matches; up to capacity written. */
    KilnResult(KILN_CALL* props_in_box)(KilnVec3 min, KilnVec3 max, uint32_t filter, KilnBuildPropInfo* out,
                                        size_t capacity, size_t* count);
    KilnResult(KILN_CALL* prop_info)(KilnEntity entity, KilnBuildPropInfo* out);

    /* ---- bases (tick) ---- */
    KilnResult(KILN_CALL* bases)(KilnBuildBase* out, size_t capacity, size_t* count);

    /* ---- items (thread-safe once the world ran) ---- */
    /* The voxel material an item places (building material items: "Stone Block" ...); 0 = none / unknown. */
    uint32_t(KILN_CALL* item_material)(uint32_t item_id);
    /* The template an item places (prop items); NOT_FOUND when it places none. */
    KilnResult(KILN_CALL* item_template)(uint32_t item_id, KilnGuid* out);

    /* ---- save regions (tick) ----
     * The game saves voxel edits only inside player-base build zones; everything else reverts at the next restart.
     * Kiln adds the 16 m chunks its own writes touch (unless KILN_BUILD_F_TRANSIENT) to the region list the game's save
     * writes, so they are saved like a base. keep() adds a box by hand (then the players' own digging there is kept
     * too); release() forgets the chunks inside a box (they revert at the next restart unless a base covers them). */
    KilnResult(KILN_CALL* keep)(const int32_t origin[3], const uint32_t dims[3]);
    KilnResult(KILN_CALL* release)(const int32_t origin[3], const uint32_t dims[3], uint64_t* released);
    /* Appended dev.29, v1: shared Terrain/recovery allowance on the tick thread. Inspect header.size before use.
     * reserve: OK admits conservative read/write cell costs in this server step (32768/4096); otherwise try next step.
     * charge: elapsed synchronous work in milliseconds; stop admission after 2 ms. Calls are not preemptible.
     * These are used by Kiln.Terrain and native transient recovery; keep/release metadata has no voxel cell cost. */
    KilnResult(KILN_CALL* terrain_budget_reserve)(uint32_t read_cells, uint32_t write_cells);
    void(KILN_CALL* terrain_budget_charge)(double milliseconds);

    /* ---- voxels from task threads: appended since 0.2.0-dev.30.3 at offset 152 (the table is 160 bytes with it).
     * Check header.size and build.voxel_grid_tasks; see "Voxels from task threads" above the table. ---- */
    /* The grid `id` ("voxel") of server world session `expected_session`: its origin, cell size and extent in cells.
     * `owner`: the caller's own KilnOwner (its plugin's, or the one its host gives it). out->size set by the caller;
     * every other field is written on KILN_OK only. Any thread but a world's own. */
    KilnResult(KILN_CALL* grid_for_session)(KilnOwner owner, uint64_t expected_session, KilnStr id,
                                            KilnBuildGridSpec* out);

    /* Since 0.2.0-dev.30.6: raw info succeeds with unknown optional metadata/provenance (-1).
     * find_wall: buildings by default, optional terrain; first crossed cell, including start, at most 64 metres.
     * PLAYER_TERRAIN skips cells of unknown provenance; the entire mode refuses when provenance is unqualified.
     * NOT_FOUND with refusal NONE means a clear line. Invalid/short output records are left alone. */
    KilnResult(KILN_CALL* block_at)(KilnVec3 position, KilnBuildBlockInfo* out);
    KilnResult(KILN_CALL* find_wall)(KilnVec3 from, KilnVec3 to, uint32_t flags, KilnBuildBlockInfo* out);
    KilnResult(KILN_CALL* break_box)(const KilnBuildBreak* request, KilnBuildBreakResult* out);
    /* ---- since 0.2.0-dev.32 (the Gate; check header.size): write, shape, prop_place, prop_remove and break_box for
     * `owner`, the same calls at once; the Gate's records of worldState's build, terrain and destroy actions name the
     * owner's mod (Conflicts; docs/kiln/services/worldstate.md). The members above count under kiln.build itself (a
     * DRY_RUN is not counted). KILN_ERR_INVALID_ARGUMENT for owner 0. ---- */
    KilnResult(KILN_CALL* write_by)(KilnOwner owner, const KilnBuildWrite* write, KilnBuildResult* result);
    KilnResult(KILN_CALL* shape_by)(KilnOwner owner, const KilnBuildShape* shape, KilnBuildResult* result);
    KilnResult(KILN_CALL* prop_place_by)(KilnOwner owner, const KilnBuildProp* prop, KilnEntity* out);
    KilnResult(KILN_CALL* prop_remove_by)(KilnOwner owner, KilnEntity entity);
    KilnResult(KILN_CALL* break_box_by)(KilnOwner owner, const KilnBuildBreak* request, KilnBuildBreakResult* out);
    /* ---- since 0.2.0-dev.32.17 at offset 224 (check header.size; feature build.placement): the game's own
     * placement-zone checks of a box (KilnBuildZoneQuery). Tick thread. KILN_ERR_INVALID_ARGUMENT for a short record,
     * a NaN/infinite coordinate or min > max; KILN_ERR_UNAVAILABLE when build.placement is off on this build or no
     * server world runs; KILN_ERR_INTERNAL when the game's code faulted (result is then 0). ---- */
    KilnResult(KILN_CALL* zone_query)(KilnBuildZoneQuery* query);
    /* ---- since 0.2.0-dev.32.18 at offset 232 (check header.size; capability build.patches): prepared whole blocks in
     * one call (KilnBuildBlockWrite, "Prepared block writes" above). Tick thread. `owner`: the caller's KilnOwner, for
     * the Gate's records as the *_by members; 0 counts under kiln.build itself. ---- */
    KilnResult(KILN_CALL* write_blocks)(KilnOwner owner, const KilnBuildBlockWrite* write, KilnBuildBlockResult* result);
    /* ---- since 0.2.0-dev.33.2 at offset 240 (check header.size): the 16 m chunks Kiln keeps in its save regions, the store
     * keep() and Kiln's own edits write (the number is KilnBuildStatus.kept_chunks). Tick thread. Read-only: a copy of the
     * store under its lock, in ascending (x, y, z) order; nothing is kept or released. *count = how many there are; up to
     * `capacity` are written. KILN_OK, or KILN_ERR_BUFFER_TOO_SMALL when `out` could not hold them all (the first `capacity`
     * are written; ask again with *count). KILN_ERR_INVALID_ARGUMENT (null count, or null out with a capacity),
     * KILN_ERR_WRONG_THREAD, KILN_ERR_UNAVAILABLE (as keep: the save regions are not hooked or no server world runs).
     * The store holds coordinates only: no owner and no "temporary" mark (a transient edit keeps nothing). ---- */
    KilnResult(KILN_CALL* kept_chunks)(KilnBuildKeptChunk* out, size_t capacity, size_t* count);
    /* ---- since 0.2.0-dev.33.3 at offset 248 (check header.size; api-geometry): prop extents ("Prop extents" above). Tick
     * thread (the server world's step, a host's too). The loaded-entity walk can repeat if the buffer fills.
     * prop_geometry: one entity and its loaded descendants. KILN_ERR_NOT_FOUND: no such entity;
     * KILN_ERR_INVALID_ARGUMENT: a short record, id 0, a player id (1-1023) or a creature/NPC (not a prop);
     * KILN_ERR_UNAVAILABLE: props are off or no server world runs. KILN_OK: what is known (flags, model_reason).
     * props_overlapping: the props of `filter` (as props_in_box, never prefiltered by their origin) whose requested
     * extent meets the closed box, ascending entity id; up to capacity written, result->count all matches, each
     * match's KILN_BUILD_GEO_MATCH_* bits set. Known matches are reported even when other candidates stay undecided;
     * result->complete says whether the list is all of them. KILN_ERR_BUFFER_TOO_SMALL: count > capacity (the first
     * capacity are written). ---- */
    KilnResult(KILN_CALL* prop_geometry)(KilnEntity entity, KilnBuildPropGeometry* out);
    KilnResult(KILN_CALL* props_overlapping)(const KilnBuildOverlapQuery* query, KilnBuildPropGeometry* out,
                                             size_t capacity, KilnBuildOverlapResult* result);
    /* Appended at 264. Check header.size and this member before requesting EXTENT_COLLIDER in props_overlapping.
     * Same thread, result layout and errors as prop_geometry. Measures authored shapes including loaded parts
     * in their current poses. Does not establish contact, placement clearance or registration with physics. */
    KilnResult(KILN_CALL* prop_collider_bounds)(KilnEntity entity, KilnBuildPropGeometry* out);
    /* Appended at 272 (since 0.2.0-dev.33.10; check header.size). Any thread: thread-safe snapshot of dynamic Solid
     * VoxelStore stats (server & client sides, OS headroom, configured cap). KILN_ERR_INVALID_ARGUMENT for null or
     * short out->size; KILN_OK otherwise (with dynamic_enabled/server_active/client_active reflecting live state). */
    KilnResult(KILN_CALL* voxel_store_stats)(KilnBuildVoxelStoreStats* out);
} KilnBuildApi;

#ifdef __cplusplus
}
static_assert(offsetof(KilnBuildApi, block_at) == 160 && offsetof(KilnBuildApi, find_wall) == 168 &&
                  offsetof(KilnBuildApi, break_box) == 176, "block rows append to kiln.build");
static_assert(sizeof(KilnBuildBlockInfo) == 64 && sizeof(KilnBuildBreak) == 184 &&
                  sizeof(KilnBuildBreakResult) == 136 && offsetof(KilnBuildBreak, terrain_health_scale) == 120 &&
                  offsetof(KilnBuildBreak, terrain_heal_seconds) == 128 && offsetof(KilnBuildBreak, sphere_center) == 136 &&
                  offsetof(KilnBuildBreak, sphere_radius) == 160 && offsetof(KilnBuildBreak, sphere_margin) == 168 &&
                  offsetof(KilnBuildBreak, sphere_minimum) == 176, "block records x64 layout");
static_assert(offsetof(KilnBuildApi, terrain_budget_charge) == 144, "kiln.build v1 ends its dev.29 members at 152");
static_assert(offsetof(KilnBuildApi, grid_for_session) == 152 && offsetof(KilnBuildApi, write_by) == 184,
              "grid_for_session stays at 152 (the table was 184 bytes, x64, before the owner members)");
static_assert(offsetof(KilnBuildApi, break_box_by) == 216 && offsetof(KilnBuildApi, zone_query) == 224,
              "the owner members (0.2.0-dev.32) append at 184; zone_query (0.2.0-dev.32.17) at 224");
static_assert(offsetof(KilnBuildApi, write_blocks) == 232 && offsetof(KilnBuildApi, kept_chunks) == 240,
              "write_blocks (0.2.0-dev.32.18) appends at 232; kept_chunks (0.2.0-dev.33.2) at 240");
static_assert(offsetof(KilnBuildApi, prop_geometry) == 248 && offsetof(KilnBuildApi, props_overlapping) == 256 &&
                  offsetof(KilnBuildApi, prop_collider_bounds) == 264 &&
                  offsetof(KilnBuildApi, voxel_store_stats) == 272 && sizeof(KilnBuildApi) == 280,
              "prop_geometry and props_overlapping at 248, prop_collider_bounds at 264, voxel_store_stats at 272 (table 280 bytes, x64)");
static_assert(sizeof(KilnBuildVoxelStoreStats) == 120 &&
                  offsetof(KilnBuildVoxelStoreStats, server_used_payload) == 32 &&
                  offsetof(KilnBuildVoxelStoreStats, client_used_payload) == 56 &&
                  offsetof(KilnBuildVoxelStoreStats, os_safe_headroom) == 80 &&
                  offsetof(KilnBuildVoxelStoreStats, server_active) == 112 &&
                  offsetof(KilnBuildVoxelStoreStats, client_active) == 116,
              "KilnBuildVoxelStoreStats layout (x64)");
static_assert(sizeof(KilnBuildKeptChunk) == 16 && offsetof(KilnBuildKeptChunk, flags) == 12, "KilnBuildKeptChunk layout");
static_assert(sizeof(KilnBuildPropGeometry) == 288 && offsetof(KilnBuildPropGeometry, prop) == 8 &&
                  offsetof(KilnBuildPropGeometry, model_min) == 224 &&
                  offsetof(KilnBuildPropGeometry, model_reason) == 272 && offsetof(KilnBuildPropGeometry, incarnation) == 280,
              "KilnBuildPropGeometry layout (x64)");
static_assert(sizeof(KilnBuildOverlapQuery) == 64 && offsetof(KilnBuildOverlapQuery, min) == 16 &&
                  sizeof(KilnBuildOverlapResult) == 24,
              "KilnBuildOverlapQuery / KilnBuildOverlapResult layout (x64)");
static_assert(sizeof(KilnBuildBlockWrite) == 88 && offsetof(KilnBuildBlockWrite, origins) == 16 &&
                  offsetof(KilnBuildBlockWrite, after) == 56 && offsetof(KilnBuildBlockWrite, actor) == 64 &&
                  offsetof(KilnBuildBlockWrite, origin_mod) == 72 && sizeof(KilnBuildBlockResult) == 48 &&
                  offsetof(KilnBuildBlockResult, cells_changed) == 16 && offsetof(KilnBuildBlockResult, zone) == 32 &&
                  offsetof(KilnBuildBlockResult, milliseconds) == 40,
              "KilnBuildBlockWrite / KilnBuildBlockResult layout (x64)");
static_assert(sizeof(KilnBuildZoneQuery) == 104 && offsetof(KilnBuildZoneQuery, no_build_min) == 8 &&
                  offsetof(KilnBuildZoneQuery, bounds_min) == 56,
              "KilnBuildZoneQuery layout");
static_assert(offsetof(KilnBuildProp, scale) == 104 && sizeof(KilnBuildProp) == 112,
              "KilnBuildProp: the scale appends at 104 (the older record is 104 bytes, x64)");
static_assert(sizeof(KilnBuildGridSpec) == 96 && offsetof(KilnBuildGridSpec, id) == 8 &&
                  offsetof(KilnBuildGridSpec, origin) == 24 && offsetof(KilnBuildGridSpec, cell_size) == 48 &&
                  offsetof(KilnBuildGridSpec, maximum) == 72,
              "KilnBuildGridSpec layout");
#else
_Static_assert(offsetof(KilnBuildApi, grid_for_session) == 152 && offsetof(KilnBuildApi, write_by) == 184 &&
                   offsetof(KilnBuildApi, zone_query) == 224 && offsetof(KilnBuildApi, write_blocks) == 232 &&
                   offsetof(KilnBuildApi, kept_chunks) == 240 && offsetof(KilnBuildApi, prop_geometry) == 248 &&
                   offsetof(KilnBuildApi, props_overlapping) == 256 &&
                   offsetof(KilnBuildApi, prop_collider_bounds) == 264 &&
                   offsetof(KilnBuildApi, voxel_store_stats) == 272 && sizeof(KilnBuildApi) == 280,
               "grid_for_session stays at 152; the owner members append at 184; zone_query at 224; write_blocks at 232; "
               "kept_chunks at 240; prop extents at 248, prop_collider_bounds at 264, voxel_store_stats at 272 (table 280 bytes, x64)");
_Static_assert(sizeof(KilnBuildVoxelStoreStats) == 120 &&
                   offsetof(KilnBuildVoxelStoreStats, server_used_payload) == 32 &&
                   offsetof(KilnBuildVoxelStoreStats, client_used_payload) == 56 &&
                   offsetof(KilnBuildVoxelStoreStats, os_safe_headroom) == 80 &&
                   offsetof(KilnBuildVoxelStoreStats, server_active) == 112 &&
                   offsetof(KilnBuildVoxelStoreStats, client_active) == 116,
               "KilnBuildVoxelStoreStats layout (x64)");
_Static_assert(sizeof(KilnBuildKeptChunk) == 16 && offsetof(KilnBuildKeptChunk, flags) == 12, "KilnBuildKeptChunk layout");
_Static_assert(sizeof(KilnBuildPropGeometry) == 288 && offsetof(KilnBuildPropGeometry, model_min) == 224 &&
                   sizeof(KilnBuildOverlapQuery) == 64 && sizeof(KilnBuildOverlapResult) == 24,
               "prop extent records (x64)");
_Static_assert(sizeof(KilnBuildBlockWrite) == 88 && offsetof(KilnBuildBlockWrite, origin_mod) == 72 &&
                   sizeof(KilnBuildBlockResult) == 48 && offsetof(KilnBuildBlockResult, milliseconds) == 40,
               "KilnBuildBlockWrite / KilnBuildBlockResult layout (x64)");
_Static_assert(sizeof(KilnBuildZoneQuery) == 104 && offsetof(KilnBuildZoneQuery, bounds_min) == 56, "KilnBuildZoneQuery layout");
_Static_assert(sizeof(KilnBuildGridSpec) == 96 && offsetof(KilnBuildGridSpec, maximum) == 72, "KilnBuildGridSpec layout");
_Static_assert(offsetof(KilnBuildProp, scale) == 104 && sizeof(KilnBuildProp) == 112,
               "KilnBuildProp: the scale appends at 104");
#endif
#endif

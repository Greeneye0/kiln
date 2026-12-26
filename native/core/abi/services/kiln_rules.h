/* SPDX-License-Identifier: MIT
 * kiln.rules v1: per-player rules the game itself enforces, changed at the place the game decides them. The managed
 * Kiln.Rules layers rule sets from several mods (scopes, owners, how values combine) and pushes the result for each
 * player here; this service only applies what it is given.
 *
 * What the hooks change (docs/re/rules.md):
 *  - flight: the gate of the game's building fly mode (player_control_action_sequence): a player with FLY_ANYWHERE may
 *    enter and keep it outside a base, without the fly-mode unlock and the building permission (still not while dead or
 *    gliding). Server world and the client's prediction world.
 *  - building zone: the server cursor's "near a building zone" test (server_cursor_no_prediction): a player with
 *    BUILD_OUTSIDE_BASES is near one everywhere. The game copies the answer into the actor state and the replicated
 *    NetworkCursor, so the hammer's menu ("Needs a Flame Altar nearby"), the cursor and the fly-mode gate all see the
 *    player as inside a base (the game's fly mode then works for this player too). Server world only.
 *  - placement: the build cursor's refusal flags (the function both cursor programs call): FLAG_BUILD_OUTSIDE_BASES
 *    clears "outside a building zone", FLAG_IGNORE_NO_BUILD_ZONES the two inhibitor-zone flags, FLAG_IGNORE_ENEMIES
 *    "enemies nearby", FLAG_IGNORE_SHROUD "inside the Shroud", FLAG_IGNORE_BASE_PERMISSIONS "no permission";
 *    build_cost 0 clears "missing materials"; since 0.2.0-dev.32.2 FLAG_IGNORE_TOO_FAR "too far", FLAG_IGNORE_OCCUPIED
 *    "not enough free space" (also right after the function's own collider query: HOOK_CURSOR_OCCUPIED),
 *    FLAG_IGNORE_SURFACE_ANGLE "surface angle not suitable", FLAG_IGNORE_TERRAIN_MATERIAL "terrain material unsuited",
 *    FLAG_IGNORE_WATER "cannot be placed in water". Server world and the client's cursor. The server world's cursor
 *    program also takes bits 0, 8, 10 and 15 from what the player's game reports of its own cursor; those waived are
 *    cleared there too (HOOK_CURSOR_REPORTED), so the server's answer follows the player's rules whatever the game sent.
 *  - costs: the materials list the building programs take (blueprints, props, undo) is scaled by build_cost; what
 *    dismantling and undo give back by build_refund. Server world only (the authority).
 *  - mining: the damage a player's terraforming deals to each material (terrain and building blocks) is scaled by
 *    dig_damage. Server world only.
 *  - tool tuning (since 0.2.0-dev.32.16): TerraformImpact gets a copy of its arguments with the radius scaled for the
 *    acting player and the kind of edit (dig_radius and the pickaxe's damage, rake_radius, overgrowth_radius,
 *    decay_radius); MINE_ANY asks the terrain damage function again with softer hardness where it refused a material.
 *    Server world only.
 *  - Shroud: the Shroud timer's drain (fog_resistance_update): SHROUD_FREEZE skips the drain while in the Shroud and
 *    the Shroud's kill; shroud_floor holds the timer at a fraction of its max. Server world and the client's prediction
 *    world (the player's own game decides ahead of the server whether the Shroud killed them; the HUD shows the server's
 *    replicated value).
 *  - gliding: the glider's step (locomotion_execution), its gravity and its stamina: GLIDE_UNLIMITED drains no stamina,
 *    glide_sink scales the sink, GLIDE_BOOST flies like a plane: the path takes its pitch from the camera, climbing
 *    trades speed for height and diving height for speed, sprint pushes along the path (up to glide_max_speed, climbing
 *    at most glide_climb). GLIDE_STEER steers the glider's own pitch (actor_rotation's step: S up to
 *    glide_steer_limit, centred holds, W dives); with it GLIDE_BOOST only sets the speed along the nose while sprint
 *    is held (no plane path) and sink 0 no longer holds the altitude. Server world and the client's prediction world
 *    (the same values on both, or the client is corrected every step).
 *  - NoClip: the game's own switch for a character's collision step (resolve_actor_collider reads
 *    MovementCollider.isEnabled first: off, it clears the collision results and leaves the position where the velocity
 *    step put it). A player with NOCLIP flies as with CHARACTER_FLIGHT, at once and also from the ground or water, and
 *    while it is in that flight its collision step sees the switch off. Nothing is written that outlives the step: with
 *    the hook gone, the rule ended or the flight over, the next step collides again. Server world and the client's
 *    prediction world.
 *
 * Sides: on a server (and a client that hosts a world) rules are per player entity of the server world (set). On a
 * client, the prediction world and the client's own cursor act only for the local player: set_local gives its rules.
 *
 * Threads: set / set_local / clear / get / status from any thread (whole rule snapshots are copied by the hooks, which run
 * on the game's program threads). Fail soft: a symbol missing on a build turns that one hook off (status says which). */
#ifndef KILN_RULES_H
#define KILN_RULES_H
#include "../kiln_api.h"
#ifdef __cplusplus
extern "C" {
#endif

#define KILN_RULES_SERVICE "kiln.rules"
#define KILN_RULES_VERSION 1u

/* KilnRulesPlayer.flags */
enum {
    KILN_RULES_FLY_ANYWHERE = 0x0001u,          /* building fly mode outside bases */
    KILN_RULES_BUILD_OUTSIDE_BASES = 0x0002u,   /* near a building zone everywhere; cursor: CursorOutsideBuildingZone cleared */
    KILN_RULES_IGNORE_NO_BUILD_ZONES = 0x0004u, /* cursor: lenient and strict build-inhibitor zones cleared */
    KILN_RULES_IGNORE_ENEMIES = 0x0008u,        /* cursor: EnemiesNearby cleared */
    KILN_RULES_IGNORE_SHROUD = 0x0010u,         /* cursor: CursorInsideFogZone cleared */
    KILN_RULES_IGNORE_BASE_PERMISSIONS = 0x0020u, /* cursor: NoPermission cleared (other players' bases) */
    KILN_RULES_SHROUD_FREEZE = 0x0040u,         /* the Shroud timer does not drain, and the Shroud cannot kill */
    KILN_RULES_GLIDE_UNLIMITED = 0x0080u,       /* gliding: no stamina cost, never forced down for lack of it */
    KILN_RULES_GLIDE_BOOST = 0x0100u,           /* gliding like a plane: pitch from the view, sprint pushes (glide_* below) */
    /* since 0.2.0-dev.16 (creative mode, docs/re/creative-mode-146.md Part 3) */
    KILN_RULES_FREE_CRAFTING = 0x0200u,         /* crafting pays nothing: the recipe's payment answers "paid" inside the game's
                                                   own transaction (the operator crafting from its own inventory); client: the
                                                   crafting menu's craft buttons stay enabled without the inputs */
    KILN_RULES_KEEP_CONSUMABLES = 0x0400u,      /* fired arrows, thrown items and spell ammunition (HOOK_CONSUME), food, drinks,
                                                   potions and bandages (HOOK_CONSUME_BUFF) are not removed */
    KILN_RULES_CHARACTER_FLIGHT = 0x0800u,      /* the character flies (HOOK_FLIGHT): airborne, it takes off into the game's
                                                   BuildingFlying locomotion state; jump climbs, sneak sinks, sprint is faster;
                                                   grounded while sinking it lands; no gravity while it may fly. Server world
                                                   and the client's prediction world (the same rules on both). Kiln.Rules
                                                   grants it only where the server's rules.json allows it (off by default) */
    KILN_RULES_FLIGHT_BASE_ONLY = 0x1000u,      /* raw base-only requests fail closed: Kiln.Rules resolves real altar
                                                   bounds server-side and sends CHARACTER_FLIGHT only while inside */
    /* since 0.2.0-dev.24 */
    KILN_RULES_GLIDE_STEER = 0x2000u,           /* the glider's own pitch steered (HOOK_GLIDE_STEER, actor_rotation): S raises
                                                   the nose up to glide_steer_limit, a centred stick holds it, W dives as in
                                                   the game; GLIDE_BOOST then speeds up along the nose instead of its plane
                                                   path. Server world and the client's prediction world (Kiln.Rules sends it
                                                   only to a game that confirmed the hook) */
    /* since 0.2.0-dev.27 */
    KILN_RULES_NOCLIP = 0x4000u,                /* the character moves through terrain, blocks and props (HOOK_NOCLIP): it flies
                                                   as with CHARACTER_FLIGHT (the same hooks; it takes off at once, from the
                                                   ground and from water too, and does not land), and while it is in that
                                                   flight the game's collision step is skipped for it. Death, the glider,
                                                   a ladder or a wall end the flight, and collision with it. Server world and
                                                   the client's prediction world (Kiln.Rules sends it only to a game that
                                                   confirmed the hook, and only where the server's rules.json allows it) */
    /* since 0.2.0-dev.32.2: more build-cursor refusals waived (keen::ecs::CursorFlag; docs/re/rules.md 2.1) */
    KILN_RULES_IGNORE_TOO_FAR = 0x8000u,          /* cursor: CursorTooFarAway (3) cleared */
    KILN_RULES_IGNORE_OCCUPIED = 0x10000u,        /* cursor: AreaOccupied (8, "not enough free space") cleared */
    KILN_RULES_IGNORE_SURFACE_ANGLE = 0x20000u,   /* cursor: InvalidSurfaceNormal (10, "surface angle not suitable") cleared */
    KILN_RULES_IGNORE_TERRAIN_MATERIAL = 0x40000u, /* cursor: InvalidCursorVoxelMaterial (11, "terrain material unsuited") cleared */
    KILN_RULES_IGNORE_WATER = 0x80000u,           /* cursor: CursorInsideWater (17, "cannot be placed in water") cleared */
    /* since 0.2.0-dev.32.12 */
    KILN_RULES_NO_GLIDER = 0x100000u,             /* the glider cannot be opened (HOOK_NO_GLIDER: player_can_trigger_glider's
                                                     answer is "no"; the game itself clears PlayerState's CanTriggerGlider,
                                                     marked written, so it replicates). An open glider stays open until it
                                                     ends as in the game. Server world and the client's prediction world */
    KILN_RULES_IGNORE_ACTIVE_ALTAR_REMOVAL = 0x200000u, /* removal inhibitors waived for eligible targets in active altar areas */
    /* since 0.2.0-dev.32.16 */
    KILN_RULES_MINE_ANY = 0x400000u,              /* the player's tools break any material (HOOK_MINE_ANY): where the terrain damage
                                                     function refuses a material for its hardness (Unbreakable) or the tool
                                                     deals it no damage, it is asked again with the next softer hardness
                                                     categories (keen::HardnessCategory, by name), and the first damage the tool
                                                     deals is used. Server world only */
    /* since 0.2.0-dev.32.17 */
    KILN_RULES_GLIDE_STRENGTH = 0x800000u,        /* GLIDE_BOOST's values are a boost strength's (Kiln.Rules sets it for a Creative
                                                     player's glider boost strength over x1, values already multiplied):
                                                     glide_max_speed and glide_climb are held at 1750 m/s and the three
                                                     accelerations at 5000 m/s^2 instead of 120 m/s and 100 m/s^2. Without
                                                     it every caller keeps the earlier bounds. Server world and the
                                                     client's prediction world (kiln:rules carries it with the values) */
    /* since 0.2.0-dev.32.37 (HOOK_FLIGHT_KEY) */
    KILN_RULES_FLIGHT_KEY = 0x1000000u,           /* CHARACTER_FLIGHT takes off by the player's flight key instead of a jump: it
                                                     arms only while FLIGHT_ON is set too. Without FLIGHT_ON the character
                                                     moves as in the game (a jump is a jump), and a flight in progress ends
                                                     (it falls). NOCLIP is not affected. Server world and the client's
                                                     prediction world (Kiln.Rules sends it only to a game that confirmed
                                                     HOOK_FLIGHT_KEY) */
    KILN_RULES_FLIGHT_ON = 0x2000000u,            /* with FLIGHT_KEY: the player turned flight on with the flight key. Airborne,
                                                     the character takes off as with CHARACTER_FLIGHT alone; on the ground it
                                                     walks, runs and sprints as in the game until it leaves the ground */
    /* since 0.2.0-dev.32.37 (HOOK_FLIGHT_POSE): how a character in Kiln's flight (CHARACTER_FLIGHT or NOCLIP) looks, a
     * two-bit field. The game has no animation for its BuildingFlying state, so locomotion_animation is shown another
     * state for it and the game's own branch animates it (actions with their own animations play over it). Server world
     * and the client's prediction world; the server's choice replicates to every client through the game's animation
     * state. 0 (no bit) = SUPERMAN, also what a game without the bits shows. */
    KILN_RULES_FLIGHT_POSE_MASK = 0xC000000u,
    KILN_RULES_FLIGHT_POSE_SUPERMAN = 0x0u,       /* the game's sky-dive body (its long fall), banking into sideways movement */
    KILN_RULES_FLIGHT_POSE_HOVER = 0x4000000u,    /* the game's swimming: upright, treading the air; a swim stroke leaning into sideways movement */
    KILN_RULES_FLIGHT_POSE_NONE = 0x8000000u,     /* Kiln leaves the animation to the game (it has none for this state) */
    /* since 0.2.0-dev.32.38, rules.flight_levitate with HOOK_FLIGHT_POSE. An upright airborne loop between actions.
     * If the current presentation selector is missing or unknown, the regular SUPERMAN look applies when available.
     * No change to movement or gameplay actions. */
    KILN_RULES_FLIGHT_POSE_LEVITATE = 0xC000000u,
    /* since 1.0 (HOOK2_AIR_JUMPS): air_jumps below counts; without the bit the game's own double jump stands */
    KILN_RULES_AIR_JUMPS = 0x10000000u,
    /* since 1.0 (HOOK2_UPDRAFTS): updrafts below counts; without the bit the game's one updraft stands */
    KILN_RULES_UPDRAFTS = 0x20000000u,
    /* since 1.0 (HOOK2_LANDING_ROLL): no roll at the end of a braced landing out of a glide; the landing stays */
    KILN_RULES_NO_LANDING_ROLL = 0x40000000u,
};

/* KilnRulesPlayer.active_altar_placement: ordinary object and hammer placement within a single active altar. */
enum {
    KILN_RULES_ALTAR_REQUIRE_FULL_COVERAGE = 1u << 0,
    KILN_RULES_ALTAR_IGNORE_NO_BUILD_ZONES = 1u << 1,
    KILN_RULES_ALTAR_BUILD_IN_SHROUD = 1u << 2,
    KILN_RULES_ALTAR_IGNORE_ENEMIES = 1u << 3,
    KILN_RULES_ALTAR_IGNORE_TOO_FAR = 1u << 4,
    KILN_RULES_ALTAR_IGNORE_OCCUPIED = 1u << 5,
    KILN_RULES_ALTAR_IGNORE_SURFACE_ANGLE = 1u << 6,
    KILN_RULES_ALTAR_IGNORE_TERRAIN_MATERIAL = 1u << 7,
    KILN_RULES_ALTAR_BUILD_IN_WATER = 1u << 8,
    KILN_RULES_ALTAR_IGNORE_WATER_SOURCE_LIMIT = 1u << 9,
    KILN_RULES_ALTAR_IGNORE_TAME_ANIMAL_LIMIT = 1u << 10,
    KILN_RULES_ALTAR_PLACEMENT_MASK = (1u << 11) - 1,
};

typedef struct KilnRulesPlayer {
    uint32_t size;        /* sizeof(KilnRulesPlayer); KILN_RULES_PLAYER_V1_SIZE (24) and the earlier 48-, 56-, 68-, 72-, 76-, 92- and 100-byte layouts are still accepted */
    uint32_t flags;       /* KILN_RULES_* */
    float build_cost;     /* x what placing takes (1 = the game's; 0 = free: also clears "missing materials") */
    float build_refund;   /* x what dismantling and undo give back (1 = the game's) */
    float dig_damage;     /* x the damage a player's tools deal to terrain and blocks (1 = the game's) */
    uint32_t reserved;    /* 0 */
    /* since 0.2.0-dev.15 (size 48) */
    float shroud_floor;    /* the Shroud timer is kept at least at this fraction of its max (0 = no floor) */
    float glide_sink;      /* x the glider's sink speed (1 = the game's; 0 = holds altitude) */
    float glide_thrust;    /* GLIDE_BOOST: acceleration along the glider's heading while sprint is held, m/s^2 */
    float glide_max_speed; /* GLIDE_BOOST: the push accelerates up to this speed, m/s (speed from a dive stays) */
    float glide_lift;      /* GLIDE_BOOST: upward acceleration while sprint is held, m/s^2 */
    float glide_coast;     /* GLIDE_BOOST: without sprint, slow down along the heading at most this fast, m/s^2 (0 = the game's drag) */
    /* since 0.2.0-dev.15 (size 56; adds to the earlier 48-byte layout) */
    float glide_climb;     /* GLIDE_BOOST: the highest climb rate while the player looks up, m/s (0 = never climbs) */
    float glide_steer_limit; /* since 0.2.0-dev.24 (was reserved, 0): GLIDE_STEER: how far above level the nose may rise,
                                degrees (0..85; held there natively) */
    /* since 0.2.0-dev.32.2 (size 68): client HUD distances for the LOCAL viewer, in metres. 0, a negative or
     * non-finite value, or an older struct without the field keeps vanilla (200 / 70 / 50). No shared getter or
     * inventory-transfer range is changed; the nameplate fade is unchanged. */
    float player_compass_distance;   /* horizontal distance; the hook supplies its square */
    float player_nameplate_distance; /* three-axis distance; the game squares it */
    float player_near_distance;      /* three-axis distance; both near-flag paths use its square */
    /* since 0.2.0-dev.32.12 (size 72): x how fast the character falls outside a glide (HOOK_FALL_SPEED): the gravity the
     * game picks while falling (the velocity not rising) and the top falling speed it holds the velocity to. 1 = the
     * game's; 0 = no falling; held to 0..10 natively. An older struct without the field keeps 1. Server world and the
     * client's prediction world (the same value on both, or the client is corrected every step) */
    float fall_speed;
    uint32_t active_altar_placement; /* KILN_RULES_ALTAR_* (size 76, defaults to 0 for older callers) */
    /* since 0.2.0-dev.32.16 (size 92): x the radius of the player's terraforming (HOOK_TOOL_RADIUS), per kind of edit
     * (keen::TerraformingType, by name): dig_radius for Remove (the pickaxe; its damage is scaled by dig_radius^3 too,
     * so a hit digs the larger sphere about as deep), rake_radius for Flatten and FlattenHorizontal, overgrowth_radius
     * for OvergrowthAdd and OvergrowthRemove, decay_radius for DecayAdd and DecayRemove. Add (placing terrain) and
     * Kiln tool families' own strokes are never scaled. 1 = the game's; 0, a negative or non-finite value keeps 1; held
     * to 0.25..4 natively. An older struct without the fields keeps 1. Server world only */
    float dig_radius;
    float rake_radius;
    float overgrowth_radius;
    float decay_radius;
    /* since 0.2.0-dev.33.23 (size 100): the vertical speed of Kiln's flight (HOOK_FLIGHT's mover; CHARACTER_FLIGHT and
     * NOCLIP alike). A held jump climbs and a held sneak sinks at flight_vertical_speed m/s, times
     * flight_vertical_sprint while sprint is held; the horizontal part stays the game's. 8 and 2.5 are the speeds
     * before these fields. 0 is no vertical movement (a sprint factor of 0: none while sprint is held). A negative or
     * non-finite value, or an older struct without the field, keeps 8 (2.5). No upper bound: a product past the float
     * range is held at the largest finite speed. Server world and the client's prediction world (the same values on
     * both, or the client is corrected every step) */
    float flight_vertical_speed;
    float flight_vertical_sprint;
    /* since 1.0 (size 108): jumps in the air (HOOK2_AIR_JUMPS). air_jumps: with KILN_RULES_AIR_JUMPS, how many jumps the
     * character has in one time in the air (also out of a fall) instead of the game's learned double jump; 0 = none; 250
     * and more never run out. air_jump_speed: a character that was falling leaves such a jump going up at least this fast,
     * m/s (0, negative, non-finite or an older struct = the game's). Server world and the client's prediction world (the
     * same values on both, or the client is corrected every step) */
    uint32_t air_jumps;
    float air_jump_speed;
    /* since 1.0 (size 112): with KILN_RULES_UPDRAFTS (HOOK2_UPDRAFTS), how many updrafts the glider gives before the
     * character is back on the ground, instead of the game's one; 0 = none. At least a second apart. Server world and the
     * client's prediction world (the same number on both, or the client is corrected) */
    uint32_t updrafts;
    /* since 1.0 (size 124): the glide boost's shape, read with KILN_RULES_GLIDE_BOOST (0, negative, non-finite or an older
     * struct = none). glide_min_speed: the glider is not slower than this over the ground, m/s: reached at 15 m/s^2, let go
     * of in a fall of 9 to 15 m/s, not applied to a glider that has stopped. glide_dive_thrust: m/s^2 added while the
     * glider dives (nose 15 degrees or more below level, falling), up to glide_dive_max m/s (0 = twice glide_max_speed).
     * Server world and the client's prediction world (the same values on both, or the client is corrected every step) */
    float glide_min_speed;
    float glide_dive_thrust;
    float glide_dive_max;
    /* since 1.0 (size 128): with KILN_RULES_GLIDE_STEER, x the game's pitch rate while the stick raises the nose: any
     * number, below 0 that stick lowers it (to the game's 80 degrees nose down at most). 0 says nothing (the game's rate),
     * as does a non-finite number or an older struct; 0 with KILN_RULES_GLIDE_PULL_UP_SET is a stick that does not raise
     * the nose. Read by the same steering step on both sides */
    float glide_pull_up;
    /* since 1.0 (size 136): with HOOK2_GLIDE_TURN (with or without KILN_RULES_GLIDE_STEER), x the game's turn rate of
     * the player's glider: any number, below 0 it turns the other way. 0 says nothing (the game's rate), as does a
     * non-finite number or an older struct; 0 with KILN_RULES_GLIDE_TURN_SET is a glider that does not turn. The
     * player's yaw step only; the glider item every player shares is not changed. Server world and the client's
     * prediction world (the same number on both) */
    float glide_turn;
    /* since 1.0 (size 136): KILN_RULES_GLIDE_* option bits (an older struct = 0; GLIDE_PULL_UP_SET is read with
     * KILN_RULES_GLIDE_STEER, the rest with or without it) */
    uint32_t glide_options;
    /* since 1.0 (size 140): with HOOK2_GLIDE_TURN, x the game's turn rate while Back (S, or back on the movement stick
     * in stick mode 0) is held; while held it takes the place of glide_turn. 0 says nothing (glide_turn counts), as does
     * a non-finite number or an older struct; 0 with KILN_RULES_GLIDE_TURN_BACK_SET stops turning while Back is held.
     * Read from PlayerInput on both sides so the server and the player's prediction agree */
    float glide_turn_back;
} KilnRulesPlayer;
#define KILN_RULES_PLAYER_V1_SIZE 24u

/* KilnRulesPlayer.glide_options */
enum {
    /* a forward stick held since before the glide dives as soon as the glider is open (HOOK2_GLIDE_DIVE); without it the
     * game ignores forward until the stick has been let go once */
    KILN_RULES_GLIDE_DIVE_ON_HELD = 0x1u,
    /* glide_turn counts although it is 0 (any other number counts without the bit; get answers with the bit) */
    KILN_RULES_GLIDE_TURN_SET = 0x2u,
    /* the same for glide_pull_up */
    KILN_RULES_GLIDE_PULL_UP_SET = 0x4u,
    /* the same for glide_turn_back */
    KILN_RULES_GLIDE_TURN_BACK_SET = 0x8u,
};

/* KilnRulesStatus.hooks bits: which hooks are installed on this build and side */
enum {
    KILN_RULES_HOOK_FLY = 0x01u,
    KILN_RULES_HOOK_CURSOR = 0x02u,
    KILN_RULES_HOOK_COSTS = 0x04u,
    KILN_RULES_HOOK_DIG = 0x08u,
    KILN_RULES_HOOK_ZONE = 0x10u,   /* the server cursor's building-zone test (BUILD_OUTSIDE_BASES) */
    KILN_RULES_HOOK_SHROUD = 0x20u, /* the Shroud timer's drain (SHROUD_FREEZE, shroud_floor) */
    KILN_RULES_HOOK_GLIDE = 0x40u,  /* gliding (GLIDE_UNLIMITED, glide_sink, GLIDE_BOOST) */
    /* since 0.2.0-dev.16 */
    KILN_RULES_HOOK_MAP = 0x80u,        /* client: the fog of war's discover call (map_reveal) */
    KILN_RULES_HOOK_CRAFT = 0x100u,     /* the recipe payments (FREE_CRAFTING) */
    KILN_RULES_HOOK_CRAFT_UI = 0x200u,  /* client: the crafting menus' dry run through kiln-items (FREE_CRAFTING) */
    KILN_RULES_HOOK_CONSUME = 0x400u,   /* the two ammunition consume removals (KEEP_CONSUMABLES) */
    KILN_RULES_HOOK_CONSUME_BUFF = 0x800u, /* ApplyBuffEvent's consume removal: food, drinks, potions, bandages (KEEP_CONSUMABLES) */
    KILN_RULES_HOOK_FLIGHT = 0x1000u,      /* character flight: the locomotion state, gravity and the BuildingFlying mover */
    /* since 0.2.0-dev.24 */
    KILN_RULES_HOOK_GLIDE_STEER = 0x2000u, /* the glider's pitch step in actor_rotation (GLIDE_STEER) */
    /* since 0.2.0-dev.27 */
    KILN_RULES_HOOK_NOCLIP = 0x4000u,      /* the character's collision step (NOCLIP); only ever set with HOOK_FLIGHT */
    /* since 0.2.0-dev.29.17 */
    KILN_RULES_HOOK_PAYMENT = 0x8000u,     /* the inventory payment (rules/InventoryPay) is hooked: free crafting, the storage
                                              upgrade and kiln.stations' craft sources answer through it. Set at the first
                                              world (never while Creative Mode runs) */
    /* since 0.2.0-dev.32.2 */
    KILN_RULES_HOOK_CURSOR_OCCUPIED = 0x10000u, /* the cursor flags' collider query (AreaOccupied right after it: IGNORE_OCCUPIED) */
    KILN_RULES_HOOK_CURSOR_REPORTED = 0x20000u, /* the server world's cursor program, after it takes the bits the player's game
                                                   reported (0, 8, 10, 15): IGNORE_OCCUPIED and IGNORE_SURFACE_ANGLE there */
    KILN_RULES_HOOK_PLAYER_COMPASS = 0x40000u,   /* client: local viewer's player-compass cutoff */
    KILN_RULES_HOOK_PLAYER_NAMEPLATE = 0x80000u, /* client: local viewer's player-nameplate cutoff (not its fade) */
    KILN_RULES_HOOK_PLAYER_NEAR = 0x100000u,     /* client: near flag, primary player-row path */
    KILN_RULES_HOOK_PLAYER_NEAR_EXTRA = 0x200000u, /* client: near flag, additional player-row path; independent hook */
    /* since 0.2.0-dev.32.12: available on this build and side; the hook itself goes in on the tick after the first
     * world on which a rule set carries the rule (until then the game's code is untouched) */
    KILN_RULES_HOOK_ACTIVE_ALTAR_PLACEMENT = 0x1000000u, /* bounds capture and final cursor verdict */
    KILN_RULES_HOOK_ACTIVE_ALTAR_REMOVAL = 0x2000000u, /* local removal inhibitor check */
    KILN_RULES_HOOK_NO_GLIDER = 0x400000u,       /* player_can_trigger_glider's answer (NO_GLIDER) */
    KILN_RULES_HOOK_FALL_SPEED = 0x800000u,      /* gravity_apply_velocity_actor's top falling speed, with the glider's gravity
                                                    hook (HOOK_GLIDE) for the falling gravity (fall_speed) */
    /* since 0.2.0-dev.32.16 */
    KILN_RULES_HOOK_TOOL_RADIUS = 0x4000000u,    /* TerraformImpact's arguments scaled for the acting player (dig_radius,
                                                    rake_radius, overgrowth_radius, decay_radius) */
    KILN_RULES_HOOK_MINE_ANY = 0x8000000u,       /* the terrain damage function asked again with softer hardness (MINE_ANY);
                                                    only ever set with HOOK_DIG */
    /* since 0.2.0-dev.32.17: not a hook. landing() reads collision readiness on this build and side (feature
     * rules.landing, and the build's reflection agrees on MovementCollider and TeleportCount); set from on_ready */
    KILN_RULES_HOOK_LANDING = 0x10000000u,
    /* since 0.2.0-dev.32.37: character flight's hooks read FLIGHT_KEY and FLIGHT_ON (only ever set with HOOK_FLIGHT) */
    KILN_RULES_HOOK_FLIGHT_KEY = 0x20000000u,
    /* since 0.2.0-dev.32.37 (feature rules.flight_pose; only ever set with HOOK_FLIGHT): locomotion_animation's
     * locomotion state and its locomotion-mode id for a character in Kiln's flight (KILN_RULES_FLIGHT_POSE_*) */
    KILN_RULES_HOOK_FLIGHT_POSE = 0x40000000u,
    /* since 0.2.0-dev.32.37 (feature rules.flight_ranged; only ever set with HOOK_FLIGHT): the ranged weapon's gate
     * counts a character in Kiln's flight as on the ground, so staffs, bows and wands fire in the air */
    KILN_RULES_HOOK_FLIGHT_RANGED = 0x80000000u,
};

/* KilnRulesStatus.hooks2 bits (since 1.0): available on this build and side; the hooks go in only while some rule set
 * asks, on the tick after the first world, and come out again when none does */
enum {
    KILN_RULES_HOOK2_AIR_JUMPS = 0x01u, /* the game's double jump (AIR_JUMPS, air_jump_speed) */
    KILN_RULES_HOOK2_UPDRAFTS = 0x02u,  /* the glider's updraft (UPDRAFTS) */
    KILN_RULES_HOOK2_LANDING_ROLL = 0x04u, /* the roll of a braced landing (NO_LANDING_ROLL) */
    KILN_RULES_HOOK2_GLIDE_TURN = 0x08u, /* the glider's turn step (glide_turn, glide_turn_back) */
    KILN_RULES_HOOK2_GLIDE_DIVE = 0x10u, /* the dive's "let go of forward first" (KILN_RULES_GLIDE_DIVE_ON_HELD) */
};

/* map_reveal modes (client) */
enum {
    KILN_RULES_MAP_DEFAULT = 0u, /* the game's own discovery range */
    KILN_RULES_MAP_RADIUS = 1u,  /* uncover at least `radius` metres around the player each frame */
    KILN_RULES_MAP_WHOLE = 2u,   /* uncover the whole map once per world (over about a second), then the game's range */
};

typedef struct KilnRulesCreative {
    uint32_t size;          /* in: sizeof(KilnRulesCreative) */
    uint32_t map_mode;      /* KILN_RULES_MAP_* in effect */
    float map_radius;       /* metres (KILN_RULES_MAP_RADIUS) */
    uint32_t map_revealed;  /* whole-map sweeps finished this session */
    uint64_t map_calls;     /* discover calls widened or added */
    uint64_t crafts_free;   /* recipe payments answered "paid" */
    uint64_t craft_ui;      /* crafting-menu dry runs answered "paid" (FREE_CRAFTING) */
    uint64_t consumes_kept; /* consume removals skipped */
    uint64_t faults;        /* creative hook bodies that faulted (the game's own path ran) */
    /* since 0.2.0-dev.16 (size 80): character flight */
    uint64_t flight_takeoffs; /* steps that turned a player's state to BuildingFlying */
    uint64_t flight_landings; /* flights that ended on the ground (sinking) */
    uint64_t flight_ends;     /* flights that ended in the air (the rule or its conditions ended): the player falls */
    /* since 0.2.0-dev.32.37 (size 96): character flight's look and ranged weapon (HOOK_FLIGHT_POSE, HOOK_FLIGHT_RANGED) */
    uint64_t flight_poses;    /* animation steps of a flying character shown its pose's state */
    uint64_t flight_ranged;   /* ranged weapon readiness tests answered "on the ground" for a flying character */
} KilnRulesCreative;

typedef struct KilnRulesStatus {
    uint32_t size;               /* in: sizeof(KilnRulesStatus) */
    uint32_t hooks;              /* KILN_RULES_HOOK_* installed */
    uint32_t players;            /* server entities with rules set */
    uint32_t local_flags;        /* the local player's flags (client) */
    uint64_t fly_allowed;        /* fly-gate decisions turned to "allowed" */
    uint64_t cursor_cleared;     /* cursor evaluations where a refusal flag was cleared */
    uint64_t costs_scaled;       /* material lists scaled (placement) */
    uint64_t refunds_scaled;     /* material lists scaled (dismantle, undo) */
    uint64_t digs_scaled;        /* damage values scaled */
    uint64_t faults;             /* hook bodies that faulted (the game's own path ran instead) */
    char detail[160];            /* what is off and why; NUL-terminated */
    /* since 0.2.0-dev.15 (size 256) */
    uint64_t zone_forced;        /* building-zone tests turned to "near one" */
    uint64_t shroud_held;        /* Shroud-timer steps held or recovering instead of draining */
    uint64_t glide_changed;      /* glider steps changed (sink, stamina, boost) */
    uint64_t glide_steered;      /* since 0.2.0-dev.24 (was reserved, 0): glider pitch steps steered (GLIDE_STEER) */
    /* since 0.2.0-dev.32.16 (size 280) */
    uint64_t tools_scaled;       /* terraforming calls whose radius (and dig damage) a tool radius rule scaled */
    uint64_t tools_skipped;      /* terraforming calls of a player with a tool radius rule left as the game's: their
                                    arguments did not read as the Terraforming native's (a mod's program, another build) */
    uint64_t mine_any;           /* materials MINE_ANY made breakable (a softer hardness answered) */
    /* since 1.0 (size 288): the hooks word above is full */
    uint32_t hooks2;             /* KILN_RULES_HOOK2_* available on this build and side */
    uint32_t reserved2;          /* 0 */
} KilnRulesStatus;

/* since 0.2.0-dev.27: NoClip as the hook sees it (noclip below) */
typedef struct KilnRulesNoClip {
    uint32_t size;    /* in: sizeof(KilnRulesNoClip) */
    uint32_t active;  /* 1 while the entity's collision step is skipped: its last one was, at most one tick ago (0 for entity 0) */
    uint64_t skipped; /* collision steps skipped for the entity since the world started (0 for entity 0) */
    uint64_t total;   /* collision steps skipped for every entity, both worlds of this process */
    uint64_t faults;  /* hook bodies that faulted (the game's collision step ran as usual) */
} KilnRulesNoClip;

/* since 0.2.0-dev.32.17: KilnRulesLanding.flags */
enum {
    KILN_RULES_LANDING_READY_KNOWN = 0x1u,     /* the readiness byte was read */
    KILN_RULES_LANDING_READY = 0x2u,           /* MovementCollider.isWorldColliderReady: the voxels round the character are
                                                  loaded and the game's collision step runs for it (0: the step holds it at
                                                  its last position) */
    KILN_RULES_LANDING_TELEPORTS_KNOWN = 0x4u, /* `teleports` was read */
};

/* since 0.2.0-dev.32.17: what landing() read for one character (Kiln.Rules' ProtectedTeleport waits on it). Read only:
 * kiln.rules writes nothing of the game's here. */
typedef struct KilnRulesLanding {
    uint32_t size;        /* in: sizeof(KilnRulesLanding) */
    uint32_t flags;       /* KILN_RULES_LANDING_* */
    uint32_t entity;      /* the entity read (on a game's client thread: the local player) */
    uint32_t world_kind;  /* KILN_WORLD_* of the world the readiness is read from */
    uint32_t teleports;   /* TeleportCount.counter: the game adds one for each teleport it carries out (wraps). On a
                             game's client thread the client world's copy, which the server replicates */
    uint32_t hooks;       /* KILN_RULES_HOOK_NO_GLIDER / KILN_RULES_HOOK_FALL_SPEED placed in the game's code now (not
                             merely available: both go in late, when a rule set first carries the rule) */
    uint32_t rules_flags; /* the KILN_RULES_* flags the hooks apply to this character now */
    float fall_speed;     /* the fall_speed the hooks apply to this character now (1 = the game's) */
} KilnRulesLanding;

typedef struct KilnRulesApi {
    KilnServiceHeader header; /* { sizeof(KilnRulesApi), KILN_RULES_VERSION } */

    /* Server world: the rules of player entity `entity` (a player 1..1023, or up to 16 other player characters, such as
     * a lab's spawned ones: KILN_ERR_UNAVAILABLE when those are taken). NULL or all-default values clear them. */
    KilnResult(KILN_CALL* set)(KilnEntity entity, const KilnRulesPlayer* rules);
    /* Clears every player's rules (a server world closing does this too). */
    void(KILN_CALL* clear)(void);
    /* The rules last set for `entity` (defaults when none). */
    KilnResult(KILN_CALL* get)(KilnEntity entity, KilnRulesPlayer* out);
    /* Client: the local player's rules (prediction world and the client's cursor). NULL clears. */
    KilnResult(KILN_CALL* set_local)(const KilnRulesPlayer* rules);
    KilnResult(KILN_CALL* status)(KilnRulesStatus* out);
    /* since 0.2.0-dev.16 (check header.size): client only. How much of the map the fog of war uncovers around the local
     * player (KILN_RULES_MAP_*; radius in metres for MAP_RADIUS, 50..5000). What is uncovered stays uncovered for the
     * character, as the game saves it. KILN_ERR_UNAVAILABLE when the hook is off on this build or side. */
    KilnResult(KILN_CALL* map_reveal)(uint32_t mode, float radius);
    KilnResult(KILN_CALL* creative)(KilnRulesCreative* out);
    /* since 0.2.0-dev.27 (check header.size): what the NoClip hook did for `entity` (a player or one of the other player
     * characters `set` accepts; 0 = the totals only). KILN_ERR_UNAVAILABLE when the hook is off on this build or side. */
    KilnResult(KILN_CALL* noclip)(KilnEntity entity, KilnRulesNoClip* out);
    /* since 0.2.0-dev.32 (check header.size): `set` with the caller's owner (the Gate, lane G8): each rule it changes is
     * told to the Gate's playerState under that owner (owned, journaled, in Conflicts; DESIGN 2.3). `set` itself is told
     * under kiln.rules' own owner. Same arguments and answers as `set`. */
    KilnResult(KILN_CALL* set_by)(KilnOwner owner, KilnEntity entity, const KilnRulesPlayer* rules);
    /* since 0.2.0-dev.32.17 (check header.size): collision readiness, the teleport count and the protection in effect for
     * one character, read from the game (KilnRulesLanding; out->size set first). On the server world's thread: player
     * entity `entity` of the server world. On the client's world thread (a game): the local player (entity 0 or the
     * local player's id; KILN_ERR_NOT_FOUND for another), its readiness in the prediction world and its teleport count
     * in the client world (the server's count, replicated: TELEPORTS_KNOWN clear when that world or its copy is not
     * there). KILN_ERR_WRONG_THREAD elsewhere;
     * KILN_ERR_UNAVAILABLE when the read is off on this build or side (KILN_RULES_HOOK_LANDING clear, the status detail
     * says why) or that world or the local player is not there now; KILN_ERR_NOT_FOUND when the entity has no
     * MovementCollider there. The flags say which fields were read. */
    KilnResult(KILN_CALL* landing)(KilnEntity entity, KilnRulesLanding* out);
} KilnRulesApi;

#ifdef __cplusplus
}
#endif
#endif

/* SPDX-License-Identifier: MIT
 * kiln.playeranim v1: states of mods in the player's animation graph, merged from every enabled mod at boot.
 * Format of a definition: <mod>/assets/player-states.json (schema/player-states.schema.json). Reference merge:
 * tools/animcook/anicook/playergraph.py; this service's portable port is native/services/playeranim/merge.cpp, and the
 * two give the same bytes for the same inputs (native/services/playeranim/tests/run.sh).
 *
 * The player's graph (21319e83-5087-4fff-8795-22997843649e, keen::anim_graph::runtime_graph::AnimationGraphResource2_0)
 * is one resource for every player, so two mods can't each override it. When the game's resource service comes up
 * (kiln.assets' when_resources_ready, on the game's thread, before the game reads it) this service reads the game's
 * graph, adds every enabled mod's states beside the game states they name (`like`), and serves the result with
 * resource_put. Server and clients do the same merge from the same mods and get the same bytes; graph_hash() says
 * which graph a side serves, so the join handshake can compare them.
 *
 * The graph is served once and never changed: an override of it put while a player's graph is live kills the game.
 * Full-body poses declared by a committed OnBoot author are included before the first read.
 * A mod's unload leaves the served graph in place until restart.
 *
 * With no player states to merge the game's graph stays in use (KILN_PA_UNTOUCHED). Actor playback still reads
 * type layouts at boot and may register sequences. Game state queries decode the player graph on demand.
 *
 * Fails closed. A wrong definition refuses that state only (KILN_PA_REFUSED, with the reason). A merge that cannot be
 * proven on this game build (the game's graph does not re-encode to its own bytes, a field the merge writes is gone,
 * the merged graph fails its own checks) leaves the game's graph in place. state() is KILN_PA_OFF. States already
 * refused keep their reason. The remaining mod states are KILN_PA_UNAVAILABLE with the service's reason.
 *
 * Sides: both (a mod's player states need "side": "both" and "clients": "mod" in its kiln.mod.json, or they are
 * refused). Graph queries may run on any thread. Runtime actor operations require the server tick thread outside
 * world programs. Strings stay valid for the life of the process.
 * The graph merge capabilities are anim.player_states and anim.villager_states; anim.pose_numbers is a pose's own numbers.
 */
#ifndef KILN_PLAYERANIM_H
#define KILN_PLAYERANIM_H
#include "../kiln_api.h"
#ifdef __cplusplus
extern "C" {
#endif

#define KILN_PLAYERANIM_SERVICE "kiln.playeranim"
#define KILN_PLAYERANIM_VERSION 1u

/* state() */
enum {
    KILN_PA_OFF = 0,       /* turned off, or the merge cannot be proven on this game build: the game's own graph is served */
    KILN_PA_WAITING = 1,   /* the game's resource service isn't up yet: nothing is merged yet */
    KILN_PA_UNTOUCHED = 2, /* no state to merge (none defined, or every one refused): the game's own graph */
    KILN_PA_MERGED = 3,    /* the merged graph is served */
};

/* How a sequence enters a state: KilnPaGameState.kind, KilnPaState.kind */
enum {
    KILN_PA_KIND_STATE = 0,   /* SetAnimationEvent.animationName = the state's GUID (full-body machines) */
    KILN_PA_KIND_OVERLAY = 1, /* SetAnimationOverlayEvent.overlayName = the state's GUID (overlay machines) */
    KILN_PA_KIND_POSE = 2,    /* a looping whole-body player pose */
};

/* KilnPaState.status */
enum {
    KILN_PA_LIVE = 0,        /* in the served graph */
    KILN_PA_REFUSED = 1,     /* not merged: `reason` says why */
    KILN_PA_PENDING = 2,     /* reserved. Late declarations are refused. */
    KILN_PA_UNAVAILABLE = 3, /* the merge is off on this game build: `reason` is the service's */
};

/* A state of the game's own player graph. The graph holds ids, never GUIDs: a sequence that names a game state needs a
 * GUID whose FNV-1a-32 is the id, and only the game's own sequences have one. */
typedef struct KilnPaGameState {
    uint32_t size;      /* set by the caller */
    uint32_t kind;      /* KILN_PA_KIND_* */
    uint32_t id;        /* the id that enters it (the first of id_count); 0 when id_count is 0 */
    uint32_t id_count;  /* 1 for most, 4 for a jump-attack state, 0 for a state no id enters (Idle_Block) */
    KilnStr machine, name;
} KilnPaGameState;

/* A state a mod defines (its assets/player-states.json, or from code). */
typedef struct KilnPaState {
    uint32_t size;      /* set by the caller */
    uint32_t status;    /* KILN_PA_LIVE ... */
    uint32_t kind;      /* KILN_PA_KIND_* */
    uint32_t id;        /* FNV-1a-32 of guid: what the graph compares */
    uint8_t guid[16];   /* game byte order: UUIDv5 "<mod>:state:<name>" (BlockIds.Derive(mod, "state", name)) */
    KilnStr mod, name, like, machine, reason;  /* machine: the debug name of the machine it is in; reason: empty when live */
    /* Since 0.2.0-dev.33.31. A caller built before it gives the smaller size and gets what that holds. */
    uint32_t sync;     /* 1: a pose that begins as far through its clip as the pose before it (its "sync") */
    uint32_t reserved; /* 0 */
    /* Since 0.2.0-dev.33.33. */
    uint32_t villagers;       /* 1: the mod asks for this state in the villagers' graph too (its "villagers") */
    uint32_t villager_status; /* KILN_PA_LIVE ... of it in the villagers' graph; read it only when villagers is 1 */
    KilnStr villager_reason;  /* why it is not in the villagers' graph; empty when it is, or when villagers is 0 */
    /* Since mod API 0.2.80 (0.2.0-dev.33.37). Seconds in the served clip, clip_to -1 without a part. */
    float clip_from, clip_to, clip_speed;
    uint32_t playback_flags;  /* bit 0: server start, bit 1: loop given, bit 2: repeats */
} KilnPaState;

/* Whose animation graph a resource is, as this side serves it: KilnPaGraphInfo.source. */
enum {
    KILN_PA_SOURCE_GAME = 0, /* the game's own */
    KILN_PA_SOURCE_KILN = 1, /* Kiln's merge (into the game's graph, or into a mod's: KilnPaGraphInfo.mod) */
    KILN_PA_SOURCE_MOD = 2,  /* a mod's graph in place of, or beside, the game's */
};

typedef struct KilnPaGraphInfo {
    uint32_t size;   /* set by the caller */
    uint32_t source; /* KILN_PA_SOURCE_* */
    KilnStr mod;     /* MOD: that mod; KILN: the mod whose graph Kiln merged into; empty otherwise */
    KilnStr hash;    /* of the served bytes, as graph_hash (for Kiln's own merge that one); "0000000000000000" for the game's own */
} KilnPaGraphInfo;

/* Qualified once on the server tick; every animation operation rechecks the entity. */
typedef struct KilnPaTarget {
    uint32_t entity, generation;
    uint64_t session, layout;
    uint64_t player_session; /* exact record-backed incarnation for a reserved player ID, otherwise 0 */
} KilnPaTarget;

typedef struct KilnPaSequence {
    uint32_t id, call;
    int64_t time;
} KilnPaSequence;

typedef struct KilnPaFrame {
    KilnPaSequence active, pending;
    uint32_t dead, playing;
} KilnPaFrame;

/* What a live pose of a mod reads beside its clip (pose_info). */
#define KILN_PA_POSE_NUMBERS 3 /* the most it reads: two numbers of the mod's own and its start time */
typedef struct KilnPaPoseInfo {
    uint32_t size;   /* set by the caller */
    uint32_t start;  /* the id of the number that says when it began ("loop": false, "timed"); 0 for a pose that begins on each screen when it comes */
    uint32_t count;  /* the numbers of the mod's own its "blend" reads */
    uint32_t numbers[KILN_PA_POSE_NUMBERS - 1]; /* FNV-1a-32 of BlockIds.Derive(mod, "input", name)'s bytes */
} KilnPaPoseInfo;

#define KILN_PA_NUMBER_START 0u /* the id that stands for the start of what the sequence plays, in seconds of the server's clock (KilnPaSequence.time) */
typedef struct KilnPaNumber {
    uint32_t id;
    uint32_t reserved; /* 0 */
    double value;      /* a pose reads a float; a start is exact to the microsecond */
} KilnPaNumber;

typedef struct KilnPlayerAnimApi {
    KilnServiceHeader header; /* { sizeof(KilnPlayerAnimApi), KILN_PLAYERANIM_VERSION } */

    int32_t(KILN_CALL* state)(void); /* KILN_PA_* */

    /* 16 hex digits: the first 8 bytes of SHA-256 over the served graph's bytes. "0000000000000000" when the graph is
     * the game's own (untouched, off, waiting): what a side without the service is taken to have. */
    KilnStr(KILN_CALL* graph_hash)(void);

    /* ---- the lookup (fixed for weapon-moves, inbox note player-anim-04) ---- */

    /* name: "State", "Machine/State", or "0x" plus eight hex digits (entry id). KILN_OK and *out_matches = how many machines have it (out = the first, in the
     * graph's order); KILN_ERR_NOT_FOUND: none; KILN_ERR_UNAVAILABLE: the game's graph cannot be read on this build. */
    KilnResult(KILN_CALL* game_state)(KilnStr name, KilnPaGameState* out, uint32_t* out_matches);
    /* Every id that enters that state (out_count is set even when capacity is too small). */
    KilnResult(KILN_CALL* game_state_ids)(KilnStr name, uint32_t* out, size_t capacity, size_t* out_count);
    /* KILN_ERR_NOT_FOUND: the mod defines no such state. */
    KilnResult(KILN_CALL* mod_state)(KilnStr mod, KilnStr name, KilnPaState* out);
    /* Every state mods define, by mod id, then name (UTF-8 bytes). 0 while waiting. */
    uint32_t(KILN_CALL* state_count)(void);
    KilnResult(KILN_CALL* state_at)(uint32_t index, KilnPaState* out);

    /* ---- definitions from code, status ---- */

    /* A transient OnBoot declaration: {"mod","generation","name","playerState"} (a player-states.json entry, checked
     * at once), {"mod","generation","name","pose"} or {"mod","generation","name","state","duration"}. kiln.boot must
     * have the mod in its OnBoot at that generation, and the generation must commit before resources are served.
     * Duration is in 60 Hz ticks. "timed": true (since 0.2.0-dev.33.28) beside a "state" that the mod's cook made timed: the sequence takes a
     * start on the server's clock (pose_numbers). The report is {"status":"pending"} or {"status":"refused","reason"}; *out_len is
     * its length, and a report buffer too small for it is KILN_ERR_BUFFER_TOO_SMALL with nothing staged (a null
     * report stages without one). KILN_ERR_UNAVAILABLE without a generation and after the resource-ready callback. */
    KilnResult(KILN_CALL* define_json)(KilnStr json, char* report, size_t capacity, size_t* out_len);

    /* Reserved, currently returns KILN_ERR_UNAVAILABLE. */
    KilnResult(KILN_CALL* prune_pending)(KilnStr mod, KilnStr defined_names_json);

    /* JSON: state, hash, the states with status and reason, the machines touched, bytes before and after, the merge's
     * time. KILN_ERR_BUFFER_TOO_SMALL sets *out_len to the length needed. */
    KilnResult(KILN_CALL* status_json)(char* json, size_t capacity, size_t* out_len);

    /* The index-th state with that name, in the graph's order (index < the *out_matches game_state gives). name:
     * "State" or "Machine/State". KILN_ERR_NOT_FOUND: no such state or index past the end; KILN_ERR_UNAVAILABLE: the
     * game's graph cannot be read on this build. Added v1 (appended); check header.size before calling. */
    KilnResult(KILN_CALL* game_state_at)(KilnStr name, uint32_t index, KilnPaGameState* out);
    /* Every id that enters the index-th state with that name (out_count is set even when capacity is too small). Added
     * v1 (appended); check header.size before calling. */
    KilnResult(KILN_CALL* game_state_ids_at)(KilnStr name, uint32_t index, uint32_t* out, size_t capacity, size_t* out_count);

    /* ---- the villager graph (appended in 0.2.0-dev.31.33, villager combat; check header.size before calling) ----
     * The villager graph 402df515-5965-4b01-a17b-17d482a91af4 (the game's 39 villagers on the player's skeleton) gets the
     * player's melee (unarmed, sword and shield, greatsword, hammer, dual daggers), block, hit, stun and die machines, the
     * tools' harvest swing (since 0.2.0-dev.33.3) and the hit flinch overlay, nested under its Main machine (reference
     * tools/animcook/anicook/villagergraph.py, port native/services/playeranim/villager.cpp: the same bytes), in a start
     * where villager combat bodies are made (capability villagers.combat.body), once, when the resource service comes up,
     * from the game's own two graphs.
     * Capability anim.villager_states, decided then, before mods load. */
    /* KILN_PA_*: UNTOUCHED when no villager got a combat body in this start, OFF when the merge cannot be proven (the
     * game's villager graph is served), MERGED when the merged graph is served. */
    int32_t(KILN_CALL* villager_state)(void);
    /* 16 hex digits of the served villager graph (as graph_hash); "0000000000000000" when it is the game's own. */
    KilnStr(KILN_CALL* villager_graph_hash)(void);
    /* 1: the served villager graph enters a state on this state-input id (the FNV-1a-32 of the state GUID a sequence's
     * SetAnimationEvent names); 0: it does not, or the villager graph is the game's own. */
    int32_t(KILN_CALL* villager_enters)(uint32_t state_id);

    /* Runtime actor animation. Server tick outside a world program. Capture must resolve a real world/generation.
     * Locomotion reads both fields; pass both new values to set them or neither to read only. */
    KilnResult(KILN_CALL* capture)(KilnEntity entity, KilnPaTarget* target);
    KilnResult(KILN_CALL* locomotion)(const KilnPaTarget* target, uint32_t* idle, uint32_t* moving,
                                     const uint32_t* new_idle, const uint32_t* new_moving);
    /* Looks up a registered actor or pose sequence by its full GUID. Duration is in ticks at 60 Hz. */
    KilnResult(KILN_CALL* sequence_asset)(const uint8_t guid[16], uint32_t* duration);
    KilnResult(KILN_CALL* sequence_frame)(const KilnPaTarget* target, KilnPaFrame* frame);
    /* Start a proven sequence when idle or when the given ticket still owns the actor. With sequence 0, retract the
     * owned pending trigger or stop the owned active sequence. Never overwrite an unrelated pending trigger. */
    KilnResult(KILN_CALL* sequence_change)(const KilnPaTarget* target, uint32_t sequence, const KilnPaSequence* expected,
                                          KilnPaSequence* queued);

    /* ---- a pose's numbers (appended in 0.2.0-dev.33.28; check header.size before calling) ---- */
    /* Any thread. KILN_ERR_NOT_FOUND: no live pose of the mod with that name. */
    KilnResult(KILN_CALL* pose_info)(KilnStr mod, KilnStr name, KilnPaPoseInfo* out);
    /* Server tick outside programs. The numbers a player's pose reads, from the next step on until this pose ends; count 0 lets go of them.
     * A creature takes one, KILN_PA_NUMBER_START, for a sequence declared "timed".
     * `sequence`: what sequence_change gave for the pose, pending or active (KILN_ECS_ERR_CONFLICT when it is neither).
     * Every client draws them; the player's own from its prediction. KILN_ERR_UNAVAILABLE: this build has no place for them (capability
     * anim.pose_numbers says why); the pose then plays with each at 0. */
    KilnResult(KILN_CALL* pose_numbers)(const KilnPaTarget* target, const KilnPaSequence* sequence, const KilnPaNumber* numbers, uint32_t count);
    /* Server tick outside programs. The server world's clock in this step, in nanoseconds: what KilnPaSequence.time counts.
     * KILN_ERR_UNAVAILABLE when it cannot be read. */
    KilnResult(KILN_CALL* clock)(int64_t* now);

    /* ---- any animation graph (appended in 0.2.0-dev.33.33; check header.size before calling) ---- */
    /* Any thread. guid: an animation graph resource (game byte order), such as the one a creature's template names.
     * KILN_ERR_NOT_FOUND: there is no such graph; KILN_ERR_UNAVAILABLE: it cannot be asked yet (the game's resource
     * service isn't up). */
    KilnResult(KILN_CALL* graph_info)(const uint8_t guid[16], KilnPaGraphInfo* out);
    /* Any thread. *out = 1 when the served graph enters a state on this state-input id (the FNV-1a-32 of the state GUID a
     * sequence's SetAnimationEvent names), 0 when it does not. An overlay's id is not such an id. KILN_ERR_NOT_FOUND: no
     * such graph; KILN_ERR_UNAVAILABLE: this build's graph cannot be read. */
    KilnResult(KILN_CALL* graph_enters)(const uint8_t guid[16], uint32_t state_id, uint32_t* out);
    /* Since 1.0. Any thread. Hash of the exact 33.x merge from these inputs for the join check.
     * Empty if there is no compatible older graph. villager_graph_hash still reports the full merge. */
    KilnStr(KILN_CALL* villager_legacy_hash)(void);
    /* Since 1.0. Installed crafter graphs and their retargeted assets, for the join check.
     * Empty when no crafter on a skeleton of their own got a combat body. */
    KilnStr(KILN_CALL* villager_crafter_hash)(void);
} KilnPlayerAnimApi;

#ifdef __cplusplus
}
#endif
#endif

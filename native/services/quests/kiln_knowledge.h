/* SPDX-License-Identifier: MIT
 * kiln.knowledge v1: the game's knowledge (every unlock, quest step, dialogue line heard, NPC rescued), per world and
 * per player, read, granted, revoked and watched from mods; the journal's vanilla quests; the dialogue-select event;
 * an opt-in veto of what clients ask for. Published by kiln-quests.dll (native/services/quests). Evidence:
 * docs/re/quests.md, docs/re/creatures.md section 7; usage: docs/kiln/services/knowledge.md. (Kept next to the service
 * while it is new; it belongs with the other service headers in native/core/abi/services/.)
 *
 * What the game keeps (server world, singleton G38Knowledge -> its registry):
 *  - a WORLD map (shared progress: NPC rescues, world quests, dialogue lines heard by anyone) and one map per player
 *    slot (personal knowledge: quest rewards, skill-point knowledge, ...), each id -> state. A state's low 32 bits are
 *    the value: Bool 0/1, Counter n, Flags a bit mask. Only ids listed in GameKnowledgeResource exist; an id can be a
 *    world object, a player object or both (a "twin": hasOptionalPlayerProgression).
 *  - The world map and the player maps of the players on the server are saved in the world save and replicated to
 *    every client (their journal, NPC directory, dialogue filters and map markers follow it).
 *  - Programs grant knowledge by pushing {id, type, value, player context} into KnowledgeTriggerQueue; the program
 *    update_knowledge_system_server applies it once per step (the world object if the id has one, then the player
 *    object for the player of the context), pays the object's XP, runs the query triggers and replicates. The queue
 *    can only raise values (Bool -> 1, Counter + n, Flags | bit).
 *
 * How Kiln changes it:
 *  - GRANT: the game's own apply function on {id, type, value, context} (exactly what the queue does), run by Kiln
 *    inside update_knowledge_system_server right after the game's own queue, in request order. A player grant of a
 *    twin id therefore also sets the world object (the game's rule). XP, query triggers, replication: the game's.
 *  - REVOKE / SET: a direct write of the map entry, the change-list entry and the version, the three things the
 *    game's apply writes (there is no game path that lowers a value), at the same point. The change list replicates:
 *    a client erases an id it receives with value 0. A revoked id is not written into the next save (the game saves
 *    non-zero values only). Re-granting a revoked player object pays its XP again. SET writes any value (no XP).
 *  - Without the in-step point (feature quests.changes off) GRANT falls back to a queue push from Kiln's program
 *    kiln_knowledge, REVOKE / SET answer KILN_ERR_UNAVAILABLE.
 *
 * Targets: 0 = the world map; a player entity (1..16 on a dedicated server: entity = slot + 1) = that player's map,
 * available while the player is on the server (their map is loaded): KILN_ERR_UNAVAILABLE otherwise.
 *
 * Threads: status, info, submit, result, events, last_seq, held_ops, decide, listen, settings, configure, roster_world,
 * roster_budget, npc_unlock_at: any thread.
 * get, list, list_states, query, resolve, name_of, catalog_*, journal_*, npc: the tick thread (KILN_ERR_WRONG_THREAD
 * elsewhere); they read game memory the knowledge program writes during the step. Results and events are produced in
 * Post (tick thread) of the step in which the game applied the change.
 * Fail soft: on an unknown build the missing parts answer KILN_ERR_UNAVAILABLE (status says which). */
#ifndef KILN_KNOWLEDGE_H
#define KILN_KNOWLEDGE_H
#include "kiln_api.h"
#include "services/kiln_capacity.h" /* KilnCapacityInfo: roster_budget (since 0.2.0-dev.29) */
#ifdef __cplusplus
extern "C" {
#endif

#define KILN_KNOWLEDGE_SERVICE "kiln.knowledge"
#define KILN_KNOWLEDGE_VERSION 1u

/* The game's KnowledgeType. */
enum {
    KILN_KNOW_BOOL = 0,
    KILN_KNOW_COUNTER = 1,
    KILN_KNOW_FLAGS = 2,
    KILN_KNOW_NONE = 0xff, /* no such object */
};

/* KilnKnowledgeInfo.flags: what GameKnowledgeResource says about an id. 0 = the game does not know it. */
enum {
    KILN_KNOW_WORLD = 0x01,       /* a world object (shared progress) */
    KILN_KNOW_PLAYER = 0x02,      /* a player object (per character) */
    KILN_KNOW_TWIN = 0x04,        /* world object with a player twin for personal progression (same id) */
    KILN_KNOW_ANALYTICS = 0x08,   /* the game reports it to its analytics when set */
    KILN_KNOW_EXPERIENCE = 0x10,  /* player object: the game pays XP when it is set (experience_id) */
    KILN_KNOW_SKILL_POINTS = 0x20 /* player object: gives skill points (skill_points) */
};

typedef struct KilnKnowledgeInfo {
    uint32_t size;          /* sizeof(KilnKnowledgeInfo) */
    uint32_t id;
    uint32_t flags;         /* KILN_KNOW_WORLD | ... */
    uint8_t world_type;     /* KILN_KNOW_BOOL/COUNTER/FLAGS of the world object, KILN_KNOW_NONE */
    uint8_t player_type;    /* the same for the player object */
    uint8_t skill_points;   /* player object: unlockedSkillPoints */
    uint8_t reserved;
    uint32_t world_flags;   /* Flags world object: the bits that exist (expectedFlags) */
    uint32_t player_flags;  /* Flags player object: expectedFlags */
    uint32_t experience_id; /* player object: experienceGainId (a BalancingRegistry experience value), 0 none */
} KilnKnowledgeInfo;        /* 28 bytes */

/* One id in one target's map. */
typedef struct KilnKnowledgeState {
    uint32_t size;      /* sizeof(KilnKnowledgeState) */
    KilnEntity target;  /* 0 world, else the player */
    uint32_t id;
    uint32_t value;     /* Bool 0/1, Counter n, Flags mask; 0 = not set */
    uint8_t type;       /* the object's type in this target (KILN_KNOW_*) */
    uint8_t new_mask;   /* the game's "new" markers (state bits 32..39); 0xff for an id without an entry */
    uint8_t present;    /* 1: the map has an entry for the id (it may hold 0 after a revoke) */
    uint8_t reserved;
    uint32_t reserved2;
    uint64_t step;      /* server-world step of the read */
} KilnKnowledgeState;   /* 32 bytes */

typedef struct KilnKnowledgeEntry {
    uint32_t id;
    uint32_t value;
} KilnKnowledgeEntry;

/* KilnKnowledgeListState.type_reason (since 0.2.0-dev.32.14): why type is or is not known. */
enum {
    KILN_KNOW_TYPE_READ = 0,      /* type is the target's static object's */
    KILN_KNOW_TYPE_NO_OBJECT = 1, /* the map holds an id this build defines no object of that target for (type NONE) */
    KILN_KNOW_TYPE_UNREAD = 2,    /* the build's static objects (or the object's type) did not read (type NONE) */
};

/* One set id of list_states (since 0.2.0-dev.32.14): list()'s id and value with the type of its object and the game's
 * "new" markers, so a list needs no info() per id. The type comes from the same per-build source as info(), get() and
 * object_at(): the target's static object in GameKnowledgeResource (the world's for target 0, else the player's). */
typedef struct KilnKnowledgeListState {
    uint32_t id;
    uint32_t value;      /* Bool 1, Counter n, Flags mask (never 0: only set ids are listed) */
    uint8_t type;        /* KILN_KNOW_BOOL/COUNTER/FLAGS; KILN_KNOW_NONE when it is not known (type_reason says why) */
    uint8_t type_reason; /* KILN_KNOW_TYPE_* */
    uint8_t new_mask;    /* the game's "new" markers (state bits 32..39) */
    uint8_t reserved;
} KilnKnowledgeListState; /* 12 bytes */

/* ---------------------------------------------------------------------------------------------- requests ------ */

/* KilnKnowledgeRequest.op */
enum {
    KILN_KNOW_OP_GRANT = 1,  /* value: Counter amount to add / Flags flag index (0..31) to set / Bool: ignored */
    KILN_KNOW_OP_REVOKE = 2, /* value: Flags flag index to clear, or KILN_KNOW_ALL (every flag; Bool / Counter: 0) */
    KILN_KNOW_OP_SET = 3,    /* value: the exact new value (a direct write: no XP, no "new" marker) */
};
#define KILN_KNOW_ALL 0xffffffffu

typedef struct KilnKnowledgeResult {
    uint32_t size;       /* sizeof(KilnKnowledgeResult) */
    uint32_t op;
    uint64_t request;    /* the id submit() returned */
    KilnEntity target;
    uint32_t id;
    KilnResult status;   /* KILN_OK, or why not (reason says it in words) */
    uint32_t steps;      /* steps from submit to the apply */
    uint32_t before;     /* the target's value before and after the apply */
    uint32_t after;
    uint8_t changed;     /* 1: the value changed */
    uint8_t experience;  /* since 0.2.0-dev.32.13: XP entries the game queued for this grant (one per player whose
                            player object with an experienceGainId changed: 0 or 1 for a player target; 0 when unknown,
                            without feature quests.grant_no_xp) */
    uint8_t experience_dropped; /* since 0.2.0-dev.32.13: 1 = KILN_KNOW_REQ_NO_EXPERIENCE took them out again */
    uint8_t reserved[5];
    uint64_t step;       /* server-world step of the apply */
    char reason[128];    /* "" on success, else why, NUL-terminated */
} KilnKnowledgeResult;   /* 184 bytes */

typedef void(KILN_CALL* KilnKnowledgeDoneFn)(const KilnKnowledgeResult* result, void* user);

enum { KILN_KNOW_REQ_UNCHECKED = 1 }; /* flags: a GRANT goes to the game's apply even when the id is in no static map (the
                                         game drops it; tests, see docs/kiln/services/npcs.md "The negative test") */
/* Since 0.2.0-dev.32.13 (shared progression): a GRANT without the knowledge's XP. The game's apply runs exactly as for
 * any grant (world twin, change list, version, analytics; the query triggers the game runs right after its apply see
 * the change, so quests, NPCs and the world react). The XP entry the game's per-player apply queued for this one grant
 * (a player object with experienceGainId whose value changed) is taken back out of the step's pending XP list before the
 * game pays it; KilnKnowledgeResult.experience_dropped says so. XP queued before or after it stays (kills, the game's
 * own knowledge, what the grant's query triggers unlock later in the step). Needs the in-step apply and feature
 * quests.grant_no_xp: submit answers KILN_ERR_UNAVAILABLE without them (share_status says why). If the pending list
 * cannot be validated before the apply, the grant is refused without applying. If validation or the cut fails after
 * applying, the result is UNAVAILABLE with a reason that knowledge may have changed and XP may be paid; only XP
 * suppression and the guard turn off, never an invented rollback or a guessed count. */
enum { KILN_KNOW_REQ_NO_EXPERIENCE = 2 };

typedef struct KilnKnowledgeRequest {
    uint32_t size;      /* sizeof(KilnKnowledgeRequest) */
    uint32_t op;        /* KILN_KNOW_OP_* */
    KilnEntity target;  /* 0 world, else a player in game */
    uint32_t id;
    uint32_t value;     /* see KILN_KNOW_OP_* */
    uint32_t flags;     /* KILN_KNOW_REQ_* or 0 */
    KilnKnowledgeDoneFn callback; /* may be NULL; runs once on the tick thread (Post of the apply step) */
    void* user;
} KilnKnowledgeRequest; /* 40 bytes */

/* ---------------------------------------------------------------------------------------------- queries ------- */

/* The game's KnowledgeQueryData (12 bytes, as in its data): a knowledge object compared to a value, or a named query
 * of GameKnowledgeQueryResourceDb (type EXTERN). */
enum { KILN_KNOW_Q_EXTERN = 0, KILN_KNOW_Q_BOOL = 1, KILN_KNOW_Q_COUNT = 2, KILN_KNOW_Q_FLAG = 3 };
enum { KILN_KNOW_CMP_GREATER = 0, KILN_KNOW_CMP_LESS = 1, KILN_KNOW_CMP_EQUALS = 2 };
typedef struct KilnKnowledgeQuery {
    uint32_t id;            /* knowledge id, or query id (EXTERN) */
    uint32_t compare_value;
    uint8_t compare;        /* KILN_KNOW_CMP_* */
    uint8_t type;           /* KILN_KNOW_Q_* */
    uint8_t player_only;    /* isExplicitPlayerKnowledgeQuery: the player's object even in shared progression */
    uint8_t reserved;
} KilnKnowledgeQuery;

/* query() mode */
enum {
    KILN_KNOW_MODE_SHARED = 0,   /* twins read the world object (shared progression) */
    KILN_KNOW_MODE_PLAYER = 1,   /* follow the player's own setting (personal progression on or off) */
    KILN_KNOW_MODE_PERSONAL = 2, /* twins read the player object (what the game's quest rewards use) */
};

/* ---------------------------------------------------------------------------------------------- names --------- */

/* KilnKnowledgeName.kind / catalog kinds */
enum {
    KILN_KNOW_NAME_KNOWLEDGE = 1, /* id is a knowledge id */
    KILN_KNOW_NAME_QUERY = 2,     /* id is a query id of GameKnowledgeQueryResourceDb (evaluate with query()) */
};
enum {
    KILN_KNOW_CAT_NPCS = 1,    /* NpcCollection: "npc:<debugName>" -> its unlock knowledge */
    KILN_KNOW_CAT_QUESTS = 2,  /* the journal's quests: "quest:0x<entryId>" -> the quest's "rewarded" knowledge */
    KILN_KNOW_CAT_QUERIES = 3, /* GameKnowledgeQueryResourceDb: "query:<name>" -> the query */
};

typedef struct KilnKnowledgeName {
    uint32_t size;            /* sizeof(KilnKnowledgeName) */
    uint32_t kind;            /* KILN_KNOW_NAME_* */
    uint32_t id;
    uint32_t catalog;         /* KILN_KNOW_CAT_* it came from, 0 raw */
    uint32_t index;           /* index in that catalog */
    KilnKnowledgeQuery query; /* the full requirement (npc unlock, quest steps): compare with query(); a plain
                                 knowledge name: {id, 1, EQUALS, BOOL} */
} KilnKnowledgeName;          /* 32 bytes */

/* ---------------------------------------------------------------------------------------------- journal ------- */

typedef struct KilnJournalQuest {
    uint32_t size;          /* sizeof(KilnJournalQuest) */
    uint32_t entry_id;      /* JournalEntryId; also the quest's player Bool knowledge "rewarded" */
    uint32_t name;          /* LocaTagId of the quest's name (texts are client data) */
    uint32_t priority;
    uint8_t source;         /* QuestSourceType: 0 None, 1 Flame, 2 Blacksmith, 3 Alchemist, 4 Huntress, 5 Farmer, ... */
    uint8_t type;           /* QuestType: 0 Auto, 1 WorldQuest, 2 PlayerQuest */
    uint8_t main;           /* isMainQuest */
    uint8_t tutorial;
    uint8_t all_players;    /* unlockForAllPlayers */
    uint8_t reserved[3];
    uint32_t steps;         /* journal entries (steps) */
    uint32_t rewards;
    uint32_t reward_xp[4];  /* experienceValueId of the first rewards (BalancingRegistry), 0 none */
    uint32_t reward_item[4];/* itemId of the first rewards, 0 none */
} KilnJournalQuest;         /* 64 bytes */

typedef struct KilnJournalStep {
    uint32_t size;          /* sizeof(KilnJournalStep) */
    uint32_t entry_id;
    uint32_t name;          /* LocaTagIds */
    uint32_t text;
    uint32_t map_marker;    /* the MapMarker.markerId tag of the step's marker, 0 none */
    KilnKnowledgeQuery visible;  /* knowledgeRequirement */
    KilnKnowledgeQuery done;     /* completionRequirement */
    uint32_t progress_steps;     /* progressStepsRequirement entries */
    uint32_t recommended_level;
    uint32_t item_icon;
} KilnJournalStep;          /* 56 bytes */

typedef struct KilnKnowledgeNpc {
    uint32_t size;          /* sizeof(KilnKnowledgeNpc) */
    uint32_t npc_id;        /* NpcId = FNV-1a-32 of the NPC template's GUID */
    uint32_t name;          /* LocaTagId */
    uint32_t workshop;      /* WorkshopId, 0 none */
    uint32_t item;          /* the summon tool's ItemId */
    KilnKnowledgeQuery unlock; /* unlockRequirement (id 0: always unlocked) */
    uint8_t unlocked;       /* the game's NpcRegistry says unlocked (npc_unlock_state_server), 0xff unknown */
    uint8_t crafting_assistant;
    uint8_t reserved[2];
} KilnKnowledgeNpc;         /* 36 bytes */

/* ---------------------------------------------------------------------------------------------- events -------- */

/* KilnKnowledgeEvent.kind */
enum {
    KILN_KNOW_EVENT_CHANGED = 1,        /* target's id: old_value -> new_value (request: the Kiln request, 0 = game) */
    KILN_KNOW_EVENT_DIALOGUE = 2,       /* ServerSelectDialogOptionEvent: target = player, npc, id = line id (0
                                           farewell, 1 missing requirement), old_value = 0 Start / 1 Stop */
    KILN_KNOW_EVENT_CLIENT = 3,         /* a client's TriggerKnowledgeAction: target = player, id, old_value = type,
                                           new_value = value; request = held id (0 = it went through) */
    KILN_KNOW_EVENT_DIALOGUE_HELD = 4,  /* a dialogue line's knowledge held for a decision: target = player, npc, id =
                                           line id, request = held id, flags = KILN_KNOW_CHECK_* that failed, extra =
                                           operations (held_ops), distance */
    KILN_KNOW_EVENT_RESOLVED = 5,       /* a held entry was decided: request = held id, new_value = 1 applied / 0
                                           dropped, flags: 1 = by a decide() call, 0 = by the default */
    KILN_KNOW_EVENT_ROSTER = 6,         /* since 0.2.0-dev.29: a roster entry's unlock state changed between two
                                           published snapshots of one world (see npc_unlock_at): target = the world
                                           kind (0 server, 2 client), npc = the world's generation, id = NpcId,
                                           old_value / new_value = 0 locked / 1 unlocked, extra = the knowledge version
                                           of the new snapshot, request = the snapshot's revision. A knowledge version
                                           change alone, and a world's first snapshot, are not events. step: that world's */
    KILN_KNOW_EVENT_XP_WITHHELD = 7,    /* since 0.2.0-dev.32.17: experience_guard kept XP from a player (posted in the Post of
                                           the step it happened in; share_status.withheld_events): target = player, id = the
                                           guarded id, flags = KILN_KNOW_WITHHELD_*. KNOWLEDGE (one per player/id per step):
                                           request = all XP entries taken out for that id in the step, extra = the id's
                                           player object's experience value id (its experienceGainId; 0
                                           when it did not read), old_value / new_value 0 (the game resolves the amount only
                                           when it pays). QUEST_REWARD (one event per amount of the reward): request = 1,
                                           old_value = the amount, new_value = its source (the game's ExperienceSourceType) */
};

/* KilnKnowledgeEvent.flags for XP_WITHHELD (since 0.2.0-dev.32.17) */
enum {
    KILN_KNOW_WITHHELD_KNOWLEDGE = 0x01,    /* the knowledge XP the per-player apply queued for the id, cut back out */
    KILN_KNOW_WITHHELD_QUEST_REWARD = 0x02, /* an amount of a journal quest's reward (id = the quest's entry id) */
};

/* KilnKnowledgeEvent.flags for DIALOGUE_HELD */
enum {
    KILN_KNOW_CHECK_REQUIREMENT = 0x01, /* the line's knowledgeRequirement is false for that player */
    KILN_KNOW_CHECK_DISTANCE = 0x02,    /* the player is farther from the NPC than settings.dialogue_range */
    KILN_KNOW_CHECK_ERROR = 0x04,       /* a check could not run (evaluator error, no position): counted as passed */
};

typedef struct KilnKnowledgeEvent {
    uint64_t seq;       /* 1, 2, 3, ... */
    uint64_t step;
    uint32_t kind;      /* KILN_KNOW_EVENT_* */
    KilnEntity target;
    uint32_t id;
    uint32_t old_value;
    uint32_t new_value;
    KilnEntity npc;
    uint64_t request;
    uint32_t flags;
    uint32_t extra;     /* CHANGED: the object's type */
    float distance;     /* DIALOGUE_HELD: metres, -1 unknown */
    uint32_t reserved;
} KilnKnowledgeEvent;   /* 64 bytes */

/* A held operation (the game's KnowledgeUnlockOperation + its player context). */
typedef struct KilnKnowledgeOp {
    uint32_t id;
    uint8_t type;       /* KILN_KNOW_BOOL/COUNTER/FLAGS */
    uint8_t reserved[3];
    uint32_t value;
    uint32_t context;   /* the game's KnowledgeTriggerEntityWrapper: (player << 16) | 1 */
} KilnKnowledgeOp;

/* decide() */
enum { KILN_KNOW_DENY = 0, KILN_KNOW_ALLOW = 1, KILN_KNOW_DEFAULT = -1 };
/* listen() kinds */
enum { KILN_KNOW_LISTEN_CLIENT = 0x1, KILN_KNOW_LISTEN_DIALOGUE = 0x2 };

/* ---------------------------------------------------------------------------------------------- settings ------ */

/* Security settings (kiln/config/knowledge.json, read at boot and when the file changes; configure() overrides them
 * until the file changes again). Both checks are OFF by default: see docs/kiln/services/knowledge.md "Security". */
typedef struct KilnKnowledgeSettings {
    uint32_t size;            /* sizeof(KilnKnowledgeSettings) */
    uint8_t veto_client;      /* hold every knowledge operation a client sends (TriggerKnowledgeAction); run it only
                                 if its id is allowed (allow list) or a listener allows it */
    uint8_t check_dialogue;   /* hold a dialogue line's knowledge; run it only if the line's requirement holds for the
                                 player and the player is within dialogue_range of the NPC (or a listener allows it) */
    uint8_t log_client;       /* log each distinct id clients send, once */
    uint8_t reserved;
    float dialogue_range;     /* metres; 0 = no distance check */
    uint32_t allow_count;     /* settings(): ids in the allow list (configure ignores it; use allow()) */
    uint32_t reserved2;
} KilnKnowledgeSettings;      /* 20 bytes */

/* ---------------------------------------------------------------------------------------------- status -------- */

typedef struct KilnKnowledgeStatus {
    uint32_t size;          /* sizeof(KilnKnowledgeStatus) */
    uint8_t knowledge;      /* reads, grants (feature quests.knowledge) */
    uint8_t changes;        /* in-step apply: revoke, set, ordered grants, change events (quests.changes) */
    uint8_t journal;        /* journal + query evaluator (quests.journal) */
    uint8_t npc;            /* NpcRegistry unlock states (quests.npc) */
    uint8_t dialogue;       /* dialogue events / hold (quests.dialogue + the kiln_knowledge program) */
    uint8_t client_input;   /* client knowledge input hold (quests.client_input) */
    uint8_t program;        /* kiln_knowledge runs */
    uint8_t world;          /* a server world with a knowledge registry exists */
    uint32_t world_objects; /* GameKnowledgeResource: static world objects */
    uint32_t player_objects;
    uint32_t world_entries; /* entries in the world map now */
    uint32_t players;       /* player maps loaded now */
    uint32_t npcs, quests, queries; /* catalog sizes */
    uint32_t pending;       /* requests waiting for the next apply */
    uint64_t submitted, applied, failed;
    uint64_t changes_seen;  /* KILN_KNOW_EVENT_CHANGED events produced */
    uint64_t client_ops, client_vetoed, dialogue_events, dialogue_held, dialogue_dropped;
    uint64_t last_seq;
    uint32_t queue_max;     /* most entries seen in KnowledgeTriggerQueue at the apply */
    uint32_t applying;      /* the game's knowledge update has run in this world (the world runs, the save's knowledge
                             * is in the maps; before that the maps read empty and changes wait). 0 without quests.changes */
    char reason[160];       /* why a part is off, "" when all is on */
} KilnKnowledgeStatus;      /* 296 bytes */

/* ---------------------------------------------------------------------------------------------- the roster ---- */
/* Since 0.2.0-dev.29 (package 17c, chapter 17.3 decisions I2 and I7). The game keeps the roster's unlock states in one
 * 64-bit value per NpcRegistry (entry 64 would share entry 0's bit); Kiln keeps a second page of 64 beside each
 * registry when a mod's roster needs more than 64 entries (docs/re/npc-roster.md), so the roster holds 64 entries, or
 * 128 where that page is installed. These reads answer from an immutable snapshot that each world publishes after its
 * step (Post): any thread, never a game call on the caller's thread. The snapshot is that of the world's last completed
 * step; a step whose registry could not be read publishes NOT_READY, never an older answer.
 *
 * A roster the boot build cannot hold (more than 128 entries, or more than 64 where the second page cannot be
 * installed on this side) stops the start before any world loads, always the same way, with a boot generation or
 * without one and for a required boot mod as for any other: kiln/state/roster-refused.json first
 * (schema/state-roster-refused.schema.json; the next start moves it to roster-refused.last.json), an error line in
 * kiln.log, then kiln.boot's stop_start (its stop line, progress.json "failed", boot.json "boot"."stop"), on a game
 * client a message box that closes after 60 s, and the process ends with KILN_KNOW_ROSTER_EXIT_CODE (a Linux parent
 * under Wine sees 2). Nothing may restart on it: the next start stops the same way. A start-time act only: once a
 * world is present or has run in this process, nothing is stopped (an error line says so). Beside an older kiln.boot
 * without stop_start, kiln.knowledge stops by itself (no boot.json stop record, no progress.json "failed"); an older
 * kiln.knowledge cannot be made to stop: run one matched bundle. A lost page is computed again on a dedicated server
 * only; a game client keeps its ids "kept" until the game's own next evaluation.
 *
 * Since 0.2.0-dev.29 the start stops the same way when the WHOLE build of the mods' native quests, knowledge and NPCs
 * fails and nothing of it is served, while at least one enabled mod ships such content: reading the mods' files
 * failed in a way that is no one mod's, the build threw, the shared resources did not build (the manifest's "failed"), kiln.assets refused the built
 * pack or is not there, or the hook on the game's resource start (assets/ResourceInit) is not there. Its state file is
 * kiln/state/content-refused.json (schema/state-content-refused.schema.json; moved to content-refused.last.json at the
 * next start), its exit code KILN_KNOW_CONTENT_EXIT_CODE (a Linux parent under Wine sees 3). One mod's own errors
 * never stop the start, a file of its own that throws when read included: that mod is loaded without its native
 * content, as before.
 *
 * world_kind: KILN_WORLD_SERVER (0, this process's server world, a hosting client's included) or KILN_WORLD_CLIENT
 * (2, this process's client world). Prediction (1) and any other value: KILN_ERR_INVALID_ARGUMENT. A generation is
 * the core session's counter of that kind (KilnSessionInfo.sessions[kind]); 0 is no token, and is
 * KILN_ERR_INVALID_ARGUMENT when supplied. A token is process-local: never save or send it.
 *
 * roster_world: *out_generation = the world's token, *out_readiness = KILN_CAPACITY_VALID; or *out_generation = 0
 *   with KILN_CAPACITY_NO_WORLD (no such world now) or KILN_CAPACITY_NOT_READY (no complete snapshot of this world
 *   yet, or its roster is one Kiln cannot read: more entries than this side's maximum). KILN_OK in all three cases.
 * roster_budget: the world's roster entries as a KilnCapacityInfo (world scope): capacity 64 or 128 (EXPANDED set
 *   when the second page is installed), game_used = the entries of the collection Kiln found at boot, kiln_used =
 *   the entries Kiln's build added, reserved = entries neither of them put there. readiness WORLD_ENDED for a token
 *   of a world that ended (or another generation), NOT_READY before its first complete snapshot, VALID otherwise.
 * npc_unlock_at: one NpcId's state in the world's snapshot. readiness as roster_budget, plus KILN_NPC_UNKNOWN_ID for
 *   an id the ready snapshot does not have. unlocked and knowledge_version (the engine's u16, zero-extended) are
 *   valid only at KILN_CAPACITY_VALID; world_kind and generation always repeat the request; revision is the
 *   snapshot's (or the service's current one when there is none). npc_id 0: KILN_ERR_INVALID_ARGUMENT.
 * KILN_ERR_UNAVAILABLE: the reads are off for that kind on this side (client world on a dedicated server; the NPC
 *   registry's layout did not resolve, feature quests.npc). out->size smaller than the struct: INVALID_ARGUMENT. */
#define KILN_NPC_UNKNOWN_ID 7u /* npc_unlock_at's readiness for an id the snapshot does not have (not a capacity readiness) */
#define KILN_KNOW_ROSTER_EXIT_CODE 0x4B02u /* the start stopped: the mods' roster cannot be held (a Unix wrapper sees 2) */
#define KILN_KNOW_CONTENT_EXIT_CODE 0x4B03u /* the start stopped: the mods' native quests and NPCs could not be built at all (a Unix wrapper sees 3) */

typedef struct KilnNpcUnlockReply {
    uint32_t size;              /* set by the caller: sizeof(KilnNpcUnlockReply) */
    uint32_t readiness;         /* KILN_CAPACITY_VALID, NO_WORLD, WORLD_ENDED, NOT_READY or KILN_NPC_UNKNOWN_ID */
    uint32_t world_kind;        /* as requested */
    uint32_t generation;        /* as requested */
    uint32_t npc_id;            /* as requested */
    uint32_t unlocked;          /* 1 / 0, only at VALID */
    uint32_t knowledge_version; /* the snapshot's engine knowledge version (u16), only at VALID */
    uint32_t reserved_zero;
    uint64_t revision;          /* +32 */
} KilnNpcUnlockReply;           /* 40 bytes */

/* ---------------------------------------------------------------------------------------------- the table ----- */

/* ------------------------------------------------------------------------------------- the Mother Flame ------ */
/* The world's flame level. The authoritative store is the `Level` attribute of the world's progress entity (template
 * 3_MotherFlame); the game copies it into NetworkServerProgress.level (what clients get) and into
 * ServerProgressSystem.progressLevel (what the altar, water-source and fog rules read) every step. flame_set writes it the
 * way the game's own admin command does (MarkWritten, the attribute's slot, the attribute formula), from a program of
 * Kiln's inside the step. Evidence: docs/re/world-status.md section 11. */
#define KILN_FLAME_NO_VALUE 0xffffffffu
enum {
    KILN_FLAME_QUEUE_MAX = 8,
    KILN_FLAME_MIRROR_UPDATES = 180,
    /* One active request plus eight waiting; each can use its apply update and 181 mirror updates. Pauses can extend it. */
    KILN_FLAME_BATCH_UPDATES = (KILN_FLAME_QUEUE_MAX + 1) * (KILN_FLAME_MIRROR_UPDATES + 2)
};

typedef struct KilnFlameStatus {
    uint32_t size;           /* sizeof(KilnFlameStatus) */
    uint8_t available;       /* 1: flame_set can work (the game's attribute functions resolved, program active) */
    uint8_t found;           /* 1: the program saw the progress entity in the last 3 s (a world with a Mother Flame runs) */
    uint8_t tracked;         /* 1: the Level component has a change tracker, so a write is marked for save and replication */
    uint8_t reserved;
    KilnEntity entity;       /* the progress entity, 0 until seen */
    uint32_t level;          /* the Level attribute's value (the authoritative store) */
    uint32_t cap;            /* its second value: the game's formula limits the level to it (the game's flameLevelMax) */
    uint32_t network_level;  /* NetworkServerProgress.level (the copy clients get) */
    uint32_t system_level;   /* ServerProgressSystem.progressLevel, KILN_FLAME_NO_VALUE when it cannot be read (tick thread only) */
    uint32_t pending;        /* requests waiting for the next step */
    uint64_t step;           /* the program's update counter at the last sample */
    uint64_t submitted, applied, failed;
    char reason[96];         /* why available is 0, "" otherwise */
} KilnFlameStatus;           /* 160 bytes */

typedef struct KilnFlameResult {
    uint32_t size;           /* sizeof(KilnFlameResult) */
    KilnResult status;       /* KILN_OK: written (see mirrored), else why not (reason) */
    uint64_t request;
    uint32_t requested;
    uint32_t before;         /* the Level attribute before and after (after is read back once the game's formula ran) */
    uint32_t after;
    uint32_t cap;
    uint8_t marked;          /* 1: MarkWritten ran (the component has a change tracker) */
    uint8_t mirrored;        /* 1: NetworkServerProgress.level followed */
    uint8_t clamped;         /* 1: the game's formula limited the value (after != requested) */
    uint8_t reserved;
    uint32_t steps_to_mirror;  /* steps from the write until NetworkServerProgress.level read the new value (0: not seen) */
    uint32_t system_level;   /* KILN_FLAME_NO_VALUE (read it with flame_status) */
    uint32_t reserved2;
    uint64_t step;           /* the program update the write ran in */
    char reason[96];
} KilnFlameResult;           /* 152 bytes */

/* ------------------------------------------------------------------------------- shared progression ---------- */
/* Since 0.2.0-dev.32.13 (check header.size covers a member before calling it). What a mod that
 * shares progress between players needs: grants without the knowledge's XP (KILN_KNOW_REQ_NO_EXPERIENCE above), the
 * list of every static knowledge object, a catch-up that raises one player to a set of values over several steps, and
 * a guard that withholds the XP of chosen ids for a player during play (experience_guard).
 * Evidence: docs/re/quests.md 2.5; behaviour as described for StlnG's Enshrouded Together (inspiration only). */

/* object_count / object_at kinds: which static map of GameKnowledgeResource */
enum { KILN_KNOW_OBJECTS_WORLD = 1, KILN_KNOW_OBJECTS_PLAYER = 2 };

/* A catch-up raises one player to at least the given values: per id, a Bool is set, a Counter raised by the missing
 * amount (one grant of target - current), a Flags object gets each missing flag of the target mask (one grant per flag;
 * flags the object does not have are left out). Everything goes through the game's own apply (KILN_KNOW_OP_GRANT), a
 * few operations per step inside the game's knowledge update, so the query triggers and replication keep up. Values are
 * read when an id's turn comes, so ids the player gained meanwhile cost nothing; values above the target stay. */
enum {
    KILN_KNOW_CATCHUP_NO_EXPERIENCE = 0x1, /* every grant as KILN_KNOW_REQ_NO_EXPERIENCE (needs share_status.no_experience) */
    KILN_KNOW_CATCHUP_NOW = 0x2,           /* do not wait for the player's character record (see WAITING) */
};
/* KilnKnowledgeCatchUpStatus.state */
enum {
    KILN_KNOW_CATCHUP_WAITING = 0,     /* not started: the world's knowledge update has not run yet, or the player's
                                          character record (it arrives ~3.5 s after the join and is written straight into
                                          the map, so grants before it would be lost) has not been seen yet; a record
                                          not seen within 600 steps is not waited for any longer. A record that
                                          arrives while it runs makes it check every id again. */
    KILN_KNOW_CATCHUP_RUNNING = 1,
    KILN_KNOW_CATCHUP_DONE = 2,        /* every id was reached (final) */
    KILN_KNOW_CATCHUP_CANCELLED = 3,   /* catchup_cancel or its owner unloaded (final; grants applied before it stay) */
    KILN_KNOW_CATCHUP_PLAYER_LEFT = 4, /* the player left (their knowledge block was released): it never resumes, also
                                          not when they join again (start a new one then: ids already reached cost no
                                          grant) (final) */
    KILN_KNOW_CATCHUP_FAILED = 5,      /* the world stopped, the game's apply faulted, or its requested XP suppression
                                          failed (final; reason) */
};

typedef struct KilnKnowledgeCatchUpRequest {
    uint32_t size;                     /* sizeof(KilnKnowledgeCatchUpRequest) */
    KilnEntity target;                 /* a player in game */
    const KilnKnowledgeEntry* entries; /* id -> the least value: Bool 1, Counter n, Flags a mask (copied by the call) */
    uint32_t count;                    /* 1 .. 65536 */
    uint32_t flags;                    /* KILN_KNOW_CATCHUP_* */
    uint32_t per_step;                 /* the most grants a step; 0 = 256. The step's total stays below the queue's
                                          limit (share_status.queue_limit) with the game's own operations counted */
    uint32_t queue_below;              /* 0, or a lower limit for this one: it grants only while the step's total (the
                                          game's own operations, Kiln's requests and the grants of every catch-up before
                                          it) stays below this */
} KilnKnowledgeCatchUpRequest;          /* 32 bytes */

typedef struct KilnKnowledgeCatchUpStatus {
    uint32_t size;          /* sizeof(KilnKnowledgeCatchUpStatus) */
    uint32_t state;         /* KILN_KNOW_CATCHUP_* */
    uint64_t id;
    KilnEntity target;
    uint32_t entries;       /* ids asked for */
    uint32_t reached;       /* ids whose turn came (entries when DONE) */
    uint32_t raised;        /* of them: ids that needed at least one grant */
    uint32_t skipped;       /* of them: no player object of that id (or a Flags mask with none of its flags) */
    uint32_t applied;       /* grants the game applied */
    uint32_t failed;        /* grants that did not apply (the reason of the last one in reason) */
    uint32_t experience_dropped; /* XP entries taken out (KILN_KNOW_CATCHUP_NO_EXPERIENCE) */
    uint32_t steps;         /* steps that applied at least one grant */
    uint32_t reserved;
    uint64_t submitted_step, finished_step; /* server-world steps (finished: 0 until final) */
    char reason[128];       /* why it waits, ended or failed; "" while it runs normally */
} KilnKnowledgeCatchUpStatus; /* 200 bytes */

typedef struct KilnKnowledgeShareStatus {
    uint32_t size;               /* sizeof(KilnKnowledgeShareStatus) (0 = the full size; a smaller size gets that much) */
    uint8_t no_experience;       /* KILN_KNOW_REQ_NO_EXPERIENCE works (quests.changes + quests.grant_no_xp) */
    uint8_t objects;             /* object_count / object_at work on this build (quests.objects); they answer once a
                                    world's knowledge registry is found */
    uint8_t catch_up;            /* catch-ups work (the in-step apply, quests.changes) */
    uint8_t guard;               /* experience_guard works (quests.grant_no_xp; 0 also when its detour failed) */
    uint32_t world_objects;      /* object_count(KILN_KNOW_OBJECTS_WORLD) */
    uint32_t player_objects;     /* object_count(KILN_KNOW_OBJECTS_PLAYER) */
    uint32_t catch_ups;          /* catch-ups not final */
    uint32_t queue_limit;        /* the operations a step may hold in all: the queue's capacity less a margin of 1/64
                                    (2016 of 2048, the limit shared-progression mods keep to) */
    uint32_t guarded_ids;        /* ids experience_guard holds, all players and mods together */
    uint8_t quest_guard;         /* since kf-quest-xp (0.2.0-dev.32.13): experience_guard also withholds the XP
                                    trigger_quest_rewards pays for a guarded quest entry id (quests.quest_rewards, its
                                    hooks in and not faulted); 0 in a status of size 216 from before */
    uint8_t reserved8[3];
    uint64_t experience_dropped; /* XP entries taken out by NO_EXPERIENCE grants and catch-ups since the start */
    uint64_t experience_withheld; /* XP entries experience_guard took out since the start */
    uint64_t catch_up_grants;    /* grants applied by catch-ups since the start */
    char reason[160];            /* why a part is off, "" when all is on */
    uint64_t quest_experience_withheld; /* since kf-quest-xp: XP experience_guard kept from quest rewards since the start
                                           (the amounts; size 224) */
    uint8_t guard_ready;         /* since 0.2.0-dev.32.14 (size 232): experience_guard takes ids now: guard is 1, and
                                    quest_guard is 1 or the journal is read (a world's first steps; until then ids are
                                    refused as KILN_KNOW_GUARD_NOT_READY, and also while no world runs). Whether a
                                    player is in game is apart. */
    uint8_t withheld_events;     /* since 0.2.0-dev.32.17 (was reserved, 0 before): experience_guard posts a
                                    KILN_KNOW_EVENT_XP_WITHHELD for each withholding (the id, and the amount of a quest
                                    reward) */
    uint8_t reserved_end[6];
} KilnKnowledgeShareStatus;      /* 232 bytes since 0.2.0-dev.32.14 (224 since kf-quest-xp, 0.2.0-dev.32.13; 216 before) */

/* experience_guard_ex's *out_refusal (since 0.2.0-dev.32.14): which refusal a KILN_ERR_UNAVAILABLE was. Nothing changes
 * on any of them. */
enum {
    KILN_KNOW_GUARD_OK = 0,           /* not refused (also for every result other than UNAVAILABLE) */
    KILN_KNOW_GUARD_NOT_READY = 1,    /* not yet: without share_status.quest_guard the ids are checked against the journal
                                         (a quest's entry id would still pay its reward), and it is not read yet (a
                                         world's first steps): try again once share_status.guard_ready is 1 */
    KILN_KNOW_GUARD_NOT_IN_GAME = 2,  /* no world, or the player is not in game (their map is not loaded) */
    KILN_KNOW_GUARD_OFF = 3,          /* the guard does not work on this build or turned off (share_status.guard 0) */
    KILN_KNOW_GUARD_QUEST_REWARD = 4, /* an id is a quest's entry id, and share_status.quest_guard is 0 */
};

/* ---------------------------------------------------------------------------------- joined-client journal --- */

/* local_watch / local_read / local_unwatch (since 0.2.0-dev.33.17, kiln#329): the journal as this client sees it. A
 * client, hosting or joined, keeps its own copy of the knowledge its journal shows (the client world's G38Knowledge);
 * these ask the client's own journal evaluator (quests/LocalQueryEval, feature quests.local_journal) about a list of
 * queries, again whenever that copy changes. Read-only: nothing is sent to the server. */
enum { KILN_KNOW_LOCAL_UNKNOWN = 0, KILN_KNOW_LOCAL_UNMET = 1, KILN_KNOW_LOCAL_MET = 2 }; /* one state per query */
enum {
    KILN_KNOW_LOCAL_OFF = 0,      /* not available: why says why */
    KILN_KNOW_LOCAL_NO_WORLD = 1, /* no client world (main menu, loading; from the world's STOPPING): every state UNKNOWN */
    KILN_KNOW_LOCAL_READING = 2,  /* in a world, waiting for the first complete pass */
    KILN_KNOW_LOCAL_READY = 3,    /* the states are the client's journal at knowledge_version */
};
enum {
    KILN_KNOW_LOCAL_WHY_NONE = 0,
    KILN_KNOW_LOCAL_WHY_NOT_CLIENT = 1, /* a dedicated server: use query() there */
    KILN_KNOW_LOCAL_WHY_NO_SYMBOLS = 2, /* this build's client lacks quests.local_journal */
    KILN_KNOW_LOCAL_WHY_NO_LAYOUT = 3,  /* the build's KnowledgeQueryData does not read (kiln.types) */
    KILN_KNOW_LOCAL_WHY_FAULTED = 4,    /* the game's evaluator faulted once: off for this process */
};
typedef struct KilnKnowledgeLocalInfo {
    uint32_t size;              /* set by the caller: sizeof(KilnKnowledgeLocalInfo) */
    uint32_t status;            /* KILN_KNOW_LOCAL_OFF / NO_WORLD / READING / READY */
    uint32_t why;               /* KILN_KNOW_LOCAL_WHY_*: why OFF */
    uint32_t count;             /* queries in the watch */
    uint32_t mode;              /* the watch's KILN_KNOW_MODE_* */
    uint32_t knowledge_version; /* the client copy's version the states were read at (0 before the first pass) */
    uint64_t revision;          /* moves whenever a published state changes (the first pass included) and when the
                                   states go back to UNKNOWN (the client world stopped or changed) */
    uint32_t passes;            /* full passes over the watch since the client world started */
    uint32_t reserved;
} KilnKnowledgeLocalInfo; /* 40 bytes */

typedef struct KilnKnowledgeApi {
    KilnServiceHeader header; /* { sizeof(KilnKnowledgeApi), KILN_KNOWLEDGE_VERSION } */

    KilnResult(KILN_CALL* status)(KilnKnowledgeStatus* out);
    /* What the game's GameKnowledgeResource says about an id. KILN_ERR_NOT_FOUND: no such object (flags 0). */
    KilnResult(KILN_CALL* info)(uint32_t id, KilnKnowledgeInfo* out);
    /* The id in target's map. KILN_ERR_NOT_FOUND: the id is not an object of that kind of target (out->type NONE).
     * KILN_ERR_UNAVAILABLE: no world, or the player's map is not loaded. Tick thread. */
    KilnResult(KILN_CALL* get)(KilnEntity target, uint32_t id, KilnKnowledgeState* out);
    /* Every id with a non-zero value in target's map; *count = how many there are (BUFFER_TOO_SMALL when more than
     * cap; the first cap are written). Id and value only: list_states (since 0.2.0-dev.32.14) adds each id's type.
     * Tick thread. */
    KilnResult(KILN_CALL* list)(KilnEntity target, KilnKnowledgeEntry* out, uint32_t cap, uint32_t* count);

    /* Queues a change; *out_request = its id. Checked now: the id must be an object of the target's kind (world / player
     * object; NOT_FOUND), a flag must exist (INVALID_ARGUMENT), REVOKE/SET need the in-step point (UNAVAILABLE). Applied
     * in the next server-world step (while the world loads: in its first knowledge update); the result arrives through
     * the callback / result(). Any thread. */
    KilnResult(KILN_CALL* submit)(KilnOwner owner, const KilnKnowledgeRequest* request, uint64_t* out_request);
    /* KILN_ERR_NOT_FOUND while pending or after it was forgotten (the last 256 results are kept). Any thread. */
    KilnResult(KILN_CALL* result)(uint64_t request, KilnKnowledgeResult* out);
    /* Shortcuts for submit without a callback. */
    KilnResult(KILN_CALL* grant)(KilnOwner owner, KilnEntity target, uint32_t id, uint32_t value, uint64_t* out_request);
    KilnResult(KILN_CALL* revoke)(KilnOwner owner, KilnEntity target, uint32_t id, uint32_t flag, uint64_t* out_request);

    /* Evaluates a requirement with the game's evaluator (named queries, NPC / inventory / flame runtime queries
     * included): target 0 = the world (player queries refused: INVALID_ARGUMENT), else that player; mode
     * KILN_KNOW_MODE_*. *out = 1 true / 0 false. KILN_ERR_NOT_FOUND: the game does not know the id. Tick thread.
     * Since 0.2.0-dev.32.15 q's compare and type are Kiln's KILN_KNOW_CMP_* / KILN_KNOW_Q_*, written into the game's
     * KnowledgeQueryData with the build's numbers by name: another number is INVALID_ARGUMENT (before, it went to the
     * game as it was); KILN_ERR_UNAVAILABLE when the build's KnowledgeQueryData does not read. */
    KilnResult(KILN_CALL* query)(KilnEntity target, const KilnKnowledgeQuery* q, uint32_t mode, uint8_t* out);

    /* Names: "0x1234abcd" / decimal, "npc:<debugName>[.unlock]", "quest:0x<entryId>[.step<n>.visible|.done]",
     * "query:<name>", "line:<template name>/<init|option|transition|farewell><k>". Case-insensitive. Tick thread (the
     * catalog is built at the world's first step: before that only raw ids resolve). */
    KilnResult(KILN_CALL* resolve)(KilnStr name, KilnKnowledgeName* out);
    /* The catalog name of an id (kind KILN_KNOW_NAME_*), "" when it has none. len excludes the NUL. */
    KilnResult(KILN_CALL* name_of)(uint32_t id, uint32_t kind, char* buf, size_t cap, size_t* out_len);
    uint32_t(KILN_CALL* catalog_count)(uint32_t catalog);
    /* Entry `index` of a catalog: its resolved name and its text name ("npc:...", "quest:...", "query:..."). */
    KilnResult(KILN_CALL* catalog_at)(uint32_t catalog, uint32_t index, KilnKnowledgeName* out, char* name, size_t cap,
                                      size_t* out_len);
    /* The journal's quests and steps (the server's JournalRegistry). */
    KilnResult(KILN_CALL* journal_quest)(uint32_t index, KilnJournalQuest* out);
    KilnResult(KILN_CALL* journal_step)(uint32_t quest_index, uint32_t step, KilnJournalStep* out);
    /* The NPC roster (NpcCollection, in NpcRegistry order) with the registry's unlock state. name: debugName. */
    KilnResult(KILN_CALL* npc)(uint32_t index, KilnKnowledgeNpc* out, char* name, size_t cap, size_t* out_len);

    /* Event ring (the last 4096): events with seq > after, oldest first. Any thread. */
    KilnResult(KILN_CALL* events)(uint64_t after, KilnKnowledgeEvent* out, uint32_t cap, uint32_t* count);
    uint64_t(KILN_CALL* last_seq)(void);

    /* Held entries (client knowledge with veto_client, dialogue knowledge with check_dialogue or a dialogue listener):
     * their operations, and the decision. A held entry is decided by decide() or, 8 steps after it was held (at once
     * when nobody listens), by its default: client knowledge dropped unless allowed, dialogue knowledge applied unless
     * a check failed. KILN_ERR_NOT_FOUND: already decided. */
    KilnResult(KILN_CALL* held_ops)(uint64_t held, KilnKnowledgeOp* out, uint32_t cap, uint32_t* count);
    KilnResult(KILN_CALL* decide)(uint64_t held, int32_t decision);
    /* A listener (Kiln.Quests' event pump) takes the decisions of these kinds (KILN_KNOW_LISTEN_*; 0 = none). With
     * LISTEN_DIALOGUE, dialogue knowledge is held even without check_dialogue. */
    KilnResult(KILN_CALL* listen)(uint32_t kinds);

    KilnResult(KILN_CALL* settings)(KilnKnowledgeSettings* out);
    KilnResult(KILN_CALL* configure)(const KilnKnowledgeSettings* in);
    /* Replaces the runtime allow list (ids that pass veto_client); the file's list is merged in again when it
     * changes. */
    KilnResult(KILN_CALL* allow)(const uint32_t* ids, uint32_t count);

    /* Appended: mods' native quests and NPCs. The boot build's manifest as JSON (mods: knowledge ids, quests, lines, NPCs,
     * markers; errors); see docs/kiln/services/npcs.md. out_len is set even when the buffer is too small
     * (KILN_ERR_BUFFER_TOO_SMALL). Any thread. Check header.size before calling. */
    KilnResult(KILN_CALL* native_manifest)(char* buffer, size_t capacity, size_t* out_len);
    /* Diagnostics, tick thread, lab only (no client in a lab): plays what a joining player's client causes on a FREE player
     * block, so the change events' baseline can be tested. Phase 0 activates the block as the game does at login (valid 1,
     * version 0, record flag 0); phase 1 writes the record into the map and raises the record flag as the game's load does;
     * phase 2 takes the block back. KILN_ERR_INVALID_ARGUMENT when the block has a player. The game's own knowledge update
     * then consumes the flag, in the same step's update, exactly as for a real record. */
    KilnResult(KILN_CALL* lab_record)(KilnEntity target, uint32_t phase, const uint32_t* ids, const uint32_t* values, uint32_t count);

    /* Appended: the Mother Flame's level (check header.size before calling any of these).
     * flame_status: any thread (system_level only on the tick thread). KILN_ERR_INVALID_ARGUMENT: out->size too small.
     * flame_set: queues a new level (1 to 255; the game's formula limits it to the maximum, see KilnFlameResult.clamped);
     *   *out_request = its id. Applied in the next server-world step. KILN_ERR_UNAVAILABLE: flame off on this build, no
     *   world, or no Mother Flame seen; KILN_ERR_BUFFER_TOO_SMALL: 8 requests are waiting. Any thread.
     * flame_result: KILN_ERR_NOT_FOUND while the request is pending or after it was forgotten (the last 16 are kept).
     *   The result is final once the game mirrored the level, 180 program updates passed, or its world ended. A full
     *   batch can take KILN_FLAME_BATCH_UPDATES updates (1638), longer if paused. Callers must await the native final
     *   result, not report a timeout while a queued request can still run. Any thread. */
    KilnResult(KILN_CALL* flame_status)(KilnFlameStatus* out);
    KilnResult(KILN_CALL* flame_set)(KilnOwner owner, uint32_t level, uint64_t* out_request);
    KilnResult(KILN_CALL* flame_result)(uint64_t request, KilnFlameResult* out);

    /* Appended in 0.2.0-dev.29: the roster's snapshots (see "the roster" above). Check header.size covers a member
     * before calling it: an older kiln.knowledge has none of the three. Any thread. */
    KilnResult(KILN_CALL* roster_world)(uint32_t world_kind, uint32_t* out_generation, uint32_t* out_readiness); /* +240 */
    KilnResult(KILN_CALL* roster_budget)(uint32_t world_kind, uint32_t generation, KilnCapacityInfo* out);       /* +248 */
    KilnResult(KILN_CALL* npc_unlock_at)(uint32_t world_kind, uint32_t generation, uint32_t npc_id,
                                         KilnNpcUnlockReply* out);                                                /* +256 */

    /* Appended in 0.2.0-dev.32.13: shared progression (see the section above the table). Check header.size covers a
     * member before calling it. Any thread.
     * share_status: INVALID_ARGUMENT for a null out.
     * object_count: the static objects of that kind (0 before a world's knowledge registry is found, or a wrong kind).
     * object_at: entry index of that map in the game's own order, as info() describes it (flags, types, expected
     *   flags, experience id, skill points). NOT_FOUND past the end; UNAVAILABLE with no world; INVALID_ARGUMENT for
     *   a wrong kind.
     * catchup_start: copies the entries; *out_id = its id. INVALID_ARGUMENT: bad size, flags, count, or target 0;
     *   UNAVAILABLE: no in-step apply, NO_EXPERIENCE without share_status.no_experience, or the player is not in game;
     *   BUFFER_TOO_SMALL: 64 catch-ups are not final.
     * catchup_status: NOT_FOUND for an id never given or forgotten (the last 64 final ones are kept).
     * catchup_cancel: ends it now (CANCELLED: no grant after the call returns; a step running it on another thread
     *   finishes first; grants applied before stay); NOT_FOUND when it is final or unknown.
     * experience_guard: replaces the ids this owner withholds XP for, for one player (count 0: none). From then on the XP
     *   entry the game's per-player knowledge apply queues for one of these ids for that player is taken back out before
     *   the game pays it, whatever made the change (the player's own play, the game's triggers, a Kiln grant). With
     *   share_status.quest_guard (kf-quest-xp) a guarded id that is a journal quest's entry id (its "rewarded" mark) also
     *   keeps the XP trigger_quest_rewards pays for that quest: the mark is set, nothing is paid or announced, and
     *   kiln.progression posts KILN_PROG_EVENT_EXPERIENCE_WITHHELD with the amounts. Since 0.2.0-dev.32.17 each withholding
     *   (knowledge XP and quest rewards) is also a KILN_KNOW_EVENT_XP_WITHHELD of this ring, with the id. Other XP is not
     *   touched. UNAVAILABLE
     *   without quest_guard when an id is a quest's entry id (or the journal is not read yet), as its reward would still
     *   be paid (capability quests.quest_reward_guard); experience_guard_ex says which. The ids of every owner count; they
     *   are dropped when the player leaves, the world stops or that owner unloads. Catch-ups are cancelled on owner
     *   unload too; catchup_start and experience_guard refuse revoked owners (REVOKED) or missing owner cleanup
     *   (UNAVAILABLE). Tick thread. INVALID_ARGUMENT: player 0 or above 64, count above 65536, ids
     *   null with a count; UNAVAILABLE: no quests.grant_no_xp, the detour on the per-player apply (installed at the first
     *   non-empty call) failed, or the player is not in game. Count 0 (a release) is always KILN_OK (after a fault and for
     *   a revoked owner too). Since 0.2.0-dev.32.14: once share_status.guard turns 0 (a fault of the XP list, the in-step
     *   apply or the detour) nothing is withheld any more: every owner's ids are dropped and new ones are UNAVAILABLE. */
    KilnResult(KILN_CALL* share_status)(KilnKnowledgeShareStatus* out);                                            /* +264 */
    uint32_t(KILN_CALL* object_count)(uint32_t kind);                                                             /* +272 */
    KilnResult(KILN_CALL* object_at)(uint32_t kind, uint32_t index, KilnKnowledgeInfo* out);                     /* +280 */
    KilnResult(KILN_CALL* catchup_start)(KilnOwner owner, const KilnKnowledgeCatchUpRequest* request,
                                         uint64_t* out_id);                                                       /* +288 */
    KilnResult(KILN_CALL* catchup_status)(uint64_t id, KilnKnowledgeCatchUpStatus* out);                          /* +296 */
    KilnResult(KILN_CALL* catchup_cancel)(uint64_t id);                                                           /* +304 */
    KilnResult(KILN_CALL* experience_guard)(KilnOwner owner, KilnEntity player, const uint32_t* ids,
                                            uint32_t count);                                                      /* +312 */

    /* Appended in 0.2.0-dev.32.14 (check header.size covers it before calling it): list() with each id's type and "new"
     * markers (KilnKnowledgeListState). The same ids, count and results as list(): *count = how many are set
     * (BUFFER_TOO_SMALL when more than cap; the first cap are written; cap 0 with out null counts them); UNAVAILABLE: no
     * world, or the player's map is not loaded. An id whose type is not known is still listed, with type NONE and
     * type_reason saying why. Tick thread. */
    KilnResult(KILN_CALL* list_states)(KilnEntity target, KilnKnowledgeListState* out, uint32_t cap,
                                       uint32_t* count);                                                          /* +320 */
    /* Appended in 0.2.0-dev.32.14 (check header.size covers it before calling it): experience_guard, and which refusal an
     * UNAVAILABLE was: *out_refusal (may be null) = KILN_KNOW_GUARD_* (KILN_KNOW_GUARD_OK for every other result). The
     * same checks, order and results as experience_guard. NOT_READY (the journal is not read yet) is a wait, not the
     * guard being off: it passes once share_status.guard_ready is 1. Tick thread. */
    KilnResult(KILN_CALL* experience_guard_ex)(KilnOwner owner, KilnEntity player, const uint32_t* ids, uint32_t count,
                                               uint32_t* out_refusal);                                            /* +328 */

    /* Appended in 0.2.0-dev.33.17 (kiln#329; check header.size covers them before calling them): the joined client's
     * journal (KilnKnowledgeLocalInfo above). Any thread; the reads themselves run in the client world's Post step.
     * local_watch: copies 1 or more queries (each as query() takes it: id not 0, KILN_KNOW_CMP_*, KILN_KNOW_Q_*) to
     *   be asked in `mode` (KILN_KNOW_MODE_*; the game's journal pages use SHARED, its player quests PERSONAL); *out_id
     *   = the watch. The caller keeps its array (copied here). No count limit: an owner may hold any number of watches
     *   and a watch any number of queries. Every state starts UNKNOWN; each full pass is published whole, from one
     *   knowledge version. All watches share 4096 query evaluations per client step. Larger watches take several
     *   steps. Repeated version changes can leave a watch READING indefinitely, or READY with the last complete
     *   pass and its older knowledge_version. A query the game cannot answer
     *   (its error byte) reads UNKNOWN. INVALID_ARGUMENT: a bad query, count 0 or mode. INTERNAL: watch allocation
     *   or owner tracking failed. UNAVAILABLE: the evaluator faulted. A watch on a dedicated server or a build
     *   without the symbols is accepted and reads OFF. REVOKED: the owner is unloading or unloaded. An owner's
     *   watches end when it unloads. An older kiln.knowledge (since 0.2.0-dev.33.17) refused more than 4096 queries a
     *   watch (INVALID_ARGUMENT) and an owner's 65th watch or a query past 65536 in all (BUFFER_TOO_SMALL).
     * local_read: copies the states (one byte each, KILN_KNOW_LOCAL_UNKNOWN / UNMET / MET, in the watch's order) and
     *   the info (set out->size first). states may be null with cap 0. BUFFER_TOO_SMALL: cap < count, the first cap
     *   written; NOT_FOUND: no such watch.
     * local_unwatch: ends a watch. NOT_FOUND when it is gone already. */
    KilnResult(KILN_CALL* local_watch)(KilnOwner owner, const KilnKnowledgeQuery* queries, uint32_t count, uint32_t mode,
                                       uint64_t* out_id);                                                         /* +336 */
    KilnResult(KILN_CALL* local_read)(uint64_t id, uint8_t* states, uint32_t cap, KilnKnowledgeLocalInfo* out); /* +344 */
    KilnResult(KILN_CALL* local_unwatch)(uint64_t id);                                                            /* +352 */

    /* Appended in 1.0 (check header.size covers it before calling it): experience_guard_get, the ids `owner` withholds
     * the XP of for `player`, as the guard holds them now: what its last accepted experience_guard set, sorted, each once.
     * *count = how many (0: none: never set, released, or the guard dropped them: the player left, the world stopped, a
     * fault turned the guard off, the owner unloaded). BUFFER_TOO_SMALL: more than cap, the first cap written; out may
     * be null with cap 0. INVALID_ARGUMENT: player 0 or above 64, count null, or out null with cap > 0. Any thread. */
    KilnResult(KILN_CALL* experience_guard_get)(KilnOwner owner, KilnEntity player, uint32_t* out, uint32_t cap,
                                                uint32_t* count);                                               /* +360 */
} KilnKnowledgeApi; /* 368 bytes since 1.0 (360 since 0.2.0-dev.33.17, 336 since 0.2.0-dev.32.14, 320 since
                       0.2.0-dev.32.13, 264 since 0.2.0-dev.29, 240 before) */

#ifdef __cplusplus
}
#endif
#endif

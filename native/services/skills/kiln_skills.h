/* SPDX-License-Identifier: MIT
 * kiln.skills v1: expands the game's own skill tree (keen::SkillTreeResource) with mod nodes and links, and guards
 * players' saved unlocks against nodes that are gone. Published by kiln-skills.dll. Evidence: docs/re/abilities.md
 * section 4 ("Expanding the skill tree"); usage: docs/kiln/services/skills.md. (Kept next to the service while it is
 * new; it belongs with the other service headers in native/core/abi/services/.)
 *
 * How it works
 *  - Definitions (JSON, one object per node; see define()) come from every mod folder's skills/ *.json files ("gameTree":
 *    {"nodes": [...]}), read natively at boot, and from define() (Kiln.Skills). A definition made by code is also
 *    cached in <kiln>/data/skills/defined/<owner>.json and read again at the next boot for a mod in the load order, so
 *    code definitions on a dedicated server (managed mods load after the world read its tree) are in from the next
 *    start.
 *  - Each world's g38_skilltree::SkillTree reads the SkillTreeResource once, in its loader (sigdb skills/TreeLoad),
 *    and builds every map from it (node id -> node, link id -> link, id -> index, the id list by index). Kiln's
 *    detour builds the expanded resource (the game's bytes untouched, the node and link arrays copied and extended at
 *    the end of the copy) and serves it through kiln.assets as an override of the game's resource right before the
 *    original loader runs: the game builds its own maps from it, in every world of the process (dedicated server;
 *    client: the hosted server world and the client world, so the game's own skill-tree screen draws the nodes).
 *  - Limits of the game (hard caps, by index): PlayerSkillsUi keeps 256 mask bits (one per tree index) and 100 level
 *    bytes (one per levelIndex). The vanilla tree uses 243 nodes and levelIndex 0..90, so 13 nodes, 9 of them with
 *    levels, fit natively. Shadow nodes include section entries even below index 256. The game's SKILLS page holds
 *    256 nodes total; skills.page_overflow (page_overflow.h, kiln#274) shows up to 4096 on qualified clients. The tree
 *    holds up to 4096. Shadow unlocks live in Kiln's table, never in
 *    UnlockedSkillNodes / PlayerSkillsUi / the character save. Hooks make the game's IsUnlocked (every IsSkillUnlocked
 *    native and requiredSkill check), NodeSet (unlock / unlearn), Reachable, PointsSpent and Reset (respec) consult
 *    it, and the client's skill-tree screen shows it. Without every one of those hooks shadow nodes are refused
 *    (hidden; the game's tree keeps working). Kiln.Skills keeps the table per character in Kiln.Saves player data,
 *    sends it to the player's client and runs the shadow nodes' effects (the game's handle_skill_impacts does not see
 *    them). Links that touch a shadow node are only in that node's own lists (and the link list the screen draws).
 *  - New nodes are ordered by node id (FNV-1a of the node GUID) behind the game's nodes, so every process with the
 *    same definitions builds the same index order (mask bits are by index: server and client must agree).
 *  - Login guard (sigdb skills/LoginCheck): when a player's UnlockedSkillNodes is checked at join, an id the tree does
 *    not know (a mod's node, the mod gone) makes the game reset the whole tree. Kiln removes only the unknown ids
 *    first (their points come back: points are derived, never stored); the rest of the tree stays.
 *
 * Threads: status, define, undefine_owner, definitions, strips: any thread. tree, simulate: the tick thread (server
 * world). Fail soft: on an unknown build the missing parts answer KILN_ERR_UNAVAILABLE (status says which). */
#ifndef KILN_SKILLS_H
#define KILN_SKILLS_H
#include "kiln_api.h"
#ifdef __cplusplus
extern "C" {
#endif

#define KILN_SKILLS_SERVICE "kiln.skills"
#define KILN_SKILLS_VERSION 1u

#define KILN_SKILLS_NODE_CAP 256u  /* PlayerSkillsUi.skillUnlockMasks: 4 x u64, one bit per tree index */
#define KILN_SKILLS_LEVEL_CAP 100u /* PlayerSkillsUi.unlockLevel: one byte per levelIndex */

typedef struct KilnSkillsStatus {
    uint32_t size;             /* set before calling */
    uint8_t tree_load;         /* 1: the loader detour is on (feature skills.tree_load + kiln.assets) */
    uint8_t login_guard;       /* 1: unknown ids are stripped at join (feature skills.login_guard) */
    uint8_t functions;         /* 1: the game's skill functions resolved (simulate, tree) */
    uint8_t texts;             /* 1: node texts reach the game's loca (kiln-content's kc_nc_set_texts export) */
    uint32_t vanilla_nodes;    /* the game's resource (0 before the first world read it) */
    uint32_t vanilla_links;
    uint32_t vanilla_level_max;/* highest levelIndex the game uses (90 on svn 1287369) */
    uint32_t nodes;            /* nodes in the resource Kiln serves now (vanilla + added) */
    uint32_t links;
    uint32_t added_nodes;
    uint32_t added_links;
    uint32_t free_nodes;       /* unused native slots, excluding shadow nodes from usage. The page counts all nodes. */
    uint32_t free_levels;      /* level slots left */
    uint32_t defined;          /* definitions known (all owners; kiln#236: edits of game nodes count too) */
    uint32_t refused;          /* definitions that are not in the tree (errors, over the caps) */
    uint32_t pending;          /* defined after every live world read its tree: in at the next world */
    uint32_t worlds;           /* tree loads Kiln served */
    uint32_t builds;           /* resources built */
    uint64_t stripped;         /* unknown ids removed at joins */
    uint64_t strip_seq;        /* newest strip record */
    uint32_t shadow_nodes;     /* nodes using shadow storage, including section entries (0 when the shadow hooks are off) */
    uint8_t shadow;            /* 1: the shadow hooks are on (server side); 2: and the client's screen hook */
    uint8_t reserved8[3];
    char reason[160];          /* why something is off ("" when everything works) */
} KilnSkillsStatus;

/* One login-guard record: a player's saved tree had ids the tree does not know. */
typedef struct KilnSkillsStrip {
    uint64_t seq;
    uint64_t step;        /* server-world step (0 when unknown) */
    KilnEntity entity;    /* the player (resolved in the next Pre; 0 when not found) */
    uint32_t count;       /* ids removed */
    uint32_t ids[16];     /* the first 16 */
    uint8_t levels[16];   /* their level bytes (level = byte >> 5) */
} KilnSkillsStrip;

/* simulate(): the game's own skill functions on a scratch UnlockedSkillNodes / PlayerSkillsUi pair (no player). */
enum {
    KILN_SKILLS_SIM_UNLOCK = 1,       /* the game's reachability check, then its NodeSet(unlock) */
    KILN_SKILLS_SIM_UNLOCK_FORCE = 2, /* NodeSet(unlock) without the reachability check */
    KILN_SKILLS_SIM_LOCK = 3,         /* NodeSet(lock) */
    KILN_SKILLS_SIM_CHECK = 4,        /* nothing: report the checks */
    KILN_SKILLS_SIM_ADD_RAW = 5,      /* write `node` into a free slot as the save would (an id the tree may not know) */
    KILN_SKILLS_SIM_STRIP = 6,        /* the login guard's strip */
    KILN_SKILLS_SIM_REPAIR = 7,       /* kiln#236: the login guard's repair by the game's join-check rules against the tree the worlds
                                         load, edited or the game's own (result.stripped: slots taken out and levels cut; ok 0 before a
                                         world read the tree) */
};
typedef struct KilnSkillsSimStep {
    uint32_t op;
    uint32_t node;
} KilnSkillsSimStep;
typedef struct KilnSkillsSimResult {
    uint32_t op, node;
    uint8_t ok;          /* the step did what it asked */
    uint8_t reachable;   /* before the step: the game's Reachable(node) on the current masks */
    uint8_t rebuild;     /* after: the game's SkillUiRebuild succeeded (fails on an id the tree does not know) */
    uint8_t connected;   /* after: the game's connectivity check (every unlocked node linked to a root) */
    uint8_t levels;      /* after: the game's level check (each id known, levels within maxLevel) */
    uint8_t level;       /* the node's level byte >> 5 after the step */
    uint8_t known;       /* the game's NodeById(node) found it */
    uint8_t reserved;
    int32_t spent;       /* after: the game's SkillPointsSpent over the rebuilt masks (-1: the rebuild failed) */
    uint32_t nodes;      /* after: mask bits set */
    uint32_t stripped;   /* STRIP: ids removed */
    int32_t index;       /* the node's tree index (the mask bit), -1 when unknown */
} KilnSkillsSimResult;

/* Shadow table (nodes past the game's caps). world: KILN_WORLD_SERVER (the server world's players; also the hosting
 * client) or KILN_WORLD_CLIENT (a joined client's local player). */
typedef struct KilnSkillsShadowEntry {
    uint32_t node;
    uint8_t level;      /* 1 for a node without levels; 1..maxLevel */
    uint8_t reserved[3];
} KilnSkillsShadowEntry;

enum {
    KILN_SKILLS_SHADOW_GAME = 1,    /* the game's unlock / unlearn path (NodeSet) */
    KILN_SKILLS_SHADOW_RESET = 2,   /* a respec: the game's paid one (Reset hook) or shadow_reset (kiln.progression) */
    KILN_SKILLS_SHADOW_MIGRATE = 3, /* a shadow node's id found in UnlockedSkillNodes at join: moved into the table */
    KILN_SKILLS_SHADOW_SET = 4,     /* shadow_set */
    KILN_SKILLS_SHADOW_LOGIN = 5,   /* the game's free reset at a join: its join check failed for the native tree */
};

typedef struct KilnSkillsShadowChange {
    uint64_t seq;
    uint32_t world;
    KilnEntity entity;
    uint32_t node;
    uint8_t old_level, new_level;
    uint8_t reason;     /* KILN_SKILLS_SHADOW_* */
    uint8_t reserved;
} KilnSkillsShadowChange;

/* One level of a node a player took while a skill cost factor applied (cost_paid): the game's price minus what was paid. */
typedef struct KilnSkillsPaid {
    uint32_t node;
    uint16_t discount;
    uint16_t reserved;
} KilnSkillsPaid;

typedef struct KilnSkillsApi {
    KilnServiceHeader header; /* { sizeof(KilnSkillsApi), KILN_SKILLS_VERSION } */
    KilnResult(KILN_CALL* status)(KilnSkillsStatus* out);
    /* Defines game-tree nodes as `owner`'s: `json` is one node object, an array of them, or {"nodes": [...]}, which may
     * name the nodes' "mod" (the native slots go by mod; a mod's code definitions are cached for its next boot) and say
     * "cache": false (0.2.0-dev.32: not cached; the registry's added nodes, defined again at every start), and "links":
     * [{"from": <node>, "to": <node>}] (0.2.0-dev.32 G6b: links between nodes the tree has, the skills registry's links of game
     * nodes; they replace the owner's earlier links, are never cached, and a pair linked already stays as it is). The node
     * object (docs/kiln/services/skills.md has the full list):
     *   {"guid": fixed GUID (the node id is FNV-1a of its 16 bytes), "name": debug name,
     *    "type": "PassiveSkill" | "Attribute" | "ActiveSkill", "class": "Warrior" | "Mage" | "Ranger" | "Neutral",
     *    "position": [x, y] | "near": <node>, "offset": [dx, dy], "cost": n, "maxLevel": 0..7,
     *    "from": [<node>, ...] (links into this node), "to": [<node>, ...] (links out), "bidirectional": bool,
     *    "like": <node> (copy its effect: program, configs, tooltip values, icons, texts),
     *    "program": <ImpactProgram GUID>, "configs": {"0x<configId>": number, ...}, "scales": {"0x<id>": factor},
     *    "icon": <UiTexture GUID> (e.g. a kiln.assets icon), "texts": {"en": {"name", "description", "perLevel"}},
     *    "unlocksAbility": <ItemInfo GUID> (activeSkillUnlockRef; its ItemId follows)}
     * <node> = "0x<id>" (a game node), a node GUID, or the "name" of another Kiln node. report (optional): JSON
     * {"ok", "nodes": [{"guid", "id", "state": "defined" | "redefined" | "pending" | "error", "error"?}]}.
     * KILN_ERR_INVALID_ARGUMENT when nothing could be defined. Definitions take effect when a world next reads its
     * tree (status.pending says which wait). Any thread. */
    KilnResult(KILN_CALL* define)(KilnOwner owner, KilnStr json, char* report, size_t cap, size_t* out_len);
    /* Sets `owner`'s definitions aside (the owner went away). Nodes a world already has stay in it until the world
     * ends (players keep their unlocks); the next world is built without them (the login guard refunds them).
     * Returns how many. Any thread. */
    uint32_t(KILN_CALL* undefine_owner)(KilnOwner owner);
    /* Every definition as a JSON array {guid, id, name, owner, source, state, index?, levelIndex?, error?}. */
    KilnResult(KILN_CALL* definitions)(char* buffer, size_t cap, size_t* out_len);
    /* The server world's tree as the game holds it (its id list by index and NodeById): JSON {"world", "nodes":
     * [{"index", "id", "type", "class", "cost", "maxLevel", "levelIndex", "x", "y", "in", "out", "kiln"}],
     * "links", "maps": {...counts and capacities...}}. `flags` 1 = the added nodes only. Tick thread. */
    KilnResult(KILN_CALL* tree)(uint32_t flags, char* buffer, size_t cap, size_t* out_len);
    /* Diagnostics, tick thread: `count` steps with the game's skill functions on a scratch node list. */
    KilnResult(KILN_CALL* simulate)(const KilnSkillsSimStep* steps, uint32_t count, KilnSkillsSimResult* out);
    /* Login-guard records with seq > after_seq (a ring of the last 32). */
    KilnResult(KILN_CALL* strips)(uint64_t after_seq, KilnSkillsStrip* out, uint32_t capacity, uint32_t* out_count);
    /* The resource Kiln serves (or would build now): `which` 0 = the expanded bytes, 1 = the game's own bytes, 2 = the copy
     * path with nothing added, 3 (kiln#236) = the tree this process's next world loads (a new build when definitions changed
     * and no world holds the tree, else what is served, else the game's own). With report (optional): the round-trip check as
     * JSON {"ok", "nodes", "links", "vanillaIdentical", "problems", "layout", "vanillaClients", ...}: the expanded resource is
     * parsed back and every game node, link and sub-array is compared with the game's; "layout" is what the unlock masks and
     * level bytes depend on (16 hex digits: a Kiln client and its server compare it), "vanillaClients" why a client without
     * Kiln would read them on other nodes ("" when it reads them right).
     * BUFFER_TOO_SMALL with *out_len set when cap is too small (buffer NULL: size only). Any thread. */
    KilnResult(KILN_CALL* resource)(uint32_t which, void* buffer, size_t cap, size_t* out_len, char* report,
                                    size_t report_cap);
    /* ---- shadow table ----
     * shadow_on: 1 when every shadow hook is in (status.reason says which is missing otherwise).
     * shadow_nodes: the shadow nodes of the tree Kiln serves now (ids in index order), any thread.
     * shadow_get / shadow_set: a player's shadow levels (set replaces them; entries for unknown nodes are dropped; a
     *   level above a node's max is cut). Any thread; the hooks see the change at once.
     * shadow_changes: changes since after_seq (a ring of 256), any thread.
     * spent / is_unlocked: diagnostics, tick thread: the game's own PointsSpent / IsUnlocked on the server-world
     *   player's real components (so the shadow hooks answer). */
    uint32_t(KILN_CALL* shadow_on)(void);
    KilnResult(KILN_CALL* shadow_nodes)(uint32_t* out_ids, uint32_t capacity, uint32_t* out_count);
    KilnResult(KILN_CALL* shadow_get)(uint32_t world, KilnEntity entity, KilnSkillsShadowEntry* out, uint32_t capacity,
                                      uint32_t* out_count);
    KilnResult(KILN_CALL* shadow_set)(uint32_t world, KilnEntity entity, const KilnSkillsShadowEntry* entries,
                                      uint32_t count);
    KilnResult(KILN_CALL* shadow_changes)(uint64_t after_seq, KilnSkillsShadowChange* out, uint32_t capacity,
                                          uint32_t* out_count);
    KilnResult(KILN_CALL* spent)(KilnEntity entity, int32_t* out_points);
    KilnResult(KILN_CALL* is_unlocked)(KilnEntity entity, uint32_t node, int32_t* out_unlocked, int32_t* out_reachable);
    /* Diagnostics, tick thread (Pre): asks the game to unlock (op 0) / unlearn (op 1) / reset the tree (op 2) for a
     * server-world player entity exactly as its client would: PlayerInput.fromClient.unlockSkillAction {skillId,
     * unlearnSkill, resetAllSkills} with a new version; the game's player_skilltree handles it in this step (cost,
     * links, the shadow hooks). For player entities without a client behind them (lab tests). Ops 0-2 refuse with
     * KILN_ERR_UNAVAILABLE before writing when kiln.players' live records attach a client (host or remote), or when
     * ownership cannot be checked; a client can overwrite the request or replay an older action. kiln.log says why once
     * per op. Op 3 marks the entity's UnlockedSkillNodes initialized: the game's join check waits for the
     * player's skill-point knowledge, which a player-template entity never has, and reads no input until then.
     * Lab tests of what depends on equipment: op 4 sets an item entity's PerkContainerNew.unlockedPerks to `node` (without
     * the game's cost and without replication), op 5 a player entity's selected hotbar slot.
     * Lab tests of a tree that changed under a character: op 6 | level << 8 writes `node` into UnlockedSkillNodes as a character's
     * save holds it; op 7 does to the list what the login guard does with the shadow ids it finds there.
     * Op 8 | slot << 8 says which inventory slot an equipment slot is (node: the inventory's entity, the slot's index in the top byte), on a player entity with none set.
     * Ops 3 and up answer KILN_ERR_UNAVAILABLE unless <kiln>/data/skills/lab-ops exists.
     * Every size and offset comes from the running build's reflection (kiln.types; game_request.h): an op whose part the
     * build does not describe answers KILN_ERR_UNAVAILABLE and kiln.log says why once. */
    KilnResult(KILN_CALL* game_request)(KilnEntity entity, uint32_t op, uint32_t node);
    /* ---- for code that calls the game's skill functions on its own copy of a player's components (kiln.progression).
     * A scratch copy has an address the shadow hooks don't know, so they would treat it as nobody's.
     * shadow_scope: until shadow_scope(0, 0) on this thread, the shadow hooks read every component address as this
     *   player's, so the game's PointsSpent and Reachable count the player's shadow nodes. Any thread.
     * shadow_level: KILN_OK with the node's level and maxLevel (0 = one unlock) when `node` is a shadow node (the level
     *   may be 0), KILN_ERR_NOT_FOUND when it is not. Any thread, no allocation.
     * shadow_reset: clears a player's table, recorded as KILN_SKILLS_SHADOW_RESET. out_levels (optional): the levels
     *   cleared. Any thread.
     * shadow_linked: *out_ok = every shadow node of the player stays linked (to a root, to a native node unlocked in
     *   the masks at `ui`, or through other taken shadow nodes) when `without` (0: nothing) is gone. Any thread. */
    KilnResult(KILN_CALL* shadow_scope)(uint32_t world, KilnEntity entity);
    KilnResult(KILN_CALL* shadow_level)(uint32_t world, KilnEntity entity, uint32_t node, uint32_t* out_level,
                                        uint32_t* out_max_level);
    KilnResult(KILN_CALL* shadow_reset)(uint32_t world, KilnEntity entity, uint32_t* out_levels);
    KilnResult(KILN_CALL* shadow_linked)(uint32_t world, KilnEntity entity, const void* ui, void* tree, uint32_t without,
                                         int32_t* out_ok);
    /* ---- skill unlock cost (PlayerRules.SkillCost; mod API 0.2.30). Appended: check header.size before use. The game's
     * unlock handler asks Reachable, then PointsSpent + the node's price <= the player's points, then NodeSet; with a
     * factor the PointsSpent hook takes the node's discount off that check, and NodeSet records the level with it. Every
     * PointsSpent of the player (the unlock check, the join check's budget, the respec's price, a client's screen) then
     * answers the game's sum less the recorded discounts of what is still taken. Needs the shadow hooks (shadow_on).
     * cost_set: the player's factor, 0 free .. 1 the game's price. Any thread.
     * cost_paid: the player's record: one row per level of a node (node, discount), lowest level first; a level taken
     *   without the record (Kiln's own unlock, another world) has discount 0, and rows follow the node's level at every
     *   unlock and unlearn. Any thread.
     * cost_paid_set: replaces the record (a saved one, at the join) and marks it given: the player's join check may now
     *   judge the tree (cost_wait). Any thread.
     * cost_discount: *out = the record's discounts of what the player has taken now (on the server's tick; elsewhere every
     *   row): what their client is told. Any thread.
     * cost_client: game client: the local player's factor and the server's count of their record (the rules channel).
     *   Ignored for a hosting game's own player, whose server record is the one that counts.
     * cost_seq: counts every change of any record (an unlock, an unlearn, a respec, the join check's reset, cost_paid_set).
     * cost_wait: on: the game's join check of each joined player (an entity of the players' records; never a lab's
     *   player-template entity) waits (the game's own "not ready yet", up to 10 s) until cost_paid_set gave their record,
     *   so levels taken under a factor never count at the game's price there. Also on
     *   once any factor < 1 or a non-empty record is set. A world stop forgets which records were given.
     * cost_forget: the player left: their record and factor go, and the join check of the next player with this entity
     *   waits for theirs. */
    KilnResult(KILN_CALL* cost_set)(uint32_t world, KilnEntity entity, float factor);
    KilnResult(KILN_CALL* cost_paid)(uint32_t world, KilnEntity entity, KilnSkillsPaid* out, uint32_t capacity, uint32_t* out_count);
    KilnResult(KILN_CALL* cost_paid_set)(uint32_t world, KilnEntity entity, const KilnSkillsPaid* rows, uint32_t count);
    KilnResult(KILN_CALL* cost_discount)(uint32_t world, KilnEntity entity, int32_t* out_points);
    KilnResult(KILN_CALL* cost_client)(float factor, int32_t discount);
    uint64_t(KILN_CALL* cost_seq)(void);
    KilnResult(KILN_CALL* cost_wait)(int32_t on);
    KilnResult(KILN_CALL* cost_forget)(uint32_t world, KilnEntity entity);
    /* ---- Kiln's own unlock at the game's price under the player's rules (unlock-pricing, 0.2.0-dev.32.11). Appended:
     * check header.size before use.
     * cost_unlock: *out_paid = what one more level of `node` costs `entity` through the game's own unlock now: the node's
     *   price less the discount its Reachable hook notes under the player's factor (the same rule, so the game's price
     *   when no factor applies, and for a factor of 1 or more). `tree`: the world's SkillTree (the node's price is read
     *   there; a shadow node's from the table). With `note` != 0, inside shadow_scope(world, entity) on this thread and
     *   after Kiln's own link check said yes, the discount is also noted exactly as the game's Reachable notes it: the
     *   scoped NodeSet of that node that follows on this thread records the level with it, so the player's PointsSpent
     *   counts what was paid. The note is for that one NodeSet only, and ends at any shadow_scope change. Without the
     *   cost hooks (shadow_on 0): KILN_ERR_UNAVAILABLE, the game's unlock then pays its own price too.
     *   KILN_ERR_INVALID_ARGUMENT: no out_paid, entity 0, no tree, or a note outside that player's shadow_scope. Any
     *   thread, no allocation. */
    KilnResult(KILN_CALL* cost_unlock)(uint32_t world, KilnEntity entity, uint32_t node, void* tree, int32_t note,
                                       uint32_t* out_paid);
    /* ---- bidirectional shadow <-> game skill bridges (kiln#323). Appended: check header.size before use.
     * disconnected_native: tick thread (server world): native node ids currently unlocked in `entity`'s initialized
     *   UnlockedSkillNodes that are no longer linked to any root (given the served tree's graph and, when bridges are
     *   active, the player's current shadow levels). Used by Kiln.Skills when shadow levels are cleared or reloaded
     *   mid-session (e.g., budget reset or carried-data reload) to lock orphaned bridged game nodes cleanly.
     *   KILN_ERR_NOT_FOUND when the entity has no UnlockedSkillNodes or its tree is not initialized yet.
     * bridge_state: queries whether bidirectional shadow-to-game bridges are active locally (`set == 0`), or sets /
     *   clears the joined client's remote-server override (`set != 0`: `val > 0` = server bridges on, `val == 0` = off,
     *   `val < 0` = clear override and fall back to local state). Any thread. */
    KilnResult(KILN_CALL* disconnected_native)(KilnEntity entity, uint32_t* out_ids, uint32_t capacity,
                                               uint32_t* out_count);
    KilnResult(KILN_CALL* bridge_state)(int32_t set, int32_t val, int32_t* out_active);
} KilnSkillsApi;

#ifdef __cplusplus
}
#endif
#endif

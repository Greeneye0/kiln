/* SPDX-License-Identifier: MIT */
/*
 * kiln.combat.speed v1 (since Kiln 0.2.0-dev.31.30, mod API 0.2.28): per-player speed of attacks and actions. Published
 * by kiln-combat.dll. Managed face: Kiln.ActionSpeed (Kiln.Combat). docs/kiln/services/combat.md, "Action speed";
 * evidence docs/re/action-speed.md.
 *
 * The table holds effective rates (every mod's values multiplied and clamped by Kiln.ActionSpeed): one per action kind
 * for every player (defaults) and, for players with their own values, one set per entity. A rate of 1 is "no
 * scaling". With every rate at 1 nothing is hooked; the first rate other than 1 installs the links and kiln.world wraps
 * (lazily, once), and from then on a hook whose rates are 1 returns at once.
 *
 * For a classified action of a player (Kiln's routes: the action's trigger and its used item's equipment slot type,
 * docs/re/action-speed.md), Kiln scales together:
 *  - the action sequence clock (gameplay events, combos, recovery): KILN_SPEED_SEQUENCE;
 *  - the animation graph delta of the actor's graph instance (visible and collision poses): KILN_SPEED_GRAPH;
 *  - for a bow, the fresh, skill-adjusted charge and fire durations (divided): KILN_SPEED_BOW. A draw already in
 *    progress keeps the durations it started with (the game latches them at a state change). Since 0.2.0-dev.32.37 the
 *    same for a staff's cast and a wand's shot, at their own kinds (KILN_ACTION_STAFF, KILN_ACTION_WAND; KILN_SPEED_CAST):
 *    the site builds WeaponParameters for all three ranged weapon types.
 * Players only: entities 1..1023 (the engine's player range). Worlds: the server world of this process (authority:
 * a dedicated server or a host) for every player; a client's prediction storage and client world (presentation) for
 * the local player only (kiln.client's local_player), with the rates this table holds (on a guest: the server's, sent
 * by Kiln.ActionSpeed over kiln.net).
 *
 * Threads: set_rates and set_item_kinds on a world's thread outside its programs (the server tick thread, or the
 * client's main thread); status and item_kinds on any thread. set_class_rates as set_rates; weapon_classes on any thread;
 * set_weapon_classes as set_item_kinds; combo_speed on the tick thread.
 * Melee contact sampling (SAMPLING, since 0.2.0-dev.31.31): while a player's effective melee rate is above 2.0
 * (Kiln.ActionSpeed.MeleeSamplingAbove), the authority (a dedicated server or a host) casts the game's own box collider
 * of the player's melee impact at up to 10 poses between two frames of the server world and hands the contacts to the
 * original impact before damage (docs/kiln/services/combat.md, "Melee contact sampling"). kiln/config/combat.json
 * {"meleeSampling": false} switches it off.
 * Capabilities (Kiln.Combat): combat.action_speed (SEQUENCE and GRAPH), combat.bow_timing (BOW),
 * combat.melee_sampling (SAMPLING), combat.action_speed.prediction (PREDICTION); since 0.2.0-dev.33.3
 * combat.creature_speed (KILN_CREATURE_SPEED_AUTHORITY) and combat.creature_speed.client (KILN_CREATURE_SPEED_PRESENTATION).
 *
 * Weapon classes (since 0.2.0-dev.32.9, kiln#172; members after set_item_kinds, version stays 1: check header.size):
 * the game's own weapon classes (keen::ItemRegistryResource.weaponCategories, one per keen::WeaponCategoryType; an item's
 * class is its ItemInfo.weaponCategoryReference), read from the game's data at run time. A class layer multiplies the
 * kind's rate for the actions of items of that class: the rate of a classified step is
 * clamp(rate(kind) x class_rate(class), MIN, MAX). KILN_SPEED_CLASSES says the classes were read here (or arrived from
 * the server). Evidence: docs/re/action-speed.md, "Weapon classes".
 *
 * Item factors (since 0.2.0-dev.32.37; members after combo_speed, version stays 1: check header.size): a factor per item
 * (the action's used item, ActionSequence.triggerContext.usedItem; a bow's from the clock's last classified draw). The
 * item factor is clamp(mods x registry, MIN, MAX): the mods' layer (set_item_rates, Kiln.ActionSpeed.SetItem) times the
 * items registry's attackSpeed factor (kiln.internal.actionspeed, Kiln-internal). On a guest (kiln.client's session
 * REMOTE) the registry's factors here are not applied: set_item_rates holds the server's effective factors, registry
 * included. The rate of a classified step is clamp(rate(kind) x class_rate(class) x item factor, MIN, MAX).
 */
#ifndef KILN_ACTION_SPEED_H
#define KILN_ACTION_SPEED_H

#include "../kiln_api.h"

#ifdef __cplusplus
extern "C" {
#endif

#define KILN_ACTION_SPEED_SERVICE "kiln.combat.speed"
#define KILN_ACTION_SPEED_VERSION 1u

/* Action kinds (Kiln.ActionKind's numbers; append only). KILN_ACTION_KINDS stays 3: it sizes KilnActionRate.rate and
 * KilnActionSpeedStatus.defaults, which shipped. The kinds from 3 on (since 0.2.0-dev.32.37) are set with set_rates_n. */
enum {
    KILN_ACTION_MELEE = 0, /* melee light and heavy attacks, combos and recovery */
    KILN_ACTION_BOW = 1,   /* bow draw and fire durations and the shot; staffs and wands have kinds of their own */
    KILN_ACTION_TOOL = 2,  /* tool swings: axe, pickaxe and the like */
    KILN_ACTION_KINDS = 3, /* the kinds of set_rates, KilnActionRate and the status' defaults (fixed) */
    KILN_ACTION_STAFF = 3, /* since 0.2.0-dev.32.37: a staff's cast: charge and fire durations (the spell's and the
                              staff's, after the game's RangedCombat_Spell_* attributes) and the cast and shot sequences */
    KILN_ACTION_WAND = 4,  /* since 0.2.0-dev.32.37: a wand's shot: its charge and fire durations (the wand's own; the
                              hold attack's fire time), the shot sequences */
    KILN_ACTION_KINDS_ALL = 5, /* every kind this header names (set_rates_n's largest `kinds`; grows when one is appended) */
};

/* Rates Kiln accepts (Kiln.ActionSpeed's Min and Max). */
#define KILN_ACTION_SPEED_MIN 0.5f
#define KILN_ACTION_SPEED_MAX 10.0f

/* KilnActionSpeedStatus.parts: what works on this build and in this process. */
enum {
    KILN_SPEED_SEQUENCE = 1u << 0,     /* the sequence clock site resolved (sigdb combat.action_speed) */
    KILN_SPEED_GRAPH = 1u << 1,        /* the graph binding and evaluation sites resolved (combat.action_speed) */
    KILN_SPEED_BOW = 1u << 2,          /* the bow parameter site resolved (combat.bow_timing) */
    KILN_SPEED_SAMPLING = 1u << 3,     /* melee contact sampling (sigdb combat.melee_sampling, layouts as reviewed, not
                                          switched off by kiln/config/combat.json; since 0.2.0-dev.31.31) */
    KILN_SPEED_PREDICTION = 1u << 4,   /* a game client: its prediction storage can be wrapped (systems.wraps.prediction) */
    KILN_SPEED_PRESENTATION = 1u << 5, /* a game client: the presentation sites resolved (combat.action_speed.client) */
    KILN_SPEED_WRAPS = 1u << 6,        /* kiln.world's program wraps are there (the runs are told apart by them) */
    KILN_SPEED_ITEMS = 1u << 7,        /* the item classification is there (kiln.items' catalog, or the server's list) */
    KILN_SPEED_CLASSES = 1u << 8,      /* the game's weapon classes were read (or the server's arrived; since 0.2.0-dev.32.9) */
    KILN_SPEED_CAST = 1u << 9,         /* staffs and wands: the bow parameter site resolved (combat.bow_timing) and the build's
                                          reflection names WeaponType Staff and Wand (since 0.2.0-dev.32.37) */
    KILN_SPEED_COMBO_HANDOVER = 1u << 10, /* combo hand-over timing site resolved (sigdb combat.combo_handover; since 0.2.0-dev.33.42) */
};

/* Weapon class ids: 1 + the game's keen::WeaponCategoryType value, 1..KILN_ACTION_CLASSES; 0 = no class. */
#define KILN_ACTION_CLASSES 32u

typedef struct KilnActionRate {
    KilnEntity entity;                /* a player entity, 1..1023 */
    float rate[KILN_ACTION_KINDS];    /* effective rates by KILN_ACTION_*: 1 = the game's timing */
} KilnActionRate;

/* One classified item (the routes' item part). kind: KILN_ACTION_MELEE, KILN_ACTION_TOOL, or KILN_ACTION_BOW for a
 * ranged weapon (a bow only while the actor's ranged weapon type is Bow). */
typedef struct KilnActionItemKind {
    uint32_t item;    /* ItemId (FNV-1a-32 of the item's GUID; the same on every side) */
    uint8_t kind;
    uint8_t weapon_class; /* the item's weapon class id (KilnActionWeaponClass.id), 0 = none (since 0.2.0-dev.32.9; was
                             reserved and 0 before) */
    uint8_t reserved[2];
} KilnActionItemKind;

/* One weapon class of the game (since 0.2.0-dev.32.9). */
typedef struct KilnActionWeaponClass {
    uint8_t id;           /* 1 + keen::WeaponCategoryType value */
    uint8_t reserved[3];
    uint32_t category;    /* the game's WeaponCategoryId (FNV-1a-32 of the category GUID; HitEvent.weaponCategory) */
    uint32_t items;       /* classified items of this class (0 on a guest until the server's list arrived) */
    char name[32];        /* the game's keen::WeaponCategoryType name ("GreatSword"), NUL-terminated */
} KilnActionWeaponClass;

/* What combo_speed answers (since 0.2.0-dev.32.9). */
#define KILN_ACTION_COMBO_SKILLS 8u
typedef struct KilnActionComboSpeed {
    uint32_t size;          /* in: sizeof(KilnActionComboSpeed) */
    uint32_t links;         /* the chain's links with the given nodes (until a sequence repeats, at most 8) */
    uint32_t default_links; /* the same with no node unlocked */
    uint32_t skill_count;   /* distinct given nodes whose opportunity the chain took (the first KILN_ACTION_COMBO_SKILLS) */
    int64_t default_ns;     /* the default chain's hand-over times added up (sequence ns) */
    int64_t chain_ns;       /* with the given nodes */
    double factor;          /* (default_ns / default_links) / (chain_ns / links): 1 = no given node shortens it */
    uint32_t skills[KILN_ACTION_COMBO_SKILLS];
} KilnActionComboSpeed;

/* One class rate (since 0.2.0-dev.32.9): entity 0 = every player (the class's default), else a player 1..1023. */
typedef struct KilnActionClassRate {
    KilnEntity entity;
    uint8_t weapon_class; /* 1..KILN_ACTION_CLASSES */
    uint8_t reserved[3];
    float rate;           /* the effective class multiplier: 1 = no change */
} KilnActionClassRate;

/* One item factor (since 0.2.0-dev.32.37): it multiplies the rate of every classified action that uses the item. */
typedef struct KilnActionItemRate {
    uint32_t item; /* ItemId (FNV-1a-32 of the item's GUID; the same on every side) */
    float rate;    /* the item factor: 1 = no change */
} KilnActionItemRate;

/* set_item_rates' row limit, and the items registry's (kiln.internal.actionspeed): ItemKinds' limit. */
#define KILN_ACTION_ITEM_RATES_MAX 8192u

typedef struct KilnActionSpeedStatus {
    uint32_t size;                    /* set by the caller: sizeof(KilnActionSpeedStatus) */
    uint32_t parts;                   /* KILN_SPEED_* that can work here */
    uint8_t active;                   /* 1: links and wraps were installed (a rate other than 1 was set once) */
    uint8_t scaling;                  /* 1: a rate other than 1 is set now */
    uint8_t reserved[2];
    uint32_t wraps;                   /* bit k: the wraps of world kind k (KILN_WORLD_*) are active */
    float defaults[KILN_ACTION_KINDS];
    uint32_t players;                 /* entities with rates of their own */
    uint32_t items;                   /* classified items known */
    uint64_t sequence_scaled;         /* sequence steps scaled (every world) */
    uint64_t graph_scaled;            /* graph evaluations scaled */
    uint64_t bow_scaled;              /* bow parameter blocks divided */
    uint64_t unmarked;                /* hook runs outside any wrapped run (left alone) */
    char detail[256];                 /* why a part is off, in words, NUL-terminated; "" when everything works */
    /* ---- appended since 0.2.0-dev.32.37: filled when `size` covers them (status accepts the older size, which ends at
     * detail) ---- */
    uint32_t kinds;                   /* the action kinds this kiln-combat.dll scales (set_rates_n's largest `kinds`) */
    uint32_t reserved2;
    uint64_t cast_scaled;             /* staff and wand parameter blocks divided */
} KilnActionSpeedStatus;

/* KilnActionSpeedStatus up to detail: the size status() accepted before 0.2.0-dev.32.37. */
#define KILN_ACTION_SPEED_STATUS_V1_SIZE 328u

/* ---- creature attack speed (since 0.2.0-dev.33.3; members appended to the table below, version stays 1) ----
 * A creature's attacks (any entity outside the players' 1..1023) at a rate of their own, apart from its locomotion and
 * every other action it plays. Managed face: Kiln.CreatureAttackSpeed (Kiln.Combat); docs/kiln/services/
 * creature-attack-speed.md. The authority (the server world of a dedicated server or a host) scales the sequence clock
 * and the graph delta of a creature's current sequence when all of these hold:
 *  1. the table has a row for the creature (set_creature_rates);
 *  2. kiln.world's entity lifetime ledger says the body is still the row's incarnation (asked every step; an id reused
 *     for another body never keeps the rate);
 *  3. the sequence's id is one of the attacks of the arsenal the creature's AI reads (kiln.creatures' arsenal_of and
 *     arsenal_info: read when the table is set and again at the server's Pre while rows exist);
 *  4. the trigger matches a reflected attack or external launch route. Unknown, movement, parry, hit reaction
 *     and death triggers keep the game's timing.
 * Other sequences retain the game's timing. During a matched attack the delta affects the whole actor graph,
 * including blended motion. Classification is cached with the instance (sequence id, trigger time) and renewed on any
 * transition or table change.
 * A host can play a matching live instance from its own authority record once. A joined client (since 1.0) plays one
 * only when the server named exactly that start of the attack (set_remote_creature_instances: entity, sequence id and
 * trigger time, the server's simulation time at the start, replicated with the sequence), so a body that takes the id
 * later never matches. Players never read these tables and their rates never reach creatures.
 * Prediction (a guest's own player) never scales a creature.
 */
#define KILN_CREATURE_SPEED_ROWS_MAX 1024u      /* set_creature_rates' row limit */
#define KILN_CREATURE_SPEED_INSTANCES_MAX 4096u /* set_remote_creature_instances' row limit */
#define KILN_CREATURE_SPEED_RATE_FLOOR 1e-6f    /* rates are saturated to [FLOOR, CEIL] (the clock's arithmetic, not a */
#define KILN_CREATURE_SPEED_RATE_CEIL 1e6f      /* balance limit: the players' MIN and MAX do not apply) */

/* KilnCreatureSpeedStatus.parts */
enum {
    KILN_CREATURE_SPEED_AUTHORITY = 1u << 0,    /* this process can scale creatures' attacks in its server world: the
                                                   sequence and graph sites (combat.action_speed), kiln.world's wraps, the
                                                   ActionSequence fields, kiln.creatures' arsenals and kiln.world's
                                                   lifetime ledger are there */
    KILN_CREATURE_SPEED_PRESENTATION = 1u << 1, /* local presentation sites (combat.action_speed.client). A host also
                                                   needs its authority part and a live server ledger; a joined client the
                                                   server's named starts. */
    KILN_CREATURE_SPEED_LEDGER = 1u << 2,       /* the lifetime ledger covers the server world now (a running world) */
};

/* One creature's effective attack rate at the authority. */
typedef struct KilnCreatureRate {
    KilnEntity entity;    /* not 0 and not a player (1..1023) */
    uint32_t incarnation; /* the body the rate is for: creature_incarnation()'s answer (!= 0) */
    float rate;           /* finite and > 0; 1 = the game's timing (the row is dropped) */
    uint32_t reserved;    /* 0 */
} KilnCreatureRate;

/* One attack instance the authority plays at a rate: the sequence runtime id the game replicates. */
typedef struct KilnCreatureInstance {
    KilnEntity entity;
    uint32_t sequence;    /* ActionSequence sequenceRuntimeId.sequenceId (FNV-1a-32 of the sequence resource's GUID) */
    int64_t trigger_time; /* ActionSequence sequenceRuntimeId.triggerTime (keen::Time, ns) */
    float rate;
    uint32_t local_incarnation; /* reserved, always zero in creature_instances output */
} KilnCreatureInstance;

typedef struct KilnCreatureSpeedStatus {
    uint32_t size;      /* set by the caller: sizeof(KilnCreatureSpeedStatus) */
    uint32_t parts;     /* KILN_CREATURE_SPEED_* */
    uint32_t rows;      /* creatures with a rate in the authority's table */
    uint32_t attacks;   /* of them, rows whose arsenal attacks are known */
    uint32_t instances; /* attack instances the authority plays at a rate now */
    uint32_t remote;    /* reserved, always zero */
    uint32_t dropped;   /* rows or arsenals the last table left out (its bounds) */
    uint32_t reserved;
    uint64_t authority_scaled;    /* authority sequence steps scaled */
    uint64_t presentation_scaled; /* client world sequence steps scaled */
    uint64_t kept;                /* rated creatures' steps of a sequence that is no attack (or a hit or a death) */
    uint64_t gone;                /* steps of an id whose body is not the row's any more */
    uint64_t busy;                /* steps a table or the ledger gave no answer: the game's timing */
    uint64_t full;                /* steps with no record slot free: the game's timing */
    uint64_t unmarked;            /* creature steps outside any wrapped run (left alone) */
    char detail[256];             /* why a part is off, in words, NUL-terminated; "" when everything works */
} KilnCreatureSpeedStatus;

/* ---- combo hand-over timing per player (since 0.2.0-dev.33.42; members appended to KilnActionSpeedApi, version stays 1) ----
 * Scales the followUpTime stored into FollowUp.localExecutionTime (+0x188) by keen::actor::SetActionOportunity inside
 * actor_basics (server and prediction worlds), without scaling the running action sequence clock or animation graph.
 * Managed face: Kiln.ComboHandover (Kiln.Combat); docs/kiln/services/combat.md, "Combo hand-over".
 * Factors multiply across layers (player-or-default x weapon-class-or-default x item) with no balance floor or cap:
 * any finite factor >= 0.0 is accepted (0.0 hands over immediately once SetActionOportunity executes; 1.0 = game timing).
 */
enum {
    KILN_COMBO_TRIGGER_PRIMARY = 1u << 0, /* Primary, Primary_Tap, Primary_Hold */
    KILN_COMBO_TRIGGER_HEAVY   = 1u << 1, /* Heavy */
    KILN_COMBO_TRIGGER_SPECIAL = 1u << 2, /* SpecialAbility */
    KILN_COMBO_TRIGGER_OTHER   = 1u << 3, /* any other ActionSequenceTrigger */
    KILN_COMBO_TRIGGER_ALL     = 0x0Fu,
};

enum {
    KILN_COMBO_RULE_PLAYER = 0, /* entity 0 = default for all players, else 1..1023; weapon_class = 0, item = 0 */
    KILN_COMBO_RULE_CLASS  = 1, /* entity 0 = class default, else 1..1023; weapon_class = 1..KILN_ACTION_CLASSES, item = 0 */
    KILN_COMBO_RULE_ITEM   = 2, /* entity = 0, weapon_class = 0, item != 0 */
};

#define KILN_COMBO_HANDOVER_RULES_MAX 8192u

typedef struct KilnComboHandoverRule {
    KilnEntity entity;    /* 0 (default / item rule) or player 1..1023 */
    uint32_t item;        /* ItemId for KILN_COMBO_RULE_ITEM, else 0 */
    uint8_t rule_kind;    /* KILN_COMBO_RULE_* */
    uint8_t weapon_class; /* 1..KILN_ACTION_CLASSES for KILN_COMBO_RULE_CLASS, else 0 */
    uint8_t trigger_mask; /* non-empty subset of KILN_COMBO_TRIGGER_ALL */
    uint8_t reserved;     /* 0 */
    float factor;         /* finite and >= 0.0; 1.0 = game timing; 0.0 = immediate on opportunity */
} KilnComboHandoverRule;

typedef struct KilnComboHandoverStatus {
    uint32_t size;     /* set by the caller: sizeof(KilnComboHandoverStatus) */
    uint32_t parts;    /* KILN_SPEED_COMBO_HANDOVER | KILN_SPEED_WRAPS | KILN_SPEED_PREDICTION | KILN_SPEED_ITEMS | KILN_SPEED_CLASSES */
    uint8_t active;    /* 1: follow-up hook and actor_basics wraps were installed */
    uint8_t scaling;   /* 1: at least one rule with factor != 1 is active */
    uint8_t reserved[2];
    uint32_t wraps;    /* bit k: actor_basics wrap of world kind k (KILN_WORLD_SERVER / _PREDICTION) is active */
    uint32_t rules;    /* expanded active rules in the table */
    uint32_t reserved2;
    uint64_t scaled;   /* SetActionOportunity stores multiplied (authority + prediction) */
    uint64_t unmarked; /* hook hits outside an actor_basics wrap (left alone) */
    char detail[256];  /* why a part is off, in words, NUL-terminated; "" when everything works */
} KilnComboHandoverStatus;

typedef struct KilnActionSpeedApi {
    KilnServiceHeader header; /* { sizeof(KilnActionSpeedApi), KILN_ACTION_SPEED_VERSION } */
    /* Replaces the whole table: defaults (KILN_ACTION_KINDS rates for every player) and `count` per-player sets
     * (count <= 64, entities 1..1023, no entity twice). Rates are clamped to [MIN, MAX]; NaN or infinity is
     * KILN_ERR_INVALID_ARGUMENT. The first table with a rate other than 1 installs the links (KILN_ERR_UNAVAILABLE
     * when neither SEQUENCE nor BOW resolved: the table is kept, nothing is scaled). KILN_ERR_WRONG_THREAD: inside a
     * game program. */
    KilnResult(KILN_CALL* set_rates)(const float defaults[KILN_ACTION_KINDS], const KilnActionRate* players, uint32_t count);
    KilnResult(KILN_CALL* status)(KilnActionSpeedStatus* out);
    /* The classified items of this process (kiln.items' catalog; KILN_ERR_UNAVAILABLE until it is read, as on a guest):
     * *count = how many there are; up to `capacity` are copied. Any thread. */
    KilnResult(KILN_CALL* item_kinds)(KilnActionItemKind* out, uint32_t capacity, uint32_t* count);
    /* A guest: the server's classified items (count <= 8192). Replaces what was set before; ignored where kiln.items'
     * catalog is there (a host or a server classifies by its own). */
    KilnResult(KILN_CALL* set_item_kinds)(const KilnActionItemKind* items, uint32_t count);

    /* ---- weapon classes: appended since 0.2.0-dev.32.9 (version stays 1). Check header.size ---- */

    /* Replaces the class layer: `count` rows (count <= KILN_ACTION_CLASS_RATES_MAX; entity 0 or 1..1023, class
     * 1..KILN_ACTION_CLASSES, no (entity, class) twice). Rates are clamped to [MIN, MAX]; NaN or infinity is
     * KILN_ERR_INVALID_ARGUMENT. A class without a row has rate 1 for that entity, or the entity-0 row's. The first table
     * with a rate other than 1 installs the links, as set_rates. Same threads as set_rates. */
    KilnResult(KILN_CALL* set_class_rates)(const KilnActionClassRate* rows, uint32_t count);
    /* The game's weapon classes known here (read from the game's data, or a guest's from the server): *count = how many;
     * up to `capacity` copied, in id order. KILN_ERR_UNAVAILABLE until they are known. Any thread. */
    KilnResult(KILN_CALL* weapon_classes)(KilnActionWeaponClass* out, uint32_t capacity, uint32_t* count);
    /* A guest: the server's classes (count <= KILN_ACTION_CLASSES; ids 1..32, each once). Ignored where the game's data
     * was read (a host or a server). */
    KilnResult(KILN_CALL* set_weapon_classes)(const KilnActionWeaponClass* classes, uint32_t count);

    /* ---- the game's own combo speed: appended since 0.2.0-dev.32.9 (version stays 1). Check header.size ---- */

    /* How much skill nodes shorten an item's light-attack combo in the game's own data (kiln#172: the game's speed skills,
     * Heavy Hitter and Swift Blades, are earlier combo hand-overs gated by the node, not a factor): the item's opener (its
     * first Primary sequence with no requirement and no skill gate), then each link's SetActionOportunity for Primary as
     * the game takes it with the input held (the first registered wins), until a sequence repeats; once with no node
     * unlocked, once with `nodes` (skill node ids) unlocked. Tick thread (it reads the game's resources).
     * KILN_ERR_NOT_FOUND: no such item, or it has no light-attack chain; KILN_ERR_UNAVAILABLE: kiln.assets or the
     * reflection of these types is missing (the status' detail says which). */
    KilnResult(KILN_CALL* combo_speed)(uint32_t item, const uint32_t* nodes, uint32_t count, KilnActionComboSpeed* out);

    /* ---- more action kinds: appended since 0.2.0-dev.32.37 (version stays 1). Check header.size ---- */

    /* set_rates for `kinds` kinds (KILN_ACTION_KINDS <= kinds <= the status' `kinds`; more is KILN_ERR_INVALID_ARGUMENT):
     * defaults[kinds] for every player, and `count` players (count <= 64, entities[i] 1..1023, no entity twice) with
     * their rates in rates[i * kinds + kind]. A kind past `kinds` is 1 (set_rates is set_rates_n with 3 kinds: staffs and
     * wands at 1). Same clamping, refusals, installs and threads as set_rates. */
    KilnResult(KILN_CALL* set_rates_n)(uint32_t kinds, const float* defaults, const KilnEntity* entities, const float* rates,
                                       uint32_t count);

    /* ---- item factors: appended since 0.2.0-dev.32.37 (version stays 1). Check header.size ---- */

    /* Replaces the mods' item layer: `count` rows (count <= KILN_ACTION_ITEM_RATES_MAX, item != 0, no item twice). Rates
     * are clamped to [MIN, MAX]; a row at 1 is dropped; NaN or infinity is KILN_ERR_INVALID_ARGUMENT. On the authority the
     * rows are the mods' values (Kiln.ActionSpeed.SetItem, multiplied); on a guest the server's effective item factors.
     * The first table with a rate other than 1 installs the links, as set_rates. Same threads as set_rates. */
    KilnResult(KILN_CALL* set_item_rates)(const KilnActionItemRate* rows, uint32_t count);
    /* The items registry's factors here (its attackSpeed field, through kiln.internal.actionspeed): *count = how many;
     * up to `capacity` copied, in item order; *generation (optional) changes with every change. Any thread. */
    KilnResult(KILN_CALL* registry_item_rates)(KilnActionItemRate* out, uint32_t capacity, uint32_t* count, uint32_t* generation);

    /* ---- creature attack speed: appended since 0.2.0-dev.33.3 (version stays 1). Check header.size ---- */

    /* Replaces the authority's creature table: `count` rows (count <= KILN_CREATURE_SPEED_ROWS_MAX; entity not 0, not a
     * player and not twice; incarnation != 0; rate finite and > 0, else KILN_ERR_INVALID_ARGUMENT). A row at 1 is
     * dropped; rates are saturated to [RATE_FLOOR, RATE_CEIL]. Each row's attacks are read from kiln.creatures now (a
     * creature whose arsenal is not known yet has a row and no attack until a later Pre reads it). The first row installs
     * the links, as set_rates. KILN_ERR_UNAVAILABLE for nonempty rates without KILN_CREATURE_SPEED_AUTHORITY.
     * A failed server wrap retires the table. A failed client wrap disables host playback.
     * Server tick outside game programs (KILN_ERR_WRONG_THREAD). */
    KilnResult(KILN_CALL* set_creature_rates)(const KilnCreatureRate* rows, uint32_t count);
    /* The body `entity` is now, by kiln.world's lifetime ledger: KILN_OK with *incarnation != 0; KILN_ERR_NOT_FOUND (no
     * entity, or born before the ledger covered it); KILN_ECS_ERR_BUSY (no answer now, ask again); KILN_ERR_UNAVAILABLE (no
     * ledger, or it does not cover a server world here); KILN_ERR_INVALID_ARGUMENT for 0 and players. Any thread. */
    KilnResult(KILN_CALL* creature_incarnation)(KilnEntity entity, uint32_t* incarnation);
    /* The attack instances the authority played at a rate at each creature's last clock, its row still there for the
     * same body and attack: *count = how many; up to `capacity` copied, in entity order. Any thread. */
    KilnResult(KILN_CALL* creature_instances)(KilnCreatureInstance* out, uint32_t capacity, uint32_t* count);
    /* Since 1.0 (33.x returned KILN_ERR_UNAVAILABLE for any row): a joined client's list of the attack starts the server
     * named. Replaces the whole list (count <= KILN_CREATURE_SPEED_INSTANCES_MAX; a row with entity or sequence 0, or a
     * rate of 1, not finite or <= 0 is dropped; local_incarnation is not read). A nonempty list only from the client
     * world's thread or the tick thread, outside programs (KILN_ERR_WRONG_THREAD), and only with the presentation part
     * (KILN_ERR_UNAVAILABLE). An empty list from any thread. The client world's end forgets the list. */
    KilnResult(KILN_CALL* set_remote_creature_instances)(const KilnCreatureInstance* rows, uint32_t count);
    KilnResult(KILN_CALL* creature_status)(KilnCreatureSpeedStatus* out);

    /* ---- combo hand-over timing: appended since 0.2.0-dev.33.42 (version stays 1). Check header.size ---- */

    /* Replaces the combo hand-over table: `count` rules (count <= KILN_COMBO_HANDOVER_RULES_MAX). Finite factors >= 0.0
     * with no balance floor or cap; NaN, infinity, negative factor, bad kind/entity/class/item/trigger or duplicate
     * (kind, entity, class, item, trigger bit) returns KILN_ERR_INVALID_ARGUMENT without changing the table.
     * The first table with any factor != 1 installs the speed/FollowUpTime link and actor_basics wraps lazily.
     * Same threads as set_rates. */
    KilnResult(KILN_CALL* set_combo_handover)(const KilnComboHandoverRule* rules, uint32_t count);
    KilnResult(KILN_CALL* combo_handover_status)(KilnComboHandoverStatus* out);
} KilnActionSpeedApi;

/* set_class_rates' row limit: a default and 64 players for each of the 32 classes. */
#define KILN_ACTION_CLASS_RATES_MAX (65u * KILN_ACTION_CLASSES)

#ifdef __cplusplus
static_assert(sizeof(KilnActionSpeedStatus) == 344 && offsetof(KilnActionSpeedStatus, kinds) == KILN_ACTION_SPEED_STATUS_V1_SIZE,
              "KilnActionSpeedStatus layout (managed mirror: Kiln.Combat/ActionSpeedNative.cs)");
static_assert(sizeof(KilnCreatureRate) == 16 && sizeof(KilnCreatureInstance) == 24 && offsetof(KilnCreatureInstance, trigger_time) == 8,
              "creature rows (managed mirror: Kiln.Combat/CreatureAttackSpeedNative.cs)");
static_assert(sizeof(KilnCreatureSpeedStatus) == 344 && offsetof(KilnCreatureSpeedStatus, authority_scaled) == 32 &&
                  offsetof(KilnCreatureSpeedStatus, detail) == 88,
              "KilnCreatureSpeedStatus layout (managed mirror: Kiln.Combat/CreatureAttackSpeedNative.cs)");
static_assert(offsetof(KilnActionSpeedApi, set_creature_rates) == sizeof(KilnServiceHeader) + 11 * sizeof(void*),
              "kiln.combat.speed members are appended (managed mirror: Kiln.Combat/CreatureAttackSpeedNative.cs)");
static_assert(sizeof(KilnComboHandoverRule) == 16 && offsetof(KilnComboHandoverRule, factor) == 12,
              "KilnComboHandoverRule layout (managed mirror: Kiln.Combat/ComboHandoverNative.cs)");
static_assert(sizeof(KilnComboHandoverStatus) == 296 && offsetof(KilnComboHandoverStatus, scaled) == 24 &&
                  offsetof(KilnComboHandoverStatus, detail) == 40,
              "KilnComboHandoverStatus layout (managed mirror: Kiln.Combat/ComboHandoverNative.cs)");
static_assert(offsetof(KilnActionSpeedApi, set_combo_handover) == sizeof(KilnServiceHeader) + 16 * sizeof(void*),
              "combo hand-over members are appended (managed mirror: Kiln.Combat/ComboHandoverNative.cs)");
#endif

#ifdef __cplusplus
}
#endif

#endif /* KILN_ACTION_SPEED_H */

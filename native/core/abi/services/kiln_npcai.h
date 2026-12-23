/* SPDX-License-Identifier: MIT
 * kiln.npcai v1: who fights whom. The game decides it in five small functions over keen::FactionType (one byte in each
 * entity's Faction component): Hostile(a, b) "a would fight b" (enemy targeting's candidate filter and the sensors call
 * it) and Friend(a, b) "b is on a's side", each by pointer and by value. kiln.npcai hooks them and answers from:
 *   1. pairs:     one entity toward one other entity (a creature's SenseFilter),
 *   2. rows:      one entity toward a faction (a creature's own relations),
 *   3. the table: a faction toward a faction (the world's relations),
 * and otherwise lets the game answer. Rows and pairs work on the pointer forms only (the game passes the Faction
 * components of the two entities; Kiln maps them back in Pre, when no job runs); the by-value forms see the table.
 * Since 1.0 a mark (KILN_REL_OVER) can sit on top of a pair: it answers for the two while it is set, and the pair under it,
 * whoever set it, keeps its own value and answers again afterwards.
 * Relations are directional: a's answer about b. Hooks go in when the first relation is set and come out when the last
 * is gone. World stops discard all settings.
 * Since 0.2.0-dev.33.28 also from how much of its sight a foe sees one entity (sight_set), with a hook of its own.
 * docs/kiln/modding/npc-ai.md, docs/re/npc-internals.md 3.6. */
#ifndef KILN_NPCAI_H
#define KILN_NPCAI_H
#include "../kiln_api.h"
#ifdef __cplusplus
extern "C" {
#endif

#define KILN_NPCAI_SERVICE "kiln.npcai"
#define KILN_NPCAI_VERSION 1u

/* A relation: what a's check about b answers. */
#define KILN_REL_GAME 0u     /* the game's own answer (clears a setting) */
#define KILN_REL_HOSTILE 1u  /* a fights b; b is not on a's side */
#define KILN_REL_FRIENDLY 2u /* b is on a's side; a does not fight b */
#define KILN_REL_NEUTRAL 3u  /* a ignores b: no fight, not on its side */
/* Since 1.0, pair_set only: with one of the four above, the relation goes on top of what is set for the two (a mark) instead
 * of in its place. Kiln.Creatures uses it for a held villager and an enemy beyond his leash, so a mod's own pair comes back as
 * it is by then. An older kiln.npcai answers KILN_ERR_INVALID_ARGUMENT. */
#define KILN_REL_OVER 0x100u

typedef struct KilnNpcAiStatus {
    uint32_t size;            /* in: sizeof(KilnNpcAiStatus) */
    uint32_t resolved;        /* bit per hook found on this build: 1 Hostile, 2 HostileValue, 4 Friend, 8 FriendOpt, 16 FriendValue */
    uint32_t installed;       /* the same bits, hooks in now */
    uint32_t relations;       /* table cells set (any owner) */
    uint32_t rows;            /* entities with relations of their own */
    uint32_t pairs;           /* entity pairs set, and marks on top of them */
    uint32_t mapped;          /* Faction components mapped back to entities in the last Pre */
    uint32_t reserved;        /* bit 0: hook installation failed; overrides are disabled for this process */
    uint64_t calls;           /* hooked calls, all five */
    uint64_t answered;        /* of those, answered by Kiln (not the game) */
    uint64_t by_pair, by_row, by_table;
} KilnNpcAiStatus;

/* From how much of its sight a foe that isn't alarmed about an entity yet sees it. Since 0.2.0-dev.33.28. */
typedef struct KilnNpcAiSight {
    uint32_t size;        /* in: sizeof(KilnNpcAiSight) */
    uint32_t available;   /* 1: sight_set works now; 0: no server world runs here, or this build has no place for the hook */
    float factor;         /* what counts: every owner's factor, multiplied; 1 without a setting */
    float seconds;        /* until the first of them runs out; negative: none does */
    float own_factor;     /* this owner's; 1 without a setting */
    float own_seconds;    /* until this owner's runs out; negative: it doesn't, or there is none */
} KilnNpcAiSight;

typedef struct KilnNpcAiApi {
    KilnServiceHeader header; /* { sizeof(KilnNpcAiApi), KILN_NPCAI_VERSION } */
    /* An owner for a mod's settings: the same name gives the same owner. Any thread. */
    uint32_t(KILN_CALL* owner_open)(KilnStr name);
    /* Drops everything the owner set. Tick thread. */
    KilnResult(KILN_CALL* owner_release)(uint32_t owner);
    /* Faction a toward faction b (0..255). KILN_REL_GAME clears this owner's cell. Several owners: the last set wins. Tick
     * thread. KILN_ERR_UNAVAILABLE: the hooks are not on this build. */
    KilnResult(KILN_CALL* relation_set)(uint32_t owner, uint8_t a, uint8_t b, uint32_t relation);
    /* The table's relation of a toward b (KILN_REL_GAME when none). Any thread. */
    uint32_t(KILN_CALL* relation_get)(uint8_t a, uint8_t b);
    /* Entity e toward every faction: 256 relations (KILN_REL_*), or NULL to clear. One owner per entity: the last wins.
     * Tick thread. */
    KilnResult(KILN_CALL* entity_row)(uint32_t owner, KilnEntity e, const uint8_t* row);
    /* Entity e toward entity other, for `seconds` (0..86400, finite; 0: until cleared). One pair per two entities: the last set
     * wins. KILN_REL_GAME clears this owner's. With KILN_REL_OVER (since 1.0) the same for the mark on top of the pair; neither
     * touches the other. Both go when one of the two entities does, also where its id is used again. Tick thread. */
    KilnResult(KILN_CALL* pair_set)(uint32_t owner, KilnEntity e, KilnEntity other, uint32_t relation, float seconds);
    /* Clears every pair and mark of e this owner set. Tick thread. */
    KilnResult(KILN_CALL* pair_clear)(uint32_t owner, KilnEntity e);
    /* What the game's checks answer for entity a about entity b, as the hooks answer them (Kiln's relation, else the game's
     * own Hostile(a, b) and FriendOpt(a, b)). A row or pair set now counts from the next Pre, the table at once. Tick thread. */
    KilnResult(KILN_CALL* query)(KilnEntity a, KilnEntity b, uint32_t* hostile, uint32_t* friendly);
    /* The same by faction value, the table, else HostileValue(a, b) and FriendValue(a, b). Any thread. */
    KilnResult(KILN_CALL* query_factions)(uint8_t a, uint8_t b, uint32_t* hostile, uint32_t* friendly);
    /* Thread-safe; entity counts and mapped count describe the last Pre. */
    KilnResult(KILN_CALL* status)(KilnNpcAiStatus* out);
    /* Added in v1; check header.size. Tick thread. Nonzero lifetime token, changed after destruction even when
     * the id and component addresses are reused. 0: no entity or lifetime observer unavailable. */
    uint64_t(KILN_CALL* entity_lifetime)(KilnEntity e);
    /* Added in v1; check header.size. Current server step, including calls before this service's Pre. 0: no tick. */
    uint64_t(KILN_CALL* tick_step)(void);
    /* Added in v1 (0.2.0-dev.33.28); check header.size. Foes that aren't alarmed about entity e yet see it from factor x
     * the distance the game gives them: 0 never, 1 clears this owner's setting, above 1 from farther. factor: finite, 0 or
     * more. seconds: 0..86400, finite; 0: until cleared. One setting for each owner and entity, the last set counts;
     * several owners' multiply. From the next Pre. Ends with the entity, the world, the owner. Sight only: hearing, being
     * hit and other foes' calls for help are not touched. Tick thread. */
    KilnResult(KILN_CALL* sight_set)(uint32_t owner, KilnEntity e, float factor, float seconds);
    /* What counts for e now, a setting made in this step included. An entity without a setting, or none (0): KILN_OK and
     * factor 1. Tick thread. */
    KilnResult(KILN_CALL* sight_get)(uint32_t owner, KilnEntity e, KilnNpcAiSight* out);
} KilnNpcAiApi;

#ifdef __cplusplus
}
#endif
#endif

/* SPDX-License-Identifier: MIT
 * kiln.gather v1 (since 1.0.0): a fresh reward from gathering, after the game's own bonuses and before it goes into the bag
 * or onto the ground. Served by kiln-items.dll. Capability: items.gathering (the sigdb feature of the same name). Managed
 * face: Kiln.Gathering. docs/kiln/services/items.md "Gathering"; evidence docs/re/gathering.md.
 *
 * Server world only (a dedicated server, or a hosting player's server world); never a prediction or client world. The
 * callback runs synchronously on a game JOB thread inside the program that hands the reward out: no blocking, no tick-thread
 * calls, no pointer kept after it returns. One call per listener and reward: a plant taken, one blow on one tree or rock,
 * one dig, one broken object, one line of fruit growing back. Never for a pick-up of something that lies on the ground, a
 * move, a trade or crafting.
 *
 * Listeners run highest priority first, then in the order they registered; each sees the lines the one before it left. set()
 * replaces the lines; without a call to it nothing changes. A listener that faults leaves the lines as they were before it.
 * What the last one leaves is what the game delivers, with its own bag, stack, ground, sound and message rules. Amounts above
 * one stack are given as several stacks.
 *
 * listen/unlisten/status: any thread. unlisten stops further calls, not one already running on another thread: keep the user
 * data until that one has returned. An owner's listeners go when it is revoked. The game's code is hooked on the first use
 * and stays hooked. With no listeners the hooks skip reward processing.
 */
#ifndef KILN_GATHER_H
#define KILN_GATHER_H
#include "../kiln_api.h"
#ifdef __cplusplus
extern "C" {
#endif

#define KILN_GATHER_SERVICE "kiln.gather"
#define KILN_GATHER_VERSION 1u

/* What gave the reward. Append-only stable codes; a reader treats an unknown code as NONE. */
enum {
    KILN_GATHER_NONE = 0u,
    KILN_GATHER_PLANT = 1u,     /* a plant taken by hand: a crop, a wild plant, a bush. Into the bag, all or nothing */
    KILN_GATHER_NODE = 2u,      /* one blow (or blast) on a tree, a trunk, a rock, an ore vein, a bush: onto the ground, or
                                   into the bag for the few kinds of node that do so (TO_BAG) */
    KILN_GATHER_TERRAIN = 3u,   /* the ground dug away, by hand or by a blast: into the bag */
    KILN_GATHER_BREAKABLE = 4u, /* a barrel, a crate, furniture and other things that broke: onto the ground */
    KILN_GATHER_REGROWTH = 5u,  /* fruit that grew back on a plant: into the plant's own inventory; nobody did it */
    KILN_GATHER_FISHING = 6u,   /* a catch. Never a KilnGatherReward: kiln.fishing has its own event. Only the source of a
                                   kiln.items.received row's reward */
};

/* KilnGatherReward.flags */
enum {
    KILN_GATHER_LAST = 0x1u,          /* NODE: this blow used the node up (the tree falls, the rock is gone). Always for PLANT
                                         and BREAKABLE */
    KILN_GATHER_PLANTED = 0x2u,       /* PLANT, REGROWTH: it grows on something a player planted */
    KILN_GATHER_PLANTED_KNOWN = 0x4u, /* PLANTED could be read; without it nothing is known */
    KILN_GATHER_TO_BAG = 0x8u,        /* the reward goes into an inventory; else onto the ground */
};

/* KilnGatherLine.change */
enum {
    KILN_GATHER_KEEP = 0u,   /* the game's own line, untouched: delivered exactly as the game would */
    KILN_GATHER_AMOUNT = 1u, /* the game's item with another amount: item and amount count, the look stays */
    KILN_GATHER_ITEM = 2u,   /* another item or an added line: item and amount count */
};

typedef struct KilnGatherLine {
    uint8_t template_guid[16]; /* 0: NODE: the loose item's own template, when the game names one instead of an item (item and
                                  amount are 0 then until a listener sets them: read the template's RuntimePickupItem); else 0 */
    uint32_t item;             /* 16: the item id */
    uint32_t amount;           /* 20: how many */
    int32_t origin;            /* 24: the game's line this one came from (0..), -1 for an added one */
    uint32_t change;           /* 28: KILN_GATHER_KEEP / AMOUNT / ITEM */
    uint32_t level;            /* 32: BREAKABLE: the level the game rolled; else 0. Read-only */
    uint8_t pickup_level;      /* 36: NODE template, AMOUNT only. Copy RuntimePickupItem.data.level with the item */
    uint8_t pickup_rarity;     /* 37: likewise RuntimePickupItem.data.rarity */
    uint16_t reserved;         /* 38: 0 */
} KilnGatherLine;

typedef struct KilnGatherReward {
    uint32_t size;             /* 0: sizeof(KilnGatherReward) */
    uint32_t source;           /* 4: KILN_GATHER_* */
    uint64_t id;               /* 8: this reward's number, never used twice while the server runs; also in the
                                  kiln.items.received rows of what came of it */
    KilnEntity causer;         /* 16: who did it: the player, a trap, a creature; 0 when nobody did or it is not known */
    KilnEntity root;           /* 20: who stands behind the causer (a bomb's thrower); 0 when not known */
    KilnEntity entity;         /* 24: what was gathered from; 0 for TERRAIN */
    uint32_t flags;            /* 28: KILN_GATHER_* flags */
    uint8_t template_guid[16]; /* 32: the entity's template; 0 when not read */
    double position[3];        /* 48: metres in the world */
    const KilnGatherLine* lines; /* 72: valid during the call, until set() */
    uint32_t count;            /* 80 */
    uint32_t has_position;     /* 84: 1: position was read */
    /* Replaces the lines (copied). Only inside the callback, with this same pointer; lines and count then show the new ones.
     * A line with ITEM or AMOUNT and amount 0 is left out. INVALID_ARGUMENT (nothing changes): an unknown change code, a KEEP
     * or AMOUNT line whose origin is no line of the game's, an amount for item 0. An item this server does not know is not
     * given: the game's own line goes out in its place, an added line is left out, and kiln.log says so once. */
    KilnResult(KILN_CALL* set)(struct KilnGatherReward* reward, const KilnGatherLine* lines, uint32_t count); /* 88 */
    const KilnGatherLine* game; /* 96: the game's own lines, whatever the listeners before this one did; a line's origin is an
                                   index into them. Valid during the call */
    uint32_t game_count;       /* 104 */
    uint32_t reserved;         /* 108: 0 */
} KilnGatherReward;

typedef void(KILN_CALL* KilnGatherFn)(KilnGatherReward* reward, void* user);

typedef struct KilnGatherStatus {
    uint32_t size;       /* in: sizeof(KilnGatherStatus) */
    uint8_t available;   /* the places resolved on this build and were not turned off */
    uint8_t hooked;      /* the hooks are in (somebody used it once) */
    uint16_t reserved;   /* 0 */
    uint32_t listeners;  /* now */
    uint32_t reserved2;  /* 0 */
    uint64_t rewards;    /* rewards listeners were called for */
    uint64_t changed;    /* of these, how many went out changed */
    uint64_t faults;     /* listeners or reads that faulted (the game's own reward went out) */
    char reason[128];    /* why it is off; NUL-terminated */
} KilnGatherStatus;

typedef struct KilnGatherApi {
    KilnServiceHeader header; /* append-only */
    /* fn and out required. UNAVAILABLE: not on this build; REVOKED: the owner is gone. */
    KilnResult(KILN_CALL* listen)(KilnOwner owner, int32_t priority, KilnGatherFn fn, void* user, KilnHandle* out);
    KilnResult(KILN_CALL* unlisten)(KilnHandle handle); /* NOT_FOUND for a removed or unknown handle */
    KilnResult(KILN_CALL* status)(KilnGatherStatus* out);
} KilnGatherApi;

#ifdef __cplusplus
}
static_assert(sizeof(KilnGatherLine) == 40 && offsetof(KilnGatherLine, item) == 16 && offsetof(KilnGatherLine, level) == 32,
              "KilnGatherLine layout (managed mirror: Kiln.Items/Gathering.cs)");
static_assert(sizeof(void*) != 8 || (sizeof(KilnGatherReward) == 112 && offsetof(KilnGatherReward, template_guid) == 32 &&
                                     offsetof(KilnGatherReward, position) == 48 && offsetof(KilnGatherReward, lines) == 72 &&
                                     offsetof(KilnGatherReward, set) == 88 && offsetof(KilnGatherReward, game) == 96),
              "KilnGatherReward layout");
static_assert(sizeof(KilnGatherStatus) == 168 && offsetof(KilnGatherStatus, rewards) == 16 && offsetof(KilnGatherStatus, reason) == 40,
              "KilnGatherStatus layout");
static_assert(sizeof(void*) != 8 || sizeof(KilnGatherApi) == 32, "KilnGatherApi layout");
#endif

#endif /* KILN_GATHER_H */

/* SPDX-License-Identifier: MIT
 * kiln.items.received v5 (v1 since 0.2.0-dev.32.11; the later parts below): every item that enters a player's
 * inventories, whoever moved it there, with where it came from. Served by kiln-items.dll; a table of its own (kiln.items
 * does not grow). Capability: items.received (the sigdb feature of the same name). Managed face: Kiln.Items
 * (ItemsReceivedEvent, ReceivedKind, Items.ReceivedEventsAvailable). docs/kiln/services/items.md "Items received";
 * evidence docs/re/items.md section 25.
 *
 * How it works: the first listener installs a hook on the game's inventory commit (the one every inventory change goes
 * through: a pickup, a container take, crafting, a Kiln give or move). For each transaction that really commits (not one
 * the commit rolls back by itself) it reads the op list: the items that arrive, the way the game's own event step counts
 * them, and the items taken. Per player and item it keeps the net: what arrived minus what left the same player in that
 * transaction, so a split, merge, sort, equip or unequip inside one player's inventories is no row; a piece of gear that
 * arrives with its own item entity (one that did not leave that player) is a row whatever else left. A transaction of
 * another world (a hosting player's prediction or client world) is left alone. Nothing runs inside the game's
 * transaction but reads: the rows are queued and delivered on the tick thread in Pre of the next step.
 *
 *   listen  registers fn for every batch of rows. The first listener installs the hook (once; it is never removed and
 *           costs one atomic load per commit while nobody listens). KILN_ERR_UNAVAILABLE: the feature is off on this build
 *           or was turned off (status says why); KILN_ERR_INVALID_ARGUMENT: fn or out_handle is NULL. At most 64 listeners.
 *   end     ends one listener (KILN_ERR_NOT_FOUND: no such handle). Its fn is not called after end returns, unless end
 *           is called from inside its own fn (then this batch's call is the last).
 *   status  fills KilnItemsReceivedStatus (status->size must be at least sizeof).
 *
 * A player is the holder Kiln finds by walking the slot's inventory up its OwnerRelationship (as the game itself does)
 * to the first entity with an InventorySetup that is not an item entity, when that setup has the IsPlayer flag. A chest,
 * a villager, a tamed animal or a player storage holder (kiln_items_storage.h) is no player.
 *
 * v2 (since 0.2.0-dev.32.11): listen_v2 delivers 96-byte KilnItemsReceivedV2 rows: the v1 row, then the item a row
 * replaced. A mod declares a replacement with kiln.items' KILN_ITEMS_REPLACE_LINKED give (kiln_items.h); Kiln names the old
 * item only when the committed transaction itself took exactly that item entity (a take, not a move) out of a slot of the
 * same player the new item arrived in, after the request was checked against the slot and Kiln's own stamp of it. Nothing
 * else ever fills it: Kiln's own re-creation (KILN_ITEMS_REPLACE), GiveEquip's take and a mod's take then give in two
 * transactions name nothing. listen and the 72-byte rows stay as they are (frozen); a v1 row of a replacement only has
 * the KILN_RECEIVED_REPLACES flag.
 *
 * v3 (since 0.2.0-dev.32.12): listen_v3 delivers 184-byte KilnItemsReceivedV3 rows: the v2 row, then who made the source
 * of a WORLD row (the loose entity picked up). Kiln says MOD only when kiln.spawn made that entity (every Kiln spawn path:
 * kiln_spawn.h origin()) and, asked inside the commit, the entity under the id was still the one it made (the engine's
 * generation and recorded SpawnTime); then the row names the mod, the spawn's owner and its spawn stamp. Everything
 * else is UNKNOWN: an entity the game, another loader's mod or the save made, one Kiln could not check, any row that is
 * not WORLD. Kiln never says GAME: the code is reserved, as nothing yet proves that the game itself made an entity. listen,
 * listen_v2 and their rows stay as they are (frozen).
 *
 * v4 (since 1.0.0): listen_contents, the other side of the same commit: what came into and went out of the inventories of
 * everything that is NOT a player (a chest, a station, a villager, a corpse, a player storage holder), whatever did it.
 * Capability items.contents (the sigdb feature of the same name; status reserved2 KILN_RECEIVED_HAS_CONTENTS). The rows
 * of one sim step are put together per holder before they are delivered: at most one group of rows per holder and step,
 * with the net per item, so a sort, a split or a take that is put back in the same step is no row. A piece of gear is
 * followed by its item entity: one piece swapped for another of the same item is came 1 and went 1. World load, an area
 * streaming in or out and a holder that goes away are no transaction and so no row. The first listen_contents also puts
 * a hook on the game's "throw this stack away" call, which writes the count to 0 before the commit sees it. While only
 * listen/listen_v2/listen_v3 listeners exist nothing of this is read, and the other way round.
 *
 * v5 (since 1.0.0): listen_v5 delivers 200-byte KilnItemsReceivedV5 rows: the v3 row, then the fresh reward the items are:
 * its number and what made it (kiln_gather.h KILN_GATHER_*). A row carries it when the items came out of a gathered plant, a
 * felled tree or mined rock, dug ground, a broken object or a caught fish, straight into the bag or as the loose item that
 * reward put on the ground (KILN_RECEIVED_REWARD_GROUND). Reward 0 means only that Kiln knows of none: a loose item from
 * before the first listen_v5 or from an earlier session has none either. The number is the one kiln.gather's listeners saw.
 * An item a player drops and picks up again is a new loose item without a reward. The first listen_v5 puts kiln.gather's
 * hooks in; where they are off (status lacks KILN_RECEIVED_HAS_REWARDS) the rows come with reward 0. */
#ifndef KILN_ITEMS_RECEIVED_H
#define KILN_ITEMS_RECEIVED_H
#include "../kiln_api.h"
#ifdef __cplusplus
extern "C" {
#endif

#define KILN_ITEMS_RECEIVED_SERVICE "kiln.items.received"
#define KILN_ITEMS_RECEIVED_VERSION 5u /* v2 (0.2.0-dev.32.11) appends listen_v2, v3 (0.2.0-dev.32.12) listen_v3, v4
                                          (1.0.0) listen_contents, v5 (1.0.0) listen_v5; check header.size */

/* KilnItemsReceived.kind: where the items came from. Append-only stable codes; a reader treats an unknown code as UNKNOWN. */
enum {
    KILN_RECEIVED_UNKNOWN = 0u,   /* moved in, but nothing in the transaction says from where */
    KILN_RECEIVED_INVENTORY = 1u, /* taken out of another inventory (a chest, a corpse, a villager, another player, a
                                     player storage holder): source = that holder */
    KILN_RECEIVED_WORLD = 2u,     /* picked up or gathered: the game made the items and named the entity they came from (a
                                     loose item, a plant): source = that entity, usually gone after the pickup */
    KILN_RECEIVED_CREATED = 3u,   /* made new with no source: crafting output, a reward, a refund, a Kiln give */
};

/* KilnItemsReceived.flags */
enum {
    KILN_RECEIVED_PICKUP = 0x1u,  /* the game sent its own pickup notice for it (PickupEvent, the "+N" popup, item-obtained
                                     knowledge): the transaction had the pickup bit and this player as its operator */
    KILN_RECEIVED_BY_KILN = 0x2u, /* a kiln.items request committed it (owner and ticket say whose when known) */
    KILN_RECEIVED_GEAR = 0x4u,    /* a piece of gear: pide is its item entity, count 1 */
    KILN_RECEIVED_LEVEL = 0x8u,   /* level and rarity were read (gear, items.gear on this build) */
    KILN_RECEIVED_REPLACES = 0x10u, /* v2: the item was created in place of another (KILN_ITEMS_REPLACE_LINKED, checked as
                                       the header says); KilnItemsReceivedV2.replaces names it. Set in v1 rows too */
};

typedef struct KilnItemsReceived {
    KilnEntity player;  /* 0: the player who received it */
    uint32_t item;      /* 4: the item id */
    uint32_t count;     /* 8: how many (the net for that player in that transaction) */
    uint32_t kind;      /* 12: KILN_RECEIVED_* */
    uint64_t slot;      /* 16: where it arrived (KILN_SLOT_ID; plain items: the first slot of the arrival) */
    KilnEntity pide;    /* 24: gear: the item entity (the one the commit created for new gear) */
    uint32_t stamp;     /* 28: gear: its stamp (kiln_items.h "item instances"); 0 when off */
    KilnEntity source;  /* 32: see kind; 0 when none */
    uint32_t flags;     /* 36: KILN_RECEIVED_* flags */
    uint16_t level;     /* 40: LEVEL: the gear's level */
    uint8_t rarity;     /* 42: LEVEL: the gear's rarity (0 Common .. 4 Legendary); 0xFF unknown */
    uint8_t reserved0;  /* 43: 0 */
    uint32_t reserved1; /* 44: 0 */
    KilnOwner owner;    /* 48: BY_KILN: the owner of the kiln.items request (0: Kiln's own work, or not known) */
    uint64_t ticket;    /* 56: BY_KILN: its ticket (0: not known) */
    uint64_t step;      /* 64: the sim step the transaction committed in */
} KilnItemsReceived;

/* Tick thread, Pre of the step after the commits: one call per listener with every row since the last call. The rows
 * are valid during the call. Never called inside a game transaction. */
typedef void(KILN_CALL* KilnItemsReceivedFn)(const KilnItemsReceived* rows, uint32_t count, void* user);

/* v2 (0.2.0-dev.32.11): a row and the item it replaced. 96 bytes; listen_v2 takes exactly this size. */
typedef struct KilnItemsReceivedV2 {
    KilnItemsReceived row;    /* 0: the v1 row */
    KilnEntity replaces;      /* 72: REPLACES: the item entity this item replaced (the same transaction destroyed it);
                                 0 when none */
    uint32_t replaces_stamp;  /* 76: its stamp (kiln.items' item instances), as Kiln checked it before the transaction */
    uint32_t replaces_item;   /* 80: its item id */
    uint32_t reserved;        /* 84: 0 */
    uint64_t replaces_slot;   /* 88: the slot it was taken from (KILN_SLOT_ID); 0 when none */
} KilnItemsReceivedV2;

/* As KilnItemsReceivedFn, with v2 rows. */
typedef void(KILN_CALL* KilnItemsReceivedV2Fn)(const KilnItemsReceivedV2* rows, uint32_t count, void* user);

/* KilnItemsReceivedV3.source_origin (v3, 0.2.0-dev.32.12): who made the source of a WORLD row. Append-only stable codes; a
 * reader treats an unknown code as UNKNOWN. */
enum {
    KILN_RECEIVED_ORIGIN_UNKNOWN = 0u, /* not known: not made by a Kiln spawn, or not checked; every row that is not WORLD */
    KILN_RECEIVED_ORIGIN_GAME = 1u,    /* reserved: the game itself made it. Never reported yet (nothing proves it) */
    KILN_RECEIVED_ORIGIN_MOD = 2u,     /* a Kiln spawn made it (kiln_spawn.h origin(): SPAWNED at the commit) */
};

/* v3 (0.2.0-dev.32.12): a v2 row and who made its source. 184 bytes; listen_v3 takes exactly this size. */
typedef struct KilnItemsReceivedV3 {
    KilnItemsReceivedV2 v2;   /* 0: the v2 row */
    uint32_t source_origin;   /* 96: KILN_RECEIVED_ORIGIN_* (UNKNOWN for every row that is not WORLD) */
    uint32_t reserved;        /* 100: 0 */
    KilnOwner source_owner;   /* 104: MOD: the owner the spawn was made for (kiln.spawn's spawn_by, the Gate's spawn action);
                                 0 when the spawn named none (spawn, spawn_item) */
    uint64_t source_stamp;    /* 112: MOD: the source's spawn stamp (Kiln.Spawn's EntityRef serial of it); 0 otherwise */
    char source_mod[64];      /* 120: MOD: the mod id the spawn named (the managed API: the calling mod; EMF "emf:<package>"),
                                 else its owner's mod; "" when none (Kiln's own). NUL-terminated */
} KilnItemsReceivedV3;

/* As KilnItemsReceivedFn, with v3 rows. */
typedef void(KILN_CALL* KilnItemsReceivedV3Fn)(const KilnItemsReceivedV3* rows, uint32_t count, void* user);

/* KilnItemsReceivedV5.reward_flags (v5, 1.0.0) */
enum {
    KILN_RECEIVED_REWARD_GROUND = 0x1u, /* the reward lay on the ground first and was picked up */
};

/* v5 (1.0.0): a v3 row and the fresh reward it is. 200 bytes; listen_v5 takes exactly this size. */
typedef struct KilnItemsReceivedV5 {
    KilnItemsReceivedV3 v3; /* 0: the v3 row */
    uint64_t reward;        /* 184: the reward's number (KilnGatherReward.id); 0: no fresh reward Kiln knows of */
    uint32_t reward_source; /* 192: KILN_GATHER_* (kiln_gather.h): what made it; 0 with reward 0 */
    uint32_t reward_flags;  /* 196: KILN_RECEIVED_REWARD_* */
} KilnItemsReceivedV5;

/* As KilnItemsReceivedFn, with v5 rows. */
typedef void(KILN_CALL* KilnItemsReceivedV5Fn)(const KilnItemsReceivedV5* rows, uint32_t count, void* user);

/* KilnItemsContents.flags (v4, 1.0.0) */
enum {
    KILN_CONTENTS_BY_KILN = 0x1u,      /* every transaction of the step on this holder was a kiln.items request of one owner
                                          (owner says whose; 0: Kiln's own work, or not known) */
    KILN_CONTENTS_MANY_PLAYERS = 0x2u, /* more than one player changed it in this step: player is 0 */
    KILN_CONTENTS_INCOMPLETE = 0x4u,   /* the counts may be short: a transaction with more than 512 ops, more kinds of item
                                          than Kiln keeps for one step, or a thrown-away stack whose count was not read */
};

/* v4 (1.0.0): one item of one holder whose contents changed in one step. 48 bytes; listen_contents takes exactly this
 * size. The rows of a holder follow each other in the batch. */
typedef struct KilnItemsContents {
    KilnEntity container; /* 0: the holder of the inventory: the chest itself, never one of its pages */
    uint32_t item;        /* 4: the item id */
    uint32_t came;        /* 8: how many came in (net over the step) */
    uint32_t went;        /* 12: how many went out. came and went are both above 0 only for gear: other pieces of the item */
    KilnEntity player;    /* 16: the player who did it: the other side of the move, else the transaction's operator; 0 when
                             the game names none (a mod, a villager, the game itself) or MANY_PLAYERS */
    uint32_t flags;       /* 20: KILN_CONTENTS_* */
    KilnOwner owner;      /* 24: BY_KILN: the owner of the request */
    uint64_t step;        /* 32: the sim step */
    uint64_t reserved;    /* 40: 0 */
} KilnItemsContents;

/* Tick thread, Pre of the step after the commits, after the received rows: one call per listener with every row of that
 * step. The rows are valid during the call. Never called inside a game transaction. */
typedef void(KILN_CALL* KilnItemsContentsFn)(const KilnItemsContents* rows, uint32_t count, void* user);

/* KilnItemsReceivedStatus.reserved2 bits (v3, 0.2.0-dev.32.12; 0 from an older kiln.items) */
enum {
    KILN_RECEIVED_HAS_CONTENTS = 0x2u, /* v4 (1.0.0): listen_contents works on this build */
    KILN_RECEIVED_HAS_REWARDS = 0x4u,  /* v5 (1.0.0): the rows of listen_v5 name the fresh reward (items.gathering is on) */
    KILN_RECEIVED_HAS_SOURCE_ORIGIN = 0x1u, /* v3 rows can say MOD: kiln.items found a kiln.spawn with origin() and that
                                               kiln.spawn can check entities (KILN_SPAWN_CAP_ORIGIN) */
};

typedef struct KilnItemsReceivedStatus {
    uint32_t size;          /* in: sizeof(KilnItemsReceivedStatus) */
    uint8_t available;      /* 1: listen works (the feature is on and was not turned off) */
    uint8_t hooked;         /* 1: the commit hook is installed (a listener came once) */
    uint16_t reserved;      /* 0 */
    uint32_t listeners;     /* listeners now */
    uint32_t reserved2;     /* KILN_RECEIVED_HAS_*: SOURCE_ORIGIN (v3), CONTENTS (v4), REWARDS (v5); 0 from an older one */
    uint64_t commits;       /* server-world commits the hook read while someone listened */
    uint64_t rows;          /* rows queued */
    uint64_t dropped;       /* rows dropped: more than 4096 waited for delivery */
    uint64_t truncated;     /* transactions with more than 512 ops or 64 rows (the rest was not read) */
    uint64_t faults;        /* reads inside the hook that faulted (the transaction went on untouched) */
    char detail[160];       /* why it is off; NUL-terminated */
} KilnItemsReceivedStatus;

typedef struct KilnItemsReceivedApi {
    KilnServiceHeader header; /* KILN_ITEMS_RECEIVED_VERSION; append-only */
    KilnResult(KILN_CALL* listen)(KilnOwner owner, KilnItemsReceivedFn fn, void* user, uint64_t* out_handle);
    KilnResult(KILN_CALL* end)(uint64_t handle);
    KilnResult(KILN_CALL* status)(KilnItemsReceivedStatus* out);
    /* v2 (0.2.0-dev.32.11; check header.size): listen with KilnItemsReceivedV2 rows. record_size must be
     * sizeof(KilnItemsReceivedV2) (96): any other size is KILN_ERR_INVALID_ARGUMENT, never silently changed. Otherwise as
     * listen (the same 64 listeners, end, cancellation, delivery and batches); the handle is ended with end. */
    KilnResult(KILN_CALL* listen_v2)(KilnOwner owner, uint32_t record_size, KilnItemsReceivedV2Fn fn, void* user,
                                     uint64_t* out_handle);
    /* v3 (0.2.0-dev.32.12; check header.size): listen with KilnItemsReceivedV3 rows (the source's origin). record_size must
     * be sizeof(KilnItemsReceivedV3) (184): any other size is KILN_ERR_INVALID_ARGUMENT. Otherwise as listen_v2. */
    KilnResult(KILN_CALL* listen_v3)(KilnOwner owner, uint32_t record_size, KilnItemsReceivedV3Fn fn, void* user,
                                     uint64_t* out_handle);
    /* v4 (1.0.0; check header.size): listen to what comes into and goes out of everything that is not a player.
     * record_size must be sizeof(KilnItemsContents) (48): any other size is KILN_ERR_INVALID_ARGUMENT. KILN_ERR_UNAVAILABLE
     * where status lacks KILN_RECEIVED_HAS_CONTENTS. Otherwise as listen (the same 64 listeners, end, cancellation). */
    KilnResult(KILN_CALL* listen_contents)(KilnOwner owner, uint32_t record_size, KilnItemsContentsFn fn, void* user,
                                           uint64_t* out_handle);
    /* v5 (1.0.0; check header.size): listen with KilnItemsReceivedV5 rows (the fresh reward). record_size must be
     * sizeof(KilnItemsReceivedV5) (200): any other size is KILN_ERR_INVALID_ARGUMENT. Otherwise as listen_v3. */
    KilnResult(KILN_CALL* listen_v5)(KilnOwner owner, uint32_t record_size, KilnItemsReceivedV5Fn fn, void* user,
                                     uint64_t* out_handle);
} KilnItemsReceivedApi;

#ifdef __cplusplus
}
#endif

#ifdef __cplusplus
static_assert(sizeof(KilnItemsReceived) == 72, "KilnItemsReceived is 72 bytes");
static_assert(offsetof(KilnItemsReceived, slot) == 16 && offsetof(KilnItemsReceived, source) == 32 &&
                  offsetof(KilnItemsReceived, level) == 40 && offsetof(KilnItemsReceived, owner) == 48 &&
                  offsetof(KilnItemsReceived, step) == 64,
              "KilnItemsReceived layout");
static_assert(sizeof(KilnItemsReceivedStatus) == 216 && offsetof(KilnItemsReceivedStatus, commits) == 16 &&
                  offsetof(KilnItemsReceivedStatus, detail) == 56,
              "KilnItemsReceivedStatus layout");
static_assert(sizeof(KilnItemsReceivedV2) == 96 && offsetof(KilnItemsReceivedV2, replaces) == 72 &&
                  offsetof(KilnItemsReceivedV2, replaces_stamp) == 76 &&
                  offsetof(KilnItemsReceivedV2, replaces_item) == 80 && offsetof(KilnItemsReceivedV2, replaces_slot) == 88,
              "KilnItemsReceivedV2 layout");
static_assert(sizeof(KilnItemsReceivedV3) == 184 && offsetof(KilnItemsReceivedV3, source_origin) == 96 &&
                  offsetof(KilnItemsReceivedV3, source_owner) == 104 && offsetof(KilnItemsReceivedV3, source_stamp) == 112 &&
                  offsetof(KilnItemsReceivedV3, source_mod) == 120,
              "KilnItemsReceivedV3 layout");
static_assert(sizeof(void*) != 8 || (offsetof(KilnItemsReceivedApi, listen) == 8 && offsetof(KilnItemsReceivedApi, status) == 24 &&
                                     offsetof(KilnItemsReceivedApi, listen_v2) == 32 &&
                                     offsetof(KilnItemsReceivedApi, listen_v3) == 40 &&
                                     offsetof(KilnItemsReceivedApi, listen_contents) == 48 &&
                                     offsetof(KilnItemsReceivedApi, listen_v5) == 56 && sizeof(KilnItemsReceivedApi) == 64),
              "KilnItemsReceivedApi is 64 bytes on x64 (v1 ends at 32, v2 at 40, v3 at 48, v4 at 56)");
static_assert(sizeof(KilnItemsReceivedV5) == 200 && offsetof(KilnItemsReceivedV5, reward) == 184 &&
                  offsetof(KilnItemsReceivedV5, reward_source) == 192 && offsetof(KilnItemsReceivedV5, reward_flags) == 196,
              "KilnItemsReceivedV5 layout");
static_assert(sizeof(KilnItemsContents) == 48 && offsetof(KilnItemsContents, player) == 16 &&
                  offsetof(KilnItemsContents, owner) == 24 && offsetof(KilnItemsContents, step) == 32,
              "KilnItemsContents layout");
#endif

#endif /* KILN_ITEMS_RECEIVED_H */

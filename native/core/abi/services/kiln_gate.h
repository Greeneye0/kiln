/* SPDX-License-Identifier: MIT
 * kiln.gate v1 (0.2.0-dev.32 round 3): the one read and write path to game data (docs/kiln/services/gate.md).
 *
 * "Registries should be the only gate that interacts with game data" (owner, 2026-11-27). Every Kiln service that knows
 * a game area registers a binder for it with the Gate (Kiln-internal, kiln.internal.gate); mods, plugins, native mods
 * and hosted loaders read and write through this table (or Kiln.Gate, or an old API that became a front-end of it).
 *
 * Fields and refs. Every value is a field of a space, named by one text form (also the report form):
 *   definitions  items[game:material_t1_wood_logs].maxStack          (today's registries; writes become layers)
 *   instance     creatureState[e:4711.3].health, playerState[c:0110000100abcdef.2].level, worldState[world].timeOfDay
 *   frame        frame[e:4711.3].transform.position                   (per-frame state: leases, not registries)
 *   event        event[ImpactStarting].damage                         (per-cast writes from inside a dispatch)
 *   raw          raw[sym:<sigdb name>+0x18:4], raw[addr:0x7ff6...:4], raw[game:<view>/<id>/<member path>] (Advanced)
 *   assets       assets[game:texture/<guid>].source
 *   declared     <mod>:lootTables[<id>].weight
 * resolve() turns a ref into a field handle (KilnGateField.id, process-stable while its binder is loaded) and a binary
 * key (KilnGateKey); hot paths pass the handle and the key, never text. Names are Kiln names only; the raw space is the
 * one exception and is Advanced.
 *
 * Owners. Every call names its KilnOwner; owner 0 (the core) is refused for writes and holds. The Gate binds an owner to
 * a mod (the owner's core id without its kind prefix, lower case: kiln.registry's rule), a generation (0: built before
 * the Gate, relative ops keep the game-value base; 1: built for it, relative ops stack on the value beneath), a side and
 * a label. Hosted loader packages get sub-owners (bind_foreign: "emf:<mod>", "shroudforge:<pkg>", ...), always
 * generation 0; revoking the host revokes them.
 *
 * Write kinds (KilnGateWrite.kind) and holds:
 *  - ONCE (the default for live values): applied at the next Gate turn, journaled with its owner; the game carries on
 *    from it. Within one turn, per field: generation-0 writes in submission order, then generation-1 writes in load
 *    order (a mod the order does not name after every named one, by mod id), then holds in load order (pin sets, min
 *    raises, max lowers, range clamps), then one write of the result when it differs from memory. Two owners writing one
 *    field in one turn is never a refusal: both apply in that order and the report names both (sameTurn).
 *  - hold() pins or caps a field (PIN, MIN, MAX, RANGE) and the Gate re-applies it at the field's cadence until it is
 *    released. One hold per owner per (field, key): a second hold replaces it. A definitions field takes no hold
 *    (gate:use_a_layer: a registry layer already is one).
 *  - ACTION: a call into the game's own code (give, take, damage, spawn, teleport, ...), at the next turn, recorded.
 *  - RAW_WRITE / RAW_PATCH (Advanced): bytes by address or symbol, owned, journaled and reverted; patches of game code
 *    are restored when their owner is revoked.
 * Removal: when an owner is revoked (mod unload, reload, failed start) its live writes revert unless it asked to keep
 * them (removal KEEP), with compare-before-write: a value that is no longer the owner's stays and is reported
 * "drifted". A hold that goes gives the field back the value beneath the holds (a write it clamped, the game's last
 * change, the value before it), never a value no hold made. List writes are put back by their binder. A hot reload of
 * the same mod keeps its holds through the reload.
 *
 * Threads:
 *  - resolve, status, result, journal_json, report_json, hold_status, read_json of a published value: any thread;
 *  - read: any thread (the last turn's published value); on the field's world thread: live through its binder;
 *  - write, hold, release, set_removal, txn_*, request, subscribe, unsubscribe, declare_generation, bind_foreign: any
 *    thread (they queue; the Gate applies at the next turn of the field's world, on that world's thread);
 *  - write with KILN_GATE_NOW (raw data writes only): the world's thread, outside a program update;
 *  - frame_open / frame_component / frame_close: the world's thread (Pre or Post), or inside a declared program;
 *    elsewhere KILN_ERR_WRONG_THREAD;
 *  - event_write: inside the event's own dispatch only (the event's binder checks the context).
 * Notices (subscribe) are delivered on the world's thread, in Pre, after the turn that produced them.
 *
 * Results and refusals. A write or hold that is malformed is refused by its return code (KILN_ERR_INVALID_ARGUMENT:
 * NULL, a bad size, owner 0; KILN_ERR_REVOKED: a revoked owner; KILN_ERR_BUFFER_TOO_SMALL: a queue, hold or transaction
 * bound; for hold() also the refusals its member comment lists). Every other write is KILN_OK with a ticket, and the
 * ticket's result (result(), or a notice) says what happened: QUEUED, APPLIED, CLAMPED (a hold changed it; the hold's
 * owner is named), REFUSED, DROPPED (its key went away, its owner was revoked, its transaction aborted), PENDING (the
 * binder answers in a later turn), UNCERTAIN (a PENDING whose binder never answered within the results' keep time). A
 * refusal's reason starts with a stable token, never to be parsed from the rest of the text:
 *   gate:unmapped gate:unproven gate:removed gate:read_only gate:not_exact gate:range gate:no_key gate:stale_key
 *   gate:server_owned gate:client_owned gate:queue_full gate:hold_limit gate:budget gate:wrong_thread gate:revoked
 *   gate:restart_required gate:save_check:<class> gate:raw_covered:<field> gate:raw_unsafe gate:use_a_layer
 *   gate:no_hold gate:no_binder gate:txn
 * Results are kept 10 minutes, or until read twice, and at most 131,072 finished ones (the oldest go first; an open one
 * is never dropped). One refusal never takes back another owner's write.
 *
 * Text out (read_json, journal_json, report_json): copied into buf, NUL-terminated, cut at cap (at most cap - 1
 * bytes of text); *out_len (may be NULL) = the whole text's length without the NUL; KILN_ERR_BUFFER_TOO_SMALL when it
 * did not fit (call again with cap >= *out_len + 1). buf may be NULL only when cap is 0.
 * Records: size is the caller's sizeof on the way in; a size below v1's is KILN_ERR_INVALID_ARGUMENT. Strings in are
 * UTF-8 KilnStr, not NUL-terminated; Kiln copies what it keeps.
 *
 * This table is append-only from v1 on: check header.size before calling a member added later than your build.
 */
#ifndef KILN_GATE_H
#define KILN_GATE_H
#include "../kiln_api.h"
#include "kiln_content.h"
#ifdef __cplusplus
extern "C" {
#endif

#define KILN_GATE_SERVICE "kiln.gate"
#define KILN_GATE_VERSION 1u

/* KilnGateField.space */
enum {
    KILN_GATE_SPACE_DEF = 1,   /* definitions: today's registries (items, recipes, ...); writes become layers */
    KILN_GATE_SPACE_INST = 2,  /* instance registries: one creature's, character's, item's, holder's or world's values */
    KILN_GATE_SPACE_FRAME = 3, /* per-frame state (positions, velocities, poses): leases, tick-queued writes */
    KILN_GATE_SPACE_EVENT = 4, /* per-cast fields, written from inside an event's dispatch */
    KILN_GATE_SPACE_RAW = 5,   /* the Native tier: bytes by game path, symbol or address (Advanced) */
    KILN_GATE_SPACE_ASSET = 6, /* the asset registry: references to models, textures, sounds, VFX, ... */
    KILN_GATE_SPACE_DECL = 7   /* registries a mod (or Kiln) declared: "<mod>:<name>" */
};

/* KilnGateWrite.kind */
enum { KILN_GATE_ONCE = 1, KILN_GATE_ACTION = 2, KILN_GATE_RAW_WRITE = 3, KILN_GATE_RAW_PATCH = 4 };
/* KilnGateHold.kind; KilnGateField.holds has bit (1u << kind) for each kind its binder supports */
enum { KILN_GATE_PIN = 1, KILN_GATE_MIN = 2, KILN_GATE_MAX = 3, KILN_GATE_RANGE = 4 };
/* KilnGateWrite.op: relative ops of ONCE compute on the field's value at the turn (the value beneath) */
enum { KILN_GATE_OP_SET = 0, KILN_GATE_OP_ADD = 1, KILN_GATE_OP_MUL = 2 };
/* removal: what happens to a write or hold when its owner goes. DEFAULT = REVERT (in release(): the hold's own choice) */
enum { KILN_GATE_REMOVAL_DEFAULT = 0, KILN_GATE_REMOVAL_REVERT = 1, KILN_GATE_REMOVAL_KEEP = 2 };
/* hold cadence. DEFAULT: the field's. STEP: checked every step at the field's hold point. CHANGE: re-applied when the
 * binder sees the field written. INLINE: the binder enforces it inside the game's own code path. A hold may ask STEP of
 * any field; CHANGE and INLINE only of a field whose default they are. */
enum { KILN_GATE_CADENCE_DEFAULT = 0, KILN_GATE_CADENCE_STEP = 1, KILN_GATE_CADENCE_CHANGE = 2, KILN_GATE_CADENCE_INLINE = 3 };
/* KilnGateResult.outcome */
enum {
    KILN_GATE_QUEUED = 0, KILN_GATE_APPLIED = 1, KILN_GATE_CLAMPED = 2, KILN_GATE_REFUSED = 3, KILN_GATE_DROPPED = 4,
    KILN_GATE_PENDING = 5, KILN_GATE_UNCERTAIN = 6
};
/* generations (declare_generation; KilnGateOwnerInfo in the internal table) */
enum { KILN_GATE_GEN_GAME_BASE = 0, KILN_GATE_GEN_STACK = 1 };

/* KilnGateWrite.flags and KilnGateHold.flags */
enum {
    KILN_GATE_NOW = 1u << 0,     /* raw data write applied at once (the world's thread only) */
    KILN_GATE_SESSION = 1u << 1, /* not saved with the world */
    KILN_GATE_VERIFY = 1u << 2   /* read back one turn later (ECS: the tracked write's VERIFY) */
};
/* KilnGateField.flags */
enum {
    KILN_GATE_F_READ_ONLY = 1u << 0,
    KILN_GATE_F_CLIENT_OWNED = 1u << 1,      /* lives only in a client's Gate, never sent, never affects others */
    KILN_GATE_F_SAVED = 1u << 2,             /* its journal records and holds are saved with the world */
    KILN_GATE_F_GAME_REPLICATES = 1u << 3,   /* the game replicates it itself (Health -> NetworkHealth) */
    KILN_GATE_F_HOLD_STEP_LIMIT = 1u << 4,   /* the game acts on it inside one step: a hold is re-applied after the
                                                step and cannot prevent what the game did meanwhile (a min health hold
                                                does not prevent death; invulnerability does) */
    KILN_GATE_F_LIST = 1u << 5,              /* a list: read_json, list ops in KilnGateWrite.json */
    KILN_GATE_F_ACTION = 1u << 6,            /* an action (KILN_GATE_ACTION only; arguments in json) */
    KILN_GATE_F_LAYERED = 1u << 7,           /* writes become its binder's layers (definitions): no hold */
    KILN_GATE_F_RESTORE = 1u << 8            /* its binder keeps the value itself (no game memory behind it, nothing the
                                                game saves): at a world's load the Gate writes a saved ONCE record's
                                                value back (a list: its JSON), not only its journal row */
};

/* KilnGateKey.kind. a and b are the binder's (each registry's docs say what they hold); the forms below are Kiln's. */
enum {
    KILN_GATE_KEY_NONE = 0,
    KILN_GATE_KEY_ENTITY = 1,    /* a: entity id, b: its generation               e:4711.3 */
    KILN_GATE_KEY_CHARACTER = 2, /* a, b: the character id, a GUID: its first and last 8 bytes, little endian
                                    (an account-only key, no character id on this build: a = account, b = 0)
                                                                                     c:0110000100abcdef.<id, 32 hex> */
    KILN_GATE_KEY_ITEM = 3,      /* live: a: the item entity, b: its kiln.items stamp   ie:9120.7
                                    saved: a: the instance record id, b: 0             i:5f1c09aa31d2e0b4 */
    KILN_GATE_KEY_HOLDER = 4,    /* a: the holder entity (a player, a chest), b: 0  h:4711 */
    KILN_GATE_KEY_WORLD = 5,     /* a = b = 0                                       world */
    KILN_GATE_KEY_PET = 6,       /* a: pet record id                                pet:<id> */
    KILN_GATE_KEY_ID = 7,        /* a: the Gate's number for a Kiln id (resolve fills it), b: 0   game:wood */
    KILN_GATE_KEY_EVENT = 8,     /* a = b = 0 (no per-cast key)                     event[ImpactStarting] */
    KILN_GATE_KEY_RAW = 9,       /* a: address, b: byte count (resolve fills both)  raw[addr:0x...:4] */
    KILN_GATE_KEY_ASSET = 10     /* a: the Gate's number for an asset id, b: 0 */
};

typedef struct KilnGateKey { /* a binary key; text keys go through resolve() */
    uint32_t size;           /* sizeof(KilnGateKey) (24) */
    uint32_t kind;           /* KILN_GATE_KEY_* */
    uint64_t a, b;
} KilnGateKey;

typedef struct KilnGateField { /* resolve() fills it */
    uint32_t size;             /* in: sizeof(KilnGateField) of the caller (v1: 208); out: the bytes Kiln filled */
    uint32_t id;               /* the process-stable field handle (0: none) */
    uint32_t space, type;      /* KILN_GATE_SPACE_*; KILN_REGISTRY_TYPE_* (kiln_registry.h) */
    uint32_t applies, holds;   /* KILN_REGISTRY_APPLIES_*; bit (1u << KILN_GATE_PIN..) per hold kind supported */
    uint32_t cadence, flags;   /* the field's default cadence (KILN_GATE_CADENCE_*); KILN_GATE_F_* */
    uint32_t side, mapping;    /* KILN_SIDE_* that owns it; KILN_REGISTRY_MAPPED .. REMOVED on this game build */
    uint32_t world_kind;       /* KILN_WORLD_* its values live in */
    uint32_t key_kind;         /* KILN_GATE_KEY_* its keys are */
    char reason[160];          /* why it is not writable here ("" when it is); a gate: token first */
} KilnGateField;

typedef struct KilnGateWrite {
    uint32_t size;          /* sizeof(KilnGateWrite) (v1: 144) */
    uint32_t kind;          /* KILN_GATE_ONCE / ACTION / RAW_WRITE / RAW_PATCH */
    uint32_t field, op;     /* field handle (0: use ref); KILN_GATE_OP_* */
    KilnStr ref;            /* text ref when field is 0: "creatureState[e:4711.3].health" */
    KilnGateKey key;        /* the binary key when field is set */
    KilnContentValue value; /* a scalar value (kiln_content.h); raw writes of at most 8 bytes: i (little endian) */
    KilnStr json;           /* list ops, action arguments ({"give": {...}}), raw bytes as hex (more than 8 bytes) */
    uint32_t removal;       /* KILN_GATE_REMOVAL_* */
    uint32_t flags;         /* KILN_GATE_NOW / SESSION / VERIFY */
    uint64_t txn;           /* 0, or a txn_begin handle: the write waits for txn_commit */
    KilnStr source;         /* the label reports print ("bigstacks x4") */
} KilnGateWrite;

typedef struct KilnGateHold {
    uint32_t size;          /* sizeof(KilnGateHold) (v1: 160) */
    uint32_t kind;          /* KILN_GATE_PIN .. RANGE */
    uint32_t field;         /* field handle (0: use ref) */
    uint32_t removal;       /* KILN_GATE_REMOVAL_*: what happens to the field when the hold goes with its owner */
    KilnStr ref;
    KilnGateKey key;
    KilnContentValue lo, hi; /* pin: lo; min: lo; max: hi; range: both */
    uint32_t cadence;       /* KILN_GATE_CADENCE_* */
    uint32_t flags;         /* KILN_GATE_SESSION */
    KilnStr source;
} KilnGateHold;

/* KilnGateResult.flags */
enum {
    KILN_GATE_RESULT_SAME_TURN = 1u << 0, /* another owner wrote the field in the same turn (report: sameTurn) */
    KILN_GATE_RESULT_TXN = 1u << 1,       /* the result of a whole transaction (txn_commit's ticket) */
    KILN_GATE_RESULT_HOLD = 1u << 2,      /* the result of a hold (hold()'s ticket: its first application) */
    KILN_GATE_RESULT_REQUEST = 1u << 3    /* a client request answered by the server */
};

typedef struct KilnGateResult {
    uint32_t size;          /* in: sizeof(KilnGateResult) of the caller (v1: 272); out: the bytes Kiln filled */
    uint32_t outcome;       /* KILN_GATE_QUEUED .. UNCERTAIN */
    uint64_t ticket;
    uint64_t step;          /* the world step it was applied in (0 while queued) */
    uint32_t field;         /* the field handle */
    uint32_t flags;         /* KILN_GATE_RESULT_* */
    KilnContentValue before, after; /* the field before the turn and after it */
    char reason[160];       /* a stable token first ("gate:range: ..."), "" when applied as asked */
} KilnGateResult;

typedef struct KilnGateFrame { /* a read lease: valid until frame_close or the end of the callback it was opened in */
    uint32_t size;          /* sizeof(KilnGateFrame) (40) */
    uint32_t world_kind;    /* KILN_WORLD_* */
    uint64_t step;
    uint32_t reads_left;    /* the owner's frame-read budget left in this step */
    uint32_t flags;         /* 0 */
    uint64_t reserved[2];   /* Kiln's: do not change */
} KilnGateFrame;

typedef struct KilnGateStatus {
    uint32_t size;          /* in: sizeof(KilnGateStatus) of the caller (v1: 88); out: the bytes Kiln filled */
    uint32_t world_kind;    /* in: KILN_WORLD_* the status is about */
    uint64_t world;         /* Kiln's world session token (0: no world of that kind); never a game pointer */
    uint64_t step;          /* the last step a turn ran in */
    uint64_t queued;        /* entries waiting for a turn */
    uint64_t applied_last_turn;
    uint32_t holds;         /* active holds of that world */
    uint32_t journal_fields;/* journal records (field, key) of that world */
    uint32_t turn_us_last, turn_us_max;
    uint32_t holds_us_last, hold_lag_max; /* hold lag: steps the most-behind hold waited for its check */
    uint32_t side;          /* KILN_SIDE_* of this process */
    uint32_t flags;         /* 0 */
    uint64_t journal_dropped;
    uint64_t refused;       /* refusals since the world started */
} KilnGateStatus;

/* subscribe() mask: bit (1u << outcome) for each outcome to hear about; the subscriber's own tickets only, unless
 * KILN_GATE_NOTICE_ALL_OWNERS is set (tools, Conflicts) */
#define KILN_GATE_NOTICE_ALL_OWNERS (1u << 31)

/* r: valid only during the call; ref: the field's text form with its key (Kiln's copy, valid during the call). */
typedef void(KILN_CALL* KilnGateNoticeFn)(const KilnGateResult* r, KilnStr ref, void* user);

typedef struct KilnGateApi {
    KilnServiceHeader header; /* { sizeof(KilnGateApi), KILN_GATE_VERSION } */
    /* where one world's Gate stands (set out->size and out->world_kind). Any thread */
    KilnResult(KILN_CALL* status)(KilnGateStatus* out);
    /* a text ref -> its field (out, size set by the caller) and, when the ref names a key, the key (key_out may be
     * NULL). KILN_ERR_NOT_FOUND: no such registry or field (out->reason says which); a field that exists but is not
     * writable here is KILN_OK with the reason set. Any thread */
    KilnResult(KILN_CALL* resolve)(KilnStr ref, KilnGateField* out, KilnGateKey* key_out);
    /* a scalar field's value as mods see it (resolved: the Gate's writes and holds included) */
    KilnResult(KILN_CALL* read)(KilnOwner owner, uint32_t field, const KilnGateKey* key, KilnContentValue* out);
    /* any field by text ref, as JSON (lists, ids, enums by name) */
    KilnResult(KILN_CALL* read_json)(KilnOwner owner, KilnStr ref, char* buf, size_t cap, size_t* out_len);
    /* queue one write; *ticket (never 0) names it in result() and notices */
    KilnResult(KILN_CALL* write)(KilnOwner owner, const KilnGateWrite* w, uint64_t* ticket);
    /* hold a field; *out: the hold's handle (release); *ticket (may be NULL): its first application's result. A hold the
     * field cannot take is not queued: KILN_ERR_UNAVAILABLE (gate:use_a_layer, gate:no_hold, gate:read_only, gate:unmapped,
     * gate:server_owned, ...) or KILN_ERR_NOT_FOUND (no such field), the ticket's reason says why; KILN_ERR_BUFFER_TOO_SMALL:
     * gate:hold_limit */
    KilnResult(KILN_CALL* hold)(KilnOwner owner, const KilnGateHold* h, KilnHandle* out, uint64_t* ticket);
    /* end a hold (removal: KILN_GATE_REMOVAL_DEFAULT = the hold's own; REVERT; KEEP). KILN_ERR_NOT_FOUND: no such hold
     * of that owner */
    KilnResult(KILN_CALL* release)(KilnOwner owner, KilnHandle hold, uint32_t removal);
    /* change the removal choice for a field the owner wrote or holds */
    KilnResult(KILN_CALL* set_removal)(KilnOwner owner, uint32_t field, const KilnGateKey* key, uint32_t removal);
    /* a ticket's result (out->size set). KILN_ERR_NOT_FOUND: an unknown ticket, or one read twice / older than 10 min */
    KilnResult(KILN_CALL* result)(uint64_t ticket, KilnGateResult* out);
    /* several writes in one turn, all or nothing: writes with KilnGateWrite.txn = *txn wait until txn_commit, which
     * queues them as one entry (*ticket: the whole transaction's result; each write keeps its own ticket too). A
     * refusal of one refuses all. Every write of a transaction must be in one world. Bounds: 4,096 writes per transaction
     * and 64 open transactions per owner (KILN_ERR_BUFFER_TOO_SMALL). A rollback leaves no trace (journal, results) */
    KilnResult(KILN_CALL* txn_begin)(KilnOwner owner, uint64_t* txn);
    KilnResult(KILN_CALL* txn_commit)(KilnOwner owner, uint64_t txn, uint64_t* ticket);
    KilnResult(KILN_CALL* txn_abort)(KilnOwner owner, uint64_t txn);
    /* ---- per-frame reads, no copies ----
     * frame_open: a lease on one world's live state (out->size set), on that world's thread. frame_component: a const
     * pointer into the component's own memory (valid until frame_close or the end of the callback), counted against
     * the owner's frame budget (soft by default: over it, a warning once and a count; an operator setting makes it a
     * refusal, KILN_ERR_UNAVAILABLE "gate:budget"). component_hash: kiln.world's component name hash. */
    KilnResult(KILN_CALL* frame_open)(KilnOwner owner, uint32_t world_kind, KilnGateFrame* out);
    KilnResult(KILN_CALL* frame_component)(KilnGateFrame* frame, KilnEntity entity, uint32_t component_hash,
                                           const void** out, uint32_t* size);
    void(KILN_CALL* frame_close)(KilnGateFrame* frame);
    /* ---- the raw tier (Advanced) ----
     * n bytes of game memory by text ref (raw[...] form, or "sym:..."/"addr:..." alone) or, with ref empty, by address:
     * SEH-guarded, counted against the owner's frame budget, never journaled. KILN_ERR_UNAVAILABLE: unreadable, or
     * outside game memory (gate:raw_unsafe) */
    KilnResult(KILN_CALL* raw_read)(KilnOwner owner, KilnStr ref, uintptr_t address, void* out, size_t n);
    /* ---- per-cast writes from inside an event's dispatch ----
     * event_context: what the event handler received (the event's binder checks it is the dispatch running now) */
    KilnResult(KILN_CALL* event_write)(KilnOwner owner, const void* event_context, uint32_t field,
                                       const KilnContentValue* value);
    /* ---- reports ----
     * journal_json: one field's journal (base, last, writers, holds, the game's coalesced changes); for a definitions
     * ref the binder's layers. report_json: the Gate's whole report (registry.json's "instance", "raw", "events",
     * "loaders", "gate" sections are made from it). Any thread */
    KilnResult(KILN_CALL* journal_json)(KilnStr ref, char* buf, size_t cap, size_t* out_len);
    KilnResult(KILN_CALL* report_json)(char* buf, size_t cap, size_t* out_len);
    /* results as notices (mask: bit (1u << outcome); KILN_GATE_NOTICE_ALL_OWNERS), on the world's thread in Pre.
     * unsubscribe never waits: fn and user stay valid until it returned and a call running on another thread finished.
     * The owner's revoke (an unload) does wait for that call, so the callback must return and must not wait for the
     * thread that unloads */
    KilnResult(KILN_CALL* subscribe)(KilnOwner owner, uint32_t mask, KilnGateNoticeFn fn, void* user, KilnHandle* out);
    KilnResult(KILN_CALL* unsubscribe)(KilnHandle h);
    /* ---- multiplayer ----
     * a client's write request for a server-owned field (write() on a client does this itself): sent to the server,
     * applied there only when a server-side mod accepts it; the ticket's result comes back from the server */
    KilnResult(KILN_CALL* request)(KilnOwner owner, const KilnGateWrite* w, uint64_t* ticket);
    /* ---- owners ----
     * declare_generation: plugins and native mods say which generation they are (KILN_GATE_GEN_*); others are told by
     * their manifest. bind_foreign: a hosting plugin's sub-owner for one package of a loader it hosts ("emf",
     * "shroudforge", "eml", "set", "shroudtopia", "greeneye", "enshwick", "flame", "dllmod", "ember", or another
     * [a-z][a-z0-9_-]* name), reported as "<loader>:<package>", generation 0; the same three give the same owner;
     * revoking the host revokes it */
    KilnResult(KILN_CALL* declare_generation)(KilnOwner owner, uint32_t generation);
    KilnResult(KILN_CALL* bind_foreign)(KilnOwner host, KilnStr loader, KilnStr package, KilnOwner* out);
    /* since 1.0: KILN_OK while the Gate holds this hold of the owner's (from hold() on, also while its key is away);
     * KILN_ERR_NOT_FOUND once it is over: released, replaced by a newer hold of the field, its thing gone, the world
     * stopped; KILN_ERR_REVOKED when the owner is gone. Any thread, cheap enough to ask each step */
    KilnResult(KILN_CALL* hold_status)(KilnOwner owner, KilnHandle hold);
} KilnGateApi;

#ifdef __cplusplus
}
#define KILN_GATE_ASSERT static_assert
#else
#define KILN_GATE_ASSERT _Static_assert
#endif
KILN_GATE_ASSERT(sizeof(KilnGateKey) == 24 && offsetof(KilnGateKey, kind) == 4 && offsetof(KilnGateKey, a) == 8 &&
    offsetof(KilnGateKey, b) == 16, "KilnGateKey v1");
KILN_GATE_ASSERT(sizeof(KilnGateField) == 208 && offsetof(KilnGateField, id) == 4 && offsetof(KilnGateField, space) == 8 &&
    offsetof(KilnGateField, type) == 12 && offsetof(KilnGateField, applies) == 16 && offsetof(KilnGateField, holds) == 20 &&
    offsetof(KilnGateField, cadence) == 24 && offsetof(KilnGateField, flags) == 28 && offsetof(KilnGateField, side) == 32 &&
    offsetof(KilnGateField, mapping) == 36 && offsetof(KilnGateField, world_kind) == 40 &&
    offsetof(KilnGateField, key_kind) == 44 && offsetof(KilnGateField, reason) == 48, "KilnGateField v1");
KILN_GATE_ASSERT(sizeof(KilnGateWrite) == 144 && offsetof(KilnGateWrite, kind) == 4 && offsetof(KilnGateWrite, field) == 8 &&
    offsetof(KilnGateWrite, op) == 12 && offsetof(KilnGateWrite, ref) == 16 && offsetof(KilnGateWrite, key) == 32 &&
    offsetof(KilnGateWrite, value) == 56 && offsetof(KilnGateWrite, json) == 96 && offsetof(KilnGateWrite, removal) == 112 &&
    offsetof(KilnGateWrite, flags) == 116 && offsetof(KilnGateWrite, txn) == 120 && offsetof(KilnGateWrite, source) == 128,
    "KilnGateWrite v1");
KILN_GATE_ASSERT(sizeof(KilnGateHold) == 160 && offsetof(KilnGateHold, kind) == 4 && offsetof(KilnGateHold, field) == 8 &&
    offsetof(KilnGateHold, removal) == 12 && offsetof(KilnGateHold, ref) == 16 && offsetof(KilnGateHold, key) == 32 &&
    offsetof(KilnGateHold, lo) == 56 && offsetof(KilnGateHold, hi) == 96 && offsetof(KilnGateHold, cadence) == 136 &&
    offsetof(KilnGateHold, flags) == 140 && offsetof(KilnGateHold, source) == 144, "KilnGateHold v1");
KILN_GATE_ASSERT(sizeof(KilnGateResult) == 272 && offsetof(KilnGateResult, outcome) == 4 &&
    offsetof(KilnGateResult, ticket) == 8 && offsetof(KilnGateResult, step) == 16 && offsetof(KilnGateResult, field) == 24 &&
    offsetof(KilnGateResult, flags) == 28 && offsetof(KilnGateResult, before) == 32 && offsetof(KilnGateResult, after) == 72 &&
    offsetof(KilnGateResult, reason) == 112, "KilnGateResult v1");
KILN_GATE_ASSERT(sizeof(KilnGateFrame) == 40 && offsetof(KilnGateFrame, world_kind) == 4 && offsetof(KilnGateFrame, step) == 8 &&
    offsetof(KilnGateFrame, reads_left) == 16 && offsetof(KilnGateFrame, flags) == 20 &&
    offsetof(KilnGateFrame, reserved) == 24, "KilnGateFrame v1");
KILN_GATE_ASSERT(sizeof(KilnGateStatus) == 88 && offsetof(KilnGateStatus, world_kind) == 4 &&
    offsetof(KilnGateStatus, world) == 8 && offsetof(KilnGateStatus, step) == 16 && offsetof(KilnGateStatus, queued) == 24 &&
    offsetof(KilnGateStatus, applied_last_turn) == 32 && offsetof(KilnGateStatus, holds) == 40 &&
    offsetof(KilnGateStatus, journal_fields) == 44 && offsetof(KilnGateStatus, turn_us_last) == 48 &&
    offsetof(KilnGateStatus, turn_us_max) == 52 && offsetof(KilnGateStatus, holds_us_last) == 56 &&
    offsetof(KilnGateStatus, hold_lag_max) == 60 && offsetof(KilnGateStatus, side) == 64 &&
    offsetof(KilnGateStatus, flags) == 68 && offsetof(KilnGateStatus, journal_dropped) == 72 &&
    offsetof(KilnGateStatus, refused) == 80, "KilnGateStatus v1");
KILN_GATE_ASSERT(sizeof(KilnGateApi) == 208 && offsetof(KilnGateApi, status) == 8 && offsetof(KilnGateApi, resolve) == 16 &&
    offsetof(KilnGateApi, read) == 24 && offsetof(KilnGateApi, read_json) == 32 && offsetof(KilnGateApi, write) == 40 &&
    offsetof(KilnGateApi, hold) == 48 && offsetof(KilnGateApi, release) == 56 && offsetof(KilnGateApi, set_removal) == 64 &&
    offsetof(KilnGateApi, result) == 72 && offsetof(KilnGateApi, txn_begin) == 80 && offsetof(KilnGateApi, txn_commit) == 88 &&
    offsetof(KilnGateApi, txn_abort) == 96 && offsetof(KilnGateApi, frame_open) == 104 &&
    offsetof(KilnGateApi, frame_component) == 112 && offsetof(KilnGateApi, frame_close) == 120 &&
    offsetof(KilnGateApi, raw_read) == 128 && offsetof(KilnGateApi, event_write) == 136 &&
    offsetof(KilnGateApi, journal_json) == 144 && offsetof(KilnGateApi, report_json) == 152 &&
    offsetof(KilnGateApi, subscribe) == 160 && offsetof(KilnGateApi, unsubscribe) == 168 &&
    offsetof(KilnGateApi, request) == 176 && offsetof(KilnGateApi, declare_generation) == 184 &&
    offsetof(KilnGateApi, bind_foreign) == 192 && offsetof(KilnGateApi, hold_status) == 200, "KilnGateApi v1");
#undef KILN_GATE_ASSERT
#endif

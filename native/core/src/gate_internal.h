/* SPDX-License-Identifier: MIT
 * Kiln-internal (NOT core/abi, NOT kiln-abi, NOT the SDK): checked with the build stamp, never an ABI promise.
 *
 * kiln.internal.gate v1 (0.2.0-dev.32 round 3): the binder side of kiln.gate (abi/services/kiln_gate.h). Only binder code
 * dereferences game memory: every Kiln service that knows a game area registers a binder kind for it here, and the Gate
 * calls it at its turn (docs/kiln/services/gate.md "Binders").
 *  - Resolved only through the KilnApi of kiln/services DLLs of this build (the core's kiln.internal. name rule, api.cpp);
 *    plugins, managed mods and foreign DLLs never see it. In-core services use it through gate_table_internal() (gate_host.h).
 *  - Exact: a consumer takes the table only with header.version == KILN_GATE_INTERNAL_VERSION, header.size covering every
 *    member it calls, kind_desc_size == sizeof(KilnGateKindDesc) and bind_write_size == sizeof(KilnGateBindWrite) (one
 *    tree builds both sides); a mismatch is refused loudly and the consumer reports its rows unavailable.
 *
 * A binder kind (register_kind):
 *  - one registry of one space (creatureState, items, frame, raw, ...), its fields (KilnGateFieldDesc, kind-local
 *    indexes 0..field_count-1; the Gate gives them consecutive field handles from *out_first_field), the world its
 *    values live in, the side that owns them, its hold point and callbacks;
 *  - callbacks run on the kind's world thread, at the Gate turn (in Pre) or at the kind's hold point, never under a Gate
 *    lock but the turn's own; KILN_GATE_KIND_READ_ANY_THREAD lets read run on any thread (values a binder keeps itself).
 *    resolve_key and format_key run on any thread, format_key also inside report_json under the Gate's turn lock: pure
 *    parsing and formatting of a and b (or a table the binder owns), no game memory, no lock that waits for a turn;
 *  - a binder never calls back into kiln.gate's write/hold while it holds its own lock; a write it performed itself (an
 *    old path, an action's effect, a hosted loader's diff) is told with note(), a write another writer made to a field
 *    the Gate holds or journals with foreign();
 *  - write() answers in *out (outcome APPLIED, CLAMPED with the value the game kept in after when it kept another one (its
 *    bounds: the Gate reports that value and compares with it), REFUSED with a gate: token, or PENDING when the value is
 *    written later: an ECS tracked write; then complete(out->ticket, result) when it is known, at the latest a few steps later).
 *    out arrives with size, ticket, step, field and before set; the binder sets outcome, after and reason.
 *
 * Lock order (normative): the Gate's queue lock is a leaf; the turn holds no Gate lock across binder calls; binder locks
 * (kiln.content's store mutex) come after. Every callback is called under the core's fault guard: a binder that faults
 * has its kind marked failed (gate:no_binder) and kiln.log says so.
 */
#pragma once
#include <cstddef>
#include <cstdint>

#include "kiln_api.h"
#include "services/kiln_gate.h"

#define KILN_GATE_INTERNAL_SERVICE "kiln.internal.gate"
#define KILN_GATE_INTERNAL_VERSION 1u

extern "C" {

/* KilnGateKindDesc.hold_point: where the Gate re-applies the kind's step-cadence holds */
enum {
    KILN_GATE_POINT_PRE = 0,            /* the Gate turn (Pre): plain memory */
    KILN_GATE_POINT_AFTER_PROGRAMS = 1, /* the binder's own program after the game's programs of the step: it calls
                                           run_holds(kind, step) from there (ECS components) */
    KILN_GATE_POINT_CHANGE = 2,         /* only when the binder reports a write (foreign) */
    KILN_GATE_POINT_INLINE = 3          /* the binder enforces holds in the game's own code (ARM / DISARM) */
};

/* KilnGateBindWrite.bind: why the Gate calls write() */
enum {
    KILN_GATE_BIND_ONCE = 1,   /* the turn's composed result of ONCE writes and holds: write value (absolute) */
    KILN_GATE_BIND_HOLD = 2,   /* a hold re-applied (step / change cadence), or the turn's result when only holds changed
                                  it (a hold armed, released or restored): write value (absolute) */
    KILN_GATE_BIND_REVERT = 3, /* a removal: put back value (compare-before-write was done by the Gate just before). A
                                  scalar field's removal names the removed mod in `source` (its Gate mod id: "<manifest
                                  id>", "emf:<package>", "set:<folder>"; G5b), for what the binder keeps per mod (kiln.settings'
                                  widened bounds). A transaction rollback carries BIND_F_TXN.
                                  A KILN_GATE_F_LIST field (D11): put back what owner's list ops changed (value and
                                  json empty; the binder keeps each owner's list ops as its own layers); REFUSED with a
                                  gate: reason when it cannot (reported "kept: <reason>").
                                  `ticket` is the removal's own (0: none, as in a rollback or for a saved list): a binder
                                  that puts the value or the list back later answers PENDING and then complete()s that
                                  ticket once, whatever happens (the report's row reads "pending" until then). It
                                  completes the ticket after its write call has returned, or from another thread, never
                                  inside the call */
    KILN_GATE_BIND_ARM = 4,    /* inline cadence: enforce [value, hi] (the composed holds of the cell) from now on */
    KILN_GATE_BIND_DISARM = 5, /* inline cadence: the cell has no inline hold any more */
    KILN_GATE_BIND_LAYER = 6,  /* a LAYERED kind (definitions): one owner's write as its layer, op and value as asked */
    KILN_GATE_BIND_EVENT = 7,  /* an event write: event_context is the dispatch's context the handler passed. The binder
                                  may answer the running dispatch's serial in out->ticket (0: none): two owners' writes of
                                  one context count as an override only inside one dispatch (a reused buffer's next
                                  dispatch is another cast) */
    KILN_GATE_BIND_RAW = 8,    /* the raw kind: json holds the bytes as hex, value.i the first 8 (little endian) */
    KILN_GATE_BIND_ACTION = 9  /* action(): json holds the arguments */
};

/* KilnGateBindWrite.flags: KilnGateWrite.flags as the write asked, and the Gate's own bits */
enum {
    KILN_GATE_BIND_F_ACCEPTED = 1u << 19, /* an action from a client, accepted by a server mod */
    KILN_GATE_BIND_F_CLEAR_LAYER = 1u << 18, /* BIND_REVERT on a KILN_GATE_FIELD_LIVE_REVERT field when no open Gate
                                                ONCE row remains: clear the binder's Gate override layer and return the
                                                live value beneath it in out->after */
    KILN_GATE_BIND_F_TXN = 1u << 17, /* transactional ONCE: out->before may return a private rollback value. On
                                        REVERT, restore that value without removing any owner or hold. */
    KILN_GATE_BIND_F_SAVED = 1u << 16 /* the value is a saved record's (the gate/ bundles, G1b), written at a world's load:
                                         BIND_ONCE of a KILN_GATE_F_RESTORE field puts back a loaded mod's value; BIND_REVERT
                                         of a KILN_GATE_F_LIST field puts back an uninstalled mod's list (the value before
                                         its first op: the binder kept no layer of it over the restart). A list's json is
                                         then the whole list, as read_json gives it, not list ops */
};

/* Internal-only KilnGateResult.flags bit returned by a KILN_GATE_FIELD_LIVE_REVERT binder's write() when a
 * BIND_ONCE or BIND_REVERT write cleared the binder's Gate override layer. Consumed by Gate core and never copied
 * to public ticket results. */
#define KILN_GATE_RESULT_INTERNAL_CLEARED (1u << 30)

/* KilnGateKindDesc.key_alive answers */
enum { KILN_GATE_KEY_GONE = 0, KILN_GATE_KEY_ALIVE = 1, KILN_GATE_KEY_AWAY = 2 };

/* KilnGateKindDesc.flags */
enum {
    KILN_GATE_KIND_LAYERED = 1u << 0,         /* the binder keeps its own owner layers (kiln.content): the Gate forwards
                                                 each write as BIND_LAYER with its op, never composes, never journals
                                                 (journal_json asks the binder), refuses holds (gate:use_a_layer) */
    KILN_GATE_KIND_READ_ANY_THREAD = 1u << 1, /* read() may run on any thread */
    KILN_GATE_KIND_NO_SAVE = 1u << 2          /* nothing of this kind is saved with the world */
};

/* KilnGateFieldDesc.flags, in addition to public KILN_GATE_F_* flags. Opt in only for a scalar whose write and
 * rollback finish synchronously in this turn. A refusal must leave the field untouched. */
#define KILN_GATE_FIELD_TRANSACTIONAL (1u << 30)
/* This scalar has a client-world read through the kind's read_replica callback. */
#define KILN_GATE_FIELD_READ_REPLICA (1u << 29)
/* World-saved field whose persistent holds save with the world while one-off ONCE writes and noted writes stay session-only. */
#define KILN_GATE_FIELD_SAVE_HOLDS_ONLY (1u << 26)
/* Binder keeps a Gate override layer over live underlying state: reverting the last open Gate row clears that layer
 * (KILN_GATE_BIND_F_CLEAR_LAYER) and uncovers the live value beneath instead of writing a stale snapshot back. */
#define KILN_GATE_FIELD_LIVE_REVERT (1u << 25)

/* KilnGateFieldDesc.save */
enum { KILN_GATE_SAVE_WORLD = 0, KILN_GATE_SAVE_SESSION = 1 };

/* KilnGateOwnerInfo.kind */
enum {
    KILN_GATE_OWNER_OTHER = 0,   /* an owner no rule names (counts as generation 0) */
    KILN_GATE_OWNER_MOD = 1,     /* a Kiln mod (Kiln.Host's "mod:<id>") */
    KILN_GATE_OWNER_NATIVE = 2,  /* a native mod ("native:<id>") */
    KILN_GATE_OWNER_PLUGIN = 3,  /* a plugin ("plugin:<name>", "early:<name>") */
    KILN_GATE_OWNER_HOSTED = 4,  /* a hosted loader's package ("<loader>:<package>"): always generation 0 */
    KILN_GATE_OWNER_SERVICE = 5  /* Kiln acting for itself ("service:kiln-<name>", in-core "kiln.<name>"): generation 1 */
};

/* mod_reload() phase */
enum { KILN_GATE_RELOAD_BEGIN = 1, KILN_GATE_RELOAD_END = 2 };

/* KilnGateRawBackend.classify */
enum {
    KILN_GATE_RAW_UNKNOWN = 0,
    KILN_GATE_RAW_GAME_CODE = 1,   /* the game's .text: patch only */
    KILN_GATE_RAW_GAME_DATA = 2,   /* the game's heap, resource memory, ECS chunks, writable image data: write / hold */
    KILN_GATE_RAW_KILN_IMAGE = 3,  /* Kiln's own modules */
    KILN_GATE_RAW_OTHER_IMAGE = 4, /* another module's image */
    KILN_GATE_RAW_UNMAPPED = 5,    /* not mapped, guard or no-access pages */
    KILN_GATE_RAW_GAME_RDATA = 6   /* the game's read-only data: patch only (like code) */
};

typedef struct KilnGateFieldDesc {
    KilnStr name;           /* "attributes.stamina" (Kiln's field name) */
    uint32_t type;          /* KILN_REGISTRY_TYPE_* */
    uint32_t applies;       /* KILN_REGISTRY_APPLIES_* (instance fields: NOW) */
    uint32_t holds;         /* bit (1u << KILN_GATE_PIN..) per hold kind the binder supports */
    uint32_t cadence;       /* the default hold cadence: KILN_GATE_CADENCE_STEP / CHANGE / INLINE */
    uint32_t flags;         /* KILN_GATE_F_* (CLIENT_OWNED is the kind's side; set it anyway for client kinds) */
    uint32_t save;          /* KILN_GATE_SAVE_* */
    uint32_t mapping;       /* KILN_REGISTRY_MAPPED .. REMOVED on this build (set_mapping changes it later) */
    uint32_t lock_id;       /* the field's ids.lock id (0: none yet) */
    double min, max;        /* the schema range for scalar writes and holds (min > max: none) */
    KilnStr reason;         /* why it is not mapped ("" when it is) */
    KilnStr enum_values;    /* comma-separated schema names for KILN_REGISTRY_TYPE_ENUM ("" / null: none) */
} KilnGateFieldDesc;

typedef struct KilnGateBindWrite {
    uint32_t size;          /* sizeof(KilnGateBindWrite) (176) */
    uint32_t bind;          /* KILN_GATE_BIND_* */
    uint32_t field;         /* kind-local field index */
    uint32_t op;            /* KILN_GATE_OP_*: LAYER / EVENT as asked; every other bind gets an absolute value (SET) */
    KilnContentValue value; /* the value to write; ARM: the lower bound */
    KilnContentValue hi;    /* ARM: the upper bound (pin: = value) */
    uint32_t hold_kind;     /* ARM: KILN_GATE_PIN when lo == hi, else RANGE (MIN/MAX bounds are +-inf as doubles) */
    uint32_t removal;       /* LAYER: KILN_GATE_REMOVAL_* */
    KilnOwner owner;        /* the owner the write is for (the composed cell's: the last writer) */
    uint32_t generation;    /* KILN_GATE_GEN_* of that owner */
    uint32_t flags;         /* KilnGateWrite.flags */
    uint64_t ticket;        /* the ticket the result goes to (0: a hold's or a removal's own) */
    uint64_t step;          /* the world step */
    KilnStr json;           /* list ops, action arguments, raw bytes (hex) */
    KilnStr source;         /* the report label */
    const void* event_context;
} KilnGateBindWrite;

/* Private scalar admission and owned side-effect lifecycle (never public field flags). */
#define KILN_GATE_FIELD_SET_ONLY      (1u << 28)
#define KILN_GATE_FIELD_OWNED_EFFECTS (1u << 27)

enum {
    KILN_GATE_EFFECT_APPLY = 1,
    KILN_GATE_EFFECT_END_HOLD = 2,
    KILN_GATE_EFFECT_END_ONCE = 3,
    KILN_GATE_EFFECT_KEY_GONE = 4,
    KILN_GATE_EFFECT_WORLD_END = 5,
    KILN_GATE_EFFECT_REPLACE_HOLD = 6
};
enum {
    KILN_GATE_EFFECT_F_WRITE_SCALAR = 1u << 0,
    KILN_GATE_EFFECT_F_NO_MEMORY = 1u << 1
};
typedef struct KilnGateEffectHold {
    KilnHandle handle;
    KilnOwner owner;
    uint32_t generation;
    uint32_t removal;
    KilnContentValue lo, hi;
    KilnStr mod, source;
} KilnGateEffectHold;
typedef struct KilnGateBindEffect {
    uint32_t size, event, flags, hold_count;
    uint64_t session;
    KilnHandle claim;
    KilnStr mod;
    KilnContentValue expected;
    const KilnGateEffectHold* holds;
} KilnGateBindEffect;
typedef KilnResult(KILN_CALL* KilnGateOwnedEffectFn)(
    void* user, const KilnGateKey* key, const KilnGateBindWrite* write,
    const KilnGateBindEffect* effect, KilnGateResult* out);

typedef struct KilnGateKindDesc {
    uint32_t size;          /* sizeof(KilnGateKindDesc) (160) */
    uint32_t space;         /* KILN_GATE_SPACE_* */
    KilnStr registry;       /* "creatureState", "items", "frame", "raw", "<mod>:lootTables" */
    const KilnGateFieldDesc* fields; /* copied by register_kind */
    uint32_t field_count;
    uint32_t key_kind;      /* KILN_GATE_KEY_* */
    uint32_t world_kind;    /* KILN_WORLD_* its values live in (the turn and thread that serve it) */
    uint32_t side;          /* KILN_SIDE_* that owns the values (client kinds: KILN_SIDE_CLIENT) */
    uint32_t hold_point;    /* KILN_GATE_POINT_* */
    uint32_t flags;         /* KILN_GATE_KIND_* */
    void* user;
    /* text inside the ref's brackets ("e:4711.3", "game:wood") -> key. KILN_ERR_NOT_FOUND: no such thing (gate:no_key) */
    KilnResult(KILN_CALL* resolve_key)(void* user, KilnStr text, KilnGateKey* out);
    /* key -> its text form (reports, notices); optional (NULL: "<kind>:<a>.<b>"). Any thread, maybe under the Gate's turn
     * lock (report_json): format a and b only */
    KilnResult(KILN_CALL* format_key)(void* user, const KilnGateKey* key, char* buf, size_t cap, size_t* out_len);
    /* KILN_GATE_KEY_ALIVE (1): the key names a live thing; KILN_GATE_KEY_GONE (0): it is gone or names another one now
     * (gate:stale_key); KILN_GATE_KEY_AWAY (2): it names a thing that is not here now and comes back under this key (a
     * character not in game): its holds stay armed, unchecked, and apply when it is back; its records are saved as live;
     * writes and reads now are refused, a removal at load waits for it. Optional (none: always alive) */
    int32_t(KILN_CALL* key_alive)(void* user, const KilnGateKey* key);
    KilnResult(KILN_CALL* read)(void* user, const KilnGateKey* key, uint32_t field, KilnContentValue* out);
    /* lists (and anything read_json asks of the kind); optional. A KILN_GATE_F_LIST field's value is a JSON array: the
     * Gate reads it before an owner's first list op and after each (the gate/ bundles save both) */
    KilnResult(KILN_CALL* read_json)(void* user, const KilnGateKey* key, uint32_t field, char* buf, size_t cap,
                                     size_t* out_len);
    KilnResult(KILN_CALL* write)(void* user, const KilnGateKey* key, const KilnGateBindWrite* w, KilnGateResult* out);
    /* actions (KILN_GATE_F_ACTION fields); optional */
    KilnResult(KILN_CALL* action)(void* user, const KilnGateKey* key, const KilnGateBindWrite* w, KilnGateResult* out);
    /* the save's identity of a live key and back (kiln.saves' matchers; gate/ bundles, G1b); optional */
    KilnResult(KILN_CALL* persist_key)(void* user, const KilnGateKey* key, char* buf, size_t cap, size_t* out_len);
    KilnResult(KILN_CALL* match_key)(void* user, KilnStr persisted, KilnGateKey* out);
    /* LAYERED kinds: the binder's own journal of a field (store slot, layers, writers); optional */
    KilnResult(KILN_CALL* journal_json)(void* user, const KilnGateKey* key, uint32_t field, char* buf, size_t cap,
                                        size_t* out_len);
    /* Optional for server-owned fields with KILN_GATE_FIELD_READ_REPLICA. Runs on a joined client's world thread.
     * Validates the key against the same client entity it reads. Writes and server reads use the owning world. */
    KilnResult(KILN_CALL* read_replica)(void* user, const KilnGateKey* key, uint32_t field, KilnContentValue* out);
    /* OWNED_EFFECTS fields only: called instead of write, even on scalar equality. Arguments are borrowed;
     * queued work must copy them. NO_MEMORY only invalidates metadata, including pending work. */
    KilnGateOwnedEffectFn owned_effect;
} KilnGateKindDesc;

typedef struct KilnGateOwnerInfo {
    uint32_t size;          /* in: sizeof(KilnGateOwnerInfo) (312) */
    uint32_t generation;    /* KILN_GATE_GEN_* as the Gate composes it now */
    uint32_t kind;          /* KILN_GATE_OWNER_* */
    uint32_t side;          /* KILN_SIDE_* of the process (owners are per process) */
    KilnOwner host;         /* a hosted package's host owner, else 0 */
    char mod[128];          /* the mod id the owner is bound to ("" when none), NUL-terminated */
    char label[160];        /* what reports print ("bigstacks", "emf:big_stacks", "kiln.items") */
} KilnGateOwnerInfo;

/* The Native tier's back-end (G5a registers it over kiln.hooks): the Gate's raw space calls it on the world thread at the
 * turn, or on the caller's thread for raw_read and NOW writes. Every member is SEH-guarded by the back-end. */
typedef struct KilnGateRawBackend {
    uint32_t size;          /* sizeof(KilnGateRawBackend) (72) */
    uint32_t reserved;
    void* user;
    /* the address range's class (KILN_GATE_RAW_*) now: memory outside the images is asked of the system at every call */
    uint32_t(KILN_CALL* classify)(void* user, uintptr_t address, size_t n);
    /* a game path ("game:<view>/<id>/<member path>") or symbol ("sym:<name>+0x18:4") -> address and byte count now */
    KilnResult(KILN_CALL* resolve)(void* user, KilnStr ref, uintptr_t* address, size_t* n);
    KilnResult(KILN_CALL* read)(void* user, uintptr_t address, void* out, size_t n);
    KilnResult(KILN_CALL* write)(void* user, uintptr_t address, const void* bytes, size_t n);
    /* code patches, held by the back-end and restored on unpatch or the owner's revoke (today's kiln.hooks patch) */
    KilnResult(KILN_CALL* patch)(void* user, KilnOwner owner, uintptr_t address, const void* bytes, size_t n,
                                 KilnHandle* out);
    KilnResult(KILN_CALL* unpatch)(void* user, KilnHandle h);
    /* the Kiln field handle whose memory covers [address, address + n) (0: none); name: its text form */
    uint32_t(KILN_CALL* covered)(void* user, uintptr_t address, size_t n, char* name, size_t cap);
} KilnGateRawBackend;

/* The per-frame back-end (G10 registers it over kiln.world): a const pointer into a live component's memory. */
typedef struct KilnGateFrameBackend {
    uint32_t size;          /* sizeof(KilnGateFrameBackend) (24) */
    uint32_t reserved;
    void* user;
    KilnResult(KILN_CALL* component)(void* user, uint32_t world_kind, KilnEntity entity, uint32_t component_hash,
                                     const void** out, uint32_t* size);
} KilnGateFrameBackend;

/* An alias field's key mapping (register_alias, lane G8, appended to v1): the alias kind's key (a character) -> the
 * target's key as its text ("e:4711": the character's entity while it is in game), which the Gate reads with the target
 * kind's own resolve_key, so the target's key rules (an entity's generation) stay its binder's. KILN_OK: buf/out_len hold
 * the text; KILN_ERR_NOT_FOUND: the key names nothing of the target now (a character not in game: gate:no_key). Any
 * thread (it runs at the write's enqueue, a read, a resolve); no Gate call, no lock that waits for a turn. */
typedef KilnResult(KILN_CALL* KilnGateAliasKeyFn)(void* user, const KilnGateKey* key, char* buf, size_t cap, size_t* out_len);

typedef struct KilnGateInternalApi {
    KilnServiceHeader header; /* { sizeof(KilnGateInternalApi), KILN_GATE_INTERNAL_VERSION } */
    uint32_t kind_desc_size;  /* sizeof(KilnGateKindDesc) of this build */
    uint32_t bind_write_size; /* sizeof(KilnGateBindWrite) of this build */
    /* a binder kind (service: the registering Kiln service's owner; its revoke unregisters the kind). One kind per
     * registry name. *out_kind: the kind's id; *out_first_field: the handle of field 0 (field i is first + i).
     * Binder callbacks must return: unregister_kind and the service's revoke wait for running ones. Do not call
     * unregister_kind while you hold a lock a binder callback takes. */
    KilnResult(KILN_CALL* register_kind)(KilnOwner service, const KilnGateKindDesc* desc, uint32_t* out_kind,
                                         uint32_t* out_first_field);
    KilnResult(KILN_CALL* unregister_kind)(KilnOwner service, uint32_t kind);
    /* a write the binder performed itself (an old API's write for a generation-0 caller, an action's effect, a hosted
     * loader's diff): journaled as `kind` (KILN_GATE_ONCE / ACTION / RAW_WRITE) of `owner`, revertible as a ONCE.
     * Any thread (queued for the turn's journal) */
    KilnResult(KILN_CALL* note)(KilnOwner owner, uint32_t field, const KilnGateKey* key, const KilnContentValue* before,
                                const KilnContentValue* after, uint32_t kind, KilnStr source);
    /* another writer (the game, a foreign loader) changed a field: coalesced into its journal record (only when one
     * exists: nothing is recorded for untouched values); a CHANGE-cadence hold of it is re-applied at the next turn.
     * who: "game" or a writer's label. Any thread */
    KilnResult(KILN_CALL* foreign)(uint32_t field, const KilnGateKey* key, const KilnContentValue* now, KilnStr who);
    /* what the Gate knows of an owner (out->size set) */
    KilnResult(KILN_CALL* owner_info)(KilnOwner owner, KilnGateOwnerInfo* out);
    /* a PENDING write's answer (a tracked write's Kept / GameWriters): result->outcome, after, reason */
    KilnResult(KILN_CALL* complete)(uint64_t ticket, const KilnGateResult* result);
    /* AFTER_PROGRAMS kinds: re-apply the kind's step holds now (from the binder's own program, on the world thread) */
    KilnResult(KILN_CALL* run_holds)(uint32_t kind, uint64_t step);
    /* the runtime load order with each mod's generation and load state, from Kiln.Host's order rows (kiln.content's
     * registry host passes them on): [{"mod": "<id>", "gate": 0|1, "state": "loaded"|"failed"}, ...] in load order. A
     * later call replaces the order */
    KilnResult(KILN_CALL* set_mod_order)(KilnStr json);
    /* a field's mapping on this build changed (a proof ran): writes are refused unless MAPPED */
    KilnResult(KILN_CALL* set_mapping)(uint32_t field, uint32_t mapping, KilnStr reason);
    /* the Native tier's and the per-frame back-ends (one each; a later registration replaces the earlier one) */
    KilnResult(KILN_CALL* register_raw)(KilnOwner service, const KilnGateRawBackend* backend);
    KilnResult(KILN_CALL* register_frame)(KilnOwner service, const KilnGateFrameBackend* backend);
    /* a mod's hot reload: between BEGIN and END its revoked owner's holds stay armed and its ONCE and list rows stay; at
     * END the holds the new owner did not take again are released (with their removal choice) one turn later. Without
     * these calls the Gate cannot tell a reload from an unload: one turn after the revoke, a mod with a live new owner
     * keeps its rows (holds not taken again go one turn after that owner appeared), a mod without one has them removed
     * (reverted or kept). A reload slower than one turn needs BEGIN/END (Kiln.Host's reload, G2) */
    KilnResult(KILN_CALL* mod_reload)(KilnStr mod, uint32_t phase);
    /* appended (lane G8, 0.2.0-dev.32 round 3; check header.size): field `field` of the caller's own kind is an alias of
     * `target` ("creatureState.attributes.stamina", a field of another kind): every write, hold, read, set_removal,
     * journal and request through the alias's handle or ref goes to the target field under the key `map` gives, so both
     * refs land in one cell (one stack: holds compose, the journal and Conflicts list every owner of either ref). The
     * target kind may register later (until then the alias is refused gate:unmapped); a key `map` cannot place is refused
     * gate:no_key. The alias field's own descriptor is its schema row (type, holds) for resolve; what is written follows the
     * target's. One alias per field; a later call replaces it; it goes with its kind (unregister_kind, the service's
     * revoke) */
    KilnResult(KILN_CALL* register_alias)(KilnOwner service, uint32_t field, KilnStr target, KilnGateAliasKeyFn map,
                                          void* user);
    /* appended (lane G8; check header.size): the caller's own field `field` claims the keys of another kind's field
     * `claimed` ("creatureState.attributes.stamina") that `map` places: a call on the claimed field with such a key
     * (write, hold, read, read_json, journal_json, set_removal, request, note, foreign) goes to the caller's field under
     * the key `map` gives (as text, read by the caller's own resolve_key), so the caller's cell is the one stack and the
     * one persistent identity (playerState[c:<character>].attributes.stamina is creatureState[<the character's entity>]'s,
     * whatever entity the character plays: the binder applies it to the current one). `map` answers KILN_OK (the key is
     * claimed), or anything else: not claimed (the claimed field's own cell). A note() of the claiming service's own
     * owner on a claimed cell is its binder's write and is not journaled again. The claimed kind may register later.
     * One claim per claimed field; a later call replaces it; it goes with the caller's kind */
    KilnResult(KILN_CALL* register_claim)(KilnOwner service, KilnStr claimed, uint32_t field, KilnGateAliasKeyFn map,
                                          void* user);
    /* appended (the review of G10, 0.2.0-dev.32 round 3; check header.size; TM3 put it after G8's two members) reads of game memory a Kiln service made for an owner
     * outside a frame lease (kiln.queries' rays and entity scans): counted against that owner's frame-read budget of the
     * world (DESIGN 4.1, Q4) as `reads` component reads. KILN_OK: counted (over a soft budget too: warned once, counted);
     * KILN_ERR_UNAVAILABLE: over the operator's strict budget (gate:budget): the service gives the caller nothing;
     * KILN_ERR_REVOKED: a revoked owner; KILN_ERR_INVALID_ARGUMENT: owner 0, a bad world kind. Any thread */
    KilnResult(KILN_CALL* frame_charge)(KilnOwner owner, uint32_t world_kind, uint32_t reads);
} KilnGateInternalApi;

}  // extern "C"

static_assert(sizeof(KilnGateFieldDesc) == 96 && offsetof(KilnGateFieldDesc, type) == 16 &&
                  offsetof(KilnGateFieldDesc, applies) == 20 && offsetof(KilnGateFieldDesc, holds) == 24 &&
                  offsetof(KilnGateFieldDesc, cadence) == 28 && offsetof(KilnGateFieldDesc, flags) == 32 &&
                  offsetof(KilnGateFieldDesc, save) == 36 && offsetof(KilnGateFieldDesc, mapping) == 40 &&
                  offsetof(KilnGateFieldDesc, lock_id) == 44 && offsetof(KilnGateFieldDesc, min) == 48 &&
                  offsetof(KilnGateFieldDesc, max) == 56 && offsetof(KilnGateFieldDesc, reason) == 64 &&
                  offsetof(KilnGateFieldDesc, enum_values) == 80,
              "KilnGateFieldDesc v1 (Kiln-internal)");
static_assert(sizeof(KilnGateBindWrite) == 176 && offsetof(KilnGateBindWrite, bind) == 4 &&
                  offsetof(KilnGateBindWrite, field) == 8 && offsetof(KilnGateBindWrite, op) == 12 &&
                  offsetof(KilnGateBindWrite, value) == 16 && offsetof(KilnGateBindWrite, hi) == 56 &&
                  offsetof(KilnGateBindWrite, hold_kind) == 96 && offsetof(KilnGateBindWrite, removal) == 100 &&
                  offsetof(KilnGateBindWrite, owner) == 104 && offsetof(KilnGateBindWrite, generation) == 112 &&
                  offsetof(KilnGateBindWrite, flags) == 116 && offsetof(KilnGateBindWrite, ticket) == 120 &&
                  offsetof(KilnGateBindWrite, step) == 128 && offsetof(KilnGateBindWrite, json) == 136 &&
                  offsetof(KilnGateBindWrite, source) == 152 && offsetof(KilnGateBindWrite, event_context) == 168,
              "KilnGateBindWrite v1 (Kiln-internal)");
static_assert(sizeof(KilnGateKindDesc) == 160 && offsetof(KilnGateKindDesc, space) == 4 &&
                  offsetof(KilnGateKindDesc, registry) == 8 && offsetof(KilnGateKindDesc, fields) == 24 &&
                  offsetof(KilnGateKindDesc, field_count) == 32 && offsetof(KilnGateKindDesc, key_kind) == 36 &&
                  offsetof(KilnGateKindDesc, world_kind) == 40 && offsetof(KilnGateKindDesc, side) == 44 &&
                  offsetof(KilnGateKindDesc, hold_point) == 48 && offsetof(KilnGateKindDesc, flags) == 52 &&
                  offsetof(KilnGateKindDesc, user) == 56 && offsetof(KilnGateKindDesc, resolve_key) == 64 &&
                  offsetof(KilnGateKindDesc, format_key) == 72 && offsetof(KilnGateKindDesc, key_alive) == 80 &&
                  offsetof(KilnGateKindDesc, read) == 88 && offsetof(KilnGateKindDesc, read_json) == 96 &&
                  offsetof(KilnGateKindDesc, write) == 104 && offsetof(KilnGateKindDesc, action) == 112 &&
                  offsetof(KilnGateKindDesc, persist_key) == 120 && offsetof(KilnGateKindDesc, match_key) == 128 &&
                  offsetof(KilnGateKindDesc, journal_json) == 136 && offsetof(KilnGateKindDesc, read_replica) == 144 &&
                  offsetof(KilnGateKindDesc, owned_effect) == 152,
              "KilnGateKindDesc v1 (Kiln-internal)");
static_assert(sizeof(KilnGateOwnerInfo) == 312 && offsetof(KilnGateOwnerInfo, generation) == 4 &&
                  offsetof(KilnGateOwnerInfo, kind) == 8 && offsetof(KilnGateOwnerInfo, side) == 12 &&
                  offsetof(KilnGateOwnerInfo, host) == 16 && offsetof(KilnGateOwnerInfo, mod) == 24 &&
                  offsetof(KilnGateOwnerInfo, label) == 152,
              "KilnGateOwnerInfo v1 (Kiln-internal)");
static_assert(sizeof(KilnGateRawBackend) == 72 && offsetof(KilnGateRawBackend, user) == 8 &&
                  offsetof(KilnGateRawBackend, classify) == 16 && offsetof(KilnGateRawBackend, resolve) == 24 &&
                  offsetof(KilnGateRawBackend, read) == 32 && offsetof(KilnGateRawBackend, write) == 40 &&
                  offsetof(KilnGateRawBackend, patch) == 48 && offsetof(KilnGateRawBackend, unpatch) == 56 &&
                  offsetof(KilnGateRawBackend, covered) == 64,
              "KilnGateRawBackend v1 (Kiln-internal)");
static_assert(sizeof(KilnGateFrameBackend) == 24 && offsetof(KilnGateFrameBackend, user) == 8 &&
                  offsetof(KilnGateFrameBackend, component) == 16,
              "KilnGateFrameBackend v1 (Kiln-internal)");
static_assert(sizeof(KilnGateInternalApi) == 136 && offsetof(KilnGateInternalApi, register_alias) == 112 &&
                  offsetof(KilnGateInternalApi, register_claim) == 120 && offsetof(KilnGateInternalApi, frame_charge) == 128 &&
                  offsetof(KilnGateInternalApi, kind_desc_size) == 8 &&
                  offsetof(KilnGateInternalApi, bind_write_size) == 12 &&
                  offsetof(KilnGateInternalApi, register_kind) == 16 && offsetof(KilnGateInternalApi, unregister_kind) == 24 &&
                  offsetof(KilnGateInternalApi, note) == 32 && offsetof(KilnGateInternalApi, foreign) == 40 &&
                  offsetof(KilnGateInternalApi, owner_info) == 48 && offsetof(KilnGateInternalApi, complete) == 56 &&
                  offsetof(KilnGateInternalApi, run_holds) == 64 && offsetof(KilnGateInternalApi, set_mod_order) == 72 &&
                  offsetof(KilnGateInternalApi, set_mapping) == 80 && offsetof(KilnGateInternalApi, register_raw) == 88 &&
                  offsetof(KilnGateInternalApi, register_frame) == 96 && offsetof(KilnGateInternalApi, mod_reload) == 104,
              "kiln.internal.gate v1 (Kiln-internal; checked with the build stamp, not an ABI promise)");

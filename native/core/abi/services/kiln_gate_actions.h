/* SPDX-License-Identifier: MIT
 * kiln.gate.actions v1 (0.2.0-dev.32 round 3, lane G10): the Gate's actions framework (docs/kiln/services/gate.md
 * "Actions").
 *
 * An action is a per-call change made through the game's own code: give, take, damage, heal, kill, spawn, destroy,
 * teleport, apply or remove a buff, unlock a node, play a sequence, inject a chat line, kick (DESIGN 4.3, owner decision
 * D4). It is not a value with a layer: it is asked once, applied once at the Gate's next turn of its world, recorded with
 * the mod that asked, and has nothing to revert. Every action is one field of an instance (or frame, or declared)
 * registry with KILN_GATE_F_ACTION set: "creatureState[e:4711.3].damage", "inventoryState[h:c:0110000100abcdef.2].give",
 * "frame[e:4711.3].teleport", "worldState[world].spawn".
 *
 * Asking: kiln.gate's write() with kind KILN_GATE_ACTION, the action's field (a handle, or its text ref) and key, and its
 * arguments as one JSON object in KilnGateWrite.json ({"amount": 25}); value, op and removal are not used. The ticket's
 * result (kiln.gate result() or a notice) says what happened: APPLIED, REFUSED with a gate: token (gate:range for an
 * argument outside the action's arguments, gate:stale_key, gate:server_owned, ...), DROPPED, or PENDING first for an
 * action the game finishes in a later step (KILN_GATE_ACTION_F_PENDING: spawn, teleport); then its receipt here says what
 * the game did ({"entity": "e:9120.1"}, {"given": 5}). A client's call of a server-owned action goes to the server as a
 * request (kiln.gate request()) and runs only when a server-side mod accepts it.
 *
 * This table: the catalog of the actions of every registered binder (name, key, arguments, receipt, side), the receipt
 * of one call, and the action records (who asked what, counted per (action, mod): the Conflicts page's actions rows).
 * An old API that calls the game directly for a mod built before the Gate (Combat.Damage) keeps doing so and records
 * the call here as "noted": its numbers and timing stay today's (owner decision D5), the record names the mod.
 *
 * Threads: every member, any thread. Text out: kiln_gate.h's rules (NUL-terminated, cut at cap, *out_len the whole
 * length, KILN_ERR_BUFFER_TOO_SMALL when it did not fit). Strings in KilnGateActionInfo are Kiln's copies, valid while the
 * action's binder is registered.
 *
 * This table is append-only from v1 on: check header.size before calling a member added later than your build.
 */
#ifndef KILN_GATE_ACTIONS_H
#define KILN_GATE_ACTIONS_H
#include "../kiln_api.h"
#include "kiln_gate.h"
#ifdef __cplusplus
extern "C" {
#endif

#define KILN_GATE_ACTIONS_SERVICE "kiln.gate.actions"
#define KILN_GATE_ACTIONS_VERSION 1u

/* KilnGateActionArg.type: what one argument of the arguments object holds */
enum {
    KILN_GATE_ARG_NUMBER = 1, /* a JSON number (double) */
    KILN_GATE_ARG_INT = 2,    /* a whole JSON number (int64) */
    KILN_GATE_ARG_BOOL = 3,   /* true or false */
    KILN_GATE_ARG_STRING = 4, /* a JSON string (at most 4 KiB) */
    KILN_GATE_ARG_ID = 5,     /* a Kiln id as a string: "game:material_t1_wood_logs", "<mod>:<name>" */
    KILN_GATE_ARG_KEY = 6,    /* a Gate key's text form as a string: "e:4711.3", "c:0110000100abcdef.2", "world" */
    KILN_GATE_ARG_VEC3 = 7,   /* [x, y, z]: three JSON numbers (positions in metres, as kiln.world's) */
    KILN_GATE_ARG_ENUM = 8,   /* one of the argument's values (KilnGateActionArg.values), as a string */
    KILN_GATE_ARG_JSON = 9    /* any JSON value, read by the binder itself (documented by its registry) */
};
/* KilnGateActionArg.flags */
enum {
    KILN_GATE_ARG_REQUIRED = 1u << 0 /* the call is refused (gate:range) without it */
};
/* KilnGateActionInfo.flags (and KilnGateActionDesc.flags, Kiln-internal) */
enum {
    KILN_GATE_ACTION_F_PENDING = 1u << 0, /* the game finishes it in a later step: PENDING first, then the answer */
    KILN_GATE_ACTION_F_RECEIPT = 1u << 1, /* it gives a receipt (receipt_json) */
    KILN_GATE_ACTION_F_CLIENT = 1u << 2   /* client-owned: runs on the caller's client only, never affects others */
};
/* KilnGateActionRecord.flags (records_json "noted") */
enum {
    KILN_GATE_ACTION_NOTED = 1u << 0 /* the binder performed it itself (an old API's immediate call), not queued */
};

typedef struct KilnGateActionArg { /* one argument of an action (the catalog; Kiln-internal descriptors use it too) */
    KilnStr name;           /* "amount" (lower camel case) */
    uint32_t type;          /* KILN_GATE_ARG_* */
    uint32_t flags;         /* KILN_GATE_ARG_* flags */
    double min, max;        /* NUMBER / INT: the range (min > max: none) */
    KilnStr values;         /* ENUM: the names, comma separated ("fire,frost,poison"); else empty */
    KilnStr doc;            /* one line */
} KilnGateActionArg;

typedef struct KilnGateActionInfo { /* find() fills it */
    uint32_t size;          /* in: sizeof(KilnGateActionInfo) of the caller (v1: 104); out: the bytes Kiln filled */
    uint32_t field;         /* the action's field handle (KilnGateWrite.field with kind KILN_GATE_ACTION) */
    uint32_t key_kind;      /* KILN_GATE_KEY_* its keys are */
    uint32_t side;          /* KILN_SIDE_* that runs it */
    uint32_t world_kind;    /* KILN_WORLD_* whose turn runs it */
    uint32_t flags;         /* KILN_GATE_ACTION_F_* */
    uint32_t arg_count;     /* entries of args */
    uint32_t reserved;
    KilnStr registry;       /* "creatureState" */
    KilnStr name;           /* "damage" */
    KilnStr doc;            /* what it does */
    KilnStr receipt;        /* the receipt's fields as a JSON object ({"entity": "key"}), "" when it gives none */
    const KilnGateActionArg* args;
} KilnGateActionInfo;

typedef struct KilnGateActionsApi {
    KilnServiceHeader header; /* { sizeof(KilnGateActionsApi), KILN_GATE_ACTIONS_VERSION } */
    /* every action of every registered binder, as JSON: [{"action": "creatureState.damage", "ref":
     * "creatureState[<key>].damage", "key": "entity", "side": "server", "world": "server", "pending": false, "receipt":
     * {...}, "state": "proven" (else "unmapped" / "unproven" / "removed" with its "reason": a call is refused with it),
     * "arguments": {"amount": {"type": "number", "required": true, "min": 0, "doc": "..."}}, "doc": "..."}] */
    KilnResult(KILN_CALL* catalog_json)(char* buf, size_t cap, size_t* out_len);
    /* one action by name ("creatureState.damage") or, with name empty, by its field handle (out->size set).
     * KILN_ERR_NOT_FOUND: no such action registered now */
    KilnResult(KILN_CALL* find)(KilnStr name, uint32_t field, KilnGateActionInfo* out);
    /* one call's receipt as JSON, kept independently of result reads for up to 10 minutes (latest 16,384).
     * A refusal can carry a receipt, e.g. when playerMarkers.send stored a marker but could not deliver it.
     * KILN_ERR_NOT_FOUND when no receipt is available, including while QUEUED or PENDING. */
    KilnResult(KILN_CALL* receipt_json)(uint64_t ticket, char* buf, size_t cap, size_t* out_len);
    /* the action records: {"actions": [{"action", "who", "calls", "noted", "refused", "pending", "lastStep", "slow" (calls
     * whose handler ran longer than the turn's 1.0 ms budget; kiln.log names the first), "maxUs" (the longest)}], "recent":
     * [the last 256 calls: {"ticket", "action", "key", "who", "outcome", "arguments", "receipt", "reason", "step",
     * "noted", "source" (the label: an old API's name for a noted call, "Combat.Damage")}]}: per (action, mod), which mods
     * touch which actions (Conflicts) */
    KilnResult(KILN_CALL* records_json)(char* buf, size_t cap, size_t* out_len);
} KilnGateActionsApi;

#ifdef __cplusplus
}
#define KILN_GATE_ACTIONS_ASSERT static_assert
#else
#define KILN_GATE_ACTIONS_ASSERT _Static_assert
#endif
KILN_GATE_ACTIONS_ASSERT(sizeof(KilnGateActionArg) == 72 && offsetof(KilnGateActionArg, type) == 16 &&
    offsetof(KilnGateActionArg, flags) == 20 && offsetof(KilnGateActionArg, min) == 24 && offsetof(KilnGateActionArg, max) == 32 &&
    offsetof(KilnGateActionArg, values) == 40 && offsetof(KilnGateActionArg, doc) == 56, "KilnGateActionArg v1");
KILN_GATE_ACTIONS_ASSERT(sizeof(KilnGateActionInfo) == 104 && offsetof(KilnGateActionInfo, field) == 4 &&
    offsetof(KilnGateActionInfo, key_kind) == 8 && offsetof(KilnGateActionInfo, side) == 12 &&
    offsetof(KilnGateActionInfo, world_kind) == 16 && offsetof(KilnGateActionInfo, flags) == 20 &&
    offsetof(KilnGateActionInfo, arg_count) == 24 && offsetof(KilnGateActionInfo, registry) == 32 &&
    offsetof(KilnGateActionInfo, name) == 48 && offsetof(KilnGateActionInfo, doc) == 64 &&
    offsetof(KilnGateActionInfo, receipt) == 80 && offsetof(KilnGateActionInfo, args) == 96, "KilnGateActionInfo v1");
KILN_GATE_ACTIONS_ASSERT(sizeof(KilnGateActionsApi) == 40 && offsetof(KilnGateActionsApi, catalog_json) == 8 &&
    offsetof(KilnGateActionsApi, find) == 16 && offsetof(KilnGateActionsApi, receipt_json) == 24 &&
    offsetof(KilnGateActionsApi, records_json) == 32, "KilnGateActionsApi v1");
#undef KILN_GATE_ACTIONS_ASSERT
#endif

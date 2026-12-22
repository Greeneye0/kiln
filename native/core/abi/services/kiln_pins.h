/* SPDX-License-Identifier: MIT
 * kiln.pins v1 (kiln-markers.dll): read, observe, create and remove the current player's own character map pins.
 * Distinct from kiln.markers' session-only records. Writes are queued from any thread and at most 16 admitted
 * operations run per client Pre, BEFORE the game program pass rebuilds its borrowed pin-name views.
 * Successful Kiln creates assign their id before completion and queue exactly ONE ADDED for client Post, with no
 * origin field. The Post diff knows that record already and does not emit a duplicate. Removal likewise queues
 * its REMOVED for Post. Done callbacks run at Pre after the admitted batch, outside game mutations and locks.
 * Revocation immediately drops that owner's PENDING work AND callbacks; never call a dead owner. Cancellation
 * for a world/session/registry replacement yields CANCELLED at the next client Pre only while the owner is live.
 *
 * Vanilla events are sampled once per client tick at the existing client Post, after the game's update. A vanilla
 * add+remove inside one tick is not reported. Kiln's own mutations are reconciled per operation, delivered at Post. An edited pin is reported as removed + added with a new id: a changed payload
 * in an existing native slot cannot be distinguished from slot reuse. CHANGED remains in the ABI but is never emitted
 * until a native edit path is qualified. Unchanged payload preserves the id. Initial enumeration/new registry emits
 * RESET then ADDED records; registry loss invalidates the snapshot immediately and queues RESET for the next Post.
 * All API reads are copied snapshots (available without opening the map); no subscriber borrows a game's name view.
 *
 * CLIENT ONLY, including a client hosting a world. A dedicated server answers KILN_ERR_UNAVAILABLE: no qualified
 * server-side per-player collection exists. Shared engine functions in the server executable do not confer support.
 * The executable guard is sigdb markers.personal_pins; read, events, create and remove availability are separate bits.
 *
 * Pins belong to the player, not their creating mod. They persist through the game's normal character save.
 * "Created" means accepted into the game's data, NOT written to disk/cloud; there is no immediate durability promise.
 * Mod unload/revocation removes subscriptions and cancels pending work; it NEVER deletes accepted pins and never calls
 * into an unloaded owner. Sharing pins with other players is a mod's choice, not automatic replication by this service.
 *
 * Identity: id = (uint64_t(epoch) << 32) | serial, never 0. Epoch and serial are nonzero Kiln identities, not native
 * pool slots or pointers. A serial is never reused within its epoch, including after native slot reuse. Ids do not
 * survive a character/registry reload or process restart; a reset invalidates all previous ids. Never persist them.
 * Native slot 0 is valid. Before calling the native remover, the implementation MUST resolve the Kiln id and validate
 * its epoch, live serial, native slot bounds and occupancy: the game reads its bitmap BEFORE its own bounds check.
 *
 * Names are counted bytes, not NUL-terminated. Exactly 128 bytes are allowed; name_len > 128 is refused (the game
 * would silently drop the name). Create requires valid UTF-8 (counted control/NUL bytes are allowed). Colour is a scheme 0..7: White, Red, Green, Blue, Yellow, Purple, Turquoise, Black.
 * Coordinates are signed 32.32 fixed-point metres exactly as stored, not floats or integer metres. No map-region or
 * per-mod pin policy is imposed by this contract; the game's own pool can fill. Every int64 coordinate is already
 * finite/in range in this ABI; callers converting floats must reject nonfinite/out-of-range values before conversion.
 * Create validates type against the complete copied MapMarkerRegistryResource when reachable (not just icon rows);
 * when unreachable, any NONZERO type is accepted. This fallback is deliberate, not a claim the game has that type.
 *
 * All input/output struct sizes are supplied by their caller; a size smaller than this v1 layout is INVALID_ARGUMENT,
 * a larger size is accepted. Output reserved fields are zero; input reserved fields must be zero. API calls are any
 * thread and operate on Kiln-owned copies/queues, never traversing or mutating game nodes on a caller's thread.
 * Mutations run on the owning client main thread BEFORE the client SimStep/program pass and its pin copier, not in
 * Post/render: the game's UI cache borrows node name pointers. Callbacks run outside locks/native list mutations at
 * a safe client dispatch boundary, under their owner, with immutable copies valid only for that call.
 */
#ifndef KILN_PINS_H
#define KILN_PINS_H
#include "../kiln_api.h"
#ifdef __cplusplus
extern "C" {
#endif

#define KILN_PINS_SERVICE "kiln.pins"
#define KILN_PINS_VERSION 1u

/* KilnPinsStatus.capabilities: availability here, not just signature presence. */
enum {
    KILN_PINS_READ = 1u << 0,
    KILN_PINS_EVENTS = 1u << 1,
    KILN_PINS_CREATE = 1u << 2,
    KILN_PINS_REMOVE = 1u << 3,
};

/* KilnPin.colour */
enum {
    KILN_PIN_WHITE = 0, KILN_PIN_RED = 1, KILN_PIN_GREEN = 2, KILN_PIN_BLUE = 3,
    KILN_PIN_YELLOW = 4, KILN_PIN_PURPLE = 5, KILN_PIN_TURQUOISE = 6, KILN_PIN_BLACK = 7,
};

/* KilnPinEvent.kind */
enum { KILN_PIN_ADDED = 1, KILN_PIN_CHANGED = 2, KILN_PIN_REMOVED = 3, KILN_PIN_RESET = 4 };

/* KilnPinResult.status: ordinary game/state refusals follow Kiln's one error rule, not ABI errors. */
enum {
    KILN_PIN_ACCEPTED = 0,
    KILN_PIN_NOT_FOUND = 1,    /* stale id or no live pin; native removal was not called */
    KILN_PIN_FULL = 2,         /* the game's node pool could not allocate */
    KILN_PIN_NOT_READY = 3,    /* no current character/registry, or it changed before queued work ran */
    KILN_PIN_CANCELLED = 4,    /* queued work was cancelled, with no native mutation */
    KILN_PIN_GAME_REFUSED = 5, /* other native refusal; native_result and reason describe it */
};

typedef struct KilnPin {
    uint32_t size;
    uint32_t reserved;
    uint64_t id;              /* Kiln epoch << 32 | serial, never a native slot; create spec: 0 */
    int64_t x, y, z;          /* signed 32.32 fixed-point metres */
    uint32_t type;            /* game's marker-type id, not a Kiln drawn-marker key */
    uint8_t colour;           /* KILN_PIN_WHITE .. KILN_PIN_BLACK */
    uint8_t name_len;         /* 0..128 bytes, not including or requiring a NUL */
    uint16_t reserved2;
    char name[128];           /* only name_len bytes are meaningful; unused output bytes are zero */
} KilnPin;

typedef struct KilnPinEvent {
    uint32_t size;
    uint32_t kind;            /* KILN_PIN_ADDED, CHANGED, REMOVED, RESET */
    uint64_t sequence;        /* monotonically increasing nonzero process-local notification sequence */
    KilnPin before, after;   /* ADDED: after; REMOVED: before; CHANGED: both, same id; RESET: neither.
                              * An absent record has size = sizeof(KilnPin), all other fields zero. */
} KilnPinEvent;

typedef struct KilnPinsStatus {
    uint32_t size;
    uint32_t capabilities;    /* KILN_PINS_READ | EVENTS | CREATE | REMOVE */
    uint32_t epoch;           /* current identity epoch, 0 without a current registry */
    uint32_t generation;      /* game's u32 change counter, diagnostic only (not an identity) */
    uint32_t count;           /* live pins in the published snapshot */
    uint32_t reserved;
    uint64_t sequence;        /* latest published event sequence, 0 before any event */
    char detail[256];         /* NUL-terminated reason a capability is off, empty when all are available */
} KilnPinsStatus;

typedef struct KilnPinResult {
    uint32_t size;
    uint32_t status;          /* KILN_PIN_ACCEPTED, ...; a refusal always has reason text */
    uint64_t ticket;          /* the nonzero ticket returned when this work was queued */
    uint32_t native_result;   /* native create status byte (0 accepted, 0x27 allocation failure), 0 if not called; UINT32_MAX on a native fault */
    uint32_t reserved;
    KilnPin pin;              /* ACCEPTED: created pin / removed pin's before-value; otherwise an absent record */
    char reason[256];         /* NUL-terminated; empty when accepted */
} KilnPinResult;

typedef void(KILN_CALL* KilnPinEventFn)(const KilnPinEvent* event, void* user);
typedef void(KILN_CALL* KilnPinDoneFn)(const KilnPinResult* result, void* user);

typedef struct KilnPinsApi {
    KilnServiceHeader header; /* { sizeof(KilnPinsApi), KILN_PINS_VERSION } */

    /* UNAVAILABLE on a dedicated server or with no supported personal-pin capability; fills diagnostics for a valid
     * output struct even then (capabilities = 0 on a server). No registry yet: UNAVAILABLE, epoch/count = 0. */
    KilnResult(KILN_CALL* status)(KilnPinsStatus* out);
    /* Copies one consistent published snapshot. *count is the total required, not the number copied. NULL out is
     * valid only with cap = 0 (count query: KILN_OK). Otherwise a short cap returns BUFFER_TOO_SMALL and copies
     * nothing; initialize the size of every supplied element. No registry yet: UNAVAILABLE, count = 0. */
    KilnResult(KILN_CALL* snapshot)(KilnPin* out, uint32_t cap, uint32_t* count);
    /* No initial replay: obtain the initial state from snapshot. Subscribing before the initial sample does receive
     * that sample's RESET and ADDED records. RESET marks registry replacement/loss before events for a new registry.
     * Observation is sampled per tick, not lossless; CHANGED is reserved and not emitted in this build. */
    KilnResult(KILN_CALL* subscribe)(KilnOwner owner, KilnPinEventFn fn, void* user, KilnHandle* out);
    /* The callback must return; unsubscribe waits for a callback running elsewhere (inside its own callback, removes
     * it without waiting on itself); do not call it while holding a lock the callback takes. */
    KilnResult(KILN_CALL* unsubscribe)(KilnHandle handle);
    /* Both queue calls copy their inputs and return immediately. At most 1024 operations may wait in the queue;
     * a full queue returns BUFFER_TOO_SMALL with ticket zero and no callback (retry after a later Pre).
     * KILN_OK means queued, not committed: *ticket is nonzero and done (required) is called once with the final result
     * while the owner remains live. Immediate ABI
     * errors, REVOKED, a missing capability (UNAVAILABLE), or an unknown/stale remove id (NOT_FOUND at admission)
     * set *ticket = 0 and schedule no callback. Later slot reuse/occupancy failure and a full native pool are completion
     * refusals. create requires spec.id = 0, colour <= 7, name_len <= 128, valid UTF-8, a valid type (header comment)
     * and valid sizes/reserved fields; it never keeps spec
     * or its name pointer. remove validates identity/slot/occupancy again when executing. A queued operation is bound
     * to its admission epoch: never apply it to a replacement character. A still-live owner receives CANCELLED at Pre
     * for such a replacement; revoked owners' work/callbacks are dropped. Unload never rolls back accepted pins.
     * Native faults are not transactional: GAME_REFUSED describes an unknown outcome when the native call may have
     * started mutating. Kiln invalidates its snapshot and reconciles later; it never attempts a blind rollback. */
    KilnResult(KILN_CALL* create)(KilnOwner owner, const KilnPin* spec, KilnPinDoneFn done, void* user, uint64_t* ticket);
    KilnResult(KILN_CALL* remove)(KilnOwner owner, uint64_t id, KilnPinDoneFn done, void* user, uint64_t* ticket);
} KilnPinsApi;

#if defined(__cplusplus)
#define KILN_PINS_SIZE(type, bytes) static_assert(sizeof(type) == (bytes), #type " is " #bytes " bytes in v1")
#elif defined(__STDC_VERSION__) && __STDC_VERSION__ >= 201112L
#define KILN_PINS_SIZE(type, bytes) _Static_assert(sizeof(type) == (bytes), #type " is " #bytes " bytes in v1")
#else
#define KILN_PINS_SIZE(type, bytes)
#endif
#if UINTPTR_MAX == 0xffffffffffffffffu
KILN_PINS_SIZE(KilnPin, 176);
KILN_PINS_SIZE(KilnPinEvent, 368);
KILN_PINS_SIZE(KilnPinsStatus, 288);
KILN_PINS_SIZE(KilnPinResult, 456);
KILN_PINS_SIZE(KilnPinsApi, 56);
#endif
#undef KILN_PINS_SIZE

#ifdef __cplusplus
}
#endif
#endif /* KILN_PINS_H */

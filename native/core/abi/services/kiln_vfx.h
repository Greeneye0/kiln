/* SPDX-License-Identifier: MIT
 * kiln.vfx v1: play the game's VFX from code and keep an unknown VFX GUID from killing the client (docs/kiln/services/vfx.md,
 * research docs/re/vfx.md). Client only: a dedicated server has no VFX, and the service
 * is absent there. Kiln.Vfx relays server calls to Kiln clients.
 *
 * The guard is the point. The game aborts on a VFX GUID it did not register at init. Kiln detours VfxCreateInstance and the
 * FxController's start: an unknown GUID gets handle 0 (the path an empty instance pool already takes) and one log line.
 *
 * Threads
 *  - Every function may be called from any thread. Requests are queued and run inside the game's FxController update
 *    (client_update_fx_controller), the code that makes the game's own VFX calls. A handle is returned at once in state
 *    PENDING. No world means no FxController, so a request waits there for 10 s and then fails (TIMEOUT).
 *  - state / info / status read Kiln's own bookkeeping, never game memory. is_registered reads the VFX system's map.
 * Handles
 *  - KilnVfx ids are Kiln's (1..2^31-1, never reused within a process). A finished handle reads STOPPED or FAILED for at least
 *    60 s, then NONE.
 * Fail soft
 *  - Signatures missing on this build (features vfx.guard, vfx.play): the service is not registered, or play returns 0. A
 *    fault in a game call turns kiln.vfx off for the session with an error line.
 * Owners
 *  - The service cannot see owner_revoke: call stop_owner when an owner goes away (Kiln.Vfx does for mods).
 * The resource budget (since 0.2.0-dev.29, members after bind_guid; chapter 17.1 §5, I1, I5)
 *  - The game's VFX system holds a fixed number of VFX resources (its count limit: 2,048 on client 27410447, of which the
 *    game's own 1,611 leave 437 for mods; kiln.vfx makes it 4,096 at a start whose mods need more, expand.h).
 *    resource_budget reads it, define_vfx_result defines a VFX with an answer (registered in this process, accepted for
 *    the next start, or refused with a code) and vfx_registration reads that answer again by its registration id. Shapes:
 *    kiln_capacity.h. The budget's numbers say what fits from the next start on: capacity is what one start can hold
 *    (4,096, or 2,048 where the larger table is off), EXPANDED that this start's table is the larger one, reserved
 *    includes definitions accepted for the next start. */
#ifndef KILN_VFX_H
#define KILN_VFX_H
#include "../kiln_api.h"
#include "kiln_capacity.h"
#ifdef __cplusplus
extern "C" {
#endif

#define KILN_VFX_SERVICE "kiln.vfx"
#define KILN_VFX_VERSION 1u

typedef uint32_t KilnVfx; /* 0 = none */

/* KilnVfxPlay.flags */
enum {
    KILN_VFX_AT = 1u,            /* play at `position`, `rotation`, `scale` */
    KILN_VFX_ON = 2u,            /* attach to client-world `entity` at `slot` with the offset; moves with it, stops when it
                                    is gone */
    KILN_VFX_VERIFY = 4u,        /* with ON: `position` is where the entity should be (the server's view). Attach only if the
                                    client's entity of that id is within verify_radius; else play at `position` with AT, fail without it */
    KILN_VFX_TEST_FX = 8u,       /* test only, unknown GUIDs only: skip Kiln's check and go through the FxController, so the
                                    guard in the game's own path must catch it */
    KILN_VFX_TEST_CREATE = 16u,  /* test only, unknown GUIDs only: skip Kiln's check and call the game's RenderCreateVfx
                                    directly, so the guard on VfxCreateInstance must catch it */
    KILN_VFX_WAIT_GUID = 32u,    /* `vfx` is not known yet: the entry waits, up to the 10 s every request has, for bind_guid.
                                    For names only another thread can resolve */
};

/* AttachmentSlot values: keen::AttachmentSlot (Root 0, HandR 8, HandL 9, Generic00 16, ..., Generic19 35). */
#define KILN_VFX_SLOTS 36u

typedef struct KilnVfxPlay {
    uint32_t size;            /* sizeof(KilnVfxPlay) */
    uint32_t flags;           /* KILN_VFX_* */
    uint8_t vfx[16];          /* VfxResource GUID, game byte order (.NET Guid.ToByteArray()) */
    KilnVec3 position;        /* AT: metres */
    float rotation[4];        /* AT: x, y, z, w. All zero = identity */
    float scale;              /* AT: 0 = 1 */
    KilnEntity entity;        /* ON */
    uint32_t slot;            /* ON: AttachmentSlot, 0 = the entity's root */
    float local_offset[3];    /* ON: keen::ecs::Offset.localOffset, metres in the slot's space */
    float world_offset[3];    /* ON: keen::ecs::Offset.worldOffset, metres in world axes */
    float offset_rotation[4]; /* ON: keen::ecs::Offset.orientationOffset, all zero = identity */
    float verify_radius;      /* VERIFY: metres, 0 = 10 */
    int64_t lifetime_ns;      /* 0 = one-shot: the game has no "finished" signal, so Kiln stops it after the length of the effect. A
                                 mod's block: its delay, duration and longest particle life. Otherwise what its resource gives:
                                 the larger of killTimeInSeconds and its duration + lifetime parameters, 10 s if it says
                                 nothing, 1 to 60 s. > 0 = stopped after that time. < 0 = until stop (a loop; ON also
                                 ends when the entity goes) */
} KilnVfxPlay;

/* state() */
enum {
    KILN_VFX_NONE = 0,    /* unknown or expired handle */
    KILN_VFX_PENDING = 1, /* queued: waiting for the next FxController update */
    KILN_VFX_PLAYING = 2, /* the FxController holds it. The game may still be loading its pipelines: first plays start late */
    KILN_VFX_STOPPED = 3, /* ended (see KilnVfxInfo.reason) */
    KILN_VFX_FAILED = 4,  /* never started (see KilnVfxInfo.reason) */
};

/* KilnVfxInfo.reason */
enum {
    KILN_VFX_END_NONE = 0,
    KILN_VFX_END_FINISHED = 1,    /* the FxController dropped it: the lifetime ran out and the instance went */
    KILN_VFX_END_STOPPED = 2,     /* stop / stop_owner */
    KILN_VFX_END_ENTITY_GONE = 3, /* ON: the entity is not in the client world. In a hosting player's game, a play on an entity
                                     that only the server's world has yet waits for it first, one second at most (since 1.0) */
    KILN_VFX_END_UNKNOWN_VFX = 4, /* the game has no VFX with that GUID: ignored */
    KILN_VFX_END_START_FAILED = 5,/* the FxController returned no handle (its pool is full) */
    KILN_VFX_END_TIMEOUT = 6,     /* waited 10 s: no FxController update (no client world) or the VFX system not ready */
    KILN_VFX_END_WORLD_ENDED = 7, /* the client world ended */
    KILN_VFX_END_FAULT = 8,       /* a game call faulted: kiln.vfx is off for this session */
    KILN_VFX_END_REFUSED = 9,     /* a test flag on a GUID the game knows */
    KILN_VFX_END_NO_INSTANCE = 10,/* no instance after 5 s: the body has no such slot, or the instance pool is full */
};

/* KilnVfxInfo.flags */
enum {
    KILN_VFX_INFO_ATTACHED = 1u,  /* ON took effect */
    KILN_VFX_INFO_UNMATCHED = 2u, /* VERIFY failed: played at `position` without attaching */
};

#define KILN_VFX_INFO_V1_SIZE 88u /* the struct before 1.0 (up to lifetime_ns): info() takes any size from this one up */

typedef struct KilnVfxInfo {
    uint32_t size;       /* set by the caller: sizeof(KilnVfxInfo), or KILN_VFX_INFO_V1_SIZE. info() sets it to what it wrote */
    uint32_t state;      /* KILN_VFX_* */
    uint32_t reason;     /* KILN_VFX_END_* */
    uint32_t flags;      /* KILN_VFX_INFO_* */
    uint32_t fx_handle;  /* the FxController's handle, 0 = none */
    uint32_t instance;   /* the VFX instance behind it, 0 = none yet (an attachment that is not resolved) */
    uint32_t thread;     /* thread that made the game call */
    KilnEntity entity;
    uint64_t queued_ms, started_ms, ended_ms; /* GetTickCount64 style */
    KilnVec3 position;
    int64_t lifetime_ns; /* what the play settled on: < 0 until stop; 0 before it started */
    /* ---- since 1.0: the play's own values, as KilnVfxPlay gave them (move's rotation replaces rotation). Only for a caller
       struct of sizeof(KilnVfxInfo); the effect plays with them sanitized (a rotation normalized, scale 0 as 1) ---- */
    uint32_t play_flags;      /* 88  KilnVfxPlay.flags: KILN_VFX_AT, KILN_VFX_ON, ... */
    uint32_t slot;            /* 92  ON: KilnVfxPlay.slot */
    float rotation[4];        /* 96  AT: KilnVfxPlay.rotation, then the last move's rotation; all zero = none given */
    float scale;              /* 112 AT: KilnVfxPlay.scale */
    float local_offset[3];    /* 116 ON: KilnVfxPlay.local_offset */
    float world_offset[3];    /* 128 ON: KilnVfxPlay.world_offset */
    float offset_rotation[4]; /* 140 ON: KilnVfxPlay.offset_rotation; all zero = none given */
    uint32_t pad;             /* 156 0. A later field goes at 160 */
} KilnVfxInfo;

/* KilnVfxStatus.flags */
enum {
    KILN_VFX_HAS_GUARD = 1u,  /* the guard is hooked and its map layout checked out */
    KILN_VFX_HAS_PLAY = 2u,   /* play can reach the game (signatures resolved, no fault) */
    KILN_VFX_CONTROLLER = 4u, /* an FxController update ran and no world ended since */
    KILN_VFX_SYSTEM = 8u,     /* the VFX system's map holds entries */
    KILN_VFX_SIM = 16u,       /* simulated game (kiln/config/vfx.json "sim", labs and tests only) */
    KILN_VFX_HAS_MOVE = 32u,  /* move can reach the game (feature vfx.move: VfxSetTransform), since 0.2.0-dev.32.12 */
    KILN_VFX_HAS_STRICT_ATTACH = 64u, /* ON | VERIFY without AT refuses an unmatched entity (since 0.2.0-dev.32.38) */
};

typedef struct KilnVfxStatus {
    uint32_t size;          /* set by the caller: sizeof(KilnVfxStatus) */
    uint32_t flags;         /* KILN_VFX_HAS_* ... */
    uint32_t registered;    /* VFX in the game's map */
    uint32_t map_capacity;
    uint32_t thread;        /* thread of the FxController update, 0 = not seen */
    uint32_t live;          /* Kiln's handles pending or playing */
    uint64_t played;        /* Kiln's plays that reached the FxController */
    uint64_t failed;        /* Kiln's plays that never started */
    uint64_t refused;       /* the guard refused: requests that would have aborted the game */
    uint64_t updates;       /* FxController updates seen */
    uint64_t controller;    /* the FxController's address, 0 = none */
} KilnVfxStatus;

/* Since 0.2.0-dev.33.28: how full three of the game's effect pools are, as the last FxController update read them. None of the
 * three ends the game when full: the first two start nothing more, the third keeps what matters most to the camera. */
typedef struct KilnVfxUsage {
    uint32_t size;          /* set by the caller: sizeof(KilnVfxUsage) */
    /* effects and sounds game objects and mods play, in the FxController's pool; peak: the most Kiln has read at an update of this world */
    uint32_t effects, effects_max, effects_peak;
    /* VFX in the world's scene; peak as effects_peak */
    uint32_t instances, instances_max, instances_peak;
    /* ... of those, the ones the graphics card simulates this update; peak as effects_peak */
    uint32_t simulating, simulating_max, simulating_peak;
} KilnVfxUsage;

/* Since 1.0. Client VfxResource culling distances in metres. The game pair is the baseline before
 * any hold. The shown pair changes on the renderer. wanted and mine require held and own respectively. */
typedef struct KilnVfxDistance {
    float min_m, max_m;
} KilnVfxDistance;
typedef struct KilnVfxCullingInfo {
    uint32_t size, held, own;
    KilnVfxDistance game, shown, wanted, mine;
} KilnVfxCullingInfo;

typedef struct KilnVfxApi {
    KilnServiceHeader header;
    KilnResult(KILN_CALL* status)(KilnVfxStatus* out);
    KilnVfx(KILN_CALL* play)(KilnOwner owner, const KilnVfxPlay* play); /* 0: unavailable, bad arguments or too many live */
    /* immediate 0: the game's stop. With killTimeInSeconds 0 the instance goes at once; otherwise it stays that many seconds at
       most, then goes whatever is alive (10 for almost every VFX). 1: the instance is destroyed at the next update. */
    KilnResult(KILN_CALL* stop)(KilnVfx vfx, int immediate);
    /* A named parameter of the effect: name_hash = FNV-1a of the name, type_id = keen::DsTypeId, at most 16 B. Set before the start
       (KILN_VFX_WAIT_GUID holds a play until bind_guid), a value the VFX describes goes into the block it starts with; anything else
       is applied with the game's setter once the instance exists. A name or type the VFX does not have is ignored by the game.
       Since 1.0, once the VFX's parameters are known (the effect started and kiln.vfx read them on this build): a size other than
       the parameter's of that name and type is refused with KILN_ERR_INVALID_ARGUMENT and never reaches the game, whose setter
       copies the size it is given and would write past the parameter. A queued value of such a size is dropped at the start (a
       warning in kiln.log). Before the start, or where the parameters are not readable, it is taken as before.
       KILN_ERR_NOT_FOUND: no such handle. KILN_ERR_BUFFER_TOO_SMALL: 16 names already wait for the instance. KILN_OK for an
       effect that has ended (nothing to set). */
    KilnResult(KILN_CALL* set_param)(KilnVfx vfx, uint32_t name_hash, uint32_t type_id, const void* data, size_t size);
    uint32_t(KILN_CALL* state)(KilnVfx vfx);
    /* out->size set first. Writes sizeof(KilnVfxInfo) bytes when out->size is at least that, else KILN_VFX_INFO_V1_SIZE without
       the play's values (1.0), and that size into out->size. Nothing past out->size is ever written. KILN_ERR_INVALID_ARGUMENT: out
       NULL or out->size below KILN_VFX_INFO_V1_SIZE. KILN_ERR_NOT_FOUND: no such handle (or it expired, 60 s after it ended).
       A kiln.vfx older than 1.0 writes its 88 bytes and leaves out->size as given: zero the struct before the call, and
       play_flags 0 then says the play's values were not written. */
    KilnResult(KILN_CALL* info)(KilnVfx vfx, KilnVfxInfo* out);
    uint32_t(KILN_CALL* stop_owner)(KilnOwner owner, int immediate);
    /* 1 registered, 0 not, -1 the VFX system is not known or not ready yet */
    int32_t(KILN_CALL* is_registered)(const uint8_t guid[16]);
    /* Holds a reference on the VFX, for the session, so its first real play does not start late; where the game's effect textures or
       effect data have no room for it, it is not held and loads when it first plays. Queued like play, until the VFX
       system is ready. Taken once per VFX for the process and never released (it has no owner: a mod's unload keeps it); a request
       of one already taken or waiting is KILN_OK and nothing more. KILN_ERR_BUFFER_TOO_SMALL (since 1.0; before, KILN_OK): 4,096 VFX
       already wait, and this one is not taken. KILN_ERR_UNAVAILABLE: kiln.vfx cannot reach the game. */
    KilnResult(KILN_CALL* preload)(const uint8_t guid[16]);
    KilnResult(KILN_CALL* status_json)(char* buf, size_t cap, size_t* out_len); /* status + recent handles */
    /* A VFX defined from code: {"format": 1, "mod": id, "dir": folder, "vfx": {...}}, the same blocks as a JSON file in a mod's blocks folder.
       Validates and builds it. The report is JSON (docs/kiln/services/vfx-cook.md): each block with its GUID, timing and status "registered", or "pending"
       when it is there from the next start, since the game enumerates VFX once. */
    KilnResult(KILN_CALL* define_json)(KilnOwner owner, KilnStr json, char* report, size_t cap, size_t* out_len);
    KilnResult(KILN_CALL* build_status)(char* buf, size_t cap, size_t* out_len); /* JSON: what was built, the budget, the fingerprint */
    /* The GUID of a play made with KILN_VFX_WAIT_GUID. All zero: no such VFX, the entry fails as unknown. */
    KilnResult(KILN_CALL* bind_guid)(KilnVfx vfx, const uint8_t guid[16]);

    /* ---- the resource budget: appended since 0.2.0-dev.29 (version stays 1). Check header.size covers a member ---- */
    /* The VFX resources of the game's VFX system (process scope; units: resource records), counted from the next start on
     * since 0.2.0-dev.33.29. capacity = what the next start's table can hold: the running table's count limit, read from
     * the game's VFX system (sys + caps/vfx.map + caps/vfx.map_limit_relative) and no more than the whole table holds, or
     * the 4,096 kiln.vfx can make it for while that is possible (flag EXPANDED: the running table is that larger one);
     * game_used = the game's own VfxResources (counted in its archive); kiln_used = Kiln's VFX of loaded mods that are in
     * the game's table with the bytes Kiln served; reserved = the rest: Kiln's VFX of a mod that is no longer loaded (they
     * stay for the process), resources of other loaders (the table's count less the game's and Kiln's), and new VFX
     * accepted for the next start. readiness NOT_READY
     * until kiln.vfx read the table at an FxController update of a client world with the system's state ready (2);
     * ACCOUNTING_MISMATCH when the counts do not add up; UNKNOWN_EXTERNAL when the game's own count could not be read
     * from its archive. A snapshot the update thread keeps: never a read of game memory. Any thread.
     * KILN_ERR_INVALID_ARGUMENT: out NULL or out->size too small. KILN_ERR_UNAVAILABLE: this build cannot read the count
     * limit (capability vfx.budget). */
    KilnResult(KILN_CALL* resource_budget)(KilnCapacityInfo* out);
    /* Defines one VFX block of a mod with an answer. name: the block's name (letters, digits, '-', '_', '.'; at most
     * 128). typed_vfx_json: {"format": 1, "mod": "<mod id>", "dir": "<the mod's folder>", "block": {<one VfxBlock, as in
     * a blocks file's "vfx" section>}}; the same validation and builder as a blocks file (docs/kiln/services/vfx-cook.md).
     * The game lists its VFX once, before any mod loads, so a definition registers in this process only when the block
     * is one the start built with this same content:
     *  - REGISTERED (slots_consumed 1): the system's state is 2, its GUID map has the GUID (a read of the map, never
     *    vfx/Resolve, which would acquire it) and the table's resource holds the bytes Kiln served.
     *  - timing KILN_DEFINE_REQUIRE_REGISTERED and not registered: refused, nothing written. REGISTRY_CLOSED (a new GUID,
     *    or a content the start did not build), NOT_READY (built at this start, the table not read yet: the first
     *    FxController update of a client world reads it), GAME_REFUSED (not in the game's table, or other bytes there),
     *    OWNER_INACTIVE, ID_COLLISION (the GUID is another mod's built VFX), CAPACITY_EXCEEDED.
     *  - A call refused for its owner, a collision, the capacity or storage answers that refusal; a VFX the definition still
     *    occupies in the game's table is RETAINED with its slot (never reported free).
     *  - timing KILN_DEFINE_ALLOW_NEXT_START: when only the moment stands in the way, the block is written (atomically)
     *    to <kiln>/data/vfx/pending/<mod>/<name>.json with its registration id, and the next start builds it before the
     *    game lists its VFX (ACCEPTED_NEXT_START, slots_consumed 0; STORAGE_FAILURE when it cannot be written). A new GUID
     *    that would not fit (the game's, Kiln's and other resources now, the new ones accepted in this process, and this
     *    one, over the capacity) is CAPACITY_EXCEEDED, never accepted. The next start checks every stored block again.
     * The same definition again answers the same and writes nothing new. report: {"reason": null | "...", "warnings":
     * [...]}, at most 4096 bytes: with less room KILN_ERR_BUFFER_TOO_SMALL before anything is read (*out_len 4096).
     * KILN_ERR_INVALID_ARGUMENT: not such a document, a bad name, a block the builder refuses (the report says why), a bad
     * timing, out NULL or too small; nothing was changed. KILN_ERR_UNAVAILABLE: capability blocks.vfx_registration is
     * off. Any thread (Kiln.Blocks calls it on the tick thread); never a game call. */
    KilnResult(KILN_CALL* define_vfx_result)(KilnOwner owner, KilnStr name, KilnStr typed_vfx_json, uint32_t timing,
                                             KilnDefinitionReply* out, char* report, size_t capacity, size_t* out_len);
    /* The answer for registration_id now: what became of the definition since its call (registered once the table was
     * read, kept for a mod that is no longer loaded: RETAINED with OWNER_INACTIVE, superseded by a later definition of
     * the block, stored for the next start). A definition stored at an earlier start is known again at this one: its
     * receipt says what this start made of it. ok = 0 with NOT_FOUND for an id this process does not know. owner may
     * be 0. report and its room as define_vfx_result. Any thread. KILN_ERR_INVALID_ARGUMENT: registration_id NULL or all
     * zero, out NULL or too small. KILN_ERR_UNAVAILABLE: capability blocks.vfx_registration is off. */
    KilnResult(KILN_CALL* vfx_registration)(KilnOwner owner, const uint8_t registration_id[16], KilnDefinitionReply* out,
                                            char* report, size_t capacity, size_t* out_len);

    /* ---- moving an effect: appended since 0.2.0-dev.32.12 (version stays 1). Check header.size covers it ---- */
    /* Moves an effect played at a position (KILN_VFX_AT) to position (metres), and turns it to rotation (x, y, z, w; normalised; NULL
     * keeps its rotation). A pending one starts there; a playing one is moved with the game's VfxSetTransform at the next FxController
     * update that has its instance, and again whenever the game makes it a new instance. Any thread, as set_param.
     * KILN_ERR_NOT_FOUND: no such handle, or it has ended or been stopped. KILN_ERR_INVALID_ARGUMENT: position NULL, not finite or
     * outside signed 32.32 metres, or the effect follows the entity it was played on (KILN_VFX_ON: attached, or not started yet).
     * KILN_ERR_UNAVAILABLE: this build
     * cannot move effects (feature vfx.move off; KILN_VFX_HAS_MOVE clear). */
    KilnResult(KILN_CALL* move)(KilnVfx vfx, const KilnVec3* position, const float rotation[4]);

    /* ---- reading an effect's parameters back: appended since 0.2.0-dev.33.28 (version stays 1). Check header.size covers a member ---- */
    /* The value the parameter name_hash (FNV-1a of the name) of type type_id (keen::DsTypeId) has now in the effect: what the play's
     * parameters or set_param gave it, else the VFX's default. kiln.vfx keeps its own copy of the 64-byte block each effect it played
     * plays with: the block it starts with (the play's values over the VFX's defaults), then each set_param value the VFX takes. Only
     * Kiln writes that block after the start (docs/re/vfx.md 2.6), and a new instance the game makes of the effect gets the later
     * values again. A set_param whose size is not the parameter's is refused once the parameters are known, and dropped at the start
     * before that, so it is never in the copy nor in the game (since 1.0). size is the parameter's size in the VFX (4 for a float, 12 for
     * three). While the effect is pending (not started yet): the last value set_param gave under that name, type and size, as its block is
     * not known before the start.
     * KILN_OK: out holds size bytes. KILN_ERR_NOT_FOUND: no such handle, it has ended or a stop was asked for, the VFX has no
     * parameter of that name, type and size, nothing set under it yet while pending, or kiln.vfx could not read the VFX's
     * parameters on this build. KILN_ERR_INVALID_ARGUMENT: out NULL, size 0 or above 16. Any thread, as set_param. */
    KilnResult(KILN_CALL* get_param)(KilnVfx vfx, uint32_t name_hash, uint32_t type_id, void* out, size_t size);
    /* The whole block get_param reads (16 words, as keen::VfxUserEffectParameterDataBlock), once the effect has started.
     * KILN_ERR_NOT_FOUND: no such handle, pending, ended or a stop was asked for, or the VFX's parameters are not readable on this
     * build. KILN_ERR_INVALID_ARGUMENT: out NULL. Any thread. */
    KilnResult(KILN_CALL* get_block)(KilnVfx vfx, uint32_t out[16]);

    /* ---- how full the effect pools are: appended since 0.2.0-dev.33.28 (version stays 1). Check header.size covers it ---- */
    /* Fills all of out but size. KILN_ERR_INVALID_ARGUMENT: out NULL or out->size too small. KILN_ERR_UNAVAILABLE: this build's
     * pools are not found, no client world, or none has updated for two seconds (a server, the main menu); out is untouched.
     * A snapshot the update thread keeps: never a read of game memory. Any thread. */
    KilnResult(KILN_CALL* usage)(KilnVfxUsage* out);

    /* Since 1.0. Check header.size. get takes out->size and returns NOT_FOUND until the resource loads.
     * set queues a hold for every instance, including future instances. The latest owner wins until
     * clear, owner retirement or world exit. Requires finite 0 <= min_m <= max_m. Any thread. */
    KilnResult(KILN_CALL* get_culling)(KilnOwner owner, const uint8_t guid[16], KilnVfxCullingInfo* out);
    KilnResult(KILN_CALL* set_culling)(KilnOwner owner, const uint8_t guid[16], float min_m, float max_m);
    KilnResult(KILN_CALL* clear_culling)(KilnOwner owner, const uint8_t guid[16]);
} KilnVfxApi;

#ifdef __cplusplus
}
#endif
#endif

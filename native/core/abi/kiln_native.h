/* SPDX-License-Identifier: MIT
 * Kiln native mods, ABI 1: DLL mods described by a native.json (docs/kiln/launcher/contracts.md, schema/native.schema.json).
 *
 * A native mod is one or more DLLs that Kiln loads with LoadLibrary at a chosen phase. It does not need to know Kiln:
 * a plain DLL mod (no "init" in native.json) is only loaded, and its DllMain does the rest. A Kiln-aware native mod
 * names an exported init function in native.json "init"; Kiln calls it once, right after loading the DLL that exports
 * it, with a KilnNativeContext.
 *
 * Phases (native.json "phase"):
 *   dllmain  loaded by the proxy's entry gate after the core's build decision, before the game's entry point
 *            (kiln/chain.ini [profile]); its DllMain runs under the loader lock. No init call: "init" must be absent.
 *            Risky (loader-lock deadlocks); the launcher warns.
 *   early    (default) at the start of kiln_boot, after paths, log, kiln.json, the profile and the build decision;
 *            runs when the build policy allows mods (not in a declined or verified-only idle start).
 *   boot     after Kiln's service DLLs and plugins ran (kiln_plugin_main, on_ready); may run without resolved hook
 *            definitions.
 *   world    at the first world step (the server world on a server, the first client world on a client); needs hooks.
 * Each load and init call is guarded by a structured-exception handler: a fault marks that mod failed, the game runs
 * on. Kiln never calls FreeLibrary on a native mod. Status goes to <kiln>/state/native.json.
 *
 * Hot reload (since 1.0.0; docs/kiln/native-mods.md "Hot reload"):
 * Opt-in via `"reload": true` in native.json (requires "init"; not allowed with phase "dllmain"). Without it nothing
 * changes and no extra instruction runs on the mod's hooks (`reload_enabled == 0`, `enter`/`leave`/`safe_point`/`token`
 * are NULL). With it, each generation loads from a shadow copy beside the DLL (the old DLL is never unloaded, so a late
 * call always lands in mapped code), and the mod may export:
 *   - `kiln_mod_prepare(char* reason, size_t reason_cap)`: stop own threads / flush state; return 0 to allow or non-zero
 *     to decline (writing a UTF-8 reason into `reason`).
 *   - `kiln_mod_ready(const KilnNativeContext* ctx)`: called on the new generation once it is active.
 *   - `kiln_mod_resume(const char* reason)`: called on the old generation if the new generation failed to start (after
 *     its hooks and subscriptions have been restored).
 * Every callback or worker of a reloadable mod brackets its mod-state access with `enter(ctx->token)` / `leave()`.
 */
#ifndef KILN_NATIVE_H
#define KILN_NATIVE_H

#include "kiln_api.h"

#ifdef __cplusplus
extern "C" {
#endif

#define KILN_NATIVE_ABI_VERSION 1u

/* KilnNativeContext.phase */
enum {
    KILN_NATIVE_PHASE_DLLMAIN = 0,
    KILN_NATIVE_PHASE_EARLY = 1,
    KILN_NATIVE_PHASE_BOOT = 2,
    KILN_NATIVE_PHASE_WORLD = 3,
};

/* Return values of the init function. Anything else counts as KILN_NATIVE_INIT_FAILED. */
enum {
    KILN_NATIVE_INIT_OK = 0,
    KILN_NATIVE_INIT_FAILED = 1,      /* the mod could not start; it stays loaded, its status is "failed" */
    KILN_NATIVE_INIT_UNSUPPORTED = 2, /* this game build / side is not supported; status "unsupported", not an error.
                                         Log a brief explanation with ctx->api->log(ctx->owner, KILN_LOG_WARN, ...) before returning 2. */
};

/* KilnNativeContext.keep refusal when `key` already exists with a different size (first size wins; *out_ptr is set to
 * NULL and *out_size to the existing block's size, never a crash). */
#define KILN_NATIVE_ERR_SIZE_MISMATCH 200

/* Passed to init. Filled by the core; the struct and every string in it stay valid for the life of the process.
 * Append-only: check `size` (KILN_NATIVE_CONTEXT_HAS) before reading fields added after v1 (128 bytes). */
typedef struct KilnNativeContext {
    uint32_t size;          /* bytes supplied by the core. Require KILN_NATIVE_CONTEXT_V1_SIZE for the original fields. */
    uint32_t abi_version;   /* KILN_NATIVE_ABI_VERSION */
    uint32_t phase;         /* KILN_NATIVE_PHASE_* this call runs in */
    uint32_t side;          /* KILN_SIDE_SERVER or KILN_SIDE_CLIENT */
    const KilnApi* api;     /* the Kiln API (same table as kiln_plugin_main gets) */
    KilnOwner owner;        /* owner of everything this mod registers (created for it, id "native:<id>") */
    void* module;           /* HMODULE of the DLL that exports init */
    KilnStr id;             /* native.json "id" */
    KilnStr version;        /* native.json "version" */
    KilnStr directory;      /* the mod's folder (absolute, Windows form, UTF-8) */
    KilnStr config_dir;     /* <configDir>/native/<id>: the mod's own settings files; created before init */
    KilnStr data_dir;       /* <dataDir>/<id>: persistent per-mod data (dataDir = profile dataDir or kiln/data) */
    uint32_t hooks_enabled; /* 0 = safe idle: hooks and game-memory functions of api return KILN_ERR_UNAVAILABLE */
    uint32_t play_once;     /* KILN_PLAY_ONCE_* of this launch (KilnBootInfo.play_once) */

    /* ---- hot reload tail (since 1.0.0; check KILN_NATIVE_CONTEXT_HAS before reading) ----
     * Without `"reload": true` in native.json: generation is 1, reload_enabled is 0, token/enter/leave/safe_point are
     * NULL (zero overhead on the mod's hooks), and keep still works for process-lived zeroed memory. */
    uint32_t generation;     /* 1 at first load, increases on reload. Failed attempts can leave gaps. */
    uint32_t reload_enabled; /* 1 when native.json sets "reload": true, else 0 */
    void* token;             /* opaque generation token passed to enter(token); NULL when reload_enabled == 0 */
    /* Per-thread counted lease (same model as Greeneye Loader's enter/leave):
     * Returns true while `token`'s generation is active (nested calls on one thread are counted without re-acquiring
     * the mod's gate). The same token may nest on that thread even during closure. Returns false for new calls
     * during closure, superseded tokens or nesting overflow: skip mod state and call on to
     * the original. Every enter() MUST be paired with leave() on the same thread (even when enter() returned false). */
    bool(KILN_CALL* enter)(void* token);
    void(KILN_CALL* leave)(void);
    /* Offer a safe point outside a lease. Drains deferred retirement and, at server Pre or joined client Pre,
     * checks for reload files at most once per second. Can synchronously run a reload. */
    void(KILN_CALL* safe_point)(void);
    /* Zeroed memory for NUL-terminated UTF-8 `key` that outlives reloads (process lifetime; shared by key name).
     * First call with `size > 0` allocates `size` zeroed bytes and decides the size for the life of the process.
     *   - KILN_OK: *out_ptr receives the block and (if non-NULL) *out_size receives its size. `size == 0` queries an
     *     existing block without creating one (KILN_ERR_NOT_FOUND if absent).
     *   - KILN_NATIVE_ERR_SIZE_MISMATCH: `key` already exists with a different size; *out_ptr is set to NULL and
     *     (if non-NULL) *out_size receives the existing size (first size wins; never reallocates or crashes).
     *   - KILN_ERR_INVALID_ARGUMENT: NULL/empty key or NULL out_ptr. */
    KilnResult(KILN_CALL* keep)(const char* key, size_t size, void** out_ptr, size_t* out_size);
} KilnNativeContext;

#define KILN_NATIVE_CONTEXT_V1_SIZE ((uint32_t)offsetof(KilnNativeContext, generation))
/* True for a usable ABI 1 context, including the 128 bytes supplied by 33.x.
 * Pass a pointer variable. Check individual later fields with KILN_NATIVE_CONTEXT_HAS. */
#define KILN_NATIVE_CONTEXT_HAS_V1(ctx) \
    ((ctx) != NULL && (ctx)->size >= KILN_NATIVE_CONTEXT_V1_SIZE && \
     (ctx)->abi_version == KILN_NATIVE_ABI_VERSION && (ctx)->api != NULL)
#define KILN_NATIVE_CONTEXT_HAS(ctx, field) \
    ((ctx) != NULL && (ctx)->size >= offsetof(KilnNativeContext, field) + sizeof(((const KilnNativeContext*)0)->field))

/* int __cdecl <init>(const KilnNativeContext* ctx); the export name comes from native.json "init". Runs on the game's
 * main thread (phase world: on that world's thread; on a hot reload: at the safe point). Look services up with
 * ctx->api->service. */
typedef int(KILN_CALL* KilnNativeInitFn)(const KilnNativeContext* ctx);

/* Optional hot-reload exports (only called for mods with "reload": true in native.json):
 *  - kiln_mod_prepare: called on the outgoing generation before its hooks, timers, subscriptions and network handlers
 *    are removed and before the new generation starts. Stop own background threads and flush state here. Return 0
 *    (KILN_OK) to allow the reload; return non-zero to decline, optionally writing a NUL-terminated UTF-8 reason into
 *    `reason` (shown to the caller/player and logged in kiln.log).
 *  - kiln_mod_ready: called on the new generation right after its init returned KILN_NATIVE_INIT_OK and it became the
 *    active generation.
 *  - kiln_mod_resume: called on the old generation if the new generation failed to start (after the old generation's
 *    hooks, patches, timers and subscriptions have been restored). `reason` is NUL-terminated UTF-8 explaining why. */
typedef int(KILN_CALL* KilnNativePrepareFn)(char* reason, size_t reason_cap);
typedef void(KILN_CALL* KilnNativeReadyFn)(const KilnNativeContext* ctx);
typedef void(KILN_CALL* KilnNativeResumeFn)(const char* reason);

/* The exports Kiln's templates use; native.json may name any other export for init. */
#define KILN_NATIVE_INIT_DEFAULT "kiln_native_init"
#define KILN_MOD_PREPARE "kiln_mod_prepare"
#define KILN_MOD_READY "kiln_mod_ready"
#define KILN_MOD_RESUME "kiln_mod_resume"

#ifdef __cplusplus
}

namespace kiln {
/* RAII scope for a reloadable native mod's per-thread lease. When `ctx` has reload off (enter == nullptr), always active
 * with zero lock operations. */
class NativeLease {
public:
    explicit NativeLease(const KilnNativeContext* ctx) noexcept
        : leave_(ctx && KILN_NATIVE_CONTEXT_HAS(ctx, leave) && ctx->enter && ctx->leave ? ctx->leave : nullptr),
          active_(leave_ ? ctx->enter(ctx->token) : true) {}
    ~NativeLease() noexcept {
        if (leave_) leave_();
    }
    explicit operator bool() const noexcept { return active_; }
    NativeLease(const NativeLease&) = delete;
    NativeLease& operator=(const NativeLease&) = delete;

private:
    void(KILN_CALL* leave_)(void);
    bool active_;
};
}  // namespace kiln
#endif

#endif /* KILN_NATIVE_H */

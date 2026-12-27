/* SPDX-License-Identifier: MIT
 * kiln.native.reload v1 (in-core service, since 1.0.0): live read and trigger for hot-reloadable native mods
 * (native.json `"reload": true`; docs/kiln/native-mods.md "Hot reload").
 *
 * Every read (`count`, `get`, `find`) works from any thread and reports each loaded/known native mod's active
 * generation, reload count, retained DLL copies and mapped image bytes (because old DLLs are never unloaded), and last
 * reload answer.
 *
 * `reload` runs a reload of a `"reload": true` native mod at the safe point:
 *   - Refuses immediately (never silently queued) when another reload is running, while the world is loading, while a
 *     player is joining, or when the mod does not opt into `"reload": true`.
 *   - Order: `kiln_mod_prepare` -> old hooks, patches, timers, subscriptions and network handlers go -> new generation
 *     starts -> `kiln_mod_ready` (or on failure: old hooks/subscriptions come back and `kiln_mod_resume` runs).
 *
 * `poll_triggers` checks `<mod folder>/reload` at an explicit native safe point. Kiln.Host watches the same
 * files on its existing control poller using `trigger_folder`. The first caller to claim a file handles it.
 */
#ifndef KILN_NATIVE_RELOAD_H
#define KILN_NATIVE_RELOAD_H

#include "../kiln_api.h"

#ifdef __cplusplus
extern "C" {
#endif

#define KILN_NATIVE_RELOAD_SERVICE "kiln.native.reload"
#define KILN_NATIVE_RELOAD_VERSION 1u

/* KilnNativeReloadInfo.last_result and reload()'s *out_result */
enum {
    KILN_NATIVE_RELOAD_NONE = 0,           /* no reload attempted yet */
    KILN_NATIVE_RELOAD_OK = 1,             /* new generation is active */
    KILN_NATIVE_RELOAD_DECLINED = 2,       /* a service table was acquired or prepare vetoed/faulted. See last_answer. */
    KILN_NATIVE_RELOAD_BUSY = 3,           /* another reload is in progress, or an active hook lease held up the swap */
    KILN_NATIVE_RELOAD_WORLD_LOADING = 4,  /* refused while the world is loading */
    KILN_NATIVE_RELOAD_PLAYER_JOINING = 5, /* refused while a player is joining */
    KILN_NATIVE_RELOAD_LOAD_FAILED = 6,    /* new DLL copy failed to copy/load or missed init; old generation stays active */
    KILN_NATIVE_RELOAD_INIT_FAILED = 7,    /* new generation init failed/faulted; old generation resumed with hooks back */
    KILN_NATIVE_RELOAD_NOT_RELOADABLE = 8, /* native.json does not have "reload": true (RestartRequired) */
    KILN_NATIVE_RELOAD_NOT_FOUND = 9,      /* no native mod with that id, or it is not loaded */
};

/* Snapshot of one native mod's reload state. Strings are UTF-8 and always NUL-terminated. */
typedef struct KilnNativeReloadInfo {
    uint32_t size;                 /* set to sizeof(KilnNativeReloadInfo) before calling */
    uint32_t generation;           /* active generation: 1 at first load, 2, 3, ... after reloads; 0 if not loaded */
    uint32_t reload_enabled;       /* 1 when native.json has "reload": true, else 0 */
    uint32_t reload_count;         /* successful reloads so far */
    uint32_t attempt_count;        /* total reload attempts so far (including declined/busy/failed) */
    uint32_t retained_modules;     /* DLL copies kept mapped in process memory (old DLLs are never unloaded) */
    uint64_t retained_image_bytes; /* sum of PE SizeOfImage bytes of all retained DLL copies for this mod */
    int32_t last_result;           /* KILN_NATIVE_RELOAD_* of the most recent attempt */
    uint32_t reserved;             /* 0 */
    char id[65];                   /* native.json "id" */
    char last_answer[256];         /* human-readable last reload answer (empty when last_result == NONE) */
} KilnNativeReloadInfo;

typedef struct KilnNativeReloadApi {
    KilnServiceHeader header; /* { sizeof(KilnNativeReloadApi), KILN_NATIVE_RELOAD_VERSION } */
    /* Number of discovered native mods (reloadable and non-reloadable). Any thread. */
    KilnResult(KILN_CALL* count)(uint32_t* out);
    /* Snapshot of native mod `index` (0..count-1). Set out->size first. Any thread. */
    KilnResult(KILN_CALL* get)(uint32_t index, KilnNativeReloadInfo* out);
    /* Snapshot of native mod `id`. Set out->size first. KILN_ERR_NOT_FOUND when no native mod has that id. Any thread. */
    KilnResult(KILN_CALL* find)(KilnStr id, KilnNativeReloadInfo* out);
    /* Attempts a hot reload of native mod `id` now. Always answers immediately (never silently queued):
     *   - *out_result (when non-NULL) receives KILN_NATIVE_RELOAD_*.
     *   - `answer` (when non-NULL and answer_cap > 0) receives a NUL-terminated UTF-8 explanation; *out_len (when
     *     non-NULL) receives the full UTF-8 byte length without the NUL.
     *   - Returns KILN_OK when the call produced an answer (inspect *out_result for KILN_NATIVE_RELOAD_OK vs refusal),
     *     KILN_ERR_INVALID_ARGUMENT for empty id. */
    KilnResult(KILN_CALL* reload)(KilnStr id, int32_t* out_result, char* answer, size_t answer_cap, size_t* out_len);
    /* Checks `<mod folder>/reload` trigger files for reloadable native mods, deleting each found trigger and running
     * its reload (writing `<mod folder>/hotload.status`). Returns how many trigger files were processed. Zero work
     * when no native mod has `"reload": true`. */
    uint32_t(KILN_CALL* poll_triggers)(void);
    /* The discovered directory of an enabled, opt-in mod at get() index, including pending world starts.
     * UTF-8, valid until process exit. KILN_ERR_NOT_FOUND for other entries. Any thread. */
    KilnResult(KILN_CALL* trigger_folder)(uint32_t index, KilnStr* folder);
} KilnNativeReloadApi;

#ifdef __cplusplus
}
#endif

#endif /* KILN_NATIVE_RELOAD_H */

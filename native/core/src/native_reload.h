// SPDX-License-Identifier: MIT
// Portable hot-reload engine for native mods (`"reload": true` in native.json; abi/kiln_native.h,
// abi/services/kiln_native_reload.h, docs/kiln/native-mods.md "Hot reload").
//
// Zero Win32 dependencies: compiles into kiln-core.dll (wired by native_mods.cpp) and runs directly on Linux under
// ASan+UBSan and ThreadSanitizer (native/core/tests/native_reload_test.cpp).
//
// Thread and lock discipline:
//   - L_op (op_mu_, leaf): non-blocking single-flight admission (`in_progress_`, `active_id_`). Never waited on; a
//     concurrent reload is refused immediately with KILN_NATIVE_RELOAD_BUSY.
//   - L_meta (meta_mu_, leaf): mod metadata and status counters for count/get/find/state reads. Never held across any
//     Env callback, foreign code, or L_gate.
//   - L_gate(mod) (hot_core::GateLock): shared on outermost enter() per thread, released on outermost leave().
//     Exclusive ONLY via non-blocking try_lock() followed immediately by unlock() before prepare, with
//     ZERO other locks held. NEVER held across LoadLibrary, prepare, hook suspend/revoke, init, ready, resume, or
//     owner_revoke.
//   - L_keep (KeepStore::mu_, leaf): process-lived zeroed memory shared by key (first size wins; mismatch returns
//     KILN_NATIVE_ERR_SIZE_MISMATCH with the winning size and never crashes).
#pragma once

#include <algorithm>
#include <atomic>
#include <chrono>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <deque>
#include <mutex>
#include <string>
#include <string_view>
#include <thread>
#include <utility>

#include "hot_reload_core.h"
#include "kiln_native.h"
#include "services/kiln_native_reload.h"

namespace kiln::native_reload {

struct ModRecord;

struct Generation {
    ModRecord* mod = nullptr;
    uint32_t number = 0;
    KilnOwner owner = 0;
    void* module_handle = nullptr;
    uint64_t image_bytes = 0;
    KilnNativeContext ctx{};
    KilnNativeInitFn init_fn = nullptr;
    KilnNativePrepareFn prepare_fn = nullptr;
    KilnNativeReadyFn ready_fn = nullptr;
    KilnNativeResumeFn resume_fn = nullptr;
};

struct ModRecord {
    std::string id;
    bool reload_enabled = false;
    bool loaded = false;
    uint32_t next_gen_number = 1;  // mutated only at initial load or under L_op

    hot_core::GateLock gate;
    std::atomic<Generation*> active{nullptr};
    std::deque<Generation> generations;  // process lifetime: never freed or invalidated

    // Status snapshot fields (protected by Engine::meta_mu_)
    uint32_t generation = 0;
    uint32_t reload_count = 0;
    uint32_t attempt_count = 0;
    uint32_t retained_modules = 0;
    uint64_t retained_image_bytes = 0;
    int32_t last_result = KILN_NATIVE_RELOAD_NONE;
    std::string last_answer;
    KilnOwner active_owner = 0;
};

struct LoadResult {
    bool ok = false;
    void* module_handle = nullptr;
    uint32_t modules_loaded = 0;
    uint64_t image_bytes = 0;
    KilnNativeInitFn init_fn = nullptr;
    KilnNativePrepareFn prepare_fn = nullptr;
    KilnNativeReadyFn ready_fn = nullptr;
    KilnNativeResumeFn resume_fn = nullptr;
    std::string error;
};

struct CallOutcome {
    bool ok = true;  // false = faulted (SEH / exception)
    int rc = 0;
    unsigned long fault = 0;
};

// One reservation per reload. No publication lock is held across a call
// into a mod. validate can still veto the change before owner retirement.
struct ServiceReload {
    bool (*reserve)(KilnOwner previous, std::string& why);
    void (*stage)(KilnOwner replacement);
    bool (*validate)(std::string& why);
    void (*finish)(bool commit);
};

struct Env {
    void* ctx = nullptr;
    const ServiceReload* services = nullptr;
    // Runtime refusal guards (called at M0 outside every lock; return true to refuse immediately).
    bool (*is_world_loading)(void* ctx, std::string* why) = nullptr;
    bool (*is_player_joining)(void* ctx, std::string* why) = nullptr;
    // Shadow-copy and load the next generation DLL(s) (M1; outside every lock).
    LoadResult (*load_generation)(void* ctx, std::string_view mod_id, uint32_t gen_number) = nullptr;
    // Owner creation + KilnNativeContext base population for a reload generation (M6; outside every lock).
    KilnOwner (*create_owner)(void* ctx, std::string_view mod_id) = nullptr;
    bool (*allow_replacement)(KilnOwner old_owner, KilnOwner candidate) = nullptr;
    void (*fill_context)(void* ctx, std::string_view mod_id, const Generation& gen, KilnNativeContext* out) = nullptr;
    // Fault-guarded calls into mod exports (outside every lock).
    CallOutcome (*call_prepare)(void* ctx, KilnNativePrepareFn fn, char* reason, size_t cap) = nullptr;
    CallOutcome (*call_init)(void* ctx, KilnNativeInitFn fn, const KilnNativeContext* mod_ctx) = nullptr;
    bool (*call_ready)(void* ctx, KilnNativeReadyFn fn, const KilnNativeContext* mod_ctx, unsigned long* fault) = nullptr;
    bool (*call_resume)(void* ctx, KilnNativeResumeFn fn, const char* reason, unsigned long* fault) = nullptr;
    // Reversible owner suspension/restoration and final retirement (outside L_gate and L_meta).
    void (*suspend_owner)(void* ctx, KilnOwner owner) = nullptr;
    void (*resume_owner)(void* ctx, KilnOwner owner) = nullptr;
    void (*commit_suspended_owner)(void* ctx, KilnOwner owner) = nullptr;
    void (*retire_owner)(void* ctx, KilnOwner owner) = nullptr;
    // Called from ctx->safe_point() when this thread holds no mod lease and is not inside a reload.
    void (*drain_deferred_retires)(void* ctx) = nullptr;
    // Called outside every lock when mod status/reload fields changed (e.g. rewrite state/native.json).
    void (*on_state_changed)(void* ctx, std::string_view mod_id) = nullptr;
    // Optional log sink (KILN_LOG_INFO / WARN / ERROR) and monotonic ms clock.
    void (*log)(void* ctx, int level, std::string_view message) = nullptr;
    double (*now_ms)(void* ctx) = nullptr;
    // Allow an admitted reader to be descheduled for a time slice. This budget is
    // for try_lock retries before prepare only. Hook removal never waits.
    uint32_t quiescence_timeout_ms = 50;
    uint32_t quiescence_sleep_ms = 1;
};

struct ModStatus {
    std::string id;
    uint32_t generation = 0;
    bool reload_enabled = false;
    bool loaded = false;
    uint32_t reload_count = 0;
    uint32_t attempt_count = 0;
    uint32_t retained_modules = 0;
    uint64_t retained_image_bytes = 0;
    int32_t last_result = KILN_NATIVE_RELOAD_NONE;
    std::string last_answer;
    KilnOwner active_owner = 0;
};

class Engine {
public:
    // Key the thread's admitted entries by token. The outer lease pins that
    // generation, not every past or future generation of the same mod.
    using LeaseStack = hot_core::ThreadLeases<Generation, Generation, 64u>;

    explicit Engine(const Env& env = {}) : env_(env) {
        prev_engine_ = current_engine_slot().exchange(this, std::memory_order_acq_rel);
    }

    ~Engine() {
        Engine* expected = this;
        current_engine_slot().compare_exchange_strong(expected, prev_engine_, std::memory_order_acq_rel);
        // Production allocates Engine with process lifetime (destructor never runs); test-local Engines clean up
        // kept blocks here so LeakSanitizer stays clean.
        keep_.clear_for_test();
    }

    Engine(const Engine&) = delete;
    Engine& operator=(const Engine&) = delete;

    void set_env(const Env& env) { env_ = env; }

    static LeaseStack& thread_leases() noexcept {
        thread_local LeaseStack stack;
        return stack;
    }

    // ---- C ABI callbacks handed to mods via KilnNativeContext tail ----
    static bool KILN_CALL c_enter(void* token) noexcept {
        auto* gen = static_cast<Generation*>(token);
        auto& leases = thread_leases();
        const bool nested = gen && leases.holds(gen);
        // A stream of rejected calls must not keep taking the shared lock while the
        // reloader tries to drain it. Recheck under the gate if admission looked open:
        // it can close between this read and lock_shared. Only opt-in mods enter here.
        if (!nested && gen && (!gen->mod || gen->mod->active.load(std::memory_order_acquire) != gen))
            gen = nullptr;
        const bool entered = leases.enter(
            gen, gen,
            [](Generation& g) noexcept { g.mod->gate.lock_shared(); },
            [nested](Generation& g) noexcept {
                return nested ? &g : g.mod->active.load(std::memory_order_acquire);
            });
        if (gen && !entered && !leases.overflow) {
            // Lost the race. Keep the paired leave but drop the gate before forwarding.
            c_leave();
            leases.stack[leases.depth++] = nullptr;
        }
        return entered;
    }

    static void KILN_CALL c_leave(void) noexcept {
        thread_leases().leave([](Generation& g) noexcept { g.mod->gate.unlock_shared(); });
    }

    static void KILN_CALL c_safe_point(void) noexcept {
        const LeaseStack& ls = thread_leases();
        if (ls.any_held() || ls.in_reload) return;
        Engine* e = current_engine_slot().load(std::memory_order_acquire);
        if (e && e->env_.drain_deferred_retires) e->env_.drain_deferred_retires(e->env_.ctx);
    }

    static KilnResult KILN_CALL c_keep(const char* key, size_t size, void** out_ptr, size_t* out_size) noexcept {
        Engine* e = current_engine_slot().load(std::memory_order_acquire);
        if (!e) {
            if (out_ptr) *out_ptr = nullptr;
            if (out_size) *out_size = 0;
            return KILN_ERR_UNAVAILABLE;
        }
        return e->keep(key, size, out_ptr, out_size);
    }

    KilnResult keep(const char* key, size_t size, void** out_ptr, size_t* out_size) noexcept {
        try {
            switch (keep_.get(key, size, out_ptr, out_size)) {
                case hot_core::KeepStore::Status::Ok: return KILN_OK;
                case hot_core::KeepStore::Status::NotFound: return KILN_ERR_NOT_FOUND;
                case hot_core::KeepStore::Status::SizeMismatch: return static_cast<KilnResult>(KILN_NATIVE_ERR_SIZE_MISMATCH);
                case hot_core::KeepStore::Status::InvalidArgument: return KILN_ERR_INVALID_ARGUMENT;
                case hot_core::KeepStore::Status::OutOfMemory: return KILN_ERR_INTERNAL;
            }
        } catch (...) {
            if (out_ptr) *out_ptr = nullptr;
            if (out_size) *out_size = 0;
            return KILN_ERR_INTERNAL;
        }
        return KILN_ERR_INTERNAL;
    }

    // ---- Registration & initial load ----
    ModRecord* register_mod(std::string_view id, bool reload_enabled) {
        if (id.empty()) return nullptr;
        std::lock_guard lock(meta_mu_);
        for (ModRecord& m : mods_) {
            if (m.id == id) return &m;  // resolve() keeps the first manifest for each id
        }
        ModRecord& m = mods_.emplace_back();
        m.id = std::string(id);
        m.reload_enabled = reload_enabled;
        return &m;
    }

    // Records a non-reloadable mod that loaded normally (zero lock overhead on its hooks; visible to live reads).
    void note_non_reloadable_loaded(std::string_view id, KilnOwner owner, uint32_t modules_loaded,
                                    uint64_t image_bytes) {
        std::lock_guard lock(meta_mu_);
        ModRecord* m = find_mod_locked(id);
        if (!m) {
            m = &mods_.emplace_back();
            m->id = std::string(id);
            m->reload_enabled = false;
        }
        m->loaded = true;
        m->generation = 1;
        m->active_owner = owner;
        m->retained_modules += modules_loaded;
        m->retained_image_bytes += image_bytes;
    }

    // Records retained DLL copies for a mod whose initial load failed after loading one or more DLLs.
    void note_retained_modules(std::string_view id, uint32_t modules_loaded, uint64_t image_bytes) {
        if (modules_loaded == 0 && image_bytes == 0) return;
        std::lock_guard lock(meta_mu_);
        if (ModRecord* m = find_mod_locked(id)) {
            m->retained_modules += modules_loaded;
            m->retained_image_bytes += image_bytes;
        }
    }

    // Prepares generation 1 for a `"reload": true` mod before calling its init.
    // Leaves mod->active == nullptr until commit_initial_generation(), so hooks installed during init stay gated.
    Generation* begin_initial_generation(std::string_view id, KilnOwner owner, void* module_handle,
                                         uint32_t modules_loaded, uint64_t image_bytes, const KilnNativeContext& base_ctx,
                                         KilnNativeInitFn init_fn, KilnNativePrepareFn prepare_fn,
                                         KilnNativeReadyFn ready_fn, KilnNativeResumeFn resume_fn) {
        ModRecord* m = register_mod(id, true);
        if (!m) return nullptr;
        Generation& g = m->generations.emplace_back();
        g.mod = m;
        g.number = 1;
        g.owner = owner;
        g.module_handle = module_handle;
        g.image_bytes = image_bytes;
        g.init_fn = init_fn;
        g.prepare_fn = prepare_fn;
        g.ready_fn = ready_fn;
        g.resume_fn = resume_fn;
        g.ctx = base_ctx;
        stamp_reload_tail(g, true);
        {
            std::lock_guard lock(meta_mu_);
            m->next_gen_number = 2;
            m->retained_modules += modules_loaded;
            m->retained_image_bytes += image_bytes;
        }
        return &g;
    }

    // Publishes generation 1 active after init returned KILN_NATIVE_INIT_OK and invokes optional kiln_mod_ready.
    void commit_initial_generation(Generation* gen1) {
        if (!gen1 || !gen1->mod) return;
        ModRecord* m = gen1->mod;
        m->active.store(gen1, std::memory_order_release);
        {
            std::lock_guard lock(meta_mu_);
            m->generation = gen1->number;
            m->active_owner = gen1->owner;
        }
        if (gen1->ready_fn && env_.call_ready) {
            unsigned long fault = 0;
            if (!env_.call_ready(env_.ctx, gen1->ready_fn, &gen1->ctx, &fault)) {
                logf(KILN_LOG_ERROR, "native mod " + m->id + ": kiln_mod_ready faulted (" + hex_u32(fault) +
                                         ") on initial generation 1");
            }
        }
        // Initial activation does not own the reload slot. Prevent a nested or concurrent swap
        // from retiring this generation until the initial ready callback returns.
        std::lock_guard lock(meta_mu_);
        m->loaded = true;
    }

    // Cleans up status when generation 1's init failed/faulted (DLL remains mapped and counted).
    void abort_initial_generation(Generation* gen1) {
        if (!gen1 || !gen1->mod) return;
        ModRecord* m = gen1->mod;
        m->active.store(nullptr, std::memory_order_release);
        std::lock_guard lock(meta_mu_);
        m->loaded = false;
        m->generation = 0;
        m->active_owner = 0;
    }

    // Stamps the non-reloadable KilnNativeContext tail (zero overhead on hooks; keep() still works).
    static void stamp_non_reloadable_tail(KilnNativeContext& ctx) noexcept {
        ctx.size = sizeof(KilnNativeContext);
        ctx.generation = 1;
        ctx.reload_enabled = 0;
        ctx.token = nullptr;
        ctx.enter = nullptr;
        ctx.leave = nullptr;
        ctx.safe_point = nullptr;
        ctx.keep = &c_keep;
    }

    // ---- Live reads (any thread, leaf lock L_meta only) ----
    uint32_t mod_count() const {
        std::lock_guard lock(meta_mu_);
        return static_cast<uint32_t>(mods_.size());
    }

    bool get_status(uint32_t index, ModStatus* out) const {
        if (!out) return false;
        std::lock_guard lock(meta_mu_);
        if (index >= mods_.size()) return false;
        *out = snapshot_locked(mods_[index]);
        return true;
    }

    bool find_status(std::string_view id, ModStatus* out) const {
        if (!out || id.empty()) return false;
        std::lock_guard lock(meta_mu_);
        const ModRecord* m = find_mod_locked(id);
        if (!m) return false;
        *out = snapshot_locked(*m);
        return true;
    }

    bool fill_info(const ModStatus& st, KilnNativeReloadInfo* out) const {
        if (!out || out->size < sizeof(KilnNativeReloadInfo)) return false;
        const uint32_t sz = out->size;
        std::memset(out, 0, sizeof(KilnNativeReloadInfo));
        out->size = sz;
        out->generation = st.generation;
        out->reload_enabled = st.reload_enabled ? 1u : 0u;
        out->reload_count = st.reload_count;
        out->attempt_count = st.attempt_count;
        out->retained_modules = st.retained_modules;
        out->retained_image_bytes = st.retained_image_bytes;
        out->last_result = st.last_result;
        copy_cstr(out->id, sizeof(out->id), st.id);
        copy_cstr(out->last_answer, sizeof(out->last_answer), st.last_answer);
        return true;
    }

    bool has_reloadable_mods() const {
        std::lock_guard lock(meta_mu_);
        for (const ModRecord& m : mods_)
            if (m.reload_enabled && m.loaded) return true;
        return false;
    }

    // ---- Reload state machine (ORDER.md M0..M7b) ----
    int32_t reload(std::string_view id, std::string* out_answer) {
        const double t0 = now_ms();
        struct Reservation {
            const ServiceReload* api = nullptr;
            void finish(bool commit) {
                if (auto* held = std::exchange(api, nullptr)) held->finish(commit);
            }
            ~Reservation() { finish(false); }
        } services;
        const auto done = [&](ModRecord* mod, int32_t rc, std::string answer, bool count_attempt,
                              bool succeeded) -> int32_t {
            services.finish(false);  // load failure, busy barrier or prepare veto
            if (mod && count_attempt) {
                {
                    std::lock_guard lock(meta_mu_);
                    ++mod->attempt_count;
                    if (succeeded) ++mod->reload_count;
                    mod->last_result = rc;
                    mod->last_answer = answer;
                }
                if (env_.on_state_changed) env_.on_state_changed(env_.ctx, mod->id);
            }
            if (out_answer) *out_answer = std::move(answer);
            return rc;
        };

        if (id.empty()) {
            if (out_answer) *out_answer = "no native mod id given";
            return KILN_NATIVE_RELOAD_NOT_FOUND;
        }

        std::string other;
        {
            std::lock_guard lock(op_mu_);
            if (in_progress_) other = active_id_;
            else {
                active_id_ = std::string(id);
                in_progress_ = true;
            }
        }
        if (!other.empty()) {
            // Logging and status writers can re-enter us. Never call out under the admission lock.
            ModRecord* target;
            {
                std::lock_guard lock(meta_mu_);
                target = find_mod_locked(id);
            }
            return done(target, KILN_NATIVE_RELOAD_BUSY,
                        "reload busy: another native mod reload is already in progress (" + other + ")", true, false);
        }
        struct OpGuard {
            Engine* self;
            ~OpGuard() {
                std::lock_guard lock(self->op_mu_);
                self->in_progress_ = false;
                self->active_id_.clear();
            }
        } op_guard{this};

        // M0.2: look up mod and check reload_enabled / loaded state.
        ModRecord* mod = nullptr;
        bool reload_enabled = false;
        bool loaded = false;
        {
            std::lock_guard lock(meta_mu_);
            mod = find_mod_locked(id);
            if (mod) {
                reload_enabled = mod->reload_enabled;
                loaded = mod->loaded;
            }
        }
        if (!mod) {
            return done(nullptr, KILN_NATIVE_RELOAD_NOT_FOUND, "no native mod with id '" + std::string(id) + "'",
                        false, false);
        }
        if (!reload_enabled) {
            return done(mod, KILN_NATIVE_RELOAD_NOT_RELOADABLE,
                        "RestartRequired: " + mod->id +
                            " is a native mod (native.json) without \"reload\": true; restart the game to load changes",
                        true, false);
        }
        Generation* gen1 = mod->active.load(std::memory_order_acquire);
        if (!loaded && gen1)
            return done(mod, KILN_NATIVE_RELOAD_BUSY, "reload busy: initial startup is still running", true, false);
        if (!loaded || !gen1) {
            return done(mod, KILN_NATIVE_RELOAD_NOT_FOUND,
                        "native mod '" + mod->id + "' is not loaded and cannot be reloaded", true, false);
        }

        // M0.3: refuse if this thread holds a mod lease or is already inside a reload callback.
        if (thread_leases().any_held() || thread_leases().in_reload) {
            const std::string msg = "reload busy: current thread holds an active mod lease";
            logf(KILN_LOG_WARN, "native reload " + mod->id + ": " + msg);
            return done(mod, KILN_NATIVE_RELOAD_BUSY, msg, true, false);
        }

        // M0.4: runtime guards (outside every lock; answered immediately, never queued).
        if (env_.is_world_loading) {
            std::string why;
            if (env_.is_world_loading(env_.ctx, &why)) {
                const std::string msg = "reload refused while the world is loading" +
                                        (why.empty() ? std::string() : ": " + why);
                logf(KILN_LOG_WARN, "native reload " + mod->id + ": " + msg);
                return done(mod, KILN_NATIVE_RELOAD_WORLD_LOADING, msg, true, false);
            }
        }
        if (env_.is_player_joining) {
            std::string why;
            if (env_.is_player_joining(env_.ctx, &why)) {
                const std::string msg = "reload refused while a player is joining" +
                                        (why.empty() ? std::string() : ": " + why);
                logf(KILN_LOG_WARN, "native reload " + mod->id + ": " + msg);
                return done(mod, KILN_NATIVE_RELOAD_PLAYER_JOINING, msg, true, false);
            }
        }

        // Mark this thread inside a reload so safe_point() is a no-op during prepare/init/ready/resume.
        struct InReloadGuard {
            bool prev;
            InReloadGuard() noexcept : prev(thread_leases().in_reload) { thread_leases().in_reload = true; }
            ~InReloadGuard() noexcept { thread_leases().in_reload = prev; }
        } in_reload_guard;

        // A name whose table escaped to a consumer must stay with this
        // generation. Reserve the others before loading any more images.
        if (env_.services) {
            std::string why;
            if (!env_.services->reserve(gen1->owner, why)) {
                const std::string msg = "reload declined: " + why;
                logf(KILN_LOG_WARN, "native reload " + mod->id + ": " + msg);
                return done(mod, KILN_NATIVE_RELOAD_DECLINED, msg, true, false);
            }
            services.api = env_.services;
        }

        // M1: copy & load new generation DLL(s) outside L_gate and L_meta.
        const uint32_t next_gen = mod->next_gen_number++;
        LoadResult lr;
        if (env_.load_generation) {
            lr = env_.load_generation(env_.ctx, mod->id, next_gen);
        } else {
            lr.error = "no generation loader configured";
        }
        if (lr.modules_loaded > 0 || lr.image_bytes > 0) {
            std::lock_guard lock(meta_mu_);
            mod->retained_modules += lr.modules_loaded;
            mod->retained_image_bytes += lr.image_bytes;
        }
        if (!lr.ok || !lr.init_fn) {
            const std::string detail = lr.error.empty() ? "DLL load failed" : lr.error;
            const std::string msg = "reload failed loading generation " + std::to_string(next_gen) + ": " + detail +
                                    "; generation " + std::to_string(gen1->number) + " stays active";
            logf(KILN_LOG_ERROR, "native reload " + mod->id + ": " + msg);
            return done(mod, KILN_NATIVE_RELOAD_LOAD_FAILED, msg, true, false);
        }

        // Prepare may close resources a worker is still using. Close admission first and use the gate
        // only as a barrier. Even prepare may join a worker that needs to enter and leave.
        mod->active.store(nullptr, std::memory_order_release);
        if (!quiesce_gate(*mod)) {
            mod->active.store(gen1, std::memory_order_release);
            const std::string msg = "reload busy: a call is still running in " + mod->id + ". Try again.";
            logf(KILN_LOG_WARN, msg);
            return done(mod, KILN_NATIVE_RELOAD_BUSY, msg, true, false);
        }
        const KilnOwner owner_1 = gen1->owner;
        struct Restore {
            ModRecord* mod;
            Generation* old;
            void activate() noexcept {
                if (mod) mod->active.store(old, std::memory_order_release);
                mod = nullptr;
            }
            ~Restore() { activate(); }
        } restore{mod, gen1};
        if (gen1->prepare_fn && env_.call_prepare) {
            char reason_buf[256] = {};
            const CallOutcome po = env_.call_prepare(env_.ctx, gen1->prepare_fn, reason_buf, sizeof(reason_buf));
            reason_buf[sizeof(reason_buf) - 1] = '\0';
            if (!po.ok) {
                restore.activate();
                const std::string msg = "reload declined: kiln_mod_prepare faulted (" + hex_u32(po.fault) +
                                        "); generation " + std::to_string(gen1->number) + " stays active";
                logf(KILN_LOG_ERROR, "native reload " + mod->id + ": " + msg);
                return done(mod, KILN_NATIVE_RELOAD_DECLINED, msg, true, false);
            }
            if (po.rc != 0) {
                restore.activate();
                const std::string why = reason_buf[0] ? std::string(reason_buf) : std::string("the mod declined the reload");
                const std::string msg = "reload declined by " + mod->id + ": " + why;
                logf(KILN_LOG_WARN, "native reload " + mod->id + ": " + msg);
                return done(mod, KILN_NATIVE_RELOAD_DECLINED, msg, true, false);
            }
        }

        Generation* candidate = nullptr;
        CallOutcome io{true, KILN_NATIVE_INIT_FAILED, 0};
        bool threw = false;
        bool patches_busy = false;
        std::string service_error;
        try {
            if (env_.suspend_owner) env_.suspend_owner(env_.ctx, owner_1);
            candidate = &mod->generations.emplace_back();
            Generation& gen2 = *candidate;
            gen2.mod = mod;
            gen2.number = next_gen;
            gen2.owner = env_.create_owner ? env_.create_owner(env_.ctx, mod->id) : 0;
            gen2.module_handle = lr.module_handle;
            gen2.image_bytes = lr.image_bytes;
            gen2.init_fn = lr.init_fn;
            gen2.prepare_fn = lr.prepare_fn;
            gen2.ready_fn = lr.ready_fn;
            gen2.resume_fn = lr.resume_fn;
            patches_busy = gen2.owner && env_.allow_replacement && !env_.allow_replacement(owner_1, gen2.owner);
            if (gen2.owner && !patches_busy && env_.call_init) {
                if (services.api) services.api->stage(gen2.owner);
                if (env_.fill_context) env_.fill_context(env_.ctx, mod->id, gen2, &gen2.ctx);
                gen2.ctx.owner = gen2.owner;
                gen2.ctx.module = gen2.module_handle;
                stamp_reload_tail(gen2, true);
                io = env_.call_init(env_.ctx, gen2.init_fn, &gen2.ctx);
                if (io.ok && io.rc == KILN_NATIVE_INIT_OK && services.api && !services.api->validate(service_error))
                    io.rc = KILN_NATIVE_INIT_FAILED;
            }
        } catch (...) {
            threw = true;
        }

        // Retire the old registrations before the new mod can serve calls.
        if (!threw && io.ok && io.rc == KILN_NATIVE_INIT_OK) {
            Generation& gen2 = *candidate;
            if (env_.commit_suspended_owner) env_.commit_suspended_owner(env_.ctx, owner_1);
            if (env_.retire_owner) env_.retire_owner(env_.ctx, owner_1);
            restore.mod = nullptr;
            mod->active.store(&gen2, std::memory_order_release);
            {
                std::lock_guard lock(meta_mu_);
                mod->generation = gen2.number;
                mod->active_owner = gen2.owner;
            }
            services.finish(true);
            if (gen2.ready_fn && env_.call_ready) {
                unsigned long ready_fault = 0;
                if (!env_.call_ready(env_.ctx, gen2.ready_fn, &gen2.ctx, &ready_fault)) {
                    logf(KILN_LOG_ERROR, "native reload " + mod->id + ": kiln_mod_ready faulted (" +
                                             hex_u32(ready_fault) + ") on generation " + std::to_string(gen2.number));
                }
            }
            char ms_buf[32];
            std::snprintf(ms_buf, sizeof(ms_buf), "%.1f", std::max(0.0, now_ms() - t0));
            const std::string msg = "reloaded to generation " + std::to_string(gen2.number) + " (" + ms_buf + " ms)";
            logf(KILN_LOG_INFO, "native reload " + mod->id + ": " + msg);
            return done(mod, KILN_NATIVE_RELOAD_OK, msg, true, true);
        }

        // M7b: failure / rollback path — tear down owner_2 (no wait!), restore owner_1, reactivate gen1, call resume.
        std::string fail_reason;
        if (threw) fail_reason = "an exception interrupted the new generation's start";
        else if (!service_error.empty()) fail_reason = std::move(service_error);
        else if (patches_busy) fail_reason = "a patch group is still in use. Try again";
        else if (!candidate || !candidate->owner) fail_reason = "could not create the new generation's owner";
        else if (!io.ok) fail_reason = "init faulted (" + hex_u32(io.fault) + ")";
        else if (io.rc == KILN_NATIVE_INIT_UNSUPPORTED) fail_reason = "init returned KILN_NATIVE_INIT_UNSUPPORTED (2)";
        else fail_reason = "init returned " + std::to_string(io.rc);

        if (candidate && candidate->owner && env_.retire_owner) env_.retire_owner(env_.ctx, candidate->owner);
        if (env_.resume_owner) env_.resume_owner(env_.ctx, owner_1);
        restore.activate();
        services.finish(false);
        invoke_resume(*mod, *gen1, fail_reason);

        const std::string msg = "reload failed (" + fail_reason + "); generation " + std::to_string(gen1->number) +
                                " resumed";
        logf(KILN_LOG_ERROR, "native reload " + mod->id + ": " + msg);
        return done(mod, KILN_NATIVE_RELOAD_INIT_FAILED, msg, true, false);
    }

private:
    static std::atomic<Engine*>& current_engine_slot() noexcept {
        static std::atomic<Engine*> slot{nullptr};
        return slot;
    }

    static void stamp_reload_tail(Generation& g, bool reload_enabled) noexcept {
        g.ctx.size = sizeof(KilnNativeContext);
        g.ctx.abi_version = KILN_NATIVE_ABI_VERSION;
        g.ctx.generation = g.number;
        g.ctx.reload_enabled = reload_enabled ? 1u : 0u;
        g.ctx.token = reload_enabled ? static_cast<void*>(&g) : nullptr;
        g.ctx.enter = reload_enabled ? &c_enter : nullptr;
        g.ctx.leave = reload_enabled ? &c_leave : nullptr;
        g.ctx.safe_point = reload_enabled ? &c_safe_point : nullptr;
        g.ctx.keep = &c_keep;
    }

    static void copy_cstr(char* dst, size_t cap, std::string_view src) noexcept {
        if (!dst || cap == 0) return;
        const size_t n = std::min(cap - 1, src.size());
        if (n) std::memcpy(dst, src.data(), n);
        dst[n] = '\0';
    }

    static std::string hex_u32(unsigned long v) {
        char buf[16];
        std::snprintf(buf, sizeof(buf), "0x%08lx", v);
        return buf;
    }

    double now_ms() const {
        if (env_.now_ms) return env_.now_ms(env_.ctx);
        using clock = std::chrono::steady_clock;
        return std::chrono::duration<double, std::milli>(clock::now().time_since_epoch()).count();
    }

    void logf(int level, const std::string& msg) const {
        if (env_.log) env_.log(env_.ctx, level, msg);
    }

    ModRecord* find_mod_locked(std::string_view id) {
        for (ModRecord& m : mods_)
            if (m.id == id) return &m;
        return nullptr;
    }

    const ModRecord* find_mod_locked(std::string_view id) const {
        for (const ModRecord& m : mods_)
            if (m.id == id) return &m;
        return nullptr;
    }

    static ModStatus snapshot_locked(const ModRecord& m) {
        ModStatus s;
        s.id = m.id;
        s.generation = m.generation;
        s.reload_enabled = m.reload_enabled;
        s.loaded = m.loaded;
        s.reload_count = m.reload_count;
        s.attempt_count = m.attempt_count;
        s.retained_modules = m.retained_modules;
        s.retained_image_bytes = m.retained_image_bytes;
        s.last_result = m.last_result;
        s.last_answer = m.last_answer;
        s.active_owner = m.active_owner;
        return s;
    }

    // M5: bounded non-blocking try_lock() + immediate unlock() barrier. Never calls blocking lock().
    bool quiesce_gate(ModRecord& mod) const {
        if (mod.gate.try_lock()) {
            mod.gate.unlock();
            return true;
        }
        const double start = now_ms();
        const double timeout = static_cast<double>(env_.quiescence_timeout_ms);
        const uint32_t sleep_ms = std::max<uint32_t>(1u, env_.quiescence_sleep_ms);
        for (uint32_t spin = 0;; ++spin) {
            if (spin < 64u) {
                std::this_thread::yield();
            } else {
                if (now_ms() - start >= timeout) return false;
                std::this_thread::sleep_for(std::chrono::milliseconds(sleep_ms));
            }
            if (mod.gate.try_lock()) {
                mod.gate.unlock();
                return true;
            }
            if (now_ms() - start >= timeout) return false;
        }
    }

    void invoke_resume(const ModRecord& mod, const Generation& gen1, const std::string& reason) const {
        if (!gen1.resume_fn || !env_.call_resume) return;
        unsigned long fault = 0;
        if (!env_.call_resume(env_.ctx, gen1.resume_fn, reason.c_str(), &fault)) {
            logf(KILN_LOG_ERROR, "native reload " + mod.id + ": kiln_mod_resume faulted (" + hex_u32(fault) +
                                     ") on generation " + std::to_string(gen1.number));
        }
    }

    Env env_;
    Engine* prev_engine_ = nullptr;
    hot_core::KeepStore keep_;

    std::mutex op_mu_;
    bool in_progress_ = false;
    std::string active_id_;

    mutable std::mutex meta_mu_;
    std::deque<ModRecord> mods_;
};

}  // namespace kiln::native_reload

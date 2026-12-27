// SPDX-License-Identifier: MIT
// gate: binder tick (the world clock and step every binder reads; the Gate turn runs here after each world's Pre)
#include "tick.h"
#include "tick_control.h"
#include "tick_corrections.h"
#include "tick_hold.h"
#include "tick_idle.h"
#include "tick_post.h"
#include "tick_recent.h"
#include "tick_stats.h"
#include "tick_watch.h"

#include <algorithm>
#include <atomic>
#include <chrono>
#include <condition_variable>
#include <string>
#include <thread>
#include <cstdio>
#include <cstring>
#include <memory>
#include <mutex>
#include <unordered_set>
#include <vector>

#include "api.h"
#include "game_functions/world.g.h"
#include "guard.h"
#include "image.h"
#include "log.h"
#include "registry.h"
#include "services/game_functions_host.h"
#include "services/gate_host.h"
#include "services/hooks_internal.h"
#include "services/hooks_chain.h"
#include "services/kiln_client.h"
#include "services/service.h"
#include "services/window_clock.h"
#include "sigdb.h"
#include "progress_state.h"
#include "worldinfo.h"

namespace kiln::tasks_svc {  // services/tasks.cpp: the server and client worlds' sessions and Post edges for kiln.tasks
void session_started(uint32_t world, uint32_t session);
void post_edge(uint32_t world, uint32_t session, uint64_t step);
void session_stopping(uint32_t world, uint32_t session);
void tick_hops(uint32_t world);  // the managed host's queued tick hops of that world, bounded, before its Pre
std::string running_text(double min_ms);  // mods' tasks whose body has run that long, for a log line; "" when none
// Issue #49: the task pool's diagnostics window for this line; false when the pool does not exist
// (the line then keeps its older shape). Never takes a pool lock. `world`: whose hop account the line
// carries; `apply_only`: that account alone (the pool-wide parts ride on the line that drives the mods).
bool tasks_window(uint32_t world, bool apply_only, kiln::tasks_stats::WindowSnapshot* out);
}  // namespace kiln::tasks_svc

namespace kiln::tick {
namespace {

constexpr int32_t kBasePriority = -1000000;  // below every other link: the tick is the innermost, see Link::install

// A kiln.hooks v2 raw link (owner 0 = "kiln"): `original` is the chain's continuation (the rest of the chain, then the
// game's function). Links live for the process, like the safetyhook hooks they replace.
struct Link {
    void* original = nullptr;
    KilnHandle handle = 0;
    template <class R, class... A>
    R call(A... a) const { return reinterpret_cast<R (*)(A...)>(original)(a...); }
    explicit operator bool() const { return handle != 0; }
    bool install(uintptr_t target, void* fn, const char* label) {
        if (!hooks::ensure_ready()) return false;
        hooks::chain::Order o;
        o.label = label;
        // The tick wraps the game's function itself, as it did when it was the first hook put on it: every link added
        // later (a service's, a mod's) runs before it.
        o.priority = kBasePriority;
        return hooks::chain::install_raw(0, target, o, fn, &original, &handle) == KILN_OK;
    }
};
Link g_hook;
Link g_destroy_hook;
bool g_installed = false;
bool g_lifecycle = false;
std::atomic<bool> g_faulted{false};

void disable(const char* where) {
    if (g_faulted.exchange(true)) return;
    // With lifecycle delivery stopped these pointers must not outlive the game's worlds.
    for (uint32_t kind = 0; kind < KILN_WORLD_KINDS; ++kind) worldinfo::set_world(kind, 0);
    KLOG_E("tick: exception in %s; tick delivery disabled until restart", where);
}
int64_t g_world_storage = 0;  // world -> entity storage (the sim step's first argument)
int64_t g_off_kind = 0, g_off_clock = 0, g_off_period = -1;
using WaitWorldJobsFn = void(__cdecl*)(uintptr_t world);
WaitWorldJobsFn g_wait_jobs = nullptr;

// The watch over hk_world_destroy's wait for a world's jobs (tick_watch.h): a thread started with the tick hook that only
// logs "still waiting" while that wait lasts (sparsely); it never ends the wait or frees anything. The same thread says
// when the server world's step stands still while a mod's task runs (StepWatch). It is native, so .NET never stops it.
WaitWatch g_wait_watch;
std::atomic<uint64_t> g_steps[KILN_WORLD_KINDS]{};
std::mutex g_watchdog_mu;
std::condition_variable g_watchdog_cv;
void wait_watchdog() {
    StepWatch steps;
    for (;;) {
        {
            std::unique_lock lock(g_watchdog_mu);
            g_watchdog_cv.wait_for(lock, std::chrono::milliseconds(250));
        }
        std::string line;
        if (g_wait_watch.due(now_ms(), &line)) KLOG_W("%s", line.c_str());
        const uint64_t step = g_steps[KILN_WORLD_SERVER].load(std::memory_order_relaxed);
        double still = 0;
        if (!steps.due(worldinfo::server_world() != 0, step, now_ms(), &still)) continue;
        // a second less: the task may have started within the last step, and this thread saw that step up to 250 ms late
        if (const std::string tasks = tasks_svc::running_text(still - 1000); !tasks.empty()) {
            steps.said();
            KLOG_W("%s", StepWatch::line(step, still, tasks).c_str());
        }
    }
}
bool g_post_warned = false;

thread_local uint32_t g_typed_pre = 0;
// kiln.internal.tickstats.host: the managed host's slowest handler in the step running on this thread, read when the step
// ends (account_worst). Each step starts it empty and gives an outer step on the same thread its own back at its end.
thread_local stats::HostSlow t_host_slow;
thread_local corrections::StepTop t_step_top;  // slowest handler in this step (even < 50 ms), for prediction_corrections
thread_local recent::Ring t_recent_slow;  // this thread's slow parts with when they ended (tickstats.host v4 slow_within)
struct HostSlowScope {
    const stats::HostSlow outer = t_host_slow;
    const corrections::StepTop outer_top = t_step_top;
    HostSlowScope() {
        t_host_slow.ms = t_host_slow.gc_ms = 0;
        t_step_top.clear();
    }
    ~HostSlowScope() {
        t_host_slow = outer;
        t_step_top = outer_top;
    }
};
struct TypedPreScope {
    bool active;
    explicit TypedPreScope(bool enabled) : active(enabled) { if (active) ++g_typed_pre; }
    ~TypedPreScope() { if (active) --g_typed_pre; }
};
std::atomic<DWORD> g_thread{0};  // the server world's thread (on_tick_thread)
std::mutex g_last_mutex;
KilnTickInfo g_last{};

uint64_t g_step = 0;
uint32_t g_prev_clock = 0;
double g_prev_start = 0;
stats::RecentGap g_gaps;  // the server world's longest recent gap (prediction_state); server world's thread
// The prediction world's rollbacks and the time of its steps, since boot (one writer: that world's thread; Kiln.Host's
// PredictionWatch reads them). A rollback is a step whose clock did not go forward: the game went back to a tick it had
// already run, and each replay has exactly one such step, its first.
std::atomic<uint64_t> g_rollbacks{0}, g_prediction_ns{0};
// Hosted-world rollback correction measurement (tick_corrections.h, tickstats.host v5): server thread records recent
// server steps into g_srv_steps; prediction thread compares server vs predicted local-player position and records
// corrections > 0.25 m into g_corr_acc; PredictionWatch drains g_corr_acc ~1 Hz on the server thread.
corrections::ServerStepRing g_srv_steps;
corrections::CorrectionAccumulator g_corr_acc;
corrections::PredictionTracker g_pred_corr;  // prediction world's thread only
uint32_t g_pred_local = 0;                   // client/prediction main thread only
bool g_pred_probe_faulted = false;           // main thread only: one-strike disable on game-read fault/unresolved
bool g_pred_tc_unavailable = false;          // main thread only: stop calling GetComponent if unresolved on this build
std::atomic<const KilnClientApi*> g_client_svc{nullptr};

uint64_t g_version = 0;
uint64_t g_post_gate_version = 0;
std::vector<std::shared_ptr<reg::TickSub>> g_pre, g_post;
PostGates g_post_gates;
std::vector<PostGate> g_post_gate_snap;
std::vector<uint8_t> g_post_pre_wanted;

// Off-tick background watcher for <kiln>/control/impacts (read-only "off" check for read_impact_pool).
// Heap-allocated once so DLL_PROCESS_DETACH never joins a thread under the loader lock on abnormal exit;
// normal exit calls tick::shutdown() from unload_run() to stop and join it cleanly.
std::atomic<ImpactControlWatcher*> g_impact_ctl{nullptr};

bool impact_control_off() noexcept {
    const ImpactControlWatcher* w = g_impact_ctl.load(std::memory_order_acquire);
    return w && w->is_off();
}

KilnResult KILN_CALL tick_post_set_gate(KilnHandle handle, KilnTickPostWantFn want, void* user) {
    if (handle == 0 || (handle & kHandleTag) != 0) return KILN_ERR_INVALID_ARGUMENT;
    if (!want) {
        g_post_gates.erase(handle);
        return reg::has_tick_sub(handle, KILN_TICK_POST) ? KILN_OK : KILN_ERR_NOT_FOUND;
    }
    if (!reg::has_tick_sub(handle, KILN_TICK_POST)) return KILN_ERR_NOT_FOUND;
    const KilnResult r = g_post_gates.set(handle, want, user, kHandleTag);
    if (r != KILN_OK) return r;
    // Double-check after storing so a concurrent unsubscribe / owner_revoke cannot leave an orphaned gate entry.
    if (!reg::has_tick_sub(handle, KILN_TICK_POST)) {
        g_post_gates.erase(handle);
        return KILN_ERR_NOT_FOUND;
    }
    return KILN_OK;
}

const KilnTickPostInternalApi kTickPostInternal = {
    {sizeof(KilnTickPostInternalApi), KILN_TICK_POST_INTERNAL_VERSION},
    &tick_post_set_gate,
};

struct Window {
    double start = 0;
    uint64_t steps = 0;
    uint64_t clock = 0;
    std::vector<float> step, pre, post, interval;
    std::vector<float> total;  // t3 - t0: the inclusive step (Pre + the game's step + Post), since fix-step-perf
    stats::Paused paused;  // the server world's paused gaps (tick_stats.h paused_gap), kept out of `interval`
    // since 0.2.0-dev.29, the parts of Pre and Post (tick_stats.h): the server world's job wait per step that waited, the
    // window services' end, and the worst step
    std::vector<float> wait;
    stats::Part wait_part, windows;
    stats::Worst worst;
    hooks::timing::Snapshot hook_start;         // this world's per-step baseline; numeric only on fast steps
    hooks::timing::Snapshot window_hook_start;  // this world's per-minute baseline; updated once a minute
    bool has_window_hook_start = false;
    uint64_t rollbacks = 0;  // the prediction world only
};
// A new window. The vectors keep their capacity: after the first minute a step allocates nothing for its numbers.
void reset(Window& w, bool reset_window_hooks = true) {
    w.start = 0;
    w.steps = 0;
    w.clock = 0;
    w.rollbacks = 0;
    for (auto* v : {&w.step, &w.pre, &w.post, &w.interval, &w.wait, &w.total}) v->clear();
    w.paused = stats::Paused{};
    w.wait_part = stats::Part{};
    w.windows = stats::Part{};
    stats::reset(w.worst);
    if (reset_window_hooks) w.has_window_hook_start = false;
}
Window g_win;
stats::Subs g_slots;  // the server world's subscribers' times (tick thread), parallel to g_pre / g_post
std::FILE* g_stats = nullptr;
std::mutex g_stats_mutex;  // the server and the client worlds write tick-stats.jsonl from different threads

const char* kKindName[KILN_WORLD_KINDS] = {"server", "prediction", "client"};

// ---- world sessions (all kinds) ----
std::atomic<uint32_t> g_sessions[KILN_WORLD_KINDS]{};
std::atomic<DWORD> g_kind_thread[KILN_WORLD_KINDS]{};
std::atomic<int64_t> g_last_step_ms[KILN_WORLD_KINDS]{};
std::atomic<uint32_t> g_generation{0};
IdleGate g_idle;  // KilnApi.run_idle (tick_idle.h): a new world's publication waits for an idle fn running

// ---- subscribers of client-side kinds and of world events (the registry keeps the server world's) ----
struct Sub {
    KilnHandle handle = 0;
    KilnOwner owner = 0;
    uint32_t kind = 0;
    int phase = -1;  // KILN_TICK_PRE / KILN_TICK_POST; -1 = world events
    KilnTickFn tick = nullptr;
    KilnWorldEventFn event = nullptr;
    void* user = nullptr;
    std::atomic<bool> live{true};
    bool suspended = false;  // under g_sub_mutex: paused during native-mod reload
};
std::mutex g_sub_mutex;
std::vector<std::shared_ptr<Sub>> g_subs;
std::atomic<uint64_t> g_sub_version{1};
KilnHandle g_next_sub = 1;

struct Task {
    KilnOwner owner;
    KilnTaskFn fn;
    void* user;
};
std::mutex g_task_mutex;
std::vector<Task> g_tasks[KILN_WORLD_KINDS];  // [0] unused: the server world uses the registry's queue
std::atomic<size_t> g_task_count[KILN_WORLD_KINDS]{};
std::unordered_set<KilnOwner> g_suspended_task_owners;  // under g_task_mutex

// Per client-side kind, touched only on that world's thread.
struct KindState {
    uintptr_t world = 0;
    uint64_t sub_version = 0, reg_version = 0;
    std::vector<std::shared_ptr<Sub>> pre, post;
    uint32_t prev_clock = 0;
    double prev_start = 0;
    uint64_t step = 0;
    Window win;
    stats::Subs slots;  // parallel to pre / post
};
KindState g_kind[KILN_WORLD_KINDS];
uintptr_t g_server_world_seen = 0;  // tick thread

int64_t now_i() { return static_cast<int64_t>(now_ms()); }

float pct(std::vector<float>& v, double q) {
    if (v.empty()) return 0;
    const size_t k = std::min(v.size() - 1, static_cast<size_t>(q * static_cast<double>(v.size())));
    std::nth_element(v.begin(), v.begin() + static_cast<ptrdiff_t>(k), v.end());
    return v[k];
}

float maxof(const std::vector<float>& v) { return v.empty() ? 0 : *std::max_element(v.begin(), v.end()); }

// Which part of the kiln.tasks window (issue #49) a tick-stats line carries: none (the prediction world), the whole
// window with this world's hop account (the server world; a joined client's client world), or that account alone (a
// hosting client's client world: the pool-wide parts are on its server line).
enum class TasksPart { None, Whole, ApplyOnly };

// since 0.2.0-dev.29.19 (inbox 116): the world's impact memory pool for the line (tick_stats.h ImpactPool): five guarded
// reads through sigdb's impact.pool offsets (the ones kiln.abilities' impact pool watch uses), once a minute on the world's
// thread, no allocation. False (the line keeps its older shape) on a build without them, for the prediction world (no
// singletons), with kiln/control/impacts saying "off", or on a fault.
bool read_impact_pool(uint32_t kind, stats::ImpactPool* out) {
    struct Offsets {
        int64_t used = -1, cap = -1, pool = -1, live = -1, peak = -1;
    };
    static const Offsets o = [] {  // once, thread-safe (the server and the client worlds write lines on two threads)
        Offsets x;
        if (!sigdb::feature("impact.pool") || !sigdb::constant("impact/alloc.used", &x.used) ||
            !sigdb::constant("impact/alloc.capacity", &x.cap) || !sigdb::constant("impact/sys.pool", &x.pool) ||
            !sigdb::constant("impact/pool.live", &x.live) || !sigdb::constant("impact/pool.peak", &x.peak))
            x.used = -1;
        return x;
    }();
    const int64_t used = o.used, cap = o.cap, pool = o.pool, live = o.live, peak = o.peak;
    if (used < 0 || kind == KILN_WORLD_PREDICTION) return false;
    if (impact_control_off()) return false;
    const uintptr_t world = worldinfo::world(kind);
    const uintptr_t sys = world ? worldinfo::singleton(world, "impact::ImpactSystem") : 0;
    uintptr_t alloc = 0;
    uint64_t up[2] = {};
    if (!sys || !guard::copy(&alloc, sys, 8) || !alloc || !guard::copy(up, alloc + static_cast<uintptr_t>(used), 16) ||
        !guard::copy(&out->capacity, alloc + static_cast<uintptr_t>(cap), 8) ||
        !guard::copy(&out->live, sys + static_cast<uintptr_t>(pool + live), 8) ||
        !guard::copy(&out->live_peak, sys + static_cast<uintptr_t>(pool + peak), 8))
        return false;
    out->used = up[0];
    out->peak = up[1];
    return stats::impact_pool_sane(*out);
}

// ---- kiln.internal.tickstats (tickstats_internal.h): the sections Kiln's own services add to the server world's line ----
// add/remove from any thread; the sections run once a minute on the server world's thread while its line is written.
// g_section_calls is held while they run, so remove_section returns only when none of its calls is running.
struct Section {
    KilnHandle handle = 0;
    KilnOwner owner = 0;
    std::string key;
    KilnTickStatsSectionFn fn = nullptr;
    void* user = nullptr;
};
std::mutex g_section_calls;  // before g_sections_mu, never the other way round
std::mutex g_sections_mu;
std::vector<Section> g_sections;
KilnHandle g_next_section = 1;
constexpr size_t kSectionCap = 8192;  // one section's text at most (a larger one is left out of the line)

KilnResult KILN_CALL tickstats_add(KilnOwner owner, const char* key, KilnTickStatsSectionFn fn, void* user, KilnHandle* out) {
    if (!key || !fn || !out) return KILN_ERR_INVALID_ARGUMENT;
    const std::string k(key, strnlen(key, 64));
    if (!stats::section_key_ok(k)) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lock(g_sections_mu);
    for (const Section& s : g_sections)
        if (s.key == k) return KILN_ERR_INVALID_ARGUMENT;  // one section per key
    Section s;
    s.handle = g_next_section++;
    s.owner = owner;
    s.key = k;
    s.fn = fn;
    s.user = user;
    g_sections.push_back(std::move(s));
    *out = g_sections.back().handle;
    KLOG_I("tick stats: section \"%s\" added by %s (on the server world's tick-stats.jsonl line)", k.c_str(),
           reg::owner_name(owner).c_str());
    return KILN_OK;
}

KilnResult KILN_CALL tickstats_remove(KilnHandle handle) {
    std::lock_guard calls(g_section_calls);  // waits for a line being written
    std::lock_guard lock(g_sections_mu);
    for (auto it = g_sections.begin(); it != g_sections.end(); ++it)
        if (it->handle == handle) {
            g_sections.erase(it);
            return KILN_OK;
        }
    return KILN_ERR_NOT_FOUND;
}

const KilnTickStatsInternalApi kTickStatsInternal = {
    {sizeof(KilnTickStatsInternalApi), KILN_TICKSTATS_INTERNAL_VERSION},
    &tickstats_add,
    &tickstats_remove,
};

// kiln.internal.tickstats.host v2: lock-free native hold stack and last-slow snapshot for the server world.
hold::NativeHoldState g_hold;
hold::LastSlowState g_last_slow;
thread_local uint32_t t_server_step_depth = 0;

struct ServerStepAttributionScope {
    uint32_t saved_hold_depth = 0;
    ServerStepAttributionScope() noexcept {
        if (t_server_step_depth == 0) {
            g_hold.clear();  // unwind any leaked between-step hold (e.g. SEH fault during serverSaveTick)
            saved_hold_depth = 0;
        } else {
            saved_hold_depth = g_hold.depth();
        }
        ++t_server_step_depth;
    }
    ~ServerStepAttributionScope() noexcept {
        --t_server_step_depth;
        g_hold.unwind_to(saved_hold_depth);
        if (t_server_step_depth == 0) g_last_slow.publish(t_host_slow.name, t_host_slow.len, t_host_slow.ms);
    }
    ServerStepAttributionScope(const ServerStepAttributionScope&) = delete;
    ServerStepAttributionScope& operator=(const ServerStepAttributionScope&) = delete;
};

// kiln.internal.tickstats.host note_slow: during a world's step, copies into this thread's step (no lock, no
// allocation); on the server world's thread between steps (e.g. voxel_save during serverSaveTick after SimStep
// returns), updates g_last_slow directly without dirtying t_host_slow.
void KILN_CALL tickstats_note_slow(const char* name, size_t len, float ms) {
    t_recent_slow.note(name, len, ms, now_ms());
    if (t_server_step_depth == 0 && on_tick_thread() && worldinfo::server_world() != 0) {
        g_last_slow.note(name, len, ms);
        return;
    }
    stats::note(t_host_slow, name, len, ms);
    t_step_top.note(name, len, ms);
}

uint64_t KILN_CALL tickstats_enter_hold(const char* name, size_t len) {
    if (!on_tick_thread() || !worldinfo::server_world()) return 0;
    return g_hold.enter(name, len);
}

void KILN_CALL tickstats_leave_hold(uint64_t token) {
    if (token == 0 || !on_tick_thread()) return;
    g_hold.leave(token);
}

size_t KILN_CALL tickstats_current_hold(char* out, size_t cap) { return g_hold.current(out, cap); }

size_t KILN_CALL tickstats_last_slow(char* out, size_t cap, float* ms_out) {
    return g_last_slow.read_for_thread(t_server_step_depth > 0 && on_tick_thread(), t_host_slow.name, t_host_slow.len,
                                       t_host_slow.ms, out, cap, ms_out);
}

KilnResult KILN_CALL tickstats_prediction_state(KilnPredictionState* out) {
    if (!out || out->size < sizeof(KilnPredictionState)) return KILN_ERR_INVALID_ARGUMENT;
    if (!on_tick_thread()) return KILN_ERR_WRONG_THREAD;  // g_gaps is that thread's
    out->reserved = 0;
    out->server_steps = g_steps[KILN_WORLD_SERVER].load(std::memory_order_relaxed);
    out->client_steps = g_steps[KILN_WORLD_CLIENT].load(std::memory_order_relaxed);
    out->prediction_steps = g_steps[KILN_WORLD_PREDICTION].load(std::memory_order_relaxed);
    out->rollbacks = g_rollbacks.load(std::memory_order_relaxed);
    out->prediction_ns = g_prediction_ns.load(std::memory_order_relaxed);
    g_gaps.get(now_ms(), &out->gap_max_ms, &out->gap_age_ms);
    return KILN_OK;
}

void KILN_CALL tickstats_note_gc(float ms) { stats::note_gc(t_host_slow, ms); }

size_t KILN_CALL tickstats_slow_within(float age_ms, char* out, size_t cap, float* ms_out) {
    return t_recent_slow.longest(now_ms() - age_ms, out, cap, ms_out);
}

void KILN_CALL tickstats_note_step_top(const char* name, size_t len, float ms) { t_step_top.note(name, len, ms); }

KilnResult KILN_CALL tickstats_prediction_corrections(KilnPredictionCorrections* out) {
    if (!out || out->size < sizeof(KilnPredictionCorrections)) return KILN_ERR_INVALID_ARGUMENT;
    if (!on_tick_thread()) return KILN_ERR_WRONG_THREAD;
    const corrections::CorrectionSummary s = g_corr_acc.take();
    out->count = s.count;
    out->max_m = s.max_m;
    out->server_step_ms = s.server_step_ms;
    out->server_gap_ms = s.server_gap_ms;
    out->handler_ms = s.handler_ms;
    out->handler_len = s.handler_len;
    out->reserved = 0;
    std::memcpy(out->handler, s.handler, sizeof out->handler);
    return KILN_OK;
}

const KilnTickStatsHostApi kTickStatsHost = {
    {sizeof(KilnTickStatsHostApi), KILN_TICKSTATS_HOST_VERSION},
    &tickstats_note_slow,
    &tickstats_enter_hold,
    &tickstats_leave_hold,
    &tickstats_current_hold,
    &tickstats_last_slow,
    &tickstats_prediction_state,
    &tickstats_note_gc,
    &tickstats_slow_within,
    &tickstats_note_step_top,
    &tickstats_prediction_corrections,
};

// Client/prediction main thread: reads local player entity id from kiln.client once per frame while hosting.
uint32_t refresh_pred_local() noexcept {
    const KilnClientApi* c = g_client_svc.load(std::memory_order_acquire);
    if (!c) {
        c = static_cast<const KilnClientApi*>(svc::find(KILN_CLIENT_SERVICE, 1));
        if (!c || !c->state) return 0;
        g_client_svc.store(c, std::memory_order_release);
    }
    KilnClientState st{};
    st.size = sizeof st;
    if (c->state(&st) != KILN_OK || !(st.flags & KILN_CLIENT_LOCAL_PLAYER)) return 0;
    return st.local_player;
}

// Client/prediction main thread: reads the local player's 32.32 fixed-point position from prediction storage via
// world.getEntityTransform (unhooked: never triggers mod hooks on the prediction world). One-strike disable on fault
// or unresolved symbol.
bool read_pred_pos(uintptr_t world, uint32_t entity, int64_t pos[3]) noexcept {
    const KilnGateFunctionsApi* gf_api = gate::game_functions::table();
    if (!gf_api || !world || !entity) return false;
    const auto r = gate::functions::world::getEntityTransform::call_unhooked(gf_api, 0, reinterpret_cast<void*>(world), entity);
    if (r.status == KILN_GF_ERR_FAULTED || r.status == KILN_ERR_UNAVAILABLE) {
        g_pred_probe_faulted = true;
        KLOG_W("prediction corrections: GetEntityTransform %s on the prediction world; position measurement disabled",
               r.status == KILN_GF_ERR_FAULTED ? "faulted" : "is unavailable");
        return false;
    }
    if (!r.ok() || !r.value) return false;
    if (!guard::copy(pos, reinterpret_cast<uintptr_t>(r.value), 3 * sizeof(int64_t))) {
        g_pred_probe_faulted = true;
        KLOG_W("prediction corrections: reading local player transform faulted; position measurement disabled");
        return false;
    }
    return corrections::coords_sane(pos);
}

// Client/prediction main thread: reads keen::ecs::TeleportCount (first byte) from prediction storage via world.getComponent.
// Only called once per entity to seed the baseline and lazily when a Pre correction exceeds 0.25 m.
bool read_pred_tc(uintptr_t world, uint32_t entity, uint8_t* out) noexcept {
    if (g_pred_tc_unavailable) return false;
    const KilnGateFunctionsApi* gf_api = gate::game_functions::table();
    if (!gf_api || !world || !entity || !out) return false;
    struct Slice {
        const void* ptr;
        uint64_t size;
    } s{nullptr, 0};
    const auto r = gate::functions::world::getComponent::call_unhooked(gf_api, 0, &s, reinterpret_cast<void*>(world),
                                                                       corrections::kTeleportCountHash, entity);
    if (r.status == KILN_GF_ERR_FAULTED) {
        g_pred_probe_faulted = true;
        KLOG_W("prediction corrections: GetComponent(TeleportCount) faulted; position measurement disabled");
        return false;
    }
    if (r.status == KILN_ERR_UNAVAILABLE) {
        g_pred_tc_unavailable = true;
        return false;
    }
    if (!r.ok() || !s.ptr || s.size < 1) return false;
    return guard::copy(out, reinterpret_cast<uintptr_t>(s.ptr), 1);
}

// Server thread: records this completed server step and its dominant contributor into g_srv_steps (no allocation, no
// owner-name lookup: uses cached hold_label on subscribers and t_step_top from managed PreTiming).
void record_server_step_ring(double end_ms, float total_ms, float gap_ms, float step_ms, float wait_ms,
                             bool post_ran) noexcept {
    constexpr std::string_view kHostLabel = "kiln service host";
    float host_ms = 0.0f, native_ms = 0.0f;
    std::string_view native_label;
    auto scan = [&](const std::vector<std::shared_ptr<reg::TickSub>>& subs, const std::vector<stats::Slot>& slots) {
        const size_t n = std::min(subs.size(), slots.size());
        for (size_t i = 0; i < n; ++i) {
            const float cur = slots[i].cur;
            if (!(cur > 0.0f)) continue;
            const std::string_view label = subs[i]->hold_label;
            if (label == kHostLabel) {
                if (cur > host_ms) host_ms = cur;
            } else if (cur > native_ms) {
                native_ms = cur;
                native_label = label;
            }
        }
    };
    scan(g_pre, g_slots.pre);
    if (post_ran) scan(g_post, g_slots.post);
    const corrections::Dominant dom = corrections::pick_dominant(
        step_ms, wait_ms, native_ms, native_label, host_ms, t_step_top, t_host_slow.name, t_host_slow.len, t_host_slow.ms);
    g_srv_steps.record(end_ms, total_ms, gap_ms, dom.ms, dom.name, dom.len);
}

// The sections for the server world's line (write_line), in the order they were added. A section that throws, returns
// nothing or more than the buffer, or whose owner is gone, is left out; section_ok checks the text when it is written.
void collect_sections(std::vector<std::pair<std::string, std::string>>& out) {
    std::lock_guard calls(g_section_calls);
    std::vector<Section> list;
    {
        std::lock_guard lock(g_sections_mu);
        list = g_sections;
    }
    if (list.empty()) return;
    std::string buf(kSectionCap, '\0');
    for (const Section& s : list) {
        if (s.owner && !reg::owner_alive(s.owner)) continue;
        size_t n = 0;
        try {
            n = s.fn(buf.data(), buf.size(), s.user);
        } catch (...) {
            n = 0;
        }
        if (n == 0 || n > buf.size()) continue;
        out.emplace_back(s.key, std::string(buf.data(), n));
    }
}

// One tick-stats.jsonl line of the window (write_window), the kiln.tasks part collected here, once a minute, never on
// a step.
void write_line(Window& w, const stats::Subs& slots, const char* world, double span, size_t pre_subs, size_t post_subs,
                bool waits, TasksPart tasks, uint32_t kind) {
    SYSTEMTIME t;
    GetLocalTime(&t);
    stats::Line l;
    l.year = t.wYear;
    l.month = t.wMonth;
    l.day = t.wDay;
    l.hour = t.wHour;
    l.minute = t.wMinute;
    l.second = t.wSecond;
    l.world = world;
    l.steps = static_cast<unsigned long long>(w.steps);
    l.rate = w.steps * 1000.0 / span;
    l.clock_rate = w.clock * 1000.0 / span;
    l.step = {pct(w.step, 0.5), pct(w.step, 0.99), maxof(w.step)};
    l.pre = {pct(w.pre, 0.5), pct(w.pre, 0.99), maxof(w.pre)};
    l.post = {pct(w.post, 0.5), pct(w.post, 0.99), maxof(w.post)};
    l.interval = {pct(w.interval, 0.5), pct(w.interval, 0.99), maxof(w.interval)};
    if (!w.total.empty()) {
        double sum = 0;
        for (float x : w.total) sum += x;
        l.has_total = true;
        l.total_mean = sum / static_cast<double>(w.total.size());
        l.total = {pct(w.total, 0.5), pct(w.total, 0.99), maxof(w.total)};
    }
    l.paused = w.paused;
    l.pre_count = pre_subs;
    l.post_count = post_subs;
    l.waits = waits;
    l.wait = {pct(w.wait, 0.5), pct(w.wait, 0.99), maxof(w.wait)};
    l.wait_part = w.wait_part;
    l.windows = w.windows;
    l.has_rollbacks = kind == KILN_WORLD_PREDICTION;
    l.rollbacks = w.rollbacks * 1000.0 / span;
    auto name = [](uint64_t owner) { return reg::owner_name(owner); };
    l.post_subs = stats::by_owner(slots.post, slots.gone_post, name);
    l.pre_subs = stats::by_owner(slots.pre, slots.gone_pre, name);
    stats::top(l.pre_subs, stats::kPreTop);
    if (w.worst.total >= 0) {
        l.has_worst = true;
        l.worst_pre = w.worst.pre;
        l.worst_step = w.worst.step;
        l.worst_post = w.worst.post;
        l.worst_wait = w.worst.wait;
        l.worst_windows = w.worst.windows;
        l.worst_hour = w.worst.hour;
        l.worst_minute = w.worst.minute;
        l.worst_second = w.worst.second;
        l.worst_milli = w.worst.milli;
        l.slow_hooks = w.worst.slow_hooks;
        l.worst_host_slow = w.worst.host_slow;
        l.worst_post_subs = stats::by_owner(w.worst.post_subs, name);
        l.worst_pre_subs = stats::by_owner(w.worst.pre_subs, name);
        stats::top(l.worst_pre_subs, stats::kPreTop);
    }
    if (tasks != TasksPart::None) l.has_tasks = tasks_svc::tasks_window(kind, tasks == TasksPart::ApplyOnly, &l.tasks);
    if (tasks == TasksPart::Whole && w.has_window_hook_start)
        l.window_hooks = hooks::chain::window_handlers(w.window_hook_start);
    l.has_impact = read_impact_pool(kind, &l.impact);
    if (kind == KILN_WORLD_SERVER) collect_sections(l.sections);  // kiln.internal.tickstats: the server world's line only
    const std::string line = stats::format(l);
    {
        std::lock_guard lock(g_stats_mutex);
        if (g_stats) {
            std::fputs(line.c_str(), g_stats);
            std::fflush(g_stats);
        }
    }
}

// Writes one tick-stats.jsonl line when the window spans 60 s (the line: tick_stats.h). `world` names the kind on a client
// ("server", ...); null on a dedicated server, whose lines keep their original shape. `waits`: this world's Post waits for
// its jobs (the server world with WaitWorldJobs), so the line has the wait and the window services' end. Owner names are
// looked up here, once a minute, not on each step.
void write_window(Window& w, stats::Subs& slots, const char* world, size_t pre_subs, size_t post_subs, bool waits,
                  TasksPart tasks = TasksPart::None, uint32_t kind = KILN_WORLD_SERVER) {
    const double now = now_ms();
    if (w.start == 0) w.start = now;
    const double span = now - w.start;
    if (span < 60000.0) return;
    bool keep_hook_baseline = false;
    try {  // a line that cannot be built (out of memory) is skipped; it never stops the tick
        write_line(w, slots, world, span, pre_subs, post_subs, waits, tasks, kind);
        keep_hook_baseline = (tasks == TasksPart::Whole && w.has_window_hook_start);
    } catch (...) {
    }
    reset(w, !keep_hook_baseline);
    stats::clear(slots);
    w.start = now;
}

// The step's numbers into its window: the worst step keeps its breakdown and the local time it ended.
void account_worst(Window& w, const stats::Subs& slots, float pre, float step, float post, float wait, float windows,
                   bool post_ran) {
    // After a slow step every handler call is timed exactly for a while (1-in-32 sampling books an unsampled stall at
    // the handler's usual time): a hitch that recurs is attributed by slowHooks from the next slow step on.
    if (pre + step + post > hooks::timing::kSlowStepMs) hooks::timing::force_exact(hooks::timing::kExactStepsAfterSlow);
    else hooks::timing::step_done();
    if (!stats::beat(w.worst, pre, step, post, wait, windows, slots, post_ran)) return;
    w.worst.slow_hooks = hooks::chain::slow_handlers(w.hook_start, pre + step + post);
    w.worst.host_slow = t_host_slow;  // a fixed-size copy: Kiln.Host's slowest handler of this step, if it named one
    SYSTEMTIME t;
    GetLocalTime(&t);
    w.worst.hour = t.wHour;
    w.worst.minute = t.wMinute;
    w.worst.second = t.wSecond;
    w.worst.milli = t.wMilliseconds;
}

// ---- world events ----
struct EventCall {
    const Sub* sub;
    const KilnWorldEvent* ev;
};
void KILN_CALL call_event(void* p) {
    auto* c = static_cast<EventCall*>(p);
    c->sub->event(c->ev, c->sub->user);
}

void dispatch_event(uint32_t event, uint32_t kind, uintptr_t world, uint32_t session, KilnOwner recipient = 0) {
    std::vector<std::shared_ptr<Sub>> subs;
    {
        std::lock_guard lock(g_sub_mutex);
        for (auto& s : g_subs)
            if (s->phase < 0 && (!recipient || s->owner == recipient) && s->live.load(std::memory_order_acquire))
                subs.push_back(s);
    }
    if (subs.empty()) return;
    KilnWorldEvent ev{sizeof(KilnWorldEvent), event, kind, session, world};
    for (auto& s : subs) {
        if (!s->live.load(std::memory_order_acquire) || !reg::owner_alive(s->owner)) continue;
        EventCall c{s.get(), &ev};
        unsigned long code = 0;
        if (!guard::task(&call_event, &c, &code)) {
            remove(s->handle);
            KLOG_E("world event subscriber of '%s' faulted (0x%08lx) and was removed",
                   reg::owner_name(s->owner).c_str(), code);
        }
    }
}

// First step of a world we have not seen (a new world pointer of this kind): a new session.
void begin_world(uint32_t kind, uintptr_t world) {
    const uintptr_t old = worldinfo::world(kind);
    const uint32_t session = g_sessions[kind].fetch_add(1) + 1;
    if (kind == KILN_WORLD_SERVER) {
        g_thread.store(GetCurrentThreadId(), std::memory_order_release);
        g_gaps = stats::RecentGap{};
        g_hold.clear();
        g_last_slow.clear();
        g_srv_steps.clear();
        g_corr_acc.clear();
    } else if (kind == KILN_WORLD_PREDICTION) {
        g_pred_corr.reset();
        g_pred_local = 0;
    } else if (kind == KILN_WORLD_CLIENT) {
        g_pred_local = 0;
    }
    g_idle.publish([&] { worldinfo::set_world(kind, world); });  // after a running run_idle fn, before anything else
    if (session > 1) {  // tick-stats windows per session: a window must not span the main menu between two worlds
        if (kind == KILN_WORLD_SERVER) {
            reset(g_win);
            stats::clear(g_slots);
        } else {
            reset(g_kind[kind].win);
            stats::clear(g_kind[kind].slots);
        }
    }
    g_kind_thread[kind].store(GetCurrentThreadId());
    g_generation.fetch_add(1);
    if (kind == KILN_WORLD_SERVER) window_clock::world_started();  // a new world epoch, before any subscriber hears of it
    if (kind == KILN_WORLD_SERVER && session == 1) KLOG_I("tick: first server-world step on thread %lu", GetCurrentThreadId());
    // progress.json: the game's first world (any kind): a dedicated server without .NET is ready here, and so is a client
    // whose main menu mark never came (progress_file.h, Mark::world_started; later worlds change nothing)
    if (session == 1) progress_state::mark(3);
    KLOG_I("tick: %s world 0x%llx started (session %u, thread %lu%s)", kKindName[kind],
           static_cast<unsigned long long>(world), session, GetCurrentThreadId(),
           old ? "; the previous one stopped without a destroy event" : "");
    if (kind == KILN_WORLD_SERVER || kind == KILN_WORLD_CLIENT) tasks_svc::session_started(kind, session);
    dispatch_event(KILN_WORLD_STARTED, kind, world, session);
}

// ---- server world (kind 0) ----
// Runs the subscribers in order, each one's time into its slot (`slots` is parallel to `subs`; one clock read per
// subscriber: each end is the next one's start, `t` the first start).
void run(std::vector<std::shared_ptr<reg::TickSub>>& subs, std::vector<stats::Slot>& slots, const KilnTickInfo& info,
         double t) {
    const bool timed = slots.size() == subs.size();
    for (size_t i = 0; i < subs.size(); ++i) {
        auto& s = subs[i];
        if (!s->live.load(std::memory_order_acquire)) {
            if (timed) slots[i].cur = 0;
            continue;
        }
        unsigned long code = 0;
        bool ok = false;
        {
            const hold::HoldGuard hold(g_hold, s->hold_label.data(), s->hold_label.size());
            ok = guard::tick(s->fn, &info, s->user, &code);
        }
        if (!ok) {
            s->live.store(false);
            reg::remove(s->handle);
            KLOG_E("tick subscriber of '%s' faulted (0x%08lx) and was removed", reg::owner_name(s->owner).c_str(),
                   code);
        }
        const double e = now_ms();
        if (timed) {
            slots[i].cur = static_cast<float>(e - t);
            slots[i].part.add(slots[i].cur);
        }
        t = e;
    }
}

struct PostWantCall {
    KilnTickPostWantFn fn;
    const KilnTickInfo* info;
    void* user;
    uint32_t out;
};
void KILN_CALL run_post_want(void* p) {
    auto* c = static_cast<PostWantCall*>(p);
    c->out = c->fn(c->info, c->user);
}
bool call_post_want(KilnTickPostWantFn fn, const KilnTickInfo* info, void* user, uint32_t* out, unsigned long* code) {
    PostWantCall c{fn, info, user, 0};
    if (guard::task(&run_post_want, &c, code)) {
        *out = c.out;
        return true;
    }
    *out = 0;
    return false;
}

void fault_post_sub(std::shared_ptr<reg::TickSub>& s, unsigned long code, const char* what) {
    s->live.store(false);
    g_post_gates.erase(s->handle);
    reg::remove(s->handle);
    KLOG_E("%s of '%s' faulted (0x%08lx) and was removed", what, reg::owner_name(s->owner).c_str(), code);
}

// Runs server-world Post subscribers in order, skipping gated subscribers that report no Post work on this step.
void run_post(std::vector<std::shared_ptr<reg::TickSub>>& subs, std::vector<stats::Slot>& slots,
              const KilnTickInfo& info, double t) {
    const bool timed = slots.size() == subs.size();
    unsigned long want_code = 0;
    for (size_t i = 0; i < subs.size(); ++i) {
        auto& s = subs[i];
        bool gate_faulted = false;
        const bool run_this = should_run_post_sub(
            i, s, g_post_gate_snap, g_post_pre_wanted, info,
            [&](KilnTickPostWantFn fn, const KilnTickInfo* ti, void* user, uint32_t* out) {
                want_code = 0;
                return call_post_want(fn, ti, user, out, &want_code);
            },
            [&](size_t idx) {
                gate_faulted = true;
                fault_post_sub(subs[idx], want_code, "tick Post demand gate");
            });
        if (!run_this) {
            if (timed) slots[i].cur = 0;
            if (gate_faulted) t = now_ms();
            continue;
        }
        unsigned long code = 0;
        bool ok = false;
        {
            const hold::HoldGuard hold(g_hold, s->hold_label.data(), s->hold_label.size());
            ok = guard::tick(s->fn, &info, s->user, &code);
        }
        if (!ok) {
            fault_post_sub(s, code, "tick subscriber");
        }
        const double e = now_ms();
        if (timed) {
            slots[i].cur = static_cast<float>(e - t);
            slots[i].part.add(slots[i].cur);
        }
        t = e;
    }
}

void sync_post_gates() {
    const uint64_t gv = g_post_gates.version();
    if (gv == g_post_gate_version && g_post_gate_snap.size() == g_post.size()) return;
    g_post_gate_version = g_post_gates.snapshot(g_post, g_post_gate_snap, nullptr);
    g_post_pre_wanted.assign(g_post.size(), 0);
}

// The Gate turn of one world (kiln.gate). A fault inside it is the Gate's: logged once, and the step goes on (the Gate's
// own binder calls are guarded; this catches what is left), never the tick's disable().
void gate_turn(uint32_t kind, uint64_t step) {
    static std::atomic<bool> warned{false};
    try {
        gate::turn(kind, step);
    } catch (const std::exception& e) {
        if (!warned.exchange(true)) KLOG_E("tick: the Gate turn threw (%s); the step goes on", e.what());
    } catch (...) {
        if (!warned.exchange(true)) KLOG_E("tick: the Gate turn threw; the step goes on");
    }
}

uintptr_t server_step(uintptr_t storage, uintptr_t ticked, uintptr_t r8, uintptr_t r9) {
    const double t0 = now_ms();
    KilnTickInfo info{};
    const HostSlowScope host_slow;  // Kiln.Host has named no slow handler in this step yet
    const ServerStepAttributionScope step_attr;
    try {
        hooks::chain::timing_snapshot(g_win.hook_start);
        TypedPreScope safe(true);
        const uintptr_t world = storage - static_cast<uintptr_t>(g_world_storage);
        // A new world, or the same address again after the game destroyed the previous one (allocator reuse).
        bool fresh = false;
        if (world != g_server_world_seen || worldinfo::server_world() != world) {
            g_server_world_seen = world;
            begin_world(KILN_WORLD_SERVER, world);
            fresh = true;
        }
        if (!g_win.has_window_hook_start) {
            g_win.window_hook_start = g_win.hook_start;
            g_win.has_window_hook_start = true;
        }
        const uint64_t v = reg::version();
        if (v != g_version) {
            KilnHandle watermark = 0;
            auto next_post = reg::tick_subs(KILN_TICK_POST, &watermark);
            g_post_gates.prune_before(watermark, next_post);
            g_pre = reg::tick_subs(KILN_TICK_PRE);
            g_post = std::move(next_post);
            stats::rebind(g_slots.pre, g_slots.gone_pre, g_pre);
            stats::rebind(g_slots.post, g_slots.gone_post, g_post);
            stats::reserve(g_win.worst, g_slots);
            g_post_gate_version = g_post_gates.snapshot(g_post, g_post_gate_snap, nullptr);
            g_post_pre_wanted.assign(g_post.size(), 0);
            g_version = v;
        } else {
            sync_post_gates();
        }
        reg::drain_posts();
        info.size = sizeof info;
        info.world_kind = 0;
        info.step = ++g_step;
        info.clock = *reinterpret_cast<const uint32_t*>(storage + g_off_clock);
        // A new world's clock restarts (a client hosting again): no delta across worlds, none backwards.
        info.clock_delta = (g_step == 1 || fresh || info.clock < g_prev_clock) ? 0 : info.clock - g_prev_clock;
        info.clock_period = g_off_period >= 0 ? *reinterpret_cast<const int64_t*>(storage + g_off_period) : 0;
        info.wall_delta_ms = (g_step == 1 || fresh) ? 0 : t0 - g_prev_start;
        g_steps[0].store(g_step, std::memory_order_relaxed);
        g_last_step_ms[0].store(static_cast<int64_t>(t0), std::memory_order_relaxed);
        {
            std::lock_guard lock(g_last_mutex);
            g_last = info;
        }
        window_clock::pre(info.step);
        tasks_svc::tick_hops(KILN_WORLD_SERVER);  // kiln.tasks: the managed host's tick hops (budgeted), before Pre
        run(g_pre, g_slots.pre, info, now_ms());
        // After the last Pre subscriber: the Gate turn (kiln.gate: the writes and holds queued for this world, applied
        // on its thread before the step; services/gate_service.cpp), then the window services sample the world
        // (kiln_window_clock.h, phase 2), then Sim.
        gate_turn(KILN_WORLD_SERVER, info.step);
        window_clock::begin();
    } catch (...) {
        disable("server Pre");
        return g_hook.call<uintptr_t>(storage, ticked, r8, r9);  // no Post with incomplete tick info
    }

    const double t1 = now_ms();
    const uintptr_t result = g_hook.call<uintptr_t>(storage, ticked, r8, r9);
    const double t2 = now_ms();
    if (g_faulted.load()) return result;

    try {
        // A window service begun in this step makes it wait for the world's jobs also when nobody subscribed to Post
        // (kiln.decisions with no listener and nothing held is not begun: window_wanted). Built-in Kiln services that
        // opted into kiln.internal.tick.post are asked before WaitWorldJobs; when every live subscriber is gated and
        // reports idle, WaitWorldJobs and Post are skipped completely. Public / external subscribers (including
        // Kiln.Host when any managed mod has a Post handler) have no gate and always wake WaitWorldJobs.
        sync_post_gates();
        float wait_ms = 0, windows_ms = 0;
        bool post_ran = false;
        unsigned long want_code = 0;
        const bool need_post = evaluate_post_need(
            g_post, g_post_gate_snap, window_clock::wants_end(), info, g_post_pre_wanted,
            [&](KilnTickPostWantFn fn, const KilnTickInfo* ti, void* user, uint32_t* out) {
                want_code = 0;
                return call_post_want(fn, ti, user, out, &want_code);
            },
            [&](size_t idx) { fault_post_sub(g_post[idx], want_code, "tick Post demand gate"); });
        if (need_post) {
            if (g_wait_jobs) {
                g_wait_jobs(storage - static_cast<uintptr_t>(g_world_storage));
                const double tw = now_ms();
                window_clock::end();  // phase 4: the window services compare and release; then Post (phase 5)
                const double te = now_ms();
                run_post(g_post, g_slots.post, info, te);
                wait_ms = static_cast<float>(tw - t2);
                windows_ms = static_cast<float>(te - tw);
                post_ran = true;
                g_win.wait.push_back(wait_ms);
                g_win.wait_part.add(wait_ms);
                g_win.windows.add(windows_ms);
            } else if (!g_post_warned) {
                g_post_warned = true;
                KLOG_W("tick: Post subscribers exist but WaitWorldJobs is unresolved; Post is not delivered");
            }
        }
        // kiln.tasks' AFTER_STEP: Kiln's Post of this step ran (a scheduling hint); queues the released tasks for
        // the pool, never runs one here
        tasks_svc::post_edge(KILN_WORLD_SERVER, g_sessions[KILN_WORLD_SERVER].load(), info.step);
        const double t3 = now_ms();
        float non_paused_gap = 0;
        if (g_step > 1 && info.wall_delta_ms > 0) {
            const float gap = static_cast<float>(t0 - g_prev_start);
            if (stats::paused_gap(gap, info.clock_delta)) g_win.paused.add(gap);
            else {
                g_win.interval.push_back(gap);
                g_gaps.add(gap, t0);
                non_paused_gap = gap;
            }
        }
        g_win.step.push_back(static_cast<float>(t2 - t1));
        g_win.total.push_back(static_cast<float>(t3 - t0));
        g_win.pre.push_back(static_cast<float>(t1 - t0));
        g_win.post.push_back(static_cast<float>(t3 - t2));
        account_worst(g_win, g_slots, static_cast<float>(t1 - t0), static_cast<float>(t2 - t1), static_cast<float>(t3 - t2),
                      wait_ms, windows_ms, post_ran);
        if (image().side == KILN_SIDE_CLIENT)
            record_server_step_ring(t3, static_cast<float>(t3 - t0), non_paused_gap, static_cast<float>(t2 - t1), wait_ms,
                                    post_ran);
        g_win.clock += info.clock_delta;
        ++g_win.steps;
        g_prev_clock = info.clock;
        g_prev_start = t0;
        write_stats_if_due();
    } catch (...) {
        disable("server Post");
    }
    return result;
}

// ---- client-side worlds (kinds 1, 2) ----
void refresh(uint32_t kind, KindState& K) {
    const uint64_t sv = g_sub_version.load(std::memory_order_acquire), rv = reg::version();
    if (sv == K.sub_version && rv == K.reg_version) return;
    K.pre.clear();
    K.post.clear();
    std::vector<KilnHandle> dead;
    {
        std::lock_guard lock(g_sub_mutex);
        for (auto& s : g_subs) {
            if (s->phase < 0 || s->kind != kind || !s->live.load(std::memory_order_acquire)) continue;
            if (!reg::owner_alive(s->owner)) {  // owner_revoke bumps the registry version
                dead.push_back(s->handle);
                continue;
            }
            (s->phase == KILN_TICK_PRE ? K.pre : K.post).push_back(s);
        }
    }
    for (KilnHandle h : dead) remove(h);
    stats::rebind(K.slots.pre, K.slots.gone_pre, K.pre);
    stats::rebind(K.slots.post, K.slots.gone_post, K.post);
    stats::reserve(K.win.worst, K.slots);
    K.sub_version = g_sub_version.load(std::memory_order_acquire);
    K.reg_version = rv;
}

// As run() for the server world: each subscriber's time into its slot, one clock read per subscriber.
void run_subs(std::vector<std::shared_ptr<Sub>>& subs, std::vector<stats::Slot>& slots, const KilnTickInfo& info,
              double t) {
    const bool timed = slots.size() == subs.size();
    for (size_t i = 0; i < subs.size(); ++i) {
        auto& s = subs[i];
        if (!s->live.load(std::memory_order_acquire)) {
            if (timed) slots[i].cur = 0;
            continue;
        }
        unsigned long code = 0;
        if (!guard::tick(s->tick, &info, s->user, &code)) {
            remove(s->handle);
            KLOG_E("%s-world tick subscriber of '%s' faulted (0x%08lx) and was removed", kKindName[info.world_kind],
                   reg::owner_name(s->owner).c_str(), code);
        }
        const double e = now_ms();
        if (timed) {
            slots[i].cur = static_cast<float>(e - t);
            slots[i].part.add(slots[i].cur);
        }
        t = e;
    }
}

void drain_tasks(uint32_t kind) {
    if (g_task_count[kind].load(std::memory_order_acquire) == 0) return;
    std::vector<Task> tasks;
    {
        std::lock_guard lock(g_task_mutex);
        if (g_suspended_task_owners.empty()) {
            tasks.swap(g_tasks[kind]);
            g_task_count[kind].store(0, std::memory_order_release);
        } else {
            std::vector<Task> kept;
            for (Task& t : g_tasks[kind]) {
                if (g_suspended_task_owners.count(t.owner) != 0) kept.push_back(t);
                else tasks.push_back(t);
            }
            g_tasks[kind].swap(kept);
            g_task_count[kind].store(g_tasks[kind].size(), std::memory_order_release);
        }
    }
    if (tasks.empty()) return;
    for (const Task& t : tasks) {
        if (!reg::owner_alive(t.owner)) continue;
        unsigned long code = 0;
        if (!guard::task(t.fn, t.user, &code))
            KLOG_E("task posted to the %s world by '%s' faulted (0x%08lx)", kKindName[kind],
                   reg::owner_name(t.owner).c_str(), code);
    }
}

uintptr_t other_step(uint32_t kind, uintptr_t storage, uintptr_t ticked, uintptr_t r8, uintptr_t r9) {
    KindState& K = g_kind[kind];
    const double t0 = now_ms();
    KilnTickInfo info{};
    uintptr_t world = 0;
    bool hosted_pred_probe = false;
    const HostSlowScope host_slow;
    try {
        hooks::chain::timing_snapshot(K.win.hook_start);
        TypedPreScope safe(kind == KILN_WORLD_CLIENT && !worldinfo::server_world());
        world = storage - static_cast<uintptr_t>(g_world_storage);
        bool fresh = false;
        if (world != K.world || worldinfo::world(kind) != world) {
            K.world = world;
            begin_world(kind, world);
            fresh = true;
        }
        if (kind == KILN_WORLD_CLIENT && !K.win.has_window_hook_start) {
            K.win.window_hook_start = K.win.hook_start;
            K.win.has_window_hook_start = true;
        }
        refresh(kind, K);
        drain_tasks(kind);
        // kiln.tasks: the client world's tick hops (budgeted, its own budget), before its Pre subscribers
        if (kind == KILN_WORLD_CLIENT) tasks_svc::tick_hops(KILN_WORLD_CLIENT);
        info.size = sizeof info;
        info.world_kind = kind;
        info.step = ++K.step;
        info.clock = *reinterpret_cast<const uint32_t*>(storage + g_off_clock);
        // The prediction world's clock can step back (resimulation): no negative deltas, none across worlds.
        info.clock_delta = (K.step == 1 || fresh || info.clock < K.prev_clock) ? 0 : info.clock - K.prev_clock;
        // A rollback: a replay's first step (its later steps go forward). Mostly the newest tick again, seldom an older one.
        if (kind == KILN_WORLD_PREDICTION && K.step > 1 && !fresh && info.clock <= K.prev_clock) {
            g_rollbacks.store(g_rollbacks.load(std::memory_order_relaxed) + 1, std::memory_order_relaxed);
            ++K.win.rollbacks;
        }
        info.clock_period = g_off_period >= 0 ? *reinterpret_cast<const int64_t*>(storage + g_off_period) : 0;
        info.wall_delta_ms = (K.step == 1 || fresh) ? 0 : t0 - K.prev_start;
        g_steps[kind].store(K.step, std::memory_order_relaxed);
        g_last_step_ms[kind].store(static_cast<int64_t>(t0), std::memory_order_relaxed);
        if (!K.pre.empty()) run_subs(K.pre, K.slots.pre, info, now_ms());
        gate_turn(kind, info.step);  // the Gate turn of this world, after its last Pre subscriber
        // Hosted-world rollback correction probe: zero cost on remote clients (single atomic check).
        if (!g_pred_probe_faulted && worldinfo::server_world() != 0) {
            if (kind == KILN_WORLD_CLIENT) {
                g_pred_local = refresh_pred_local();
            } else if (kind == KILN_WORLD_PREDICTION) {
                if (fresh) g_pred_corr.reset();
                if (g_pred_local == 0) g_pred_local = refresh_pred_local();
                if (g_pred_local != 0) {
                    hosted_pred_probe = true;
                    if (g_pred_corr.wants_pre(g_pred_local, info.clock)) {
                        int64_t pos[3]{};
                        if (read_pred_pos(world, g_pred_local, pos))
                            g_pred_corr.check_pre(
                                g_pred_local, info.clock, pos,
                                [&](uint8_t* tc) { return read_pred_tc(world, g_pred_local, tc); }, now_ms(),
                                g_srv_steps, g_corr_acc);
                    }
                }
            }
        }
    } catch (...) {
        disable("client/prediction Pre");
        return g_hook.call<uintptr_t>(storage, ticked, r8, r9);
    }

    const double t1 = now_ms();
    const uintptr_t result = g_hook.call<uintptr_t>(storage, ticked, r8, r9);
    const double t2 = now_ms();
    if (g_faulted.load()) return result;

    try {
        if (hosted_pred_probe && !g_pred_probe_faulted) {
            int64_t pos[3]{};
            if (read_pred_pos(world, g_pred_local, pos)) {
                uint8_t tc = 0;
                const bool has_tc = !g_pred_corr.has_teleports(g_pred_local) && read_pred_tc(world, g_pred_local, &tc);
                g_pred_corr.record_post(g_pred_local, info.clock, pos, has_tc, tc);
            }
        }
        const bool post_ran = !K.post.empty();
        if (post_ran) run_subs(K.post, K.slots.post, info, t2);  // a client-side world's step finished its own jobs
        // kiln.tasks' AFTER_STEP and NextGateWindow of the client world: its Post ran (a scheduling hint)
        if (kind == KILN_WORLD_CLIENT) tasks_svc::post_edge(KILN_WORLD_CLIENT, g_sessions[KILN_WORLD_CLIENT].load(), info.step);
        const double t3 = now_ms();
        Window& w = K.win;
        if (kind == KILN_WORLD_PREDICTION)
            g_prediction_ns.store(g_prediction_ns.load(std::memory_order_relaxed) + stats::prediction_step_ns(t2 - t1),
                                  std::memory_order_relaxed);
        if (K.step > 1 && info.wall_delta_ms > 0) w.interval.push_back(static_cast<float>(t0 - K.prev_start));
        w.step.push_back(static_cast<float>(t2 - t1));
        w.total.push_back(static_cast<float>(t3 - t0));
        w.pre.push_back(static_cast<float>(t1 - t0));
        w.post.push_back(static_cast<float>(t3 - t2));
        account_worst(w, K.slots, static_cast<float>(t1 - t0), static_cast<float>(t2 - t1), static_cast<float>(t3 - t2), 0, 0,
                      post_ran);
        w.clock += info.clock_delta;
        ++w.steps;
        K.prev_clock = info.clock;
        K.prev_start = t0;
        // the client world's line carries its hop account; the pool-wide parts too while no server world drives the mods
        const TasksPart part = kind != KILN_WORLD_CLIENT ? TasksPart::None
                               : worldinfo::server_world() ? TasksPart::ApplyOnly
                                                           : TasksPart::Whole;
        write_window(w, K.slots, kKindName[kind], K.pre.size(), K.post.size(), false, part, kind);
    } catch (...) {
        disable("client/prediction Post");
    }
    return result;
}

uintptr_t __fastcall hk_sim_step(uintptr_t storage, uintptr_t ticked, uintptr_t r8, uintptr_t r9) {
    if (g_faulted.load() || !(ticked & 0xFF)) return g_hook.call<uintptr_t>(storage, ticked, r8, r9);
    const uint8_t kind = *reinterpret_cast<const uint8_t*>(storage + g_off_kind);
    if (kind == KILN_WORLD_SERVER) return server_step(storage, ticked, r8, r9);
    if (kind < KILN_WORLD_KINDS) return other_step(kind, storage, ticked, r8, r9);
    return g_hook.call<uintptr_t>(storage, ticked, r8, r9);
}

// The game destroys a world (leaving a hosted or joined game; process exit). Runs on the destroying thread: the
// server world's own thread for the server world, the main thread for the client world. The world is intact here.
void __fastcall hk_world_destroy(uintptr_t world) {
    if (g_faulted.load()) return g_destroy_hook.call<void>(world);
    try {
        uint8_t kind = 0xFF;
        const bool known = world && guard::copy(&kind, world + static_cast<uintptr_t>(g_world_storage + g_off_kind), 1) &&
                           kind < KILN_WORLD_KINDS;
        const uintptr_t published = known ? worldinfo::world(kind) : 0;
        // RegisterAllPrograms and entity births can precede the first SimStep. If loading
        // ends there, drain and retire kiln.world's registrations and ledger only. No
        // session started, so no public event, window clock, task or generation change.
        const KilnOwner cleanup = known && !published && kind == KILN_WORLD_SERVER ? world_service_owner() : 0;
        if (known && (published == world || cleanup)) {
            const uint32_t session = cleanup ? 0 : g_sessions[kind].load();
            const uint64_t steps = g_steps[kind].load();
            KLOG_I("tick: %s world 0x%llx stopping (session %u, %llu steps since boot)", kKindName[kind],
                   static_cast<unsigned long long>(world), session, static_cast<unsigned long long>(steps));
            // The engine's own wait for the world's task queue, before anyone sees STOPPING (tick_drain.h): the server
            // world, and since 0.2.0-dev.29 the client world (its own queue; the prediction world stops with it, after).
            // WaitWorldJobs is the game's (mov rcx,[world+world.jobs]; jmp WaitTaskGroup) and has no time limit, as at
            // the end of every GameServer update: it returns when the queue's tasks have finished. No program slice is
            // in that queue here (StepPrograms waited for its own); a task that never finished would hang the game's
            // next wait on that queue the same way. Safe early and twice (EMF notes).
            if (waits_before_stop(kind) && g_wait_jobs) {
                const double w0 = now_ms();
                KLOG_I("tick: %s world 0x%llx: waiting for world jobs before STOPPING (WaitWorldJobs)",
                       kKindName[kind], static_cast<unsigned long long>(world));
                g_wait_watch.arm(kKindName[kind], world, w0);  // the watchdog says so if it lasts (tick_watch.h)
                g_wait_jobs(world);
                const uint32_t said = g_wait_watch.disarm();
                KLOG_I("tick: %s world 0x%llx: its jobs are drained by the engine (WaitWorldJobs, %.0f us) before STOPPING%s",
                       kKindName[kind], static_cast<unsigned long long>(world), (now_ms() - w0) * 1000.0,
                       said ? " (after the watchdog's \"still waiting\" lines)" : "");
            } else if (waits_before_stop(kind)) {
                KLOG_W("tick: %s world 0x%llx: STOPPING without the engine's wait (tick.wait_jobs did not resolve); "
                       "subscribers have their own bounded wait only", kKindName[kind], static_cast<unsigned long long>(world));
            }
            if (cleanup) {
                dispatch_event(KILN_WORLD_STOPPING, kind, world, 0, cleanup);
            } else {
                // The prediction world is not a world object of its own: its storage lives in an object at
                // client world + 0x15F56C0, which this destroy frees (docs/re/client.md). It stops with the client world.
                const uintptr_t prediction = worldinfo::world(KILN_WORLD_PREDICTION);
                if (kind == KILN_WORLD_CLIENT && prediction) {
                    const uint32_t ps = g_sessions[KILN_WORLD_PREDICTION].load();
                    KLOG_I("tick: prediction world 0x%llx stopping with the client world (session %u, %llu steps since boot)",
                           static_cast<unsigned long long>(prediction), ps,
                           static_cast<unsigned long long>(g_steps[KILN_WORLD_PREDICTION].load()));
                    dispatch_event(KILN_WORLD_STOPPING, KILN_WORLD_PREDICTION, prediction, ps);
                    worldinfo::set_world(KILN_WORLD_PREDICTION, 0);
                }
                if (kind == KILN_WORLD_SERVER) window_clock::stopping();
                if (kind == KILN_WORLD_SERVER || kind == KILN_WORLD_CLIENT) tasks_svc::session_stopping(kind, session);
                dispatch_event(KILN_WORLD_STOPPING, kind, world, session);
                if (kind == KILN_WORLD_SERVER) window_clock::stopped();
                worldinfo::set_world(kind, 0);  // the next step of this kind (even at the same address) starts a session
                g_generation.fetch_add(1);
            }
        }
    } catch (...) {
        disable("world destroy");
    }
    g_destroy_hook.call<void>(world);
}

}  // namespace

bool install() {
    uintptr_t sim_step = 0;
    if (!sigdb::feature("tick") || !sigdb::symbol("SimStep", &sim_step) ||
        !sigdb::constant("world.storage", &g_world_storage) || !sigdb::constant("storage.kind", &g_off_kind) ||
        !sigdb::constant("storage.clock", &g_off_clock)) {
        KLOG_W("tick: feature unavailable on this build; no tick hook");
        return false;
    }
    if (!sigdb::constant("storage.clock_period", &g_off_period)) g_off_period = -1;
    uintptr_t wait = 0;
    if (sigdb::feature("tick.wait_jobs") && sigdb::symbol("WaitWorldJobs", &wait))
        g_wait_jobs = reinterpret_cast<WaitWorldJobsFn>(wait);
    window_clock::enable_windows(g_wait_jobs != nullptr);
    if (g_wait_jobs) {
        try {
            std::thread(&wait_watchdog).detach();
        } catch (...) {
            KLOG_W("tick: no watchdog thread; a wait before a world's STOPPING that does not return is only named by its "
                   "\"waiting for world jobs\" line, and a server step that stands still is not named");
        }
    }
    if (!g_hook.install(sim_step, reinterpret_cast<void*>(&hk_sim_step), "tick/SimStep")) {
        KLOG_E("tick: hooking SimStep at %p failed", reinterpret_cast<void*>(sim_step));
        return false;
    }
    g_installed = true;
    if (sigdb::feature("impact.pool")) {
        ImpactControlWatcher* watcher = g_impact_ctl.load(std::memory_order_acquire);
        if (!watcher) {
            watcher = new ImpactControlWatcher();
            g_impact_ctl.store(watcher, std::memory_order_release);
        }
        watcher->start(paths().control / L"impacts");
    }
    g_stats = _wfopen((paths().logs / L"tick-stats.jsonl").c_str(), L"w");
    KLOG_I("tick: SimStep hooked (world.storage=0x%llx kind@+0x%llx clock@+0x%llx period@%s, Post %s)",
           static_cast<unsigned long long>(g_world_storage), static_cast<unsigned long long>(g_off_kind),
           static_cast<unsigned long long>(g_off_clock), g_off_period >= 0 ? "resolved" : "-",
           g_wait_jobs ? "waits for world jobs" : "disabled");
    uintptr_t destroy = 0;
    if (sigdb::feature("world.lifecycle") && sigdb::symbol("WorldDestroy", &destroy)) {
        g_lifecycle = g_destroy_hook.install(destroy, reinterpret_cast<void*>(&hk_world_destroy), "tick/WorldDestroy");
        if (g_lifecycle)
            KLOG_I("tick: WorldDestroy hooked (rva 0x%llx): world stops are seen",
                   static_cast<unsigned long long>(rva_of(destroy)));
        else
            KLOG_W("tick: hooking WorldDestroy failed; world stops are not seen");
    }
    return true;
}

bool installed() { return g_installed && !g_faulted.load(); }
void shutdown() {
    if (ImpactControlWatcher* w = g_impact_ctl.load(std::memory_order_acquire)) w->stop();
}
bool waits_jobs() { return g_wait_jobs != nullptr; }

const KilnTickStatsInternalApi* tickstats_internal_table() { return &kTickStatsInternal; }
const KilnTickStatsHostApi* tickstats_host_table() { return &kTickStatsHost; }
const KilnTickPostInternalApi* tick_post_internal_table() { return &kTickPostInternal; }
void erase_post_gate(KilnHandle handle) { g_post_gates.erase(handle); }

StopDrain stop_drain(uint32_t kind) {
    return stop_drain_of(kind, image().side, installed(), lifecycle(), waits_jobs());
}
bool lifecycle() { return g_lifecycle && !g_faulted.load(); }

bool typed_install_pre() { return !g_faulted.load() && g_typed_pre != 0; }

namespace {
inline DWORD current_tid() noexcept {
    static thread_local DWORD tid = 0;
    if (tid == 0) tid = GetCurrentThreadId();
    return tid;
}
}  // namespace

bool on_tick_thread() {
    return g_thread.load(std::memory_order_acquire) == current_tid() && !g_faulted.load(std::memory_order_relaxed);
}

bool on_world_thread(uint32_t kind) {
    if (kind == KILN_WORLD_SERVER) return on_tick_thread();
    return kind < KILN_WORLD_KINDS && g_kind_thread[kind].load(std::memory_order_relaxed) == current_tid() &&
           !g_faulted.load(std::memory_order_relaxed);
}

KilnResult last(KilnTickInfo* out) {
    if (!out) return KILN_ERR_INVALID_ARGUMENT;
    if (!installed()) return KILN_ERR_UNAVAILABLE;
    std::lock_guard lock(g_last_mutex);
    *out = g_last;
    return KILN_OK;
}

void write_stats_if_due() {
    write_window(g_win, g_slots, image().side == KILN_SIDE_CLIENT ? "server" : nullptr, g_pre.size(), g_post.size(),
                 g_wait_jobs != nullptr, TasksPart::Whole, KILN_WORLD_SERVER);
}

KilnResult subscribe_world_tick(KilnOwner owner, uint32_t kind, int32_t phase, KilnTickFn fn, void* user,
                                KilnHandle* out) {
    if (out) *out = 0;
    if (!installed()) return KILN_ERR_UNAVAILABLE;
    if (kind == KILN_WORLD_SERVER) return reg::add_tick(owner, phase, fn, user, out);
    if (kind >= KILN_WORLD_KINDS || !fn || (phase != KILN_TICK_PRE && phase != KILN_TICK_POST))
        return KILN_ERR_INVALID_ARGUMENT;
    if (!reg::owner_alive(owner)) return KILN_ERR_REVOKED;
    auto s = std::make_shared<Sub>();
    s->owner = owner;
    s->kind = kind;
    s->phase = phase;
    s->tick = fn;
    s->user = user;
    {
        std::lock_guard lock(g_sub_mutex);
        s->handle = kHandleTag | g_next_sub++;
        g_subs.push_back(s);
    }
    g_sub_version.fetch_add(1, std::memory_order_acq_rel);
    if (out) *out = s->handle;
    return KILN_OK;
}

KilnResult post_world(KilnOwner owner, uint32_t kind, KilnTaskFn fn, void* user) {
    if (!installed()) return KILN_ERR_UNAVAILABLE;
    if (kind == KILN_WORLD_SERVER) return reg::post(owner, fn, user);
    if (kind >= KILN_WORLD_KINDS || !fn) return KILN_ERR_INVALID_ARGUMENT;
    if (!reg::owner_alive(owner)) return KILN_ERR_REVOKED;
    std::lock_guard lock(g_task_mutex);
    g_tasks[kind].push_back(Task{owner, fn, user});
    g_task_count[kind].store(g_tasks[kind].size(), std::memory_order_release);
    return KILN_OK;
}

KilnResult run_idle(KilnOwner owner, KilnTaskFn fn, void* user) {
    const KilnResult refused = idle_refusal(image().side, installed(), fn != nullptr, reg::owner_alive(owner));
    if (refused != KILN_OK) return refused;
    unsigned long code = 0;
    bool faulted = false;
    const bool ran = g_idle.run(
        [] {
            for (uint32_t kind = 0; kind < KILN_WORLD_KINDS; ++kind)
                if (worldinfo::world(kind)) return false;
            return !g_faulted.load();  // disable() marks the fault before it clears the worlds
        },
        [&] { faulted = !guard::task(fn, user, &code); });
    if (!ran) return KILN_ERR_UNAVAILABLE;
    if (!faulted) return KILN_OK;
    KLOG_E("run_idle task of '%s' faulted (0x%08lx)", reg::owner_name(owner).c_str(), code);
    return KILN_ERR_INTERNAL;
}

KilnResult subscribe_world(KilnOwner owner, KilnWorldEventFn fn, void* user, KilnHandle* out) {
    if (out) *out = 0;
    if (!installed()) return KILN_ERR_UNAVAILABLE;
    if (!fn) return KILN_ERR_INVALID_ARGUMENT;
    if (!reg::owner_alive(owner)) return KILN_ERR_REVOKED;
    auto s = std::make_shared<Sub>();
    s->owner = owner;
    s->event = fn;
    s->user = user;
    {
        std::lock_guard lock(g_sub_mutex);
        s->handle = kHandleTag | g_next_sub++;
        g_subs.push_back(s);
    }
    g_sub_version.fetch_add(1, std::memory_order_acq_rel);
    if (out) *out = s->handle;
    return KILN_OK;
}

KilnResult remove(KilnHandle handle) {
    bool found = false;
    {
        std::lock_guard lock(g_sub_mutex);
        std::erase_if(g_subs, [&](const std::shared_ptr<Sub>& s) {
            if (s->handle != handle) return false;
            s->live.store(false, std::memory_order_release);
            found = true;
            return true;
        });
    }
    if (found) g_sub_version.fetch_add(1, std::memory_order_acq_rel);
    return found ? KILN_OK : KILN_ERR_NOT_FOUND;
}

size_t suspend_owner(KilnOwner owner) {
    if (owner == 0) return 0;
    size_t paused = 0;
    {
        std::lock_guard lock(g_sub_mutex);
        for (const auto& s : g_subs) {
            if (s->owner == owner && s->live.load(std::memory_order_acquire)) {
                s->suspended = true;
                s->live.store(false, std::memory_order_release);
                ++paused;
            }
        }
    }
    if (paused) g_sub_version.fetch_add(1, std::memory_order_acq_rel);
    {
        std::lock_guard lock(g_task_mutex);
        g_suspended_task_owners.insert(owner);
    }
    return paused;
}

size_t resume_owner(KilnOwner owner) {
    if (owner == 0) return 0;
    size_t restored = 0;
    {
        std::lock_guard lock(g_sub_mutex);
        for (const auto& s : g_subs) {
            if (s->owner == owner && s->suspended) {
                s->suspended = false;
                s->live.store(true, std::memory_order_release);
                ++restored;
            }
        }
    }
    if (restored) g_sub_version.fetch_add(1, std::memory_order_acq_rel);
    {
        std::lock_guard lock(g_task_mutex);
        g_suspended_task_owners.erase(owner);
    }
    return restored;
}

void commit_suspended_owner(KilnOwner owner) {
    if (owner == 0) return;
    bool removed = false;
    {
        std::lock_guard lock(g_sub_mutex);
        const size_t before = g_subs.size();
        std::erase_if(g_subs, [owner](const std::shared_ptr<Sub>& s) {
            if (s->owner != owner) return false;
            s->live.store(false, std::memory_order_release);
            return true;
        });
        removed = g_subs.size() != before;
    }
    if (removed) g_sub_version.fetch_add(1, std::memory_order_acq_rel);
    {
        std::lock_guard lock(g_task_mutex);
        g_suspended_task_owners.erase(owner);
        for (uint32_t k = 1; k < KILN_WORLD_KINDS; ++k) {
            std::erase_if(g_tasks[k], [owner](const Task& t) { return t.owner == owner; });
            g_task_count[k].store(g_tasks[k].size(), std::memory_order_release);
        }
    }
}

KilnResult session(KilnSessionInfo* out) {
    if (!out || out->size < sizeof(KilnSessionInfo)) return KILN_ERR_INVALID_ARGUMENT;
    if (g_faulted.load()) return KILN_ERR_UNAVAILABLE;
    KilnSessionInfo s{};
    s.size = sizeof s;
    s.side = image().side;
    s.generation = g_generation.load();
    s.lifecycle = g_lifecycle ? 1 : 0;
    const int64_t now = now_i();
    bool live[KILN_WORLD_KINDS]{};
    for (uint32_t k = 0; k < KILN_WORLD_KINDS; ++k) {
        s.worlds[k] = worldinfo::world(k);
        s.sessions[k] = g_sessions[k].load();
        s.steps[k] = g_steps[k].load();
        // Without the destroy hook a world that stopped stepping 3 s ago counts as gone.
        live[k] = s.worlds[k] && (g_lifecycle || now - g_last_step_ms[k].load() < 3000);
    }
    if (s.side == KILN_SIDE_SERVER)
        s.state = live[KILN_WORLD_SERVER] ? KILN_SESSION_DEDICATED : KILN_SESSION_NONE;
    else if (live[KILN_WORLD_SERVER])
        s.state = KILN_SESSION_HOST;
    else if (live[KILN_WORLD_CLIENT])
        s.state = KILN_SESSION_REMOTE;
    else
        s.state = KILN_SESSION_NONE;
    *out = s;
    return KILN_OK;
}

}  // namespace kiln::tick

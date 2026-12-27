// SPDX-License-Identifier: MIT
// gate: binder worldState (kiln.world.relevance: server-only per-template horizontal visibility range in metres; lazy hooks on ObserverList, RelevanceScalar and RelevanceAvx2 adjust only RelMasks.cur_main_inv)
// gate: raw-function links on RelevanceScalar and RelevanceAvx2, which the game's workers call for every entity on every step: a gameFunctions listener there costs many times the look for a range; they call only the hooked function's own continuation
// kiln.world.relevance (native/core/abi/services/kiln_world_relevance.h, since 0.2.0-dev.33.37): per-template replication distance
// for creatures (creatures.visibilityRange and CreatureBlock.VisibilityRange). Portable core: relevance_range_core.h
// (host-tested under ASan/UBSan and TSan). Sigdb: sigdb/symbols/server.d/world-relevance.json; docs/re/world.md.
//
// Zero hooks are installed until a mod sets a non-zero visibility range. Once installed, ObserverList After refreshes
// the server world's lock-free entity snapshot before RelevanceBatchWorker dispatches worker threads (EntityWalk: a part
// of the entity map each step for new entities, the known ones by id), purging destroyed and reused entity IDs every
// step and recording the server's Observers* so a hosted client world is never touched.
// A failed subscribe or SEH exception turns only world.relevance_range off with a clear capability row reason.
#include <windows.h>

#include <atomic>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <string>
#include <utility>
#include <vector>

#include "game_functions/world.g.h"
#include "relevance_range_core.h"
#include "services/kiln_caps.h"
#include "services/kiln_hooks.h"
#include "services/kiln_world_relevance.h"
#include "world_internal.h"
#include "wraps.h"  // game_in_slice

namespace kw {
namespace {

namespace gf = kiln::gate::functions;

constexpr const char* kCapRow = "world.relevance_range";

kw_rel::Layout g_lay;
kw_rel::RuleTable g_rules;
kw_rel::EntitySnapshot g_snap;

bool g_have = false;
std::string g_unavail_why;

std::atomic<bool> g_hooked{false};
std::atomic<bool> g_faulted{false};
std::atomic<const char*> g_fault_why{nullptr};
char g_fault_buf[256]{};
std::atomic<bool> g_row_dirty{false};
std::atomic<bool> g_unhook_due{false};
std::atomic<bool> g_warned_many_creatures{false};
std::mutex g_hook_mu;
gf::Subscription g_sub_obs;

// The game's distance test: the same for RelevanceScalar and RelevanceAvx2, in the server and in a client that hosts. Four
// pointers in registers, the fifth on the stack, nothing returned.
using DistanceTest = void (*)(const void* track, void* masks, const void* position, const void* thresholds,
                              const void* observers);
enum : uint32_t { kScalar = 0, kAvx2 = 1 };
// Kiln's links on the two (link_in, link_out) and what runs behind each: other links, then the game's function. kiln.hooks
// writes g_behind before the link can be reached and never frees what it points to, so a worker that is still inside a
// link that was taken out goes on safely; a link that comes back gets the same value.
void* g_behind[2]{};
KilnHandle g_links[2]{};  // g_hook_mu
const KilnHooksApi* g_hooks_api = nullptr;
KilnHandle g_retire_handle = 0;

// Per-world cached template resolutions (serialized by g_cache_mu across ObserverList After and world stop).
std::mutex g_cache_mu;
uintptr_t g_cache_world = 0;
uint64_t g_cache_rule_rev = ~0ull;
uint32_t g_cache_tmap_count = 0;
uintptr_t g_cache_tmap_vals = 0;
std::vector<kw_rel::ActiveRule> g_scratch_rules;
std::vector<kw_rel::ResolvedTemplate> g_cached_targets;
std::vector<kw_rel::EntityRange> g_scratch_entities;
kw_rel::EntityWalk g_walk;
std::atomic<uintptr_t> g_last_pre_world{0};

// Lightweight QPC timing for per-step observer refresh and matched relevance apply (only active while hooked).
int64_t g_qpc_freq = 0;
uint64_t g_perf_scans = 0;
uint64_t g_perf_scan_ns_sum = 0;
uint64_t g_perf_scan_ns_max = 0;
bool g_perf_logged_base = false;
uint64_t g_perf50_scans = 0;
uint64_t g_perf50_scan_ns_sum = 0;
uint64_t g_perf50_scan_ns_max = 0;
bool g_perf_logged_50 = false;

std::atomic<uint64_t> c_scalar_hits{0};
std::atomic<uint64_t> c_avx2_hits{0};
std::atomic<uint64_t> c_apply_ns_sum{0};
std::atomic<uint64_t> c_observer_scans{0};
std::atomic<uint64_t> c_faults{0};

uint64_t qpc_now() noexcept {
    LARGE_INTEGER li{};
    QueryPerformanceCounter(&li);
    return static_cast<uint64_t>(li.QuadPart);
}

uint64_t qpc_delta_ns(uint64_t t0, uint64_t t1) noexcept {
    if (t1 <= t0) return 0;
    const int64_t f = g_qpc_freq;
    if (f <= 0) return 0;
    const uint64_t d = t1 - t0;
    const uint64_t sec = d / static_cast<uint64_t>(f);
    const uint64_t rem = d % static_cast<uint64_t>(f);
    return sec * 1000000000ull + (rem * 1000000000ull) / static_cast<uint64_t>(f);
}

const char* access_kind_name(uint32_t kind) noexcept {
    switch (kind) {
        case 0: return "read";
        case 1: return "write";
        case 8: return "exec";
        default: return "access";
    }
}

bool feature(const char* n) { return g_api->feature(KilnStr{n, std::strlen(n)}); }
int64_t cst(const char* n) {
    int64_t v = -1;
    return g_api->constant(KilnStr{n, std::strlen(n)}, &v) == KILN_OK ? v : -1;
}

bool tick_thread() { return g_api->on_tick_thread() && !game_in_slice(); }

bool is_server_storage(const void* storage) {
    const uintptr_t w = g_world.load(std::memory_order_acquire);
    return w && L.world_storage >= 0 && reinterpret_cast<uintptr_t>(storage) == storage_of(w);
}

void report_row() {
    if (!g_api || !g_api->service) return;
    const auto* caps = static_cast<const KilnCapsApi*>(
        g_api->service(KilnStr{KILN_CAPS_SERVICE, sizeof(KILN_CAPS_SERVICE) - 1}, KILN_CAPS_VERSION));
    if (!caps || caps->header.size < offsetof(KilnCapsApi, report) + sizeof(void*) || !caps->report) return;

    uint32_t state = KILN_CAP_AVAILABLE;
    uint32_t reason = KILN_CAP_REASON_NONE;
    std::string text;
    if (g_faulted.load(std::memory_order_acquire)) {
        state = KILN_CAP_UNAVAILABLE;
        reason = KILN_CAP_REASON_FAULTED;
        const char* why = g_fault_why.load(std::memory_order_acquire);
        text = std::string("per-template visibility range is off: ") + (why ? why : "hook faulted");
    } else if (!g_have) {
        state = KILN_CAP_UNAVAILABLE;
        reason = KILN_CAP_REASON_SYMBOL_MISSING;
        text = g_unavail_why.empty() ? "world.relevance_range did not resolve on this game build" : g_unavail_why;
    } else {
        text = g_hooked.load(std::memory_order_acquire)
                   ? "per-template horizontal visibility range on the server (scalar and AVX2 hooks active)"
                   : "per-template horizontal visibility range on the server (lazy; no hook installed until used)";
    }
    caps->report(g_owner, KilnStr{kCapRow, std::strlen(kCapRow)}, state, reason, KilnStr{text.data(), text.size()});
}

void trip_fault_detail(const char* why, const kw_rel::StepTrace* trace, const SehFault* fault) {
    c_faults.fetch_add(1, std::memory_order_relaxed);
    if (!g_faulted.exchange(true, std::memory_order_acq_rel)) {
        const char* step = (trace && trace->step) ? trace->step : "none";
        const unsigned long long addr = trace ? static_cast<unsigned long long>(trace->addr) : 0ull;
        if (fault && fault->code) {
            if (fault->has_access) {
                std::snprintf(g_fault_buf, sizeof g_fault_buf,
                              "%s at step=%s addr=0x%llx (exception 0x%08lx rip=0x%llx %s@0x%llx)", why, step, addr,
                              fault->code, static_cast<unsigned long long>(fault->rip),
                              access_kind_name(fault->access_kind), static_cast<unsigned long long>(fault->access_addr));
            } else {
                std::snprintf(g_fault_buf, sizeof g_fault_buf,
                              "%s at step=%s addr=0x%llx (exception 0x%08lx rip=0x%llx)", why, step, addr, fault->code,
                              static_cast<unsigned long long>(fault->rip));
            }
        } else if (trace) {
            std::snprintf(g_fault_buf, sizeof g_fault_buf, "%s at step=%s addr=0x%llx", why, step, addr);
        } else {
            std::snprintf(g_fault_buf, sizeof g_fault_buf, "%s", why);
        }
        g_fault_why.store(g_fault_buf, std::memory_order_release);
        g_snap.clear();
        g_unhook_due.store(true, std::memory_order_release);
        g_row_dirty.store(true, std::memory_order_release);
        KW_E("world.relevance_range: %s; visibilityRange is off until restart", g_fault_buf);
    }
}

void reset_cache_and_shrink() {
    std::lock_guard lock(g_cache_mu);
    g_cache_world = 0;
    g_cache_rule_rev = ~0ull;
    g_cache_tmap_count = 0;
    g_cache_tmap_vals = 0;
    g_walk.forget();
    g_perf_scans = 0;
    g_perf_scan_ns_sum = 0;
    g_perf_scan_ns_max = 0;
    g_perf_logged_base = false;
    g_perf50_scans = 0;
    g_perf50_scan_ns_sum = 0;
    g_perf50_scan_ns_max = 0;
    g_perf_logged_50 = false;
    std::vector<kw_rel::ResolvedTemplate>().swap(g_cached_targets);
    std::vector<kw_rel::EntityRange>().swap(g_scratch_entities);
    std::vector<kw_rel::ActiveRule>().swap(g_scratch_rules);
}

// Takes Kiln's links off the two distance tests. The game's functions keep the jump to kiln.hooks' stub, which then goes
// straight on to the original (or to other links). Coming back revives the same links: no thread stops, no new link slot.
void link_out(KilnHandle (&links)[2]) {
    for (KilnHandle& h : links) {
        if (h && g_hooks_api) g_hooks_api->revoke(h);
        h = 0;
    }
}

// Takes the listener and both links out when no custom rules remain (or after a fault).
void unhook_if_quiet(bool force = false) {
    if (!g_hooked.load(std::memory_order_acquire)) return;
    if (!force && g_rules.active_count() > 0 && !g_faulted.load(std::memory_order_acquire)) return;
    gf::Subscription s_obs;
    KilnHandle links[2]{};
    bool did_unhook = false;
    {
        std::lock_guard lock(g_hook_mu);
        if (!force && g_rules.active_count() > 0 && !g_faulted.load(std::memory_order_acquire)) return;
        if (g_hooked.load(std::memory_order_relaxed)) {
            s_obs = std::move(g_sub_obs);
            std::swap(links, g_links);
            g_hooked.store(false, std::memory_order_release);
            did_unhook = true;
        }
    }
    // Outside g_hook_mu, then report capability row outside any lock.
    s_obs = {};
    link_out(links);
    if (did_unhook && !force) report_row();
}

// ---- SEH-guarded bodies (no C++ objects with destructors or mutex locks in these frames) ---------------------------

struct RefreshCtx {
    uintptr_t storage;
    uintptr_t observers;
    bool rules_changed;
    uint32_t tmap_count;
    uintptr_t tmap_vals;
    uint32_t observer_count;
    uint64_t emap_cap;
    uint32_t emap_count;
    bool ok;
    kw_rel::StepTrace trace;
};

void refresh_body(void* arg) {
    auto& x = *static_cast<RefreshCtx*>(arg);
    g_scratch_entities.clear();
    kw_rel::trace_step(&x.trace, "obs.count", x.observers + static_cast<uintptr_t>(g_lay.observers_count));
    const uint8_t raw_obs = kw_rel::read_raw<uint8_t>(reinterpret_cast<const uint8_t*>(x.observers), g_lay.observers_count);
    x.observer_count = raw_obs < kw_rel::kMaxObservers ? static_cast<uint32_t>(raw_obs) : kw_rel::kMaxObservers;

    kw_rel::trace_step(&x.trace, "storage.registry", x.storage);
    const uintptr_t registry = *reinterpret_cast<const uintptr_t*>(x.storage);
    if (!registry) {
        x.tmap_count = 0;
        x.tmap_vals = 0;
        x.ok = true;
        return;
    }
    const uintptr_t tmap_addr = registry + static_cast<uintptr_t>(g_lay.reg_template_map);
    kw_rel::trace_step(&x.trace, "tmap.count", tmap_addr + static_cast<uintptr_t>(g_lay.map_count));
    const uint32_t tmap_count = kw_rel::read_raw<uint32_t>(reinterpret_cast<const uint8_t*>(tmap_addr), g_lay.map_count);
    kw_rel::trace_step(&x.trace, "tmap.vals_ptr", tmap_addr + static_cast<uintptr_t>(g_lay.map_values));
    const uintptr_t tmap_vals = kw_rel::read_raw<uintptr_t>(reinterpret_cast<const uint8_t*>(tmap_addr), g_lay.map_values);
    x.tmap_count = tmap_count;
    x.tmap_vals = tmap_vals;

    const bool targets_anew = g_cache_world != x.storage || x.rules_changed || g_cache_tmap_count != tmap_count ||
                              g_cache_tmap_vals != tmap_vals;
    if (targets_anew) {
        if (g_scratch_rules.empty()) {
            g_cached_targets.clear();
        } else if (!kw_rel::resolve_templates_in_registry(registry, g_lay, g_scratch_rules.data(), g_scratch_rules.size(),
                                                          g_cached_targets, &x.tmap_vals, &x.trace)) {
            x.ok = false;
            return;
        }
    }

    if (g_cached_targets.empty()) {
        x.ok = true;
        return;
    }

    if (!g_walk.step(x.storage, g_lay, g_cached_targets.data(), g_cached_targets.size(), targets_anew, g_scratch_entities,
                     &x.emap_cap, &x.emap_count, &x.trace)) {
        x.ok = false;
        return;
    }
    x.ok = true;
}

struct BeforeReadCtx {
    const void* masks;
    uint16_t prev_cur;
    kw_rel::StepTrace trace;
};
void before_read_body(void* arg) {
    auto& x = *static_cast<BeforeReadCtx*>(arg);
    kw_rel::trace_step(&x.trace, "masks.prev_cur", reinterpret_cast<uintptr_t>(x.masks));
    std::memcpy(&x.prev_cur, x.masks, sizeof x.prev_cur);
}

struct ApplyRelCtx {
    const void* track;
    void* masks;
    const void* pos;
    const void* observers;
    uint16_t prev_cur;
    float range_meters;
    bool applied;
    kw_rel::StepTrace trace;
};
void apply_rel_body(void* arg) {
    auto& x = *static_cast<ApplyRelCtx*>(arg);
    kw_rel::trace_step(&x.trace, "track.flags",
                       reinterpret_cast<uintptr_t>(x.track) + static_cast<uintptr_t>(g_lay.track_flags));
    const uint8_t flags = kw_rel::read_raw<uint8_t>(static_cast<const uint8_t*>(x.track), g_lay.track_flags);
    x.applied = kw_rel::apply_custom_range(x.prev_cur, static_cast<uint8_t*>(x.masks), flags,
                                           static_cast<const int32_t*>(x.pos),
                                           static_cast<const uint8_t*>(x.observers), g_lay, x.range_meters, &x.trace);
}

struct ReadEntityCtx {
    uintptr_t storage;
    uint32_t entity_id;
    bool ok;
    bool found;
    bool has_template;
    bool always_relevant;
    bool far_culling;
    uint8_t guid[16];
    kw_rel::StepTrace trace;
};
void read_entity_body(void* arg) {
    auto& x = *static_cast<ReadEntityCtx*>(arg);
    uintptr_t ti = 0;
    x.ok = kw_rel::find_entity_template(x.storage, g_lay, x.entity_id, &x.found, &ti, &x.trace);
    if (!x.ok || !x.found || !ti) return;
    x.has_template = true;
    kw_rel::trace_step(&x.trace, "tinfo.guid", ti);
    std::memcpy(x.guid, reinterpret_cast<const void*>(ti), 16);
    if (g_lay.tinfo_always_relevant >= 0) {
        kw_rel::trace_step(&x.trace, "tinfo.always_relevant", ti + static_cast<uintptr_t>(g_lay.tinfo_always_relevant));
        x.always_relevant = kw_rel::read_raw<uint8_t>(reinterpret_cast<const uint8_t*>(ti), g_lay.tinfo_always_relevant) != 0;
    }
    if (g_lay.tinfo_far_culling >= 0) {
        kw_rel::trace_step(&x.trace, "tinfo.far_culling", ti + static_cast<uintptr_t>(g_lay.tinfo_far_culling));
        x.far_culling = kw_rel::read_raw<uint8_t>(reinterpret_cast<const uint8_t*>(ti), g_lay.tinfo_far_culling) != 0;
    }
}

// ---- Hooks -----------------------------------------------------------------------------------------------------------

void on_observers_after(gf::world::observerList::AfterEvent& ev) {
    if (ev.unwinding() || ev.cancelled() || g_faulted.load(std::memory_order_relaxed)) return;
    if (!ev.storage || !is_server_storage(ev.storage)) return;
    if (g_rules.active_count() == 0) {
        if (!g_snap.empty()) g_snap.clear();
        return;
    }
    const uintptr_t obs = reinterpret_cast<uintptr_t>(ev.block);
    if (!obs) return;

    const uint64_t t0 = qpc_now();
    const uintptr_t storage = reinterpret_cast<uintptr_t>(ev.storage);
    size_t entity_count = 0;
    uint32_t observer_count = 0;
    uint64_t emap_cap = 0;
    uint32_t emap_count = 0;
    bool log_base_perf = false;
    bool log_50_perf = false;
    uint64_t snap_scans = 0, snap_ns_sum = 0, snap_ns_max = 0;
    {
        std::lock_guard cache_lock(g_cache_mu);
        const uint64_t rev = g_rules.revision();
        bool rules_changed = false;
        uint64_t pulled_rev = g_cache_rule_rev;
        if (g_cache_world != storage || g_cache_rule_rev != rev) {
            g_rules.active_rules(g_scratch_rules, &pulled_rev);
            rules_changed = true;
        }
        if (g_scratch_entities.capacity() < 64) g_scratch_entities.reserve(64);
        if (g_cached_targets.capacity() < 16) g_cached_targets.reserve(16);

        RefreshCtx ctx{storage, obs, rules_changed, 0, 0, 0, 0, 0, false, {"init", 0}};
        SehFault fault{};
        if (!seh_call_detail(&refresh_body, &ctx, &fault)) {
            trip_fault_detail("ObserverList after-hook faulted", &ctx.trace, &fault);
            return;
        }
        if (!ctx.ok) {
            trip_fault_detail("server template or entity map layout disagreed at runtime", &ctx.trace, nullptr);
            return;
        }
        g_cache_world = storage;
        g_cache_rule_rev = pulled_rev;
        g_cache_tmap_count = ctx.tmap_count;
        g_cache_tmap_vals = ctx.tmap_vals;
        entity_count = g_scratch_entities.size();
        observer_count = ctx.observer_count;
        emap_cap = ctx.emap_cap;
        emap_count = ctx.emap_count;
        g_snap.publish(obs, g_scratch_entities.data(), entity_count);

        const uint64_t dt_ns = qpc_delta_ns(t0, qpc_now());
        if (entity_count > 0 && !g_perf_logged_base) {
            ++g_perf_scans;
            g_perf_scan_ns_sum += dt_ns;
            if (dt_ns > g_perf_scan_ns_max) g_perf_scan_ns_max = dt_ns;
            if (g_perf_scans >= 120) {
                g_perf_logged_base = true;
                log_base_perf = true;
                snap_scans = g_perf_scans;
                snap_ns_sum = g_perf_scan_ns_sum;
                snap_ns_max = g_perf_scan_ns_max;
            }
        }
        if (entity_count >= kw_rel::kWarnManyEntities && !g_perf_logged_50) {
            ++g_perf50_scans;
            g_perf50_scan_ns_sum += dt_ns;
            if (dt_ns > g_perf50_scan_ns_max) g_perf50_scan_ns_max = dt_ns;
            if (g_perf50_scans >= 60) {
                g_perf_logged_50 = true;
                log_50_perf = true;
                snap_scans = g_perf50_scans;
                snap_ns_sum = g_perf50_scan_ns_sum;
                snap_ns_max = g_perf50_scan_ns_max;
            }
        }
    }
    c_observer_scans.fetch_add(1, std::memory_order_relaxed);
    if (log_base_perf || log_50_perf) {
        const uint64_t hits = c_scalar_hits.load(std::memory_order_relaxed) + c_avx2_hits.load(std::memory_order_relaxed);
        const uint64_t apply_ns = c_apply_ns_sum.load(std::memory_order_relaxed);
        const double avg_us = snap_scans ? static_cast<double>(snap_ns_sum) / (static_cast<double>(snap_scans) * 1000.0) : 0.0;
        const double max_us = static_cast<double>(snap_ns_max) / 1000.0;
        const double apply_avg_ns = hits ? static_cast<double>(apply_ns) / static_cast<double>(hits) : 0.0;
        KW_I("world.relevance_range: perf%s (%llu scans, entities=%zu, observers=%u, emap=%u/%llu): "
             "observer_refresh avg=%.1f us max=%.1f us; custom_apply hits=%llu avg=%.0f ns",
             log_50_perf ? "[50+]" : "", static_cast<unsigned long long>(snap_scans), entity_count, observer_count,
             emap_count, static_cast<unsigned long long>(emap_cap), avg_us, max_us,
             static_cast<unsigned long long>(hits), apply_avg_ns);
    }
    if (kw_rel::should_warn_many_creatures(entity_count, observer_count) &&
        !g_warned_many_creatures.exchange(true, std::memory_order_acq_rel)) {
        KW_W("world.relevance_range: %zu live creature(s) have a custom visibilityRange with %u active player(s): "
             "Kiln applies it as asked, but many far-visible creatures multiply replication traffic (roughly 1.5-4.8 KB/s "
             "per moving creature per player) and client animation CPU (50 creatures x 16 players can use ~1.2-3.8 MB/s "
             "server upload and ~1.5-4 ms/frame client CPU; see docs/kiln/modding/limits.md)",
             entity_count, observer_count);
    }
}

inline uint32_t id_of(const void* track) noexcept {
    uint32_t id = 0;
    if (track) std::memcpy(&id, track, sizeof id);
    return id;
}

// The rare way: an entity with a range of its own. Remembers the mask before the game's test, runs the test, then puts
// Kiln's answer for this range in its place. A fault in Kiln's part turns the feature off, and what the game's test wrote
// stands. An exception out of the game's test passes through: then nothing is changed.
template <uint32_t Which>
__declspec(noinline) void with_own_range(const void* track, void* masks, const void* position, const void* thresholds,
                                         const void* observers) {
    float range_meters = 0.0f;  // asked again: the snapshot may have changed since distance_link looked
    bool ours = masks && position && !g_faulted.load(std::memory_order_relaxed) &&
                g_snap.lookup(reinterpret_cast<uintptr_t>(observers), id_of(track), &range_meters);
    BeforeReadCtx before{masks, 0xffffu, {"init", 0}};
    SehFault fault{};
    if (ours && !seh_call_detail(&before_read_body, &before, &fault)) {
        trip_fault_detail("Kiln's part before the distance test faulted reading RelMasks", &before.trace, &fault);
        ours = false;
    }
    reinterpret_cast<DistanceTest>(g_behind[Which])(track, masks, position, thresholds, observers);
    if (!ours || g_faulted.load(std::memory_order_relaxed)) return;

    const uint64_t t0 = qpc_now();
    ApplyRelCtx ctx{track, masks, position, observers, before.prev_cur, range_meters, false, {"init", 0}};
    if (!seh_call_detail(&apply_rel_body, &ctx, &fault)) {
        trip_fault_detail(Which == kAvx2 ? "Kiln's part after RelevanceAvx2 faulted" : "Kiln's part after RelevanceScalar faulted",
                          &ctx.trace, &fault);
        return;
    }
    if (ctx.applied) {
        c_apply_ns_sum.fetch_add(qpc_delta_ns(t0, qpc_now()), std::memory_order_relaxed);
        (Which == kAvx2 ? c_avx2_hits : c_scalar_hits).fetch_add(1, std::memory_order_relaxed);
    }
}

// Kiln's link on a distance test. The game's workers come through here once per step for every replicated entity, nearly
// all of them without a range: those cost the entity's id, one look into the snapshot's filter and a jump to what is
// behind the link (musttail: this function is gone from the stack when the game's test runs, and all five arguments are
// where the game's caller put them). No lock, no allocation, no clock, no call. The id is read without a guard: the
// game's test reads the same record as its first act. The snapshot may change or empty meanwhile; EntitySnapshot::lookup
// says why that is safe.
template <uint32_t Which>
void distance_link(const void* track, void* masks, const void* position, const void* thresholds, const void* observers) {
    bool own = false;
    [[clang::always_inline]] own = g_snap.lookup(reinterpret_cast<uintptr_t>(observers), id_of(track), nullptr);
    if (own) [[unlikely]] {
        [[clang::musttail]] return with_own_range<Which>(track, masks, position, thresholds, observers);
    }
    [[clang::musttail]] return reinterpret_cast<DistanceTest>(g_behind[Which])(track, masks, position, thresholds, observers);
}

// Puts Kiln's link on one of the two tests, behind every other link there (the lowest priority): whoever else listens on
// the function sees the finished answer, whichever of the two came first.
bool link_in(uint32_t which, uintptr_t target, DistanceTest fn, const char* label) {
    if (!g_hooks_api || !target) return false;
    KilnHookOrder order{};
    order.size = sizeof order;
    order.priority = -1'000'000;
    order.label = KilnStr{label, std::strlen(label)};
    return g_hooks_api->raw_detour(g_owner, target, &order, reinterpret_cast<void*>(fn), &g_behind[which],
                                   &g_links[which]) == KILN_OK;
}

// Puts in the listener on ObserverList and both links on first non-zero visibilityRange. If one of them does not go in,
// the others come out again and world.relevance_range turns off.
bool ensure_hooked() {
    if (g_hooked.load(std::memory_order_acquire)) return !g_faulted.load(std::memory_order_acquire);
    bool need_report = false;
    bool ok = false;
    {
        std::lock_guard lock(g_hook_mu);
        if (g_hooked.load(std::memory_order_relaxed)) return !g_faulted.load(std::memory_order_acquire);
        if (!g_have || g_faulted.load(std::memory_order_acquire)) return false;

        auto s_obs = gf::world::observerList::after(g_owner, &on_observers_after, 0, 0, "world/ObserverList.relevance_range");
        const bool scalar = s_obs && link_in(kScalar, gf::world::relevanceScalar::address(), &distance_link<kScalar>,
                                             "world/RelevanceScalar.relevance_range");
        const bool avx2 = scalar && link_in(kAvx2, gf::world::relevanceAvx2::address(), &distance_link<kAvx2>,
                                            "world/RelevanceAvx2.relevance_range");
        if (!avx2) {
            link_out(g_links);
            KW_E("world.relevance_range: a hook did not go in (ObserverList %d, RelevanceScalar %s, RelevanceAvx2 %s)",
                 static_cast<int>(s_obs.status()), scalar ? "in" : "not in", scalar ? "not in" : "not tried");
            trip_fault_detail("one of the relevance hooks did not go in (see kiln.log)", nullptr, nullptr);
            need_report = true;
            ok = false;
        } else {
            g_sub_obs = std::move(s_obs);
            g_hooked.store(true, std::memory_order_release);
            KW_I("world.relevance_range: hooked ObserverList, RelevanceScalar and RelevanceAvx2 (custom visibilityRange active)");
            need_report = true;
            ok = true;
        }
    }
    if (need_report) report_row();
    return ok;
}

void KILN_CALL on_owner_retiring(KilnOwner owner, void*) {
    if (const uint32_t n = g_rules.clear_owner(owner)) {
        KW_I("world.relevance_range: owner %llu retired; cleared %u template visibilityRange layer(s)",
             static_cast<unsigned long long>(owner), n);
        if (g_rules.active_count() == 0) {
            g_snap.clear();
            g_unhook_due.store(true, std::memory_order_release);
        }
    }
}

void warn_large_range(KilnOwner owner, float range_m) {
    KW_W("world.relevance_range: owner %llu set visibilityRange to %.1f m (above %.0f m): Kiln applies it as asked, "
         "but the server unloads 256 m cells once all four corners are past 258 m from every player (roughly 258-620 m "
         "depending on position in the cell, pausing AI and flight), volumetric fog fades contrast around 350 m, "
         "and many far creatures add client animation and network cost (see docs/kiln/modding/limits.md)",
         static_cast<unsigned long long>(owner), static_cast<double>(range_m), static_cast<double>(kw_rel::kWarnAboveMeters));
}

// ---- C ABI table -----------------------------------------------------------------------------------------------------

uint32_t KILN_CALL r_available() { return (g_have && !g_faulted.load(std::memory_order_acquire)) ? 1u : 0u; }

KilnResult KILN_CALL r_set_template(KilnOwner owner, const uint8_t guid[16], float range_meters) {
    if (!guid || kw_rel::guid_zero(guid) || !std::isfinite(range_meters) || range_meters < 0.0f)
        return KILN_ERR_INVALID_ARGUMENT;
    if (!tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (range_meters > 0.0f) {
        if (!r_available() || !ensure_hooked()) return KILN_ERR_UNAVAILABLE;
    }

    bool warn_large = false, need_hook = false;
    const KilnResult rc = g_rules.set_template(owner, guid, range_meters, &warn_large, &need_hook);
    if (rc != KILN_OK) return rc;
    if (warn_large) warn_large_range(owner, range_meters);
    if (!need_hook) {
        g_snap.clear();
        unhook_if_quiet();
    }
    return KILN_OK;
}

KilnResult KILN_CALL r_clear_owner(KilnOwner owner) {
    if (!tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (g_rules.clear_owner(owner) > 0 && g_rules.active_count() == 0) {
        g_snap.clear();
        unhook_if_quiet();
    }
    return KILN_OK;
}

KilnResult KILN_CALL r_set_registry(const uint8_t guid[16], float range_meters, KilnOwner owner) {
    if (!guid || kw_rel::guid_zero(guid) || std::isnan(range_meters) || std::isinf(range_meters))
        return KILN_ERR_INVALID_ARGUMENT;
    if (!tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (range_meters > 0.0f) {
        if (!r_available() || !ensure_hooked()) return KILN_ERR_UNAVAILABLE;
    }

    bool warn_large = false, need_hook = false;
    const KilnResult rc = g_rules.set_registry(guid, range_meters, owner, &warn_large, &need_hook);
    if (rc != KILN_OK) return rc;
    if (warn_large) warn_large_range(owner, range_meters);
    if (!need_hook) {
        g_snap.clear();
        unhook_if_quiet();
    }
    return KILN_OK;
}

KilnResult KILN_CALL r_get_template(const uint8_t guid[16], KilnWorldRelevanceTemplateInfo* out) {
    if (!guid || kw_rel::guid_zero(guid) || !out || out->size < sizeof(KilnWorldRelevanceTemplateInfo))
        return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t sz = out->size;
    std::memset(out, 0, sizeof *out);
    out->size = sz;
    g_rules.get_template(guid, out);
    return KILN_OK;
}

KilnResult KILN_CALL r_get_entity(KilnEntity entity, KilnWorldRelevanceEntityInfo* out) {
    if (!entity || !out || out->size < sizeof(KilnWorldRelevanceEntityInfo)) return KILN_ERR_INVALID_ARGUMENT;
    if (!tick_thread()) return KILN_ERR_WRONG_THREAD;
    const uint32_t sz = out->size;
    std::memset(out, 0, sizeof *out);
    out->size = sz;

    const uintptr_t w = g_world.load(std::memory_order_acquire);
    if (!w || L.world_storage < 0) return KILN_ERR_NOT_FOUND;
    if (g_lay.storage_entities < 0 || g_lay.record_template < 0 || g_lay.entity_id < 0 || !L.map.ok())
        return KILN_ERR_UNAVAILABLE;

    ReadEntityCtx ctx{};
    ctx.storage = storage_of(w);
    ctx.entity_id = entity;
    ctx.trace = {"init", 0};
    SehFault fault{};
    if (!seh_call_detail(&read_entity_body, &ctx, &fault) || !ctx.ok) {
        if (fault.code) {
            KW_W("world.relevance_range: get_entity(%u) faulted at step=%s addr=0x%llx (exception 0x%08lx rip=0x%llx)",
                 entity, ctx.trace.step ? ctx.trace.step : "none", static_cast<unsigned long long>(ctx.trace.addr),
                 fault.code, static_cast<unsigned long long>(fault.rip));
        }
        return KILN_ERR_INTERNAL;
    }
    if (!ctx.found) return KILN_ERR_NOT_FOUND;

    const float custom = ctx.has_template ? g_rules.effective_for(ctx.guid) : 0.0f;
    kw_rel::fill_entity_info(ctx.has_template, ctx.guid, ctx.always_relevant, ctx.far_culling, custom,
                             r_available() != 0, g_hooked.load(std::memory_order_acquire), out);
    return KILN_OK;
}

KilnResult KILN_CALL r_status(KilnWorldRelevanceStatus* out) {
    if (!out || out->size < sizeof(KilnWorldRelevanceStatus)) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t sz = out->size;
    std::memset(out, 0, sizeof *out);
    out->size = sz;
    out->available = r_available();
    out->hooked = g_hooked.load(std::memory_order_acquire) ? 1u : 0u;
    out->faulted = g_faulted.load(std::memory_order_acquire) ? 1u : 0u;
    out->active_templates = g_rules.active_count();
    out->active_entities = g_snap.active_entities();
    out->scalar_hits = c_scalar_hits.load(std::memory_order_relaxed);
    out->avx2_hits = c_avx2_hits.load(std::memory_order_relaxed);
    out->observer_scans = c_observer_scans.load(std::memory_order_relaxed);
    out->faults = c_faults.load(std::memory_order_relaxed);
    const char* detail = "";
    if (out->faulted) {
        const char* why = g_fault_why.load(std::memory_order_acquire);
        detail = why ? why : "hook faulted";
    } else if (!g_have) {
        detail = g_unavail_why.c_str();
    }
    out->detail = KilnStr{detail, std::strlen(detail)};
    return KILN_OK;
}

const KilnWorldRelevanceApi kRelevanceTable = {
    {sizeof(KilnWorldRelevanceApi), KILN_WORLD_RELEVANCE_VERSION},
    &r_available,
    &r_set_template,
    &r_clear_owner,
    &r_set_registry,
    &r_get_template,
    &r_get_entity,
    &r_status,
};

}  // namespace

void relevance_range_resolve() {
    LARGE_INTEGER freq{};
    QueryPerformanceFrequency(&freq);
    g_qpc_freq = freq.QuadPart;

    g_lay = kw_rel::Layout{};
    g_lay.track_flags = cst("world/track.flags");
    g_lay.relmasks_pred_inv = cst("world/relmasks.pred_inv");
    g_lay.observers_count = cst("world/observers.count");
    g_lay.observers_entries = cst("world/observers.entries");
    g_lay.observer_slot = cst("world/observer.slot");
    g_lay.observer_pos_z = cst("world/observer.pos_z");
    g_lay.observer_hot_x = cst("world/observer.hot_x");
    g_lay.observer_hot_z = cst("world/observer.hot_z");
    g_lay.observer_stride = cst("world/observer.stride");
    g_lay.observer_normal_radius = cst("world/observer.normal_radius");

    g_lay.storage_entities = L.storage_entities;
    g_lay.map_bits = L.map.bits;
    g_lay.map_cap = L.map.cap;
    g_lay.map_keys = L.map.keys;
    g_lay.map_values = L.map.values;
    g_lay.map_count = L.map.count;
    g_lay.reg_template_map = cst("spawn/registry.template_map");
    g_lay.reg_template_map_cap = cst("spawn/registry.template_map_cap");
    g_lay.reg_template_map_values = cst("spawn/registry.template_map_values");
    g_lay.entity_id = L.entity_id;
    g_lay.record_template = cst("spawn/record.template");

    g_lay.tinfo_always_relevant = cst("gamedata/tinfo.always_relevant");
    g_lay.tinfo_far_culling = cst("gamedata/tinfo.far_culling");

    const bool feat_ok = feature("world.relevance_range");
    const bool syms_ok = gf::world::observerList::is_resolved() && gf::world::relevanceScalar::is_resolved() &&
                         gf::world::relevanceAvx2::is_resolved();

    if (L.world_storage < 0) {
        g_unavail_why = "kiln.world has no world storage offset on this build";
    } else if (!feat_ok || !syms_ok) {
        g_unavail_why = "world.relevance_range did not resolve on this game build";
    } else if (!kw_rel::relevance_layout_ok(g_lay)) {
        g_unavail_why = "captured relevance or entity-map layout is incomplete on this build";
    } else {
        g_have = true;
    }

    if (g_api && g_api->service) {
        const auto* hooks = static_cast<const KilnHooksApi*>(
            g_api->service(KilnStr{KILN_HOOKS_SERVICE, sizeof(KILN_HOOKS_SERVICE) - 1}, KILN_HOOKS_VERSION));
        if (hooks && hooks->header.size >= offsetof(KilnHooksApi, raw_detour) + sizeof(void*)) g_hooks_api = hooks;
        if (!hooks || hooks->header.size < offsetof(KilnHooksApi, unsubscribe_owner_retiring) + sizeof(void*) ||
            !hooks->subscribe_owner_retiring ||
            hooks->subscribe_owner_retiring(g_owner, &on_owner_retiring, nullptr, &g_retire_handle) != KILN_OK)
            KW_W("world.relevance_range: no owner-retiring observer here; template layers clear only via clear_owner");
    }
}

void relevance_range_ready() {
    report_row();
    KW_I("world.relevance_range: %s (nothing hooked until a non-zero visibilityRange is set)",
         g_have ? "ready" : g_unavail_why.c_str());
}

void relevance_range_pre() {
    const uintptr_t w = g_world.load(std::memory_order_acquire);
    const uintptr_t prev = g_last_pre_world.exchange(w, std::memory_order_acq_rel);
    if (prev && prev != w) {
        g_snap.clear();
        reset_cache_and_shrink();
        g_warned_many_creatures.store(false, std::memory_order_release);
    }
    if (g_unhook_due.exchange(false, std::memory_order_acq_rel)) unhook_if_quiet();
    if (g_row_dirty.exchange(false, std::memory_order_acq_rel)) report_row();
}

void relevance_range_world_event(const KilnWorldEvent* event) {
    if (!event || event->kind != KILN_WORLD_SERVER || event->event != KILN_WORLD_STOPPING) return;
    g_snap.clear();
    reset_cache_and_shrink();
    g_warned_many_creatures.store(false, std::memory_order_release);
    if (g_unhook_due.exchange(false, std::memory_order_acq_rel)) unhook_if_quiet();
}

void relevance_range_shutdown() {
    if (g_retire_handle && g_api && g_api->service) {
        const auto* hooks = static_cast<const KilnHooksApi*>(
            g_api->service(KilnStr{KILN_HOOKS_SERVICE, sizeof(KILN_HOOKS_SERVICE) - 1}, KILN_HOOKS_VERSION));
        if (hooks && hooks->header.size >= offsetof(KilnHooksApi, unsubscribe_owner_retiring) + sizeof(void*) &&
            hooks->unsubscribe_owner_retiring) {
            hooks->unsubscribe_owner_retiring(g_retire_handle);
        }
        g_retire_handle = 0;
    }
    g_snap.clear();
    unhook_if_quiet(/*force=*/true);
    reset_cache_and_shrink();
}

KilnResult relevance_range_register(const KilnApi* api, KilnOwner owner) {
    return api->register_service(
        owner, KilnStr{KILN_WORLD_RELEVANCE_SERVICE, sizeof(KILN_WORLD_RELEVANCE_SERVICE) - 1}, &kRelevanceTable);
}

}  // namespace kw

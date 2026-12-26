// SPDX-License-Identifier: MIT
// gate: binder worldState (kiln.world.relevance: server-only per-template horizontal visibility range in metres; lazy hooks on ObserverList, RelevanceScalar and RelevanceAvx2 adjust only RelMasks.cur_main_inv)
// kiln.world.relevance (native/core/abi/services/kiln_world_relevance.h, since 0.2.0-dev.33.37): per-template replication distance
// for creatures (creatures.visibilityRange and CreatureBlock.VisibilityRange). Portable core: relevance_range_core.h
// (host-tested under ASan/UBSan and TSan). Sigdb: sigdb/symbols/server.d/world-relevance.json; docs/re/world.md.
//
// Zero hooks are installed until a mod sets a non-zero visibility range. Once installed, ObserverList After refreshes
// the server world's lock-free entity snapshot before RelevanceBatchWorker dispatches worker threads, purging destroyed
// and reused entity IDs every step and recording the server's Observers* so a hosted client world is never touched.
// A failed subscribe or SEH exception turns only world.relevance_range off with a clear capability row reason.
#include <windows.h>

#include <atomic>
#include <cmath>
#include <cstring>
#include <mutex>
#include <string>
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
std::atomic<bool> g_row_dirty{false};
std::atomic<bool> g_unhook_due{false};
std::atomic<bool> g_warned_many_creatures{false};
std::mutex g_hook_mu;
gf::Subscription g_sub_obs;
gf::Subscription g_sub_sc_b;
gf::Subscription g_sub_sc_a;
gf::Subscription g_sub_av_b;
gf::Subscription g_sub_av_a;
KilnHandle g_retire_handle = 0;

// Per-world cached template resolutions (serialized by g_cache_mu across ObserverList After and world stop).
std::mutex g_cache_mu;
uintptr_t g_cache_world = 0;
uint64_t g_cache_rule_rev = ~0ull;
uint32_t g_cache_tmap_count = 0;
std::vector<kw_rel::ActiveRule> g_scratch_rules;
std::vector<kw_rel::ResolvedTemplate> g_cached_targets;
std::vector<kw_rel::EntityRange> g_scratch_entities;
std::atomic<uintptr_t> g_last_pre_world{0};

std::atomic<uint64_t> c_scalar_hits{0};
std::atomic<uint64_t> c_avx2_hits{0};
std::atomic<uint64_t> c_observer_scans{0};
std::atomic<uint64_t> c_faults{0};

// Thread-local match state captured in Before and consumed in After on the same worker thread.
// Non-custom entities miss on the lock-free Bloom filter in Before and leave valid = false, so After exits in one TLS check.
struct PendingRel {
    const void* masks = nullptr;
    uint16_t prev_cur = 0xffffu;
    float range_meters = 0.0f;
    bool valid = false;
};
thread_local PendingRel t_pending;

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

void trip_fault(const char* why, unsigned long code) {
    c_faults.fetch_add(1, std::memory_order_relaxed);
    g_fault_why.store(why, std::memory_order_release);
    if (!g_faulted.exchange(true, std::memory_order_acq_rel)) {
        g_snap.clear();
        g_unhook_due.store(true, std::memory_order_release);
        g_row_dirty.store(true, std::memory_order_release);
        if (code)
            KW_E("world.relevance_range: %s (exception 0x%08lx); visibilityRange is off until restart", why, code);
        else
            KW_E("world.relevance_range: %s; visibilityRange is off until restart", why);
    }
}

void reset_cache_and_shrink() {
    std::lock_guard lock(g_cache_mu);
    g_cache_world = 0;
    g_cache_rule_rev = ~0ull;
    g_cache_tmap_count = 0;
    std::vector<kw_rel::ResolvedTemplate>().swap(g_cached_targets);
    std::vector<kw_rel::EntityRange>().swap(g_scratch_entities);
    std::vector<kw_rel::ActiveRule>().swap(g_scratch_rules);
}

// Unsubscribes all 5 game_functions callbacks when no custom rules remain (or after a fault), so
// game_functions_core bypasses subscriber dispatch in one relaxed load. Physical detours stay installed and
// re-subscribing later reuses them without suspending threads or taking new link slots.
void unhook_if_quiet(bool force = false) {
    if (!g_hooked.load(std::memory_order_acquire)) return;
    if (!force && g_rules.active_count() > 0 && !g_faulted.load(std::memory_order_acquire)) return;
    gf::Subscription s_obs, s_sc_b, s_sc_a, s_av_b, s_av_a;
    bool did_unhook = false;
    {
        std::lock_guard lock(g_hook_mu);
        if (!force && g_rules.active_count() > 0 && !g_faulted.load(std::memory_order_acquire)) return;
        if (g_hooked.load(std::memory_order_relaxed)) {
            s_obs = std::move(g_sub_obs);
            s_sc_b = std::move(g_sub_sc_b);
            s_sc_a = std::move(g_sub_sc_a);
            s_av_b = std::move(g_sub_av_b);
            s_av_a = std::move(g_sub_av_a);
            g_hooked.store(false, std::memory_order_release);
            did_unhook = true;
        }
    }
    // Destroy moved subscriptions outside g_hook_mu, then report capability row outside any lock.
    s_obs = {};
    s_sc_b = {};
    s_sc_a = {};
    s_av_b = {};
    s_av_a = {};
    if (did_unhook && !force) report_row();
}

// ---- SEH-guarded bodies (no C++ objects with destructors or mutex locks in these frames) ---------------------------

struct RefreshCtx {
    uintptr_t storage;
    uintptr_t observers;
    bool rules_changed;
    uint32_t tmap_count;
    uint32_t observer_count;
    bool ok;
};

void refresh_body(void* arg) {
    auto& x = *static_cast<RefreshCtx*>(arg);
    g_scratch_entities.clear();
    const uint8_t raw_obs = kw_rel::read_raw<uint8_t>(reinterpret_cast<const uint8_t*>(x.observers), g_lay.observers_count);
    x.observer_count = raw_obs < kw_rel::kMaxObservers ? static_cast<uint32_t>(raw_obs) : kw_rel::kMaxObservers;
    const uintptr_t registry = *reinterpret_cast<const uintptr_t*>(x.storage);
    if (!registry) {
        x.tmap_count = 0;
        x.ok = true;
        return;
    }
    const uint32_t tmap_count = kw_rel::read_raw<uint32_t>(
        reinterpret_cast<const uint8_t*>(registry + static_cast<uintptr_t>(g_lay.reg_templates)), g_lay.map_count);
    x.tmap_count = tmap_count;

    if (g_cache_world != x.storage || x.rules_changed || g_cache_tmap_count != tmap_count) {
        if (g_scratch_rules.empty()) {
            g_cached_targets.clear();
        } else if (!kw_rel::resolve_templates_in_registry(registry, g_lay, g_scratch_rules.data(), g_scratch_rules.size(),
                                                          g_cached_targets)) {
            x.ok = false;
            return;
        }
    }

    if (g_cached_targets.empty()) {
        x.ok = true;
        return;
    }

    if (!kw_rel::collect_entities_for_templates(x.storage, g_lay, g_cached_targets.data(), g_cached_targets.size(),
                                                g_scratch_entities)) {
        x.ok = false;
        return;
    }
    x.ok = true;
}

struct BeforeReadCtx {
    const void* track;
    const void* masks;
    const void* observers;
    uint16_t prev_cur;
    float range_meters;
    bool matched;
};
void before_read_body(void* arg) {
    auto& x = *static_cast<BeforeReadCtx*>(arg);
    uint32_t eid = 0;
    std::memcpy(&eid, x.track, sizeof eid);
    if (!g_snap.lookup(reinterpret_cast<uintptr_t>(x.observers), eid, &x.range_meters)) return;
    std::memcpy(&x.prev_cur, x.masks, sizeof x.prev_cur);
    x.matched = true;
}

struct ApplyRelCtx {
    const void* track;
    void* masks;
    const void* pos;
    const void* observers;
    uint16_t prev_cur;
    float range_meters;
    bool applied;
};
void apply_rel_body(void* arg) {
    auto& x = *static_cast<ApplyRelCtx*>(arg);
    const uint8_t flags = kw_rel::read_raw<uint8_t>(static_cast<const uint8_t*>(x.track), g_lay.track_flags);
    x.applied = kw_rel::apply_custom_range(x.prev_cur, static_cast<uint8_t*>(x.masks), flags,
                                           static_cast<const int32_t*>(x.pos),
                                           static_cast<const uint8_t*>(x.observers), g_lay, x.range_meters);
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
};
void read_entity_body(void* arg) {
    auto& x = *static_cast<ReadEntityCtx*>(arg);
    uintptr_t ti = 0;
    x.ok = kw_rel::find_entity_template(x.storage, g_lay, x.entity_id, &x.found, &ti);
    if (!x.ok || !x.found || !ti) return;
    x.has_template = true;
    std::memcpy(x.guid, reinterpret_cast<const void*>(ti), 16);
    if (g_lay.tinfo_always_relevant >= 0)
        x.always_relevant = kw_rel::read_raw<uint8_t>(reinterpret_cast<const uint8_t*>(ti), g_lay.tinfo_always_relevant) != 0;
    if (g_lay.tinfo_far_culling >= 0)
        x.far_culling = kw_rel::read_raw<uint8_t>(reinterpret_cast<const uint8_t*>(ti), g_lay.tinfo_far_culling) != 0;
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

    const uintptr_t storage = reinterpret_cast<uintptr_t>(ev.storage);
    size_t entity_count = 0;
    uint32_t observer_count = 0;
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

        RefreshCtx ctx{storage, obs, rules_changed, 0, 0, false};
        unsigned long code = 0;
        if (!seh_call(&refresh_body, &ctx, &code)) {
            trip_fault("ObserverList after-hook faulted", code);
            return;
        }
        if (!ctx.ok) {
            trip_fault("server template or entity map layout disagreed at runtime", 0);
            return;
        }
        g_cache_world = storage;
        g_cache_rule_rev = pulled_rev;
        g_cache_tmap_count = ctx.tmap_count;
        entity_count = g_scratch_entities.size();
        observer_count = ctx.observer_count;
        g_snap.publish(obs, g_scratch_entities.data(), entity_count);
    }
    c_observer_scans.fetch_add(1, std::memory_order_relaxed);
    if (kw_rel::should_warn_many_creatures(entity_count, observer_count) &&
        !g_warned_many_creatures.exchange(true, std::memory_order_acq_rel)) {
        KW_W("world.relevance_range: %zu live creature(s) have a custom visibilityRange with %u active player(s): "
             "Kiln applies it as asked, but many far-visible creatures multiply replication traffic (roughly 1.5-4.8 KB/s "
             "per moving creature per player) and client animation CPU (50 creatures x 16 players can use ~1.2-3.8 MB/s "
             "server upload and ~1.5-4 ms/frame client CPU; see docs/kiln/modding/limits.md)",
             entity_count, observer_count);
    }
}

void relevance_before_common(const void* track, const void* masks, const void* observers) {
    t_pending.valid = false;
    if (!track || !masks || !observers || g_faulted.load(std::memory_order_relaxed) || g_snap.empty()) return;
    BeforeReadCtx ctx{track, masks, observers, 0xffffu, 0.0f, false};
    unsigned long code = 0;
    if (!seh_call(&before_read_body, &ctx, &code)) {
        trip_fault("relevance before-hook faulted reading EntityTrack or RelMasks", code);
        return;
    }
    if (!ctx.matched) return;
    t_pending.masks = masks;
    t_pending.prev_cur = ctx.prev_cur;
    t_pending.range_meters = ctx.range_meters;
    t_pending.valid = true;
}

void relevance_after_common(bool avx2, bool unwinding, bool cancelled, const void* track, void* masks, const void* pos,
                            const void* observers) {
    const PendingRel saved = t_pending;
    t_pending.valid = false;
    if (unwinding || cancelled || !saved.valid || saved.masks != masks) return;
    if (g_faulted.load(std::memory_order_relaxed)) return;
    if (!track || !masks || !pos || !observers) return;

    ApplyRelCtx ctx{track, masks, pos, observers, saved.prev_cur, saved.range_meters, false};
    unsigned long code = 0;
    if (!seh_call(&apply_rel_body, &ctx, &code)) {
        trip_fault(avx2 ? "RelevanceAvx2 after-hook faulted" : "RelevanceScalar after-hook faulted", code);
        return;
    }
    if (ctx.applied) {
        if (avx2)
            c_avx2_hits.fetch_add(1, std::memory_order_relaxed);
        else
            c_scalar_hits.fetch_add(1, std::memory_order_relaxed);
    }
}

void on_scalar_before(gf::world::relevanceScalar::BeforeEvent& ev) {
    relevance_before_common(ev.track, ev.masks, ev.observers);
}
void on_scalar_after(gf::world::relevanceScalar::AfterEvent& ev) {
    relevance_after_common(false, ev.unwinding(), ev.cancelled(), ev.track, ev.masks, ev.position, ev.observers);
}
void on_avx2_before(gf::world::relevanceAvx2::BeforeEvent& ev) {
    relevance_before_common(ev.track, ev.masks, ev.observers);
}
void on_avx2_after(gf::world::relevanceAvx2::AfterEvent& ev) {
    relevance_after_common(true, ev.unwinding(), ev.cancelled(), ev.track, ev.masks, ev.position, ev.observers);
}

// Installs all 3 game-function hooks atomically on first non-zero visibilityRange.
// If any subscribe fails, RAII Subscription destructors roll back partial hooks and world.relevance_range turns off.
bool ensure_hooked() {
    if (g_hooked.load(std::memory_order_acquire)) return !g_faulted.load(std::memory_order_acquire);
    bool need_report = false;
    bool ok = false;
    {
        std::lock_guard lock(g_hook_mu);
        if (g_hooked.load(std::memory_order_relaxed)) return !g_faulted.load(std::memory_order_acquire);
        if (!g_have || g_faulted.load(std::memory_order_acquire)) return false;

        auto s_obs = gf::world::observerList::after(g_owner, &on_observers_after, 0, 0, "world/ObserverList.relevance_range");
        auto s_sc_b = gf::world::relevanceScalar::before(g_owner, &on_scalar_before, 0, 0, "world/RelevanceScalar.before");
        auto s_sc_a = gf::world::relevanceScalar::after(g_owner, &on_scalar_after, 0, 0, "world/RelevanceScalar.after");
        auto s_av_b = gf::world::relevanceAvx2::before(g_owner, &on_avx2_before, 0, 0, "world/RelevanceAvx2.before");
        auto s_av_a = gf::world::relevanceAvx2::after(g_owner, &on_avx2_after, 0, 0, "world/RelevanceAvx2.after");

        if (!s_obs || !s_sc_b || !s_sc_a || !s_av_b || !s_av_a) {
            KW_E("world.relevance_range: hook subscribe failed (obs=%d sc_b=%d sc_a=%d av_b=%d av_a=%d)",
                 static_cast<int>(s_obs.status()), static_cast<int>(s_sc_b.status()), static_cast<int>(s_sc_a.status()),
                 static_cast<int>(s_av_b.status()), static_cast<int>(s_av_a.status()));
            trip_fault("one of the relevance hooks did not go in (see kiln.log)", 0);
            need_report = true;
            ok = false;
        } else {
            g_sub_obs = std::move(s_obs);
            g_sub_sc_b = std::move(s_sc_b);
            g_sub_sc_a = std::move(s_sc_a);
            g_sub_av_b = std::move(s_av_b);
            g_sub_av_a = std::move(s_av_a);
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
         "but the server area sleeps past ~242-258 m (AI and flight pause), volumetric fog fades contrast around 350 m, "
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
    unsigned long code = 0;
    if (!seh_call(&read_entity_body, &ctx, &code) || !ctx.ok) return KILN_ERR_INTERNAL;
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
    g_lay.reg_templates = L.reg_templates;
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

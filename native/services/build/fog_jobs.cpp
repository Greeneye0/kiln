// SPDX-License-Identifier: MIT
// gate: binder worldState (kiln.build: Shroud-removal jobs the fog VoxelWorld's 16-slot queue drops)
// kiln.build's hooks for fog_jobs.h (docs/re/build.md §19): FogJobPush observed (a job the full queue dropped is kept),
// VoxelWorldUpdate Before (kept jobs pushed back while the queue has free slots), VoxelWorldDestroy Before (a world's
// kept jobs forgotten). On by default: a pure engine-limit fix, nothing changes while the queue never fills.
// kiln/config/build.json "fogJobOverflow": false switches it off.
// The same hooks say how full the fog world's store is (fog_jobs.h StoreWatch, 0.2.0-dev.33.17): the world the lift
// pushes into is the fog world; its update reads the store's AllocatorStats (read only).

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>

#include <array>
#include <atomic>
#include <climits>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <mutex>
#include <string>

#include "fog_jobs.h"
#include "game_functions/build.g.h"
#include "internal.h"
#include "nlohmann/json.hpp"
#include "voxel_store_dynamic.h"

namespace kb {
namespace {
namespace gf = kiln::gate::functions;
namespace fj = kb::fogjobs;

constexpr int kEpisodesLogged = 16;  // overflows told at info level; later ones at debug

fj::Layout g_lay;
fj::Store g_store;
std::atomic<bool> g_active{false};
std::atomic<int> g_episodes{0};
std::atomic<bool> g_warned_lost{false};
std::atomic<bool> g_warned_failed{false};

// The fog store (fog_jobs.h StoreWatch): sigdb build/world.store and build/vstore.alloc, the world the lift pushes into.
int64_t g_world_store = -1, g_vstore_alloc = -1;
std::atomic<bool> g_store_diag{false};
std::atomic<uintptr_t> g_fog_world{0};
std::atomic<uint64_t> g_lift_pushed{0};  // the game's own pushes (the hooked call; Kiln's re-queues are unhooked)
std::mutex g_watch_mu;
fj::StoreWatch g_watch;

// Game memory through the SEH guard: a fault reads as "unreadable", never as a crash.
bool read_game(uintptr_t address, void* out, size_t n) noexcept {
    return address && seh_copy(out, reinterpret_cast<const void*>(address), n);
}

// What a look at a VoxelWorld's store gave: its numbers, no store (yet), or a read that failed.
enum class StoreRead : uint8_t { Ok, NoStore, Failed };

// A VoxelWorld's store, by the game's own AllocatorGetStats on [world + world.store] + vstore.alloc (the 88 bytes
// getUsedTerraformingBudget reads; docs/re/build.md §17).
StoreRead read_store(uintptr_t world, fj::StoreUse& u) noexcept {
    if (!g_store_diag.load(std::memory_order_acquire) || !world) return StoreRead::Failed;
    uintptr_t store = 0;
    if (!read_game(world + static_cast<uintptr_t>(g_world_store), &store, sizeof store)) return StoreRead::Failed;
    if (!store) return StoreRead::NoStore;
    void* const alloc = reinterpret_cast<void*>(store + static_cast<uintptr_t>(g_vstore_alloc));
    vstore_dyn::AllocatorStatsSnapshot st{};
    if (!gf::build::allocatorGetStats::call(g_owner, alloc, &st).ok()) return StoreRead::Failed;
    u.grows = voxel_store_dynamic_grows_fog(alloc);
    u.used = st.used_bytes;
    u.peak = st.peak_used_bytes;
    u.capacity = st.total_capacity_bytes;
    u.allocations = st.live_alloc_count;
    u.fallback = st.fallback_used_bytes;
    u.fallback_allocations = st.fallback_live_count;
    return StoreRead::Ok;
}

unsigned long long kib(uint64_t bytes) noexcept { return static_cast<unsigned long long>(bytes >> 10); }

void say_store(const fj::StoreUse& u, const fj::StoreSay& s) noexcept {
    if (s.line != fj::StoreSay::Line::None)
        logf(s.quiet ? KILN_LOG_DEBUG : KILN_LOG_INFO,
             "fog store: %u%% full %s (%llu job(s), used %llu KiB of %llu KiB, peak %llu KiB, %u allocations, fallback "
             "%llu KiB)",
             u.percent(), s.line == fj::StoreSay::Line::Drained ? "after the Shroud lift" : "while Shroud lift jobs run",
             static_cast<unsigned long long>(s.jobs), kib(u.used), kib(u.capacity), kib(u.peak), u.allocations,
             kib(u.fallback));
    if (s.warn_high)
        KB_W("fog store: %u%% full (used %llu KiB of %llu KiB): clearing the Shroud writes here, and the game drops a "
             "write that does not fit without a word, so Shroud may stay over part of a Flame Altar area",
             u.percent(), kib(u.used), kib(u.capacity));
    if (s.warn_fallback)
        KB_W("fog store: full: %u allocation(s), %llu KiB, went to the game's fallback heap (used %llu KiB of %llu KiB)",
             u.fallback_allocations, kib(u.fallback), kib(u.used), kib(u.capacity));
}

// Before each update of the fog world: busy while it has jobs queued or kept; a look at the store when StoreWatch asks.
void watch_store(uintptr_t world) noexcept {
    if (!g_store_diag.load(std::memory_order_acquire)) return;
    fj::Header h;
    const bool busy = (fj::read_header(g_lay, world, h, read_game) && h.count > 0) || g_store.pending() > 0;
    const uint64_t now = GetTickCount64();
    const uint64_t pushed = g_lift_pushed.load(std::memory_order_acquire);
    fj::StoreUse u;
    fj::StoreSay s;
    {
        std::lock_guard lock(g_watch_mu);
        if (!g_watch.due(busy, now, pushed)) return;
        const StoreRead r = read_store(world, u);
        if (r == StoreRead::NoStore) return;  // no store this update: the next update looks again
        if (r != StoreRead::Ok) {
            g_store_diag.store(false, std::memory_order_release);
            KB_W("fog store: Kiln stops reporting how full it is for this session (its stats could not be read)");
            return;
        }
        s = g_watch.see(busy, now, u, pushed);
    }
    say_store(u, s);
}

// The fog world went (destroyed, the server world stopped) or another took its place.
void forget_fog_world() noexcept {
    std::lock_guard lock(g_watch_mu);
    g_watch.forget();
}

void switch_off(const char* why) noexcept {
    g_active.store(false, std::memory_order_release);
    const size_t n = g_store.clear();
    if (!g_warned_failed.exchange(true))
        KB_W("fog removal queue: overflow fix off for this session (%s); %zu kept job(s) dropped: bases past the game's "
             "16th may keep their Shroud until the next world load",
             why, n);
}

// An announced overflow is over: its last kept job went back, or a newer job the game queued replaced it.
void log_drained(size_t requeued, size_t kept) noexcept {
    logf(g_episodes.load(std::memory_order_relaxed) <= kEpisodesLogged ? KILN_LOG_INFO : KILN_LOG_DEBUG,
         "fog removal queue: overflow cleared: %zu buffered job(s) re-queued, %zu replaced by newer ones", requeued,
         kept - requeued);
}

void on_push(const gf::build::fogJobPush::Event& ev) noexcept {
    // A cancelled push never ran: its job is not the game's to keep.
    if (ev.cancelled()) return;
    const auto world = reinterpret_cast<uintptr_t>(ev.voxelWorld);
    // The world the lift pushes into is the fog world (the store watch follows it, also after the overflow fix switched
    // itself off for the session).
    if (world && g_fog_world.exchange(world, std::memory_order_acq_rel) != world) forget_fog_world();
    if (world) g_lift_pushed.fetch_add(1, std::memory_order_acq_rel);
    if (!g_active.load(std::memory_order_acquire)) return;
    fj::Job j;
    if (!world || !seh_copy(j.min.data(), ev.boxMin, sizeof j.min) || !seh_copy(j.size.data(), ev.boxSize, sizeof j.size) ||
        !seh_copy(j.mask.data(), ev.idMask, sizeof j.mask))
        return;
    const fj::Tail t = fj::tail(g_lay, world, j, read_game);
    if (t == fj::Tail::Unreadable) return;  // not a queue Kiln can read: leave the game's call as it was
    try {
        const fj::NoteResult r = g_store.note(world, j, t != fj::Tail::Job);
        if (r.lost && !g_warned_lost.exchange(true))
            KB_W("fog removal queue: a world already keeps %zu Shroud removal jobs past the game's queue; a further one "
                 "was dropped as the game would have",
                 fj::kMaxKeptPerWorld);
        if (r.drained) log_drained(r.episode_requeued, r.episode_kept);
    } catch (...) {
    }
}

void on_update(gf::build::voxelWorldUpdate::BeforeEvent& ev) noexcept {
    const auto world = reinterpret_cast<uintptr_t>(ev.voxelWorld);
    if (world && world == g_fog_world.load(std::memory_order_acquire)) {
        try {
            watch_store(world);
        } catch (...) {
        }
    }
    if (g_store.pending() == 0 || !g_active.load(std::memory_order_acquire)) return;
    uint64_t slots = 0;
    try {
        const auto call = [&](uintptr_t w, const fj::Job& j) noexcept {
            return gf::build::fogJobPush::call_unhooked(g_owner, reinterpret_cast<void*>(w), j.min.data(), j.size.data(),
                                                        j.mask.data())
                .ok();
        };
        const fj::RefillResult r = g_store.refill(
            world, [&](const fj::Job& j) noexcept { return fj::try_push(g_lay, world, j, read_game, call, &slots); });
        if (r.announce) {
            const int n = g_episodes.fetch_add(1, std::memory_order_relaxed);
            logf(n < kEpisodesLogged ? KILN_LOG_INFO : KILN_LOG_DEBUG,
                 "fog removal queue overflowed %llu slots; buffered %zu job(s), re-queuing them as slots free "
                 "(Shroud lift over Flame Altar bases)",
                 static_cast<unsigned long long>(slots), r.episode_kept);
        }
        if (r.drained) log_drained(r.episode_requeued, r.episode_kept);
        if (r.failed) switch_off("the game's queue did not take a job back");
    } catch (...) {
    }
}

void on_destroy(gf::build::voxelWorldDestroy::BeforeEvent& ev) noexcept {
    try {
        uintptr_t world = reinterpret_cast<uintptr_t>(ev.voxelWorld);
        g_store.forget(world);
        if (world && g_fog_world.compare_exchange_strong(world, 0, std::memory_order_acq_rel)) forget_fog_world();
    } catch (...) {
    }
}

void on_sub_disabled(KilnHandle) noexcept { switch_off("one of its hooks faulted and was switched off"); }

bool config_enabled() {
    char path[1024];
    size_t len = 0;
    if (!g_api || !g_api->path || g_api->path(KILN_PATH_CONFIG, path, sizeof path, &len) != KILN_OK || len >= sizeof path)
        return true;
    std::ifstream file(std::filesystem::path(std::u8string(reinterpret_cast<const char8_t*>(path), len)) / "build.json");
    if (!file) return true;
    const auto doc = nlohmann::json::parse(file, nullptr, false);
    if (!doc.is_object() || !doc.contains("fogJobOverflow") || !doc["fogJobOverflow"].is_boolean()) return true;
    return doc["fogJobOverflow"].get<bool>();
}

bool cst(const char* name, int64_t& v) noexcept {
    return g_api && g_api->constant && g_api->constant(kstr(name), &v) == KILN_OK;
}

bool resolve_layout(fj::Layout& l) noexcept {
    return cst("build/fogq.jobs", l.jobs) && cst("build/fogq.count", l.count) && cst("build/fogq.capacity", l.capacity) &&
           cst("build/fogjob.size", l.job_size) && cst("build/fogjob.max", l.job_max) &&
           cst("build/fogjob.mask", l.job_mask) && l.valid();
}

// The store watch: the VoxelWorld's store pointer and the allocator in it (build.voxel_store_dynamic's captures), and the
// game's AllocatorGetStats. Without them the overflow fix still runs; kiln.log says the watch is off.
bool resolve_store() noexcept {
    return cst("build/world.store", g_world_store) && cst("build/vstore.alloc", g_vstore_alloc) && g_world_store > 0 &&
           g_world_store < 0x100000 && (g_world_store & 7) == 0 && g_vstore_alloc >= 0 && g_vstore_alloc < 0x1000 &&
           (g_vstore_alloc & 7) == 0 && gf::build::allocatorGetStats::is_resolved();
}

}  // namespace

void fog_jobs_install() {
    try {
        if (!config_enabled()) {
            KB_I("fog removal queue: overflow fix off by kiln/config/build.json (fogJobOverflow: false)");
            return;
        }
        if (!g_api || !g_api->feature || !g_api->feature(kstr("build.fog_job_overflow"))) {
            KB_W("fog removal queue: overflow fix off (sigdb feature build.fog_job_overflow unavailable on this game "
                 "build): with more than 16 Flame Altar bases, the Shroud may stay over some of them");
            return;
        }
        if (!resolve_layout(g_lay) || !gf::build::fogJobPush::is_resolved() || !gf::build::voxelWorldUpdate::is_resolved() ||
            !gf::build::voxelWorldDestroy::is_resolved()) {
            KB_W("fog removal queue: overflow fix off (queue layout or game functions unresolved)");
            return;
        }
        // Teardown first and the push observer last: a job is only ever kept once it can be pushed back and forgotten.
        auto destroy = gf::build::voxelWorldDestroy::before<&on_destroy>(g_owner, 0, KILN_GF_SUB_NO_CALLER,
                                                                         "build/VoxelWorldDestroy", &on_sub_disabled);
        auto update = destroy ? gf::build::voxelWorldUpdate::before<&on_update>(
                                    g_owner, 0, KILN_GF_SUB_NO_CALLER, "build/VoxelWorldUpdate", &on_sub_disabled)
                              : gf::Subscription{};
        // INT32_MIN: Kiln's own observer, innermost, so it sees the arguments the game's push received
        auto push = update ? gf::build::fogJobPush::observe<&on_push>(g_owner, INT32_MIN, KILN_GF_SUB_NO_CALLER,
                                                                      "build/FogJobPush", &on_sub_disabled)
                           : gf::Subscription{};
        if (!push) {
            KB_W("fog removal queue: overflow fix off (could not hook %s)",
                 !destroy ? "build/VoxelWorldDestroy" : !update ? "build/VoxelWorldUpdate" : "build/FogJobPush");
            return;  // the subscriptions made so far unsubscribe here
        }
        g_store_diag.store(resolve_store(), std::memory_order_release);
        g_active.store(true, std::memory_order_release);
        (void)destroy.detach();
        (void)update.detach();
        (void)push.detach();
        KB_I("fog removal queue: overflow fix on (Shroud removal jobs past the game's %llu-job queue are kept and "
             "re-queued)",
             16ull);
        if (!g_store_diag.load(std::memory_order_acquire))
            KB_I("fog store: Kiln does not report how full it is on this game build (build/world.store, "
                 "build/vstore.alloc or build/AllocatorGetStats unresolved)");
    } catch (...) {
        KB_W("fog removal queue: overflow fix off (unexpected exception during install)");
    }
}

void fog_jobs_world_closed() noexcept {
    try {
        g_store.clear();
        if (g_fog_world.exchange(0, std::memory_order_acq_rel)) forget_fog_world();
    } catch (...) {
    }
}

// ---- the lab debug channel (debug.cpp): the fog world, its store, and a Shroud lift job of one's own ----
namespace {

// The server world's FogQuery: its fog world and FogVoxelMapping (kiln.queries' captures queries/fog.world and
// queries/fog.mapping, docs/kiln/services/queries.md).
bool fog_query(uintptr_t& world, uintptr_t& mapping) noexcept {
    world = mapping = 0;
    int64_t wo = -1, mo = -1;
    const uintptr_t sw = server_world();
    if (!sw || !g_api || !g_api->singleton || !cst("queries/fog.world", wo) || !cst("queries/fog.mapping", mo) || wo < 0 ||
        mo < 0)
        return false;
    uintptr_t q = g_api->singleton(sw, kstr("FogQuery"));
    if (!q) q = g_api->singleton(sw, kstr("keen::FogQuery"));
    return q && read_game(q + static_cast<uintptr_t>(wo), &world, sizeof world) &&
           read_game(q + static_cast<uintptr_t>(mo), &mapping, sizeof mapping) && world && mapping;
}

void log_store(const char* what, uintptr_t world) {
    fj::StoreUse u;
    if (read_store(world, u) != StoreRead::Ok)
        return KB_I("build debug: %s store %p unreadable", what, reinterpret_cast<void*>(world));
    KB_I("build debug: %s store of world %p: %u%% (used %llu KiB of %llu KiB, peak %llu KiB, %u allocations, "
         "fallback %u / %llu KiB)",
         what, reinterpret_cast<void*>(world), u.percent(), kib(u.used), kib(u.capacity), kib(u.peak), u.allocations,
         u.fallback_allocations, kib(u.fallback));
}

}  // namespace

void fog_debug_store() {
    uintptr_t qw = 0, mapping = 0;
    const bool have_query = fog_query(qw, mapping);
    const uintptr_t pushed = g_fog_world.load(std::memory_order_acquire);
    const uintptr_t world = pushed ? pushed : qw;
    fj::Header h;
    const bool head = world && fj::read_header(g_lay, world, h, read_game);
    KB_I("build debug: fog world %p (pushed into %p, FogQuery %p, mapping %p), queue %llu of %llu, kept %zu, watch %s",
         reinterpret_cast<void*>(world), reinterpret_cast<void*>(pushed), have_query ? reinterpret_cast<void*>(qw) : nullptr,
         reinterpret_cast<void*>(mapping), head ? static_cast<unsigned long long>(h.count) : 0ull,
         head ? static_cast<unsigned long long>(h.capacity) : 0ull, g_store.pending(),
         g_store_diag.load() ? "on" : "off");
    if (head) {
        // each queued job: its box and its cursor (the 12 bytes after max, docs/re/build.md §19), in fog units (0.5 m)
        for (uint64_t i = 0; i < h.count && i < 32; ++i) {
            uint8_t e[fj::kMaxJobSize];
            int32_t mn[3], mx[3], cur[3];
            if (!read_game(static_cast<uintptr_t>(h.data + i * static_cast<uint64_t>(g_lay.job_size)), e,
                           static_cast<size_t>(g_lay.job_size)))
                break;
            std::memcpy(mn, e, sizeof mn);
            std::memcpy(mx, e + g_lay.job_max, sizeof mx);
            std::memcpy(cur, e + g_lay.job_max + sizeof mx, sizeof cur);
            KB_I("build debug:   job %llu min (%d, %d, %d) max (%d, %d, %d) cursor (%d, %d, %d)",
                 static_cast<unsigned long long>(i), mn[0], mn[1], mn[2], mx[0], mx[1], mx[2], cur[0], cur[1], cur[2]);
        }
    }
    if (world) log_store("fog", world);
    if (const VoxelWorld* v = vox(); v && v->voxels) log_store("solid", v->voxels);
}

void fog_debug_levels(int64_t levels_off) {
    uintptr_t world = 0, mapping = 0;
    uint8_t t[256];
    if (!fog_query(world, mapping) || levels_off < 0 || levels_off > 0x10000 ||
        !read_game(mapping + static_cast<uintptr_t>(levels_off), t, sizeof t))
        return KB_I("build debug: foglevels: no FogVoxelMapping, or its table at +0x%llx is unreadable",
                    static_cast<unsigned long long>(levels_off));
    uint32_t per[256] = {};
    for (uint8_t v : t) ++per[v];
    std::string hist;
    for (int lv = 0; lv < 256; ++lv)
        if (per[lv]) hist += " " + std::to_string(lv) + ":" + std::to_string(per[lv]);
    KB_I("build debug: foglevels mapping %p +0x%llx: level:ids%s", reinterpret_cast<void*>(mapping),
         static_cast<unsigned long long>(levels_off), hist.c_str());
    for (int row = 0; row < 256; row += 64) {
        std::string line;
        char b[4];
        for (int i = row; i < row + 64; ++i) {
            std::snprintf(b, sizeof b, "%x", t[i] < 16 ? t[i] : 15);
            line += b;
        }
        KB_I("build debug:   ids %3d..%3d: %s", row, row + 63, line.c_str());
    }
}

void fog_debug_push(double x, double y, double z, double side, int max_level, int64_t levels_off) {
    uintptr_t qw = 0, mapping = 0;
    uint8_t t[256];
    if (!fog_query(qw, mapping) || levels_off < 0 || levels_off > 0x10000 ||
        !read_game(mapping + static_cast<uintptr_t>(levels_off), t, sizeof t))
        return KB_I("build debug: fogpush: no FogQuery or FogVoxelMapping");
    if (!gf::build::fogJobPush::is_resolved() || !(side > 0) || side > 4096)
        return KB_I("build debug: fogpush: FogJobPush unresolved, or a side outside 0..4096 m");
    // the lift's mask (docs/re/build.md §19): the ids whose level is set and at most the Flame level
    std::array<uint64_t, 4> mask{};
    uint32_t ids = 0;
    for (int id = 0; id < 256; ++id)
        if (t[id] != 0 && t[id] <= max_level) mask[id >> 6] |= 1ull << (id & 63), ++ids;
    // the lift's box in fog units (0.5 m): min = trunc(min m * 2), size = trunc(side m * 2)
    const double c[3] = {x, y, z};
    std::array<int32_t, 3> mn{}, sz{};
    for (int a = 0; a < 3; ++a) {
        mn[a] = static_cast<int32_t>(std::trunc((c[a] - side / 2) * 2));
        sz[a] = static_cast<int32_t>(std::trunc(side * 2));
    }
    const auto r = gf::build::fogJobPush::call(g_owner, reinterpret_cast<void*>(qw), mn.data(), sz.data(), mask.data());
    fj::Header h;
    const bool head = fj::read_header(g_lay, qw, h, read_game);
    KB_I("build debug: fogpush world %p min (%d, %d, %d) size %d: %u ids (levels 1..%d), call %s, queue %llu, kept %zu",
         reinterpret_cast<void*>(qw), mn[0], mn[1], mn[2], sz[0], ids, max_level, r.ok() ? "ok" : "failed",
         head ? static_cast<unsigned long long>(h.count) : 0ull, g_store.pending());
}

}  // namespace kb

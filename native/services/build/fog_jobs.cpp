// SPDX-License-Identifier: MIT
// gate: binder worldState (kiln.build: Shroud-removal jobs the fog VoxelWorld's 16-slot queue drops)
// kiln.build's hooks for fog_jobs.h (docs/re/build.md §19): FogJobPush observed (a job the full queue dropped is kept),
// VoxelWorldUpdate Before (kept jobs pushed back while the queue has free slots), VoxelWorldDestroy Before (a world's
// kept jobs forgotten). On by default: a pure engine-limit fix, nothing changes while the queue never fills.
// kiln/config/build.json "fogJobOverflow": false switches it off.

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>

#include <atomic>
#include <climits>
#include <cstdint>
#include <filesystem>
#include <fstream>

#include "fog_jobs.h"
#include "game_functions/build.g.h"
#include "internal.h"
#include "nlohmann/json.hpp"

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

// Game memory through the SEH guard: a fault reads as "unreadable", never as a crash.
bool read_game(uintptr_t address, void* out, size_t n) noexcept {
    return address && seh_copy(out, reinterpret_cast<const void*>(address), n);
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
    if (ev.cancelled() || !g_active.load(std::memory_order_acquire)) return;
    const auto world = reinterpret_cast<uintptr_t>(ev.voxelWorld);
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
    if (g_store.pending() == 0 || !g_active.load(std::memory_order_acquire)) return;
    const auto world = reinterpret_cast<uintptr_t>(ev.voxelWorld);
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
        g_store.forget(reinterpret_cast<uintptr_t>(ev.voxelWorld));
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

bool resolve_layout(fj::Layout& l) noexcept {
    auto cst = [](const char* name, int64_t& v) noexcept {
        return g_api && g_api->constant && g_api->constant(kstr(name), &v) == KILN_OK;
    };
    return cst("build/fogq.jobs", l.jobs) && cst("build/fogq.count", l.count) && cst("build/fogq.capacity", l.capacity) &&
           cst("build/fogjob.size", l.job_size) && cst("build/fogjob.max", l.job_max) &&
           cst("build/fogjob.mask", l.job_mask) && l.valid();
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
        g_active.store(true, std::memory_order_release);
        (void)destroy.detach();
        (void)update.detach();
        (void)push.detach();
        KB_I("fog removal queue: overflow fix on (Shroud removal jobs past the game's %llu-job queue are kept and "
             "re-queued)",
             16ull);
    } catch (...) {
        KB_W("fog removal queue: overflow fix off (unexpected exception during install)");
    }
}

void fog_jobs_world_closed() noexcept {
    try {
        g_store.clear();
    } catch (...) {
    }
}

}  // namespace kb

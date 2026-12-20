// SPDX-License-Identifier: MIT
// gate: binder worldState (kiln.build: sleeping water chunks the game would never wake again)
// The game retries failed water wakes through a fixed 100-entry array. With more than 100 chunks in its set of failed wakes
// it retries none of them, for as long as the world runs: that water stays still, and adds to it fail (docs/re/world.md
// "Waking a sleeping chunk, and the 100-chunk ceiling"). The WaterMaintenance Before-hook empties the set when it is over
// the limit, the way the game empties it when it makes a world's water, at most once a second (water_wake.h before_step);
// each chunk keeps its wake request, so the game's own step tries those wakes again. No water chunk, no request and no heap
// is touched, and at 100 or fewer nothing is written.
// On wherever this process runs a world's water (a dedicated server, a hosting player's game), with or without the water
// heap's growth. The hook runs inside the game's call of the step, on that call's thread, whichever it is: the step itself
// changes the set without a lock, so nothing else in the game can be using the set while the step runs. Off with one line
// when the sigdb feature is missing: the game then acts as without Kiln.

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>

#include <atomic>
#include <cstdint>

#include "game_functions/build.g.h"
#include "internal.h"
#include "water_wake.h"

namespace kb {
namespace {
namespace gf = kiln::gate::functions;

water_wake::FailedSet g_set{};
std::atomic<bool> g_on{false};
std::atomic<uint32_t> g_thread{0};    // the thread the last maintenance step ran on (lab debug line)
std::atomic<uint64_t> g_emptied{0};   // times (lab debug line)
std::atomic<uint64_t> g_released{0};  // chunks (lab debug line)
// The pace is one for the process. Two worlds' steps on two threads at once (not seen in the game) would share it: the one
// that finds it busy looks again next step.
std::atomic_flag g_pace_busy = ATOMIC_FLAG_INIT;
water_wake::Pace g_pace;  // only while holding g_pace_busy

void on_maintenance(gf::build::waterMaintenance::BeforeEvent& ev) noexcept {
    if (!g_on.load(std::memory_order_acquire)) return;
    g_thread.store(GetCurrentThreadId(), std::memory_order_relaxed);
    if (g_pace_busy.test_and_set(std::memory_order_acquire)) return;
    const water_wake::Acted a = water_wake::before_step(ev.simulation, g_set, &seh_copy, GetTickCount64(), g_pace);
    g_pace_busy.clear(std::memory_order_release);
    if (!a.looked) return;
    switch (a.r.what) {
        case water_wake::Release::NotNeeded:
            return;
        case water_wake::Release::Emptied:
            g_emptied.fetch_add(1, std::memory_order_relaxed);
            g_released.fetch_add(a.r.count, std::memory_order_relaxed);
            if (a.line.say == water_wake::Pace::Say::First)
                KB_I("water: %u sleeping water chunks could not start to flow again, and with more than %lld the game stops "
                     "trying them until the world is loaded again; Kiln let it try them again (said once until the game "
                     "restarts)",
                     a.r.count, static_cast<long long>(g_set.limit));
            else if (a.line.say == water_wake::Pace::Say::Again)
                KB_D("water: Kiln let the game try sleeping water chunks again %llu more time(s) since the last line (%llu "
                     "chunks in all)",
                     static_cast<unsigned long long>(a.line.times), static_cast<unsigned long long>(a.line.chunks));
            return;
        case water_wake::Release::Unexpected:
            if (g_on.exchange(false, std::memory_order_acq_rel))
                KB_W("water: the retry fix for sleeping water is off until the game restarts (the game's list of %u failed "
                     "wakes does not look as Kiln expects); some water may stay still until the world is loaded again",
                     a.r.count);
            return;
        case water_wake::Release::Unreadable:
            if (g_on.exchange(false, std::memory_order_acq_rel))
                KB_W("water: the retry fix for sleeping water is off until the game restarts (Kiln could not read or write "
                     "the game's list of failed wakes); some water may stay still until the world is loaded again");
            return;
    }
}

void on_sub_disabled(KilnHandle) noexcept {
    if (g_on.exchange(false, std::memory_order_acq_rel))
        KB_W("water: the retry fix for sleeping water is off until the game restarts (its hook faulted and was switched off)");
}

bool resolve(water_wake::FailedSet& f) noexcept {
    auto cst = [](const char* name, int64_t& v) noexcept {
        return g_api && g_api->constant && g_api->constant(kstr(name), &v) == KILN_OK;
    };
    return cst("build/water.sim_world", f.sim_world) && cst("build/water.wake_failed", f.count) &&
           cst("build/water.wake_failed_bits", f.bits) && cst("build/water.wake_failed_capacity", f.capacity) &&
           cst("build/water.wake_retry_limit", f.limit) && f.valid();
}

}  // namespace

void water_wake_install() noexcept {
    try {
        if (!g_api || !g_api->feature || !g_api->feature(kstr("build.water_wake_retry")) || !resolve(g_set) ||
            !gf::build::waterMaintenance::is_resolved()) {
            KB_I("water: the retry fix for sleeping water is off on this game build (sigdb feature build.water_wake_retry "
                 "unavailable); the game acts as without Kiln");
            return;
        }
        auto sub = gf::build::waterMaintenance::before<&on_maintenance>(g_owner, 0, KILN_GF_SUB_NO_CALLER,
                                                                        "build/WaterMaintenance", &on_sub_disabled);
        if (!sub) {
            KB_W("water: the retry fix for sleeping water is off (could not hook build/WaterMaintenance)");
            return;
        }
        (void)sub.detach();
        g_on.store(true, std::memory_order_release);
    } catch (...) {
        KB_W("water: the retry fix for sleeping water is off (unexpected exception during install)");
    }
}

void water_wake_debug() {
    KB_I("build debug: water retry fix %s: emptied the set %llu time(s), %llu chunks in all; the maintenance step ran on "
         "thread %u, this line on %u",
         g_on.load() ? "on" : "off", static_cast<unsigned long long>(g_emptied.load()),
         static_cast<unsigned long long>(g_released.load()), g_thread.load(), static_cast<uint32_t>(GetCurrentThreadId()));
}

}  // namespace kb

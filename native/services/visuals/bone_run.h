// SPDX-License-Identifier: MIT
// gate: binder visuals (what both bone services share on their way into the game: a guarded call, the one clock, and how long
// a stage may work; own_pose.cpp, bone_layer.cpp)
#pragma once
#include <windows.h>

#include <chrono>
#include <cstdint>

#include "seh.h"

namespace kbr {

// kiln-game-value: not a game value: kiln.world gives a stage 1 ms a slice and takes one out for good that needs more ten times
// in a row. A character that finds this time used up keeps what it had and is first in the next step
constexpr auto kSliceTime = std::chrono::microseconds(400);
// kiln-game-value: not a game value: characters left waiting before the log says so, once
constexpr uint32_t kSayWaiting = 300;

using Clock = std::chrono::steady_clock;

// The clock a clip's start and end are stamped with on the managed side (IBoneHost.NowMs: the performance counter).
// GetTickCount64 is another one: the two part by seconds in a long session, and it moves in steps of 16 ms.
inline int64_t clock_ms() {
    return std::chrono::duration_cast<std::chrono::milliseconds>(Clock::now().time_since_epoch()).count();
}

// kiln.visuals' one guard (seh.h), in the shape bone_layer_core.h's Run takes.
inline bool run_guarded(void (*fn)(void*), void* context) { return kvis::seh::run_guarded(fn, context); }
using kvis::seh::guarded;

}  // namespace kbr

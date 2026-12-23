// SPDX-License-Identifier: MIT
// Lock-free shutdown progress marker for kiln-tools.dll: read by kiln-core only if on_unload times out at exit.
#pragma once
#include <atomic>

namespace kiln::tools {
inline std::atomic<const char*> g_unload_step{""};
inline std::atomic<bool> g_unloading{false};

inline void begin_unload() noexcept {
    g_unloading.store(true, std::memory_order_relaxed);
    g_unload_step.store("start", std::memory_order_release);
}
inline void set_unload_step(const char* step) noexcept {
    if (g_unloading.load(std::memory_order_relaxed))
        g_unload_step.store(step ? step : "", std::memory_order_release);
}
inline const char* unload_step() noexcept {
    return g_unload_step.load(std::memory_order_acquire);
}
}  // namespace kiln::tools

// SPDX-License-Identifier: MIT
// Optional bridge between Kiln and the Lua runtime it ships. Upstream EMF tables stay untouched.
#pragma once
#include <atomic>
#include "../lua/src/lua_host/library_api.h"

namespace kemf {
inline std::atomic<const emf::lua::LibraryApi*> lua_libraries{nullptr};
inline void reset_libraries(uint32_t kind) {
    if (const auto* api = lua_libraries.load(std::memory_order_acquire)) api->reset(api->self, kind);
}
}  // namespace kemf

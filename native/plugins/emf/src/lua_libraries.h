// SPDX-License-Identifier: MIT
// Optional bridge between Kiln and the Lua runtime it ships. Upstream EMF tables stay untouched.
#pragma once
#include <atomic>
#include "../lua/src/lua_host/library_api.h"
#include "../lua/src/lua_host/saves_api.h"

namespace kemf {
inline std::atomic<const emf::lua::LibraryApi*> lua_libraries{nullptr};
inline void reset_libraries(uint32_t kind) {
    if (const auto* api = lua_libraries.load(std::memory_order_acquire)) api->reset(api->self, kind);
}
// The Lua host's thread for the Lua mods' saved data (saves_api.h); null while none was started: every save is then
// written at once, on the world's step.
inline std::atomic<const emf::lua::SavesApi*> lua_saves{nullptr};
}  // namespace kemf

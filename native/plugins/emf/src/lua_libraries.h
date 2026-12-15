// SPDX-License-Identifier: MIT
// Optional bridge between Kiln and the Lua runtime it ships. Upstream EMF tables stay untouched.
#pragma once
#include "../lua/src/lua_host/library_api.h"

namespace kemf {
inline const emf::lua::LibraryApi* lua_libraries = nullptr;
inline void reset_libraries(uint32_t kind) {
    if (lua_libraries) lua_libraries->reset(lua_libraries->self, kind);
}
}  // namespace kemf

// SPDX-License-Identifier: MIT
#pragma once
#include "library_exchange.h"
#include "lua.h"

struct EmfWorld;
namespace emf::lua {
struct LibraryPending {
    int callback;
    uint32_t world;
    uint64_t epoch, deadline;
};
struct LibraryListener {
    int callback;
    LibraryExchange::Subscription filter;
};
struct LibraryInbox {
    uint64_t instance = 0;
    std::map<uint64_t, LibraryPending> pending;
    std::map<uint64_t, LibraryListener> listeners;
};
struct LibraryPeer {
    lua_State* L;
    LibraryInbox& inbox;
    LibraryExchange& exchange;
    std::string_view id;
};

// Platform-specific script identity, world lifetime and protected entry supplied by the Lua host.
LibraryPeer library_peer(lua_State* L);
uint32_t library_world_kind(lua_State* L);
void push_library_world(lua_State* L, EmfWorld* world);
bool library_callback(lua_State* L, int args);

void open_libraries(lua_State* L);
void drop_libraries(LibraryPeer s);
void deliver_libraries(LibraryPeer s, EmfWorld* world, int kind);
}  // namespace emf::lua

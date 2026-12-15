// SPDX-License-Identifier: MIT
// Test-only operating system adapter. Compile the real EMF Lua bindings, JSON codec and in-process
// exchange on Linux with Lua 5.4. The script ID and world below stand in for the Windows host.
#include "library_bindings.h"
#include "lauxlib.h"
#include "lualib.h"
#include <memory>

struct EmfWorld { uint32_t kind; };
namespace emf::lua {
namespace {
struct Fixture {
    lua_State* L = luaL_newstate();
    EmfWorld world{0};
    LibraryExchange exchange;
    LibraryApi api = exchange.api();
    LibraryInbox inbox;
    std::string error;

    Fixture() {
        luaL_openlibs(L);
        inbox.instance = exchange.next();
        lua_newtable(L);
        open_libraries(L);
        lua_setglobal(L, "emf");
        lua_pushinteger(L, world.kind);
        lua_setglobal(L, "world");
    }
    ~Fixture() {
        drop_libraries({L, inbox, exchange, "lua-shop"});
        lua_close(L);
    }
};
std::unique_ptr<Fixture> test;
}
LibraryPeer library_peer(lua_State* L) { return {L, test->inbox, test->exchange, "lua-shop"}; }
uint32_t library_world_kind(lua_State* L) { return static_cast<uint32_t>(luaL_checkinteger(L, 1)); }
void push_library_world(lua_State* L, EmfWorld* world) { lua_pushinteger(L, world->kind); }
bool library_callback(lua_State* L, int args) {
    if (lua_pcall(L, args, 0, 0) == LUA_OK) return true;
    test->error = lua_tostring(L, -1);
    lua_pop(L, 1);
    return false;
}

extern "C" const LibraryApi* start_lua() {
    test = std::make_unique<Fixture>();
    return &test->api;
}
extern "C" void end_lua() { test.reset(); }
extern "C" void change_world(uint32_t kind) {
    test->api.reset(test->api.self, test->world.kind);
    test->world.kind = kind;
    lua_pushinteger(test->L, kind);
    lua_setglobal(test->L, "world");
}
extern "C" void reload_lua() {
    drop_libraries(library_peer(test->L));
    test->inbox.instance = test->exchange.next();
}
extern "C" const char* step_lua(const char* script) {
    test->error.clear();
    test->exchange.begin_step(test->world.kind);
    deliver_libraries(library_peer(test->L), &test->world, test->world.kind);
    if (test->error.empty() && luaL_dostring(test->L, script) != LUA_OK) {
        test->error = lua_tostring(test->L, -1);
        lua_pop(test->L, 1);
    }
    return test->error.empty() ? nullptr : test->error.c_str();
}
}  // namespace emf::lua

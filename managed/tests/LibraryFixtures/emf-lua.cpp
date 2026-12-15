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
constexpr const char* kWorldMeta = "kiln.test.world";
EmfWorld* check_world(lua_State* L, int index) {
    return static_cast<EmfWorld*>(luaL_checkudata(L, index, kWorldMeta));
}
int w_is_server(lua_State* L) {
    lua_pushboolean(L, check_world(L, 1)->kind == LibraryExchange::server);
    return 1;
}
int w_is_client(lua_State* L) {
    lua_pushboolean(L, check_world(L, 1)->kind == LibraryExchange::client);
    return 1;
}
struct Fixture {
    lua_State* L = luaL_newstate();
    EmfWorld world{0};
    int world_refs[3] = {LUA_NOREF, LUA_NOREF, LUA_NOREF};
    LibraryExchange exchange;
    LibraryApi api = exchange.api();
    LibraryInbox inbox;
    std::string error;

    Fixture() {
        luaL_openlibs(L);
        inbox.instance = exchange.next();
        luaL_newmetatable(L, kWorldMeta);
        static const luaL_Reg methods[] = {{"is_server", w_is_server}, {"is_client", w_is_client}, {nullptr, nullptr}};
        luaL_newlib(L, methods);
        lua_setfield(L, -2, "__index");
        lua_pop(L, 1);
        const char* names[3] = {"server_world", "prediction_world", "client_world"};
        for (uint32_t kind = 0; kind < 3; ++kind) {
            auto* ud = static_cast<EmfWorld*>(lua_newuserdatauv(L, sizeof(EmfWorld), 0));
            ud->kind = kind;
            luaL_setmetatable(L, kWorldMeta);
            lua_pushvalue(L, -1);
            lua_setglobal(L, names[kind]);
            world_refs[kind] = luaL_ref(L, LUA_REGISTRYINDEX);
        }
        lua_newtable(L);
        open_libraries(L);
        lua_setglobal(L, "emf");
        lua_rawgeti(L, LUA_REGISTRYINDEX, world_refs[world.kind]);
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
uint32_t library_world_kind(lua_State* L) { return check_world(L, 1)->kind; }
void push_library_world(lua_State* L, EmfWorld* world) {
    const uint32_t kind = world && world->kind < 3 ? world->kind : 0;
    lua_rawgeti(L, LUA_REGISTRYINDEX, test->world_refs[kind]);
}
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
    test->world.kind = kind < 3 ? kind : 0;
    lua_rawgeti(test->L, LUA_REGISTRYINDEX, test->world_refs[test->world.kind]);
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

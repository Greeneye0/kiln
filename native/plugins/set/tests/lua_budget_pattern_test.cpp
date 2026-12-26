// SPDX-License-Identifier: MIT
// SET's script budget (lua_budget.h: 50 ms and a million instructions per host callback) also ends a string search that
// backtracks for long. Such a search runs inside one call of string.find and runs no Lua instruction meanwhile, so it
// needs the vendored lstrlib.c's own look at the count hook (native/third_party/lua/lstrlib.c lookhook).
#include <chrono>
#include <cstdio>
#include <cstring>

#include "lua.h"
#include "lauxlib.h"
#include "lualib.h"
#include "lua_budget.h"

int main() {
    lua_State* L = luaL_newstate();
    luaL_openlibs(L);
    kset::budget::install(L);
    int failures = 0;
    {
        kset::budget::Scope scope;
        const auto start = std::chrono::steady_clock::now();
        const int rc = luaL_dostring(L, "local s = ('a'):rep(32)\nfound = s:find(('a*'):rep(8) .. 'b')\n");
        const auto ms = std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::steady_clock::now() - start).count();
        const char* err = rc != LUA_OK ? lua_tostring(L, -1) : "";
        const bool ok = rc != LUA_OK && err && std::strstr(err, "budget exceeded") && ms < 2000;
        std::printf("%s a backtracking string search ends at the budget (rc %d, %lld ms, %s)\n", ok ? "PASS" : "FAIL", rc,
                    static_cast<long long>(ms), err ? err : "");
        failures += !ok;
        lua_settop(L, 0);
    }
    {
        kset::budget::Scope scope;
        const int rc = luaL_dostring(L, "assert(('hello world'):find('o w') == 5 and ('x'):rep(3):gsub('x', 'y') == 'yyy')");
        std::printf("%s an ordinary search still works under the budget\n", rc == LUA_OK ? "PASS" : "FAIL");
        failures += rc != LUA_OK;
    }
    lua_close(L);
    std::printf("lua-budget-pattern: %d failures\n", failures);
    return failures ? 1 : 0;
}

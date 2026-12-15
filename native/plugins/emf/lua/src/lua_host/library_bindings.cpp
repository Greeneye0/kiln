// SPDX-License-Identifier: MIT
// gate: binder hosted (bundled EMF Lua, copied JSON and the callback's world kind only)
#include "library_bindings.h"
#include "lauxlib.h"
#include "lua_json.h"

namespace emf::lua {
namespace {
int refused(lua_State* L, const char* reason) {
    lua_pushnil(L);
    lua_pushstring(L, reason);
    return 2;
}

std::string key(lua_State* L, int index) {
    size_t size;
    const char* bytes = luaL_checklstring(L, index, &size);
    const std::string_view name(bytes, size);
    const auto colon = name.find(':');
    if (size > 192 || colon == std::string_view::npos || colon == 0 || colon + 1 == size ||
        name.find(':', colon + 1) != std::string_view::npos || name.find('\0') != std::string_view::npos)
        luaL_error(L, "expected a provider:member name of at most 192 bytes");
    return std::string(name);
}
uint32_t version(lua_State* L, int index) {
    const auto major = luaL_checkinteger(L, index);
    if (major < 1 || major > INT32_MAX) luaL_error(L, "expected a positive API major version");
    return static_cast<uint32_t>(major);
}

void prune_stale(LibraryPeer s) {
    for (auto it = s.inbox.pending.begin(); it != s.inbox.pending.end();) {
        if (it->second.epoch != s.exchange.epoch(it->second.world)) {
            s.exchange.cancel(s.inbox.instance, it->first);
            luaL_unref(s.L, LUA_REGISTRYINDEX, it->second.callback);
            it = s.inbox.pending.erase(it);
        } else {
            ++it;
        }
    }
}

int request(lua_State* L) {
    auto s = library_peer(L);
    const uint32_t kind = library_world_kind(L);
    const auto name = key(L, 2);
    const auto major = version(L, 3);
    luaL_checktype(L, 5, LUA_TFUNCTION);
    if (kind != LibraryExchange::server && kind != LibraryExchange::client) return refused(L, "wrong_world");
    if (s.inbox.pending.size() >= LibraryExchange::max_pending) prune_stale(s);
    if (s.inbox.pending.size() >= LibraryExchange::max_pending) return refused(L, "busy");
    std::string input;
    if (!encode_value(L, 4, input, LibraryExchange::max_bytes)) return refused(L, "invalid_payload");
    lua_pushvalue(L, 5);
    const int callback = luaL_ref(L, LUA_REGISTRYINDEX);
    uint64_t ticket = 0, epoch = 0;
    const auto deadline = LibraryExchange::now_ms() + 10000;
    if (auto* why = s.exchange.request(s.inbox.instance, s.id, kind, name, major, std::move(input), ticket, epoch, deadline)) {
        luaL_unref(L, LUA_REGISTRYINDEX, callback);
        return refused(L, why);
    }
    try {
        s.inbox.pending.emplace(ticket, LibraryPending{callback, kind, epoch, deadline});
    } catch (...) {
        s.exchange.cancel(s.inbox.instance, ticket);
        luaL_unref(L, LUA_REGISTRYINDEX, callback);
        throw;
    }
    lua_pushboolean(L, true);
    return 1;
}

int subscribe(lua_State* L) {
    auto s = library_peer(L);
    auto name = key(L, 1);
    const auto major = version(L, 2);
    luaL_checktype(L, 3, LUA_TFUNCTION);
    size_t side_len = 0;
    const char* side_ptr = luaL_optlstring(L, 4, "server", &side_len);
    const std::string_view side(side_ptr, side_len);
    if (side != "server" && side != "client") return refused(L, "wrong_world");
    if (s.inbox.listeners.size() >= LibraryExchange::max_listeners) return refused(L, "busy");
    const uint32_t kind = side == "server" ? LibraryExchange::server : LibraryExchange::client;
    lua_pushvalue(L, 3);
    const int callback = luaL_ref(L, LUA_REGISTRYINDEX);
    const auto token = s.exchange.next();
    try {
        s.inbox.listeners.emplace(token, LibraryListener{callback, {std::move(name), major, kind, token}});
    } catch (...) {
        luaL_unref(s.L, LUA_REGISTRYINDEX, callback);
        throw;
    }
    lua_pushinteger(L, static_cast<lua_Integer>(token));
    return 1;
}

int unsubscribe(lua_State* L) {
    auto s = library_peer(L);
    const auto it = s.inbox.listeners.find(static_cast<uint64_t>(luaL_checkinteger(L, 1)));
    const bool found = it != s.inbox.listeners.end();
    if (found) {
        luaL_unref(L, LUA_REGISTRYINDEX, it->second.callback);
        s.inbox.listeners.erase(it);
    }
    lua_pushboolean(L, found);
    return 1;
}

// Decode under call_lua's allocation and time limits. No native address reaches the script.
int invoke(lua_State* L) {
    auto& msg = *static_cast<const LibraryExchange::Delivery*>(lua_touserdata(L, 3));
    lua_settop(L, 2); // function, world
    if (!msg.error && decode_value(L, msg.value)) lua_pushnil(L);
    else {
        lua_pushnil(L);
        lua_pushstring(L, msg.error ? msg.error : "invalid_reply");
    }
    lua_call(L, 3, 0);
    return 0;
}
bool deliver(LibraryPeer s, EmfWorld* world, int callback, LibraryExchange::Delivery& msg, bool once) {
    auto* L = s.L;
    lua_pushcfunction(L, invoke);
    lua_rawgeti(L, LUA_REGISTRYINDEX, callback);
    if (once) luaL_unref(L, LUA_REGISTRYINDEX, callback);
    push_library_world(L, world);
    lua_pushlightuserdata(L, &msg);
    return library_callback(L, 3);
}
}  // namespace

void open_libraries(lua_State* L) {
    static const luaL_Reg methods[] = {{"call", request}, {"subscribe", subscribe}, {"unsubscribe", unsubscribe}, {nullptr, nullptr}};
    luaL_newlib(L, methods);
    lua_setfield(L, -2, "libraries");
}

void drop_libraries(LibraryPeer s) {
    for (const auto& [ticket, item] : s.inbox.pending) {
        s.exchange.cancel(s.inbox.instance, ticket);
        if (s.L) luaL_unref(s.L, LUA_REGISTRYINDEX, item.callback);
    }
    s.inbox.pending.clear();
    for (const auto& [token, item] : s.inbox.listeners)
        if (s.L) luaL_unref(s.L, LUA_REGISTRYINDEX, item.callback);
    s.inbox.listeners.clear();
}

void deliver_libraries(LibraryPeer s, EmfWorld* world, int kind) {
    if (kind != LibraryExchange::client && kind != LibraryExchange::server) return;
    auto& exchange = s.exchange;
    const auto boundary = exchange.next();
    const auto now = LibraryExchange::now_ms();
    uint64_t ticket = 0;
    for (;;) {
        auto it = s.inbox.pending.upper_bound(ticket);
        if (it == s.inbox.pending.end() || it->first >= boundary) break;
        ticket = it->first;
        const auto item = it->second;
        if (item.epoch != exchange.epoch(item.world)) {
            exchange.cancel(s.inbox.instance, ticket);
            luaL_unref(s.L, LUA_REGISTRYINDEX, item.callback);
            s.inbox.pending.erase(it);
            continue;
        }
        if (item.world != static_cast<uint32_t>(kind)) continue;
        LibraryExchange::Delivery msg{};
        if (!exchange.receive(s.inbox.instance, ticket, msg)) {
            if (now < item.deadline) continue;
            exchange.cancel(s.inbox.instance, ticket);
            msg.error = "timeout";
        }
        s.inbox.pending.erase(it);
        if (!deliver(s, world, item.callback, msg, true)) return;
    }
    // Look the token up again after every callback. A listener may remove itself or a later listener.
    size_t remaining = 256; // per-script callback budget even with many matching subscriptions
    uint64_t token = 0;
    for (;;) {
        auto it = s.inbox.listeners.upper_bound(token);
        if (it == s.inbox.listeners.end() || it->first >= boundary) break;
        token = it->first;
        if (it->second.filter.world != static_cast<uint32_t>(kind)) continue;
        size_t index = 0;
        LibraryExchange::Delivery msg{};
        while ((it = s.inbox.listeners.find(token)) != s.inbox.listeners.end() &&
               exchange.read(it->second.filter, index, msg.value))
            if (!deliver(s, world, it->second.callback, msg, false) || --remaining == 0) return;
    }
}
}  // namespace emf::lua

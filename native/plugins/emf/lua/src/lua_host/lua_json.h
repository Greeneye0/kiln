#pragma once
#include <string>
#include <string_view>
// emf.json (Lua host 1.18): JSON text <-> Lua values for mods that send tables over emf.bus.
struct lua_State;

namespace emf::lua {

// Pushes the emf.json table (encode, decode, null) onto the stack.
void push_json_table(lua_State* L);
bool encode_value(lua_State* L, int index, std::string& text, size_t max_bytes = 1u << 20);
bool decode_value(lua_State* L, std::string_view text);

}  // namespace emf::lua

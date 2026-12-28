#!/usr/bin/env bash
# Host tests of kiln-emf against fake Kiln services (no game, no Wine): who hosts, the ABI, the model, the glue, chat and
# commands, building pickup, names, doors, permissions, paths and the enemy and move orders.
set -euo pipefail
. "$(cd "$(dirname "$0")" && pwd)/common.sh"
t_hosting() {
python3 -I "$here/hosting_test.py" "$here/../src" "$out"
}
par hosting t_hosting
t_package_owner() {
# review of G5b: a package switched off runs under a plain owner kiln.gate does not count as there (src/package_owner.h)
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -I"$here/../src" -I"$here/../include" -I"$here/../../../core/abi" \
    "$here/package_owner_test.cpp" -o "$out/package_owner_test"
"$out/package_owner_test"
}
par package_owner t_package_owner
t_abi() {
g++ -std=c++20 -Wall -Wextra -I"$here/../include" "$here/abi_test.cpp" -o "$out/abi_test"
"$out/abi_test"
}
par abi t_abi
t_compat_ticks() {
g++ -std=c++20 -Wall -Wextra -I"$here/../src" "$here/compat_ticks_test.cpp" -o "$out/compat_ticks_test"
"$out/compat_ticks_test"
}
par compat_ticks t_compat_ticks
t_mod_keys() {
g++ -std=c++20 -Wall -Wextra "$here/mod_keys_test.cpp" -o "$out/mod_keys_test"
"$out/mod_keys_test"
}
par mod_keys t_mod_keys
t_bundled_lua() {
g++ -std=c++20 -Wall -Wextra -I"$here/../src" "$here/bundled_lua_test.cpp" -o "$out/bundled_lua_test"
"$out/bundled_lua_test"
}
par bundled_lua t_bundled_lua
t_mod_switch() {
# a profile entry's switch over mod.json's "enabled": false (src/mod_switch.h; Beastmaster, Nexus 412)
g++ -std=c++20 -Wall -Wextra -I"$here/../src" "$here/mod_switch_test.cpp" -o "$out/mod_switch_test"
"$out/mod_switch_test"
}
par mod_switch t_mod_switch
t_ws_value() {
# world_setting_set's value check (Kiln 0.2.0-dev.32: no range for mods, only what kiln.settings can take)
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -I"$here/../src" -I"$here/../../../core/abi" "$here/ws_value_test.cpp" -o "$out/ws_value_test"
"$out/ws_value_test"
}
par ws_value t_ws_value
t_client_probe() {
g++ -std=c++20 -Wall -Wextra -I"$here/host" -I"$here/../include" "$here/client_probe_test.cpp" -o "$out/client_probe_test"
"$out/client_probe_test"
}
par client_probe t_client_probe
t_v26_model() {
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -I"$here/../include" -I"$here/../src" \
    "$here/v26_model_test.cpp" "$here/../src/v26_model.cpp" -o "$out/v26_model_test"
"$out/v26_model_test"
}
par v26_model t_v26_model
t_glue() {
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread \
    -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players" \
    -I"$here/../../../third_party" "$here/glue_test.cpp" "$here/../src/api_windows.cpp" "$here/../src/png_decode.cpp" "$here/../src/api_wheel.cpp" "$here/../src/api_attributes.cpp" "$here/../src/api_level.cpp" "$here/../src/api_components.cpp" "$here/../src/api_events.cpp" "$here/../src/api_v40.cpp" "$here/../src/api_paths.cpp" "$here/../src/api_villagers.cpp" "$here/../src/villager_model.cpp" "$here/../src/api_terrain.cpp" "$here/../src/v26_model.cpp" \
    -o "$out/glue_test"
"$out/glue_test" "$out"
"$out/glue_test" "$out" no-render
}
par glue t_glue
t_chat() {
# Chat speaker identity, SYSTEM flags and queued delivery through the production api_game.cpp.
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread -ffunction-sections -fdata-sections \
    -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players" \
    "$here/chat_test.cpp" "$here/../src/v26_model.cpp" -Wl,--gc-sections -o "$out/chat_test"
"$out/chat_test"
}
par chat t_chat
t_commands() {
# on_chat's waiting lines through the production commands.cpp: the overflow warning is logged once per burst.
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread \
    -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players" \
    "$here/commands_test.cpp" "$here/../src/commands.cpp" -o "$out/commands_test"
"$out/commands_test"
}
par commands t_commands
t_commands_kiln() {
# EMF commands through kiln.chat.commands: the production commands.cpp over the core's real registry and a fake Kiln.Chat.
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread     -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players"     -I"$here/../../../core/src/services" "$here/commands_kiln_test.cpp" "$here/../src/commands.cpp" -o "$out/commands_kiln_test"
"$out/commands_kiln_test"
}
par commands_kiln t_commands_kiln
t_remove_building() {
# v36 checked building pickup/refunds through native build/items/content and rarity-aware pickups.
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread -ffunction-sections -fdata-sections \
    -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players" \
    "$here/remove_building_test.cpp" -Wl,--gc-sections -o "$out/remove_building_test"
"$out/remove_building_test"
}
par remove_building t_remove_building
t_character_name() {
# v30 custom character names through the appended kiln.players read.
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread \
    -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players" \
    "$here/character_name_test.cpp" "$here/../src/api_v40.cpp" -o "$out/character_name_test"
"$out/character_name_test"
}
par character_name t_character_name
t_doors() {
# v38 directional doors through the appended native service.
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread \
    -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players" \
    "$here/doors_test.cpp" "$here/../src/api_v40.cpp" "$here/../src/api_doors.cpp" -o "$out/doors_test"
"$out/doors_test"
}
par doors t_doors
t_permissions() {
# v43 permissions through kiln.players: the production adapter, no game reads.
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread \
    -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players" \
    "$here/permissions_test.cpp" "$here/../src/api_v40.cpp" -o "$out/permissions_test"
"$out/permissions_test"
}
par permissions t_permissions
t_paths() {
# v37/v48/v49 paths: production adapter, absent service and a fake native pull queue.
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread \
    -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players" \
    "$here/path_test.cpp" "$here/../src/api_v40.cpp" "$here/../src/api_paths.cpp" -o "$out/path_test"
"$out/path_test"
}
par paths t_paths
t_path_walk() {
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread \
    -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players" \
    "$here/path_walk_test.cpp" "$here/../src/api_v40.cpp" "$here/../src/api_paths.cpp" -o "$out/path_walk_test"
"$out/path_walk_test"
}
par path_walk t_path_walk
t_orders() {
# v39 enemy orders and v40 move orders on kiln.creature_control leases, kiln.creatures and kiln.spawn (0.2.0-dev.31.13;
# also built natively: emf-orders-test).
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread \
    -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players" \
    "$here/orders_test.cpp" "$here/../src/api_v40.cpp" "$here/../src/api_orders.cpp" "$here/../src/orders_model.cpp" \
    "$here/../src/api_hit_rules.cpp" "$here/../src/hit_rules_model.cpp" \
    -o "$out/orders_test"
"$out/orders_test"
"$out/orders_test" renumbered  # the same game on a build that renumbered enemy01::State and FactionType
}
par orders t_orders
par_wait

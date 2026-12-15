#!/usr/bin/env bash
# Host tests of kiln-emf's EmfApi v10 wheel, v18 attributes, v22-v26 logic, v28-v49 answers, v28 on_player, v29 item names, v31 on_hit, v32 buffs, v33 markers, v35 player_view and v39/v40 orders (src/v26_model.*, api_*.cpp
# against fake Kiln services): no game, no Wine.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:=$here/../../../build}"
out=$KILN_OUT/emf-host-test
mkdir -p "$out"
python3 -I "$here/hosting_test.py" "$here/../src" "$out"
# G5b: EMF mods' in-place component writes attributed by diff (src/diff_attr.h) over a fake world
KILN_OUT=$KILN_OUT "$here/diff_attr_test.sh"
KILN_OUT=$KILN_OUT bash "$here/program_component_test.sh"
# review of G5b: a package switched off runs under a plain owner kiln.gate does not count as there (src/package_owner.h)
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -I"$here/../src" -I"$here/../include" -I"$here/../../../core/abi" \
    "$here/package_owner_test.cpp" -o "$out/package_owner_test"
"$out/package_owner_test"
g++ -std=c++20 -Wall -Wextra -I"$here/../include" "$here/abi_test.cpp" -o "$out/abi_test"
g++ -std=c++20 -Wall -Wextra -I"$here/../src" "$here/compat_ticks_test.cpp" -o "$out/compat_ticks_test"
"$out/compat_ticks_test"
g++ -std=c++20 -Wall -Wextra "$here/mod_keys_test.cpp" -o "$out/mod_keys_test"
"$out/mod_keys_test"
"$out/abi_test"
g++ -std=c++20 -Wall -Wextra -I"$here/../src" "$here/bundled_lua_test.cpp" -o "$out/bundled_lua_test"
# a profile entry's switch over mod.json's "enabled": false (src/mod_switch.h; Beastmaster, Nexus 412)
g++ -std=c++20 -Wall -Wextra -I"$here/../src" "$here/mod_switch_test.cpp" -o "$out/mod_switch_test"
"$out/mod_switch_test"
python3 -I "$here/mod_switch_settings_test.py" "$here/../src" "$out"
# the settings schema kiln-emf writes for the Kiln menu: a keybind's "shared" (src/settings.cpp settings_write_schema)
python3 -I "$here/settings_schema_test.py" "$here/../src" "$here/../../../third_party" "$out"
# world_setting_set's value check (Kiln 0.2.0-dev.32: no range for mods, only what kiln.settings can take)
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -I"$here/../src" -I"$here/../../../core/abi" "$here/ws_value_test.cpp" -o "$out/ws_value_test"
"$out/ws_value_test"
"$out/bundled_lua_test"
g++ -std=c++20 -Wall -Wextra -I"$here/host" -I"$here/../include" "$here/client_probe_test.cpp" -o "$out/client_probe_test"
"$out/client_probe_test"
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -I"$here/../include" -I"$here/../src" \
    "$here/v26_model_test.cpp" "$here/../src/v26_model.cpp" -o "$out/v26_model_test"
"$out/v26_model_test"
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread \
    -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players" \
    "$here/glue_test.cpp" "$here/../src/api_windows.cpp" "$here/../src/api_wheel.cpp" "$here/../src/api_attributes.cpp" "$here/../src/api_level.cpp" "$here/../src/api_components.cpp" "$here/../src/api_events.cpp" "$here/../src/api_v40.cpp" "$here/../src/api_paths.cpp" "$here/../src/api_villagers.cpp" "$here/../src/villager_model.cpp" "$here/../src/api_terrain.cpp" "$here/../src/v26_model.cpp" \
    -o "$out/glue_test"
"$out/glue_test" "$out"
"$out/glue_test" "$out" no-render
# Chat speaker identity, SYSTEM flags and queued delivery through the production api_game.cpp.
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread -ffunction-sections -fdata-sections \
    -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players" \
    "$here/chat_test.cpp" "$here/../src/v26_model.cpp" -Wl,--gc-sections -o "$out/chat_test"
"$out/chat_test"
# EMF's own API cases as conformance checks of kiln-emf (conformance/, kiln#215): doctest, the production adapters
# (api_game.cpp, commands.cpp, api_v40.cpp) over fake services, one binary per conformance/test_*.cpp and one shared
# doctest main. A case tagged [differs] asserts what Kiln does where EMF does something else; [differs?] is a
# difference nobody has decided yet (the case asserts what kiln-emf does today).
conf_flags=(-std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread -ffunction-sections -fdata-sections)
conf_inc=(-I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players"
    -I"$here/../lua/third_party/doctest")
g++ "${conf_flags[@]}" "${conf_inc[@]}" -c "$here/conformance/doctest_main.cpp" -o "$out/conformance_doctest_main.o"
# the portable string helpers (src/util_text.cpp; the rest of util.cpp is Win32), compiled on their own
g++ "${conf_flags[@]}" "${conf_inc[@]}" -c "$here/../src/util_text.cpp" -o "$out/conformance_util_text.o"
conf() {  # conf <name> <extra sources...>
    local name=$1
    shift
    g++ "${conf_flags[@]}" "${conf_inc[@]}" "$here/conformance/$name.cpp" "$@" "$out/conformance_doctest_main.o" \
        -Wl,--gc-sections -o "$out/conformance_$name"
    "$out/conformance_$name"
}
conf test_api_chat "$here/../src/v26_model.cpp"
conf test_api_chat_game "$here/../src/v26_model.cpp" "$out/conformance_util_text.o"
conf test_api_chat_on_chat "$here/../src/commands.cpp" "$out/conformance_util_text.o"
conf test_api_chat_v40 "$here/../src/api_v40.cpp"
conf test_api_chat_helpers "$here/../src/api_game.cpp" "$here/../src/commands.cpp" "$here/../src/api_v40.cpp" \
    "$here/../src/v26_model.cpp" "$out/conformance_util_text.o"
# the v33 markers, v32 buffs and v34 map cases: the adapters are linked and called through fill_<area>() (fill_v40 for
# world_to_screen) over fake kiln.markers, kiln.playerstate / kiln.abilities / kiln.spawn and kiln.map / kiln.ui
conf test_api_markers "$here/../src/api_markers.cpp" "$here/../src/api_v40.cpp"
conf test_api_buffs "$here/../src/buffs_model.cpp" "$here/../src/api_buffs.cpp" "$out/conformance_util_text.o"
conf test_api_map "$here/../src/api_map.cpp"
# the v18 attribute, v22 level and damage cases: api_attributes.cpp and api_level.cpp through fill_attributes() /
# fill_level(), damage through api_game.cpp's fill_game(), over fake kiln.combat and kiln.progression
conf test_api_attributes "$here/../src/api_attributes.cpp" "$here/../src/api_level.cpp" "$here/../src/api_game.cpp" \
    "$here/../src/v26_model.cpp" "$out/conformance_util_text.o"
# the v13 settings cases: settings.cpp through fill_settings() over temporary ini and schema files (the Win32 gmtime_s
# becomes gmtime_r; the production file has one unused helper, set_in)
conf test_api_settings "-Dgmtime_s(t,s)=gmtime_r(s,t)" -I"$here/../../../third_party" -Wno-unused-function \
    "$here/../src/settings.cpp" "$out/conformance_util_text.o"
# kiln.emf.settings v1 (src/settings_service.h, kiln-emf's private table for Kiln.Ui): settings.cpp through the table over
# temporary ini files, a fake session() for the hosted-world lock. Under ASan and UBSan, then under TSan for the threads case
# (TSan needs no address randomization on some kernels: setarch -R when the tool is there)
g++ "${conf_flags[@]}" "${conf_inc[@]}" "-Dgmtime_s(t,s)=gmtime_r(s,t)" -Wno-unused-function -I"$here/../../../third_party"     "$here/settings_service_test.cpp" "$here/../src/settings.cpp" "$out/conformance_util_text.o" "$out/conformance_doctest_main.o"     -Wl,--gc-sections -o "$out/settings_service_test"
"$out/settings_service_test"
tsan_flags=(-std=c++20 -O1 -g -Wall -Wextra -fsanitize=thread -pthread -ffunction-sections -fdata-sections)
g++ "${tsan_flags[@]}" "${conf_inc[@]}" -c "$here/conformance/doctest_main.cpp" -o "$out/tsan_doctest_main.o"
g++ "${tsan_flags[@]}" "${conf_inc[@]}" -c "$here/../src/util_text.cpp" -o "$out/tsan_util_text.o"
g++ "${tsan_flags[@]}" "${conf_inc[@]}" "-Dgmtime_s(t,s)=gmtime_r(s,t)" -Wno-unused-function -I"$here/../../../third_party"     "$here/settings_service_test.cpp" "$here/../src/settings.cpp" "$out/tsan_util_text.o" "$out/tsan_doctest_main.o"     -Wl,--gc-sections -o "$out/settings_service_test_tsan"
if command -v setarch >/dev/null; then setarch "$(uname -m)" -R "$out/settings_service_test_tsan"; else "$out/settings_service_test_tsan"; fi
# the v20 teleport cases: api_game.cpp's teleport through fill_game() over a fake kiln.world
conf test_api_teleport "$here/../src/api_game.cpp" "$here/../src/v26_model.cpp" "$out/conformance_util_text.o"
# the v15 command_sender cases: commands.cpp's chat and commands.txt paths over a fake kiln.chat
conf test_api_sender "$here/../src/commands.cpp" "$out/conformance_util_text.o"
# the v23 change_component cases: api_components.cpp and the request queue of v26_model.cpp through fill_components()
# over a fake kiln.world
conf test_api_components "$here/../src/api_components.cpp" "$here/../src/v26_model.cpp" "$out/conformance_util_text.o"
# the v38 door cases: api_doors.cpp through fill_doors() over a fake kiln.queries door service
conf test_doors "$here/../src/api_doors.cpp"
# the v39/v40 move-order cases: api_orders.cpp and orders_model.cpp through fill_orders() over fakes of kiln.creatures,
# kiln.creature_control, kiln.spawn, kiln.world, kiln.types and kiln.build (the hit rules are stubs)
conf test_move_orders "$here/../src/api_orders.cpp" "$here/../src/orders_model.cpp"
# the v24 window and v26 picture cases: api_windows.cpp and v26_model.cpp through fill_windows() over a fake kiln.ui and PNG
# files under a temporary folder (the wheel, the markers and the portrait worker are stubs)
conf test_api_windows "$here/../src/api_windows.cpp" "$here/../src/v26_model.cpp" "$out/conformance_util_text.o"
# the v21 world setting cases: api_game.cpp through fill_game() over a fake kiln.settings and kiln.saves, the kept values in a
# temporary folder
conf test_api_world_settings "$here/../src/api_game.cpp" "$here/../src/v26_model.cpp" "$out/conformance_util_text.o"
# the v27 mod message cases: api_net.cpp and EMF's own net/ service through fill_net() over a fake kiln.client, kiln.chat and
# kiln.hooks (loopback; the client link's test build, as net_test)
conf test_api_net -DKEMF_NET_CLIENT_TEST -I"$here/../../../core/src" -I"$here/../../../third_party" "$here/../../../core/src/services/game_functions_core.cpp" "$here/../src/api_net.cpp" "$here/../src/api_net_client.cpp" "$here/../src/net/net_service.cpp"     "$here/../src/net/net_link.cpp" "$here/../src/net/net_line.cpp" "$here/../src/net/net_peers.cpp" "$out/conformance_util_text.o"
# the v14 pattern, hook and game_build cases: api_hooks.cpp and api_core.cpp (game_build) through fill_hooks() / fill_core() over a
# PE file under a temporary folder and a fake kiln.hooks. The Win32 calls they make about the exe and safetyhook are host
# stand-ins (conformance/host_pe, found before tests/host), so this binary has its own include order and is not made by conf()
g++ "${conf_flags[@]}" -D__fastcall= -I"$here/conformance/host_pe" "${conf_inc[@]}" -I"$here/../../../third_party"     "$here/conformance/test_api_patterns.cpp" "$here/../src/api_hooks.cpp" "$here/../src/api_core.cpp" "$out/conformance_util_text.o"     "$out/conformance_doctest_main.o" -Wl,--gc-sections -o "$out/conformance_test_api_patterns"
"$out/conformance_test_api_patterns"
# EMF's main API file (test_api.cpp, 63 cases) as conformance checks, split by area over five binaries (kiln#215): the programs
# and events (api_events.cpp over a fake kiln.world), the items (api_game.cpp and api_text.cpp over fake kiln.items and
# kiln.content), spawn, destroy and saves (api_spawn.cpp and api_game.cpp), the commands, wheel, notes and HUD (commands.cpp,
# api_wheel.cpp and api_game.cpp over a fake kiln.ui); the worlds, components, ticks and signatures (api_core.cpp and
# api_hooks.cpp) have their own g++ line like test_api_patterns: the Win32 stand-ins of conformance/host_pe come first
conf test_api_core_events -I"$here/../../../core/src" -I"$here/../../../third_party" "$here/../../../core/src/services/game_functions_core.cpp" "$here/../src/api_events.cpp" "$out/conformance_util_text.o"
conf test_api_core_items "$here/../src/api_game.cpp" "$here/../src/api_text.cpp" "$here/../src/v26_model.cpp" "$out/conformance_util_text.o"
conf test_api_core_spawn "$here/../src/api_game.cpp" "$here/../src/api_spawn.cpp" "$here/../src/v26_model.cpp" "$out/conformance_util_text.o"
conf test_api_core_ui "$here/../src/api_game.cpp" "$here/../src/api_wheel.cpp" "$here/../src/commands.cpp" "$here/../src/v26_model.cpp" "$out/conformance_util_text.o"
# kiln.emf.hud under TSan (concurrent hud_set, generation, snapshot, claim and hud_frame)
g++ "${tsan_flags[@]}" "${conf_inc[@]}" "$here/conformance/test_api_core_ui.cpp" "$here/../src/api_game.cpp" "$here/../src/api_wheel.cpp" "$here/../src/commands.cpp" "$here/../src/v26_model.cpp" "$out/tsan_util_text.o" "$out/tsan_doctest_main.o" -Wl,--gc-sections -o "$out/conformance_test_api_core_ui_tsan"
if command -v setarch >/dev/null; then setarch "$(uname -m)" -R "$out/conformance_test_api_core_ui_tsan"; else "$out/conformance_test_api_core_ui_tsan"; fi
g++ "${conf_flags[@]}" -D__fastcall= -I"$here/conformance/host_pe" "${conf_inc[@]}" -I"$here/../../../third_party"     -I"$here/../../../core/src" "$here/conformance/test_api_core.cpp" "$here/../src/api_hooks.cpp" "$here/../src/api_core.cpp" "$here/../../../core/src/services/game_functions_core.cpp" "$out/conformance_util_text.o"     "$out/conformance_doctest_main.o" -Wl,--gc-sections -o "$out/conformance_test_api_core"
"$out/conformance_test_api_core"
# on_chat's waiting lines through the production commands.cpp: the overflow warning is logged once per burst.
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread \
    -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players" \
    "$here/commands_test.cpp" "$here/../src/commands.cpp" -o "$out/commands_test"
"$out/commands_test"
# EMF commands through kiln.chat.commands: the production commands.cpp over the core's real registry and a fake Kiln.Chat.
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread     -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players"     -I"$here/../../../core/src/services" "$here/commands_kiln_test.cpp" "$here/../src/commands.cpp" -o "$out/commands_kiln_test"
"$out/commands_kiln_test"
# v36 checked building pickup/refunds through native build/items/content and rarity-aware pickups.
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread -ffunction-sections -fdata-sections \
    -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players" \
    "$here/remove_building_test.cpp" -Wl,--gc-sections -o "$out/remove_building_test"
"$out/remove_building_test"
# v30 custom character names through the appended kiln.players read.
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread \
    -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players" \
    "$here/character_name_test.cpp" "$here/../src/api_v40.cpp" -o "$out/character_name_test"
"$out/character_name_test"
# v38 directional doors through the appended native service.
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread \
    -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players" \
    "$here/doors_test.cpp" "$here/../src/api_v40.cpp" "$here/../src/api_doors.cpp" -o "$out/doors_test"
"$out/doors_test"
# v43 permissions through kiln.players: the production adapter, no game reads.
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread \
    -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players" \
    "$here/permissions_test.cpp" "$here/../src/api_v40.cpp" -o "$out/permissions_test"
"$out/permissions_test"
# v37/v48/v49 paths: production adapter, absent service and a fake native pull queue.
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread \
    -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players" \
    "$here/path_test.cpp" "$here/../src/api_v40.cpp" "$here/../src/api_paths.cpp" -o "$out/path_test"
"$out/path_test"
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread \
    -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players" \
    "$here/path_walk_test.cpp" "$here/../src/api_v40.cpp" "$here/../src/api_paths.cpp" -o "$out/path_walk_test"
"$out/path_walk_test"
# v39 enemy orders and v40 move orders on kiln.creature_control leases, kiln.creatures and kiln.spawn (0.2.0-dev.31.13;
# also built natively: emf-orders-test).
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread \
    -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players" \
    "$here/orders_test.cpp" "$here/../src/api_v40.cpp" "$here/../src/api_orders.cpp" "$here/../src/orders_model.cpp" \
    "$here/../src/api_hit_rules.cpp" "$here/../src/hit_rules_model.cpp" \
    -o "$out/orders_test"
"$out/orders_test"
"$out/orders_test" renumbered  # the same game on a build that renumbered enemy01::State and FactionType
# v44/v45/v47 terrain translation, async queue and callback timing (ASan+UBSan, then TSan for the concurrent cases).
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread \
    -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players" \
    "$here/terrain_test.cpp" "$here/../src/api_terrain.cpp" -o "$out/terrain_test"
"$out/terrain_test"
"$out/terrain_test" unload
"$out/terrain_test" unload-pre
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=thread -pthread \
    -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players" \
    "$here/terrain_test.cpp" "$here/../src/api_terrain.cpp" -o "$out/terrain_test_tsan"
terrain_tsan=("$out/terrain_test_tsan")
if command -v setarch >/dev/null; then terrain_tsan=(setarch "$(uname -m)" -R "${terrain_tsan[@]}"); fi
"${terrain_tsan[@]}"
"${terrain_tsan[@]}" unload
"${terrain_tsan[@]}" unload-pre
# v34 ground_at (kiln#142 G1): EMF's ground search on kiln.queries rays/water and kiln.build loading, the model and the
# production adapter on fake services.
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread \
    -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players" \
    "$here/ground_test.cpp" "$here/../src/api_v40.cpp" "$here/../src/api_ground.cpp" "$here/../src/ground_model.cpp" -o "$out/ground_test"
"$out/ground_test"
# v34 cursor/clicks and v35 fog/game-map snapshots on native map services.
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread \
    -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players" \
    "$here/map_test.cpp" "$here/../src/api_map.cpp" -o "$out/map_test"
"$out/map_test"
# Native map-action registration and callback translation, with the owning registry model.
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread \
    -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players" \
    -I"$here/../../../core/src/services" "$here/actions_test.cpp" "$here/../src/api_v40.cpp" "$here/../src/api_actions.cpp" -o "$out/actions_test"
"$out/actions_test"
# v33 markers and v47 bars on kiln.markers (0.2.0-dev.31.13): the production adapter with a fake kiln.markers.
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread \
    -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players" \
    "$here/markers_test.cpp" "$here/../src/api_markers.cpp" -o "$out/markers_test"
"$out/markers_test"
"$out/markers_test" no-service
# Spawn-time yaw and component forwarding use the production adapter (no game).
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread \
    -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players" \
    "$here/spawn_test.cpp" "$here/../src/api_spawn.cpp" -o "$out/spawn_test"
"$out/spawn_test"
# v31 on_hit through the production event relay (0.2.0-dev.30.3)
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread \
    -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players" \
    "$here/hits_test.cpp" "$here/../src/api_hits.cpp" "$here/../src/hits_model.cpp" "$here/../src/api_events.cpp" \
    "$here/../src/api_hit_rules.cpp" "$here/../src/hit_rules_model.cpp" "$here/../src/api_environment_hits.cpp" -o "$out/hits_test"
for mode in "" before environment no-mods no-relay mod-event bad-layout bad-size item-layout; do "$out/hits_test" $mode; done
# v28 on_player through the production event relay, v29 item_name and game_language (0.2.0-dev.32.17; also built
# natively: emf-players-test, emf-text-test)
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread \
    -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players" \
    "$here/players_test.cpp" "$here/../src/api_players.cpp" "$here/../src/players_model.cpp" "$here/../src/api_events.cpp" \
    -o "$out/players_test"
for mode in "" host unavailable goes-off no-types no-mods; do "$out/players_test" $mode; done
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread \
    -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players" \
    "$here/text_test.cpp" "$here/../src/api_text.cpp" -o "$out/text_test"
"$out/text_test"
# v32 buffs and v35 player_view (0.2.0-dev.31.13): the production adapters with fake services; the two Impact programs
# through kiln.abilities' own verifier
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread -D__fastcall= \
    -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players" \
    -I"$here/../../../services/abilities" \
    "$here/buffs_test.cpp" "$here/../src/buffs_model.cpp" "$here/../src/api_buffs.cpp" "$here/../src/api_view.cpp" \
    "$here/../src/canvas_host.cpp" "$here/../src/canvas_model.cpp" \
    "$here/../src/api_v40.cpp" "$here/../src/api_terrain.cpp" "$here/../../../services/abilities/verify.cpp" -o "$out/buffs_test"
for mode in "" client server; do "$out/buffs_test" $mode; done
# v35 canvases: the model without the game (src/canvas_model.*: the store, the layout, the fog cells, the kiln.map canvas of a
# MAP command and the list as flat items), then canvas_host.cpp over a fake kiln.map v5 (the calling mod's canvases, the
# private service kiln.emf.canvas and the kiln.map canvases)
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -I"$here/../include" -I"$here/../src" \
    "$here/canvas_test.cpp" "$here/../src/canvas_model.cpp" -o "$out/canvas_test"
"$out/canvas_test"
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread \
    -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players" \
    "$here/canvas_host_test.cpp" "$here/../src/canvas_host.cpp" "$here/../src/canvas_model.cpp" -o "$out/canvas_host_test"
"$out/canvas_host_test"
# the same under TSan (canvases set, drawn, read, stepped and ended from several threads at once)
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=thread -pthread \
    -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players" \
    "$here/canvas_host_test.cpp" "$here/../src/canvas_host.cpp" "$here/../src/canvas_model.cpp" -o "$out/canvas_host_test_tsan"
if command -v setarch >/dev/null; then setarch "$(uname -m)" -R "$out/canvas_host_test_tsan"; else "$out/canvas_host_test_tsan"; fi
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread -DKEMF_NET_CLIENT_TEST \
    -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../core/src" -I"$here/../../../third_party" -I"$here/../../../services/players" \
    "$here/net_test.cpp" "$here/../src/api_net.cpp" "$here/../src/api_net_client.cpp" \
    "$here/../src/net/net_service.cpp" "$here/../src/net/net_link.cpp" "$here/../src/net/net_line.cpp" "$here/../src/net/net_peers.cpp" \
    "$here/../../../core/src/services/game_functions_core.cpp" \
    -o "$out/net_test"
"$out/net_test"
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread -DKEMF_PORTRAIT_TEST \
    -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players" -I"$here/../../../third_party" \
    "$here/portraits_test.cpp" "$here/../src/api_portraits.cpp" "$here/../src/v26_model.cpp" -o "$out/portraits_test"
"$out/portraits_test" "$out"
# kiln-emf's disk thread and the slow-Pre line (0.2.0-dev.29.17); argv[1]: the sources the no-disk-on-tick check reads
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread -I"$here/../src" \
    "$here/io_worker_test.cpp" -o "$out/io_worker_test"
"$out/io_worker_test" "$here/../src"
# for_each_entity's entity-map read and the per-mod cost line (0.2.0-dev.30.7); the benchmark at -O2 without sanitizers
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -I"$here/../src" \
    "$here/entity_scan_test.cpp" -o "$out/entity_scan_test"
"$out/entity_scan_test"
g++ -std=c++20 -O2 -Wall -Wextra -I"$here/../src" "$here/entity_scan_test.cpp" -o "$out/entity_scan_bench"
"$out/entity_scan_bench" bench
"$out/entity_scan_bench" bench fresh
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread \
    -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players" \
    "$here/mod_cost_test.cpp" -o "$out/mod_cost_test"
"$out/mod_cost_test"

# v46 typed villager movement and HOLD rules, production adapter/model.
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread \
    -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players" \
    "$here/villagers_test.cpp" "$here/../src/api_villagers.cpp" "$here/../src/villager_model.cpp" -o "$out/villagers_test"
"$out/villagers_test"

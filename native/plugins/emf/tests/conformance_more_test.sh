#!/usr/bin/env bash
# EMF's own API cases as conformance checks of kiln-emf (conformance/, kiln#215), second half: doors, move orders, windows,
# world settings, mod messages, patterns and hooks, and EMF's main API file split by area.
set -euo pipefail
. "$(cd "$(dirname "$0")" && pwd)/common.sh"
# EMF's own API cases as conformance checks of kiln-emf (conformance/, kiln#215): doctest, the production adapters
# (api_game.cpp, commands.cpp, api_v40.cpp) over fake services, one binary per conformance/test_*.cpp and one shared
# doctest main. A case tagged [differs] asserts what Kiln does where EMF does something else; [differs?] is a
# difference nobody has decided yet (the case asserts what kiln-emf does today).
conf_flags=(-std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread -ffunction-sections -fdata-sections)
conf_inc=(-I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players"
    -I"$here/../lua/third_party/doctest")
par doctest_main g++ "${conf_flags[@]}" "${conf_inc[@]}" -c "$here/conformance/doctest_main.cpp" -o "$out/conformance_doctest_main.o"
# the portable string helpers (src/util_text.cpp; the rest of util.cpp is Win32), compiled on their own
par util_text g++ "${conf_flags[@]}" "${conf_inc[@]}" -c "$here/../src/util_text.cpp" -o "$out/conformance_util_text.o"
tsan_flags=(-std=c++20 -O1 -g -Wall -Wextra -fsanitize=thread -pthread -ffunction-sections -fdata-sections)
par tsan_doctest_main g++ "${tsan_flags[@]}" "${conf_inc[@]}" -c "$here/conformance/doctest_main.cpp" -o "$out/tsan_doctest_main.o"
par tsan_util_text g++ "${tsan_flags[@]}" "${conf_inc[@]}" -c "$here/../src/util_text.cpp" -o "$out/tsan_util_text.o"
par_wait
conf() {  # conf <name> <extra sources...>
    local name=$1
    shift
    g++ "${conf_flags[@]}" "${conf_inc[@]}" "$here/conformance/$name.cpp" "$@" "$out/conformance_doctest_main.o" \
        -Wl,--gc-sections -o "$out/conformance_$name"
    "$out/conformance_$name"
}
# the v38 door cases: api_doors.cpp through fill_doors() over a fake kiln.queries door service
par test_doors conf test_doors "$here/../src/api_doors.cpp"
# the v39/v40 move-order cases: api_orders.cpp and orders_model.cpp through fill_orders() over fakes of kiln.creatures,
# kiln.creature_control, kiln.spawn, kiln.world, kiln.types and kiln.build (the hit rules are stubs)
par test_move_orders conf test_move_orders "$here/../src/api_orders.cpp" "$here/../src/orders_model.cpp"
# the v24 window and v26 picture cases: api_windows.cpp, png_decode.cpp and v26_model.cpp through fill_windows() over a fake
# kiln.ui and PNG files under a temporary folder (the wheel, the marker store, the portrait worker and the disk thread are stubs)
par test_api_windows conf test_api_windows -DKEMF_WINDOWS_TEST -I"$here/../../../third_party" "$here/../src/api_windows.cpp" "$here/../src/api_markers.cpp" "$here/../src/png_decode.cpp" "$here/../src/v26_model.cpp" "$out/conformance_util_text.o"
# the v21 world setting cases: api_game.cpp through fill_game() over a fake kiln.settings and kiln.saves, the kept values in a
# temporary folder
par test_api_world_settings conf test_api_world_settings "$here/../src/api_game.cpp" "$here/../src/v26_model.cpp" "$out/conformance_util_text.o"
# the v27 mod message cases: api_net.cpp and EMF's own net/ service through fill_net() over a fake kiln.client, kiln.chat and
# kiln.hooks (loopback; the client link's test build, as net_test)
par test_api_net conf test_api_net -DKEMF_NET_CLIENT_TEST -I"$here/../../../core/src" -I"$here/../../../third_party" "$here/../../../core/src/services/game_functions_core.cpp" "$here/../src/api_net.cpp" "$here/../src/api_net_client.cpp" "$here/../src/net/net_service.cpp"     "$here/../src/net/net_link.cpp" "$here/../src/net/net_line.cpp" "$here/../src/net/net_peers.cpp" "$out/conformance_util_text.o"
t_test_api_patterns() {
# the v14 pattern, hook and game_build cases: api_hooks.cpp and api_core.cpp (game_build) through fill_hooks() / fill_core() over a
# PE file under a temporary folder and a fake kiln.hooks. The Win32 calls they make about the exe and safetyhook are host
# stand-ins (conformance/host_pe, found before tests/host), so this binary has its own include order and is not made by conf()
g++ "${conf_flags[@]}" -D__fastcall= -I"$here/conformance/host_pe" "${conf_inc[@]}" -I"$here/../../../third_party"     "$here/conformance/test_api_patterns.cpp" "$here/../src/api_hooks.cpp" "$here/../src/api_core.cpp" "$out/conformance_util_text.o"     "$out/conformance_doctest_main.o" -Wl,--gc-sections -o "$out/conformance_test_api_patterns"
"$out/conformance_test_api_patterns"
}
par test_api_patterns t_test_api_patterns
# EMF's main API file (test_api.cpp, 63 cases) as conformance checks, split by area over five binaries (kiln#215): the programs
# and events (api_events.cpp over a fake kiln.world), the items (api_game.cpp and api_text.cpp over fake kiln.items and
# kiln.content), spawn, destroy and saves (api_spawn.cpp and api_game.cpp), the commands, wheel, notes and HUD (commands.cpp,
# api_wheel.cpp and api_game.cpp over a fake kiln.ui); the worlds, components, ticks and signatures (api_core.cpp and
# api_hooks.cpp) have their own g++ line like test_api_patterns: the Win32 stand-ins of conformance/host_pe come first
par test_api_core_events conf test_api_core_events -I"$here/../../../core/src" -I"$here/../../../third_party" "$here/../../../core/src/services/game_functions_core.cpp" "$here/../src/api_events.cpp" "$out/conformance_util_text.o"
par test_api_core_items conf test_api_core_items "$here/../src/api_game.cpp" "$here/../src/api_text.cpp" "$here/../src/v26_model.cpp" "$out/conformance_util_text.o"
par test_api_core_spawn conf test_api_core_spawn "$here/../src/api_game.cpp" "$here/../src/api_spawn.cpp" "$here/../src/v26_model.cpp" "$out/conformance_util_text.o"
par test_api_core_ui conf test_api_core_ui "$here/../src/api_game.cpp" "$here/../src/api_wheel.cpp" "$here/../src/commands.cpp" "$here/../src/v26_model.cpp" "$out/conformance_util_text.o"
t_core_ui_tsan() {
# kiln.emf.hud under TSan (concurrent hud_set, generation, snapshot, claim and hud_frame)
g++ "${tsan_flags[@]}" "${conf_inc[@]}" "$here/conformance/test_api_core_ui.cpp" "$here/../src/api_game.cpp" "$here/../src/api_wheel.cpp" "$here/../src/commands.cpp" "$here/../src/v26_model.cpp" "$out/tsan_util_text.o" "$out/tsan_doctest_main.o" -Wl,--gc-sections -o "$out/conformance_test_api_core_ui_tsan"
if command -v setarch >/dev/null; then setarch "$(uname -m)" -R "$out/conformance_test_api_core_ui_tsan"; else "$out/conformance_test_api_core_ui_tsan"; fi
}
par core_ui_tsan t_core_ui_tsan
t_test_api_core() {
g++ "${conf_flags[@]}" -D__fastcall= -I"$here/conformance/host_pe" "${conf_inc[@]}" -I"$here/../../../third_party"     -I"$here/../../../core/src" "$here/conformance/test_api_core.cpp" "$here/../src/api_hooks.cpp" "$here/../src/api_core.cpp" "$here/../../../core/src/services/game_functions_core.cpp" "$out/conformance_util_text.o"     "$out/conformance_doctest_main.o" -Wl,--gc-sections -o "$out/conformance_test_api_core"
"$out/conformance_test_api_core"
}
par test_api_core t_test_api_core
par_wait

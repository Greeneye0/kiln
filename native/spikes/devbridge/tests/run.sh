#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Linux host tests of kiln-devbridge's Windows-free code (the JSON reader and writer, the protocol, the log ring and tailer,
# the console file contract, the switch, state and mods, the PNG writer against an independent reader, the screenshot sizes,
# box filter, file names and retention, load_world's state machine against a fake game, its sigdb-to-layout wiring and poster checks, and the service against fake sources). No Wine, no game.
#   native/spikes/devbridge/tests/run.sh
# The Windows half (the pipe server, its security descriptor, real clients) is devbridge-pipe-test.exe, built with
# `cmake --build <build> --target devbridge-pipe-test` and run on Windows: docs/kiln/devbridge.md "Tests".
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
src=$here/../src
native=$here/../../..
out=${KILN_OUT:-$native/build}/devbridge-tests
mkdir -p "$out"
"${CXX:-c++}" -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined \
    -I"$src" -I"$native/core/abi" -I"$native/third_party" -I"$native/plugins/emf/lua/third_party/doctest" \
    "$here/host_main.cpp" "$here/json_test.cpp" "$here/protocol_test.cpp" "$here/log_test.cpp" \
    "$here/console_file_test.cpp" "$here/folder_path_test.cpp" "$here/switch_state_test.cpp" "$here/service_test.cpp" \
    "$here/png_test.cpp" "$here/shot_test.cpp" "$here/menu_start_test.cpp" "$here/menu_wire_test.cpp" "$here/game_menu_test.cpp" "$here/hud_test.cpp" "$here/bars_test.cpp" \
    "$src/json.cpp" "$src/json_out.cpp" "$src/protocol.cpp" "$src/state.cpp" "$src/service.cpp" "$src/hud.cpp" "$src/bars.cpp" \
    "$src/menu_start.cpp" "$src/menu_wire.cpp" "$src/game_menu.cpp" \
    -pthread -o "$out/host_test"
"$out/host_test"

#!/usr/bin/env bash
# Host checks of rule publication, ABI compatibility, Shroud floors and the Shroud hook, client ray guards and the flight (its look and ranged
# weapon since 0.2.0-dev.32.37), NoClip, creative,
# glider-steering, the glider's turn factor and held dive, NoGlider and fall-speed, jumps in the air, updrafts per flight, build-cursor and local-viewer HUD distance hooks, the landing read (0.2.0-dev.32.17), tool tuning, and the altar count's stages.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../build}/rules-guards
mkdir -p "$out"
cxx=${CXX:-$(command -v clang++ || command -v g++)}
"$cxx" -std=c++20 -O2 -Wall -Wextra -Wno-unused-function -pthread -I"$here/../../core/abi" -I"$here/../../core/src" \
    -I"$here/../../third_party" -c "$here/../../core/src/services/game_functions_core.cpp" -o "$out/game_functions_core.o"
"$cxx" -std=c++20 -O2 -Wall -Wextra -Wno-unused-function -pthread -I"$here/../../core/abi" -o "$out/rules_test" "$here/rules_test.cpp"
"$out/rules_test"
"$cxx" -std=c++20 -O2 -Wall -Wextra -I"$here/../../core/abi" -o "$out/tool_tuning_test" "$here/tool_tuning_test.cpp"
"$out/tool_tuning_test"
# rules.cpp's terrain damage link (Windows-only part): from struct DamageCall up to the client guards' banner
awk '/^struct DamageCall \{/{on=1} /client guards ===$/{on=0} on' "$here/rules.cpp" > "$out/rules_terrain_damage.inc"
grep -q "void hk_damage_after" "$out/rules_terrain_damage.inc"
"$cxx" -std=c++20 -O2 -Wall -Wextra -Wno-unused-function -pthread -I"$here/tests/stubs" -I"$here/../../core/abi" -I"$here/../../core/src" \
    -I"$out" -o "$out/tuning_hook_test" "$here/tuning_hook_test.cpp" "$out/game_functions_core.o"
"$out/tuning_hook_test"
# rules.cpp's Shroud hook (Windows-only part): whose rules it takes (local_player and glide_rules), then the hook itself
awk '/^uint32_t local_player\(\) \{/{on=1} /^struct GlidePre \{/{on=0} /^\/\/ =+ Shroud =+$/{on=1} /^\/\/ =+ cursor =+$/{on=0} on' \
    "$here/rules.cpp" > "$out/rules_shroud.inc"
grep -q "bool glide_rules" "$out/rules_shroud.inc" && grep -q "void hk_shroud" "$out/rules_shroud.inc"
"$cxx" -std=c++20 -O2 -Wall -Wextra -Wno-unused-function -pthread -I"$here/tests/stubs" -I"$here/../../core/abi" -I"$here/../../core/src" \
    -I"$out" -o "$out/shroud_hook_test" "$here/shroud_hook_test.cpp" "$out/game_functions_core.o"
"$out/shroud_hook_test"
"$cxx" -std=c++20 -O2 -Wall -Wextra -o "$out/creative_math_test" "$here/creative_math_test.cpp"
"$out/creative_math_test"
"$cxx" -std=c++20 -O2 -Wall -Wextra -o "$out/flight_math_test" "$here/flight_math_test.cpp"
"$out/flight_math_test"
"$cxx" -std=c++20 -O2 -Wall -Wextra -Wno-unused-function -pthread -I"$here/tests/stubs" -I"$here/../../core/abi" -I"$here/../../core/src" \
    -o "$out/flight_hook_test" "$here/flight_hook_test.cpp" "$out/game_functions_core.o"
"$out/flight_hook_test"
"$cxx" -std=c++20 -O2 -Wall -Wextra -Wno-unused-function -pthread -I"$here/tests/stubs" -I"$here/../../core/abi" -I"$here/../../core/src" \
    -o "$out/flight_pose_hook_test" "$here/flight_pose_hook_test.cpp" "$out/game_functions_core.o"
"$out/flight_pose_hook_test"
"$cxx" -std=c++20 -O2 -Wall -Wextra -Wno-unused-function -pthread -I"$here/tests/stubs" -I"$here/../../core/abi" -I"$here/../../core/src" \
    -o "$out/noclip_hook_test" "$here/noclip_hook_test.cpp" "$out/game_functions_core.o"
"$out/noclip_hook_test"
# rules.cpp's world ticks (Windows-only part): what places the late hooks, from place_falls to the end of on_client_pre
awk '/^void place_falls\(\) \{/{on=1} on{print} on && /^void KILN_CALL on_client_pre\(/{last=1} last && /^}/{exit}' \
    "$here/rules.cpp" > "$out/rules_ticks.inc"
grep -q "void KILN_CALL on_client_pre" "$out/rules_ticks.inc"
"$cxx" -std=c++20 -O2 -Wall -Wextra -Wno-unused-function -pthread -I"$here/tests/stubs" -I"$here/../../core/abi" -I"$here/../../core/src" \
    -I"$out" -o "$out/steer_hook_test" "$here/steer_hook_test.cpp" "$out/game_functions_core.o"
"$out/steer_hook_test"
"$cxx" -std=c++20 -O2 -Wall -Wextra -Wno-unused-function -pthread -I"$here/tests/stubs" -I"$here/../../core/abi" -I"$here/../../core/src" \
    -o "$out/falls_hook_test" "$here/falls_hook_test.cpp" "$out/game_functions_core.o"
"$out/falls_hook_test"
"$cxx" -std=c++20 -O2 -Wall -Wextra -o "$out/air_math_test" "$here/air_math_test.cpp"
"$out/air_math_test"
"$cxx" -std=c++20 -O2 -Wall -Wextra -Wno-unused-function -pthread -I"$here/tests/stubs" -I"$here/../../core/abi" -I"$here/../../core/src" \
    -o "$out/air_hook_test" "$here/air_hook_test.cpp" "$out/game_functions_core.o"
"$out/air_hook_test"
# Glider currents use the accepted packet clock on the server and the movement job's time on replay.
awk '/^constexpr uint8_t kDead =/{print} /^bool actor_state_of\(/{on=1} /^int g_sitting =/{on=1} on{print} /^}/{on=0}' \
    "$here/rules.cpp" > "$out/air_step.inc"
"$cxx" -std=c++20 -O2 -Wall -Wextra -Wno-unused-function -pthread -I"$here/tests/stubs" -I"$here/../../core/abi" -I"$here/../../core/src" \
    -I"$out" -o "$out/air_step_test" "$here/air_step_test.cpp" "$out/game_functions_core.o"
"$out/air_step_test"
"$cxx" -std=c++20 -O2 -Wall -Wextra -o "$out/updraft_math_test" "$here/updraft_math_test.cpp"
"$out/updraft_math_test"
"$cxx" -std=c++20 -O2 -Wall -Wextra -Wno-unused-function -pthread -I"$here/tests/stubs" -I"$here/../../core/abi" -I"$here/../../core/src" \
    -o "$out/updraft_hook_test" "$here/updraft_hook_test.cpp" "$out/game_functions_core.o"
"$out/updraft_hook_test"
"$cxx" -std=c++20 -O2 -Wall -Wextra -Wno-unused-function -pthread -I"$here/tests/stubs" -I"$here/../../core/abi" -I"$here/../../core/src" \
    -o "$out/roll_hook_test" "$here/roll_hook_test.cpp" "$out/game_functions_core.o"
"$out/roll_hook_test"
"$cxx" -std=c++20 -O2 -Wall -Wextra -Wno-unused-function -pthread -I"$here/tests/stubs" -I"$here/../../core/abi" -I"$here/../../core/src" \
    -o "$out/glide_input_hook_test" "$here/glide_input_hook_test.cpp" "$out/game_functions_core.o"
"$out/glide_input_hook_test"
"$cxx" -std=c++20 -O2 -Wall -Wextra -Wno-unused-function -pthread -I"$here/tests/stubs" -I"$here/../../core/abi" -I"$here/../../core/src" \
    -o "$out/landing_hook_test" "$here/landing_hook_test.cpp" "$out/game_functions_core.o"
"$out/landing_hook_test"
"$cxx" -std=c++20 -O2 -Wall -Wextra -Wno-unused-function -pthread -I"$here/tests/stubs" -I"$here/../../core/abi" -I"$here/../../core/src" \
    -o "$out/cursor_hook_test" "$here/cursor_hook_test.cpp" "$out/game_functions_core.o"
"$out/cursor_hook_test"
"$cxx" -std=c++20 -O2 -Wall -Wextra -Wno-unused-function -pthread -I"$here/tests/stubs" -I"$here/../../core/abi" -I"$here/../../core/src" \
    -o "$out/view_ranges_hook_test" "$here/view_ranges_hook_test.cpp" "$out/game_functions_core.o"
"$out/view_ranges_hook_test"
"$cxx" -std=c++20 -O2 -Wall -Wextra -Wno-unused-function -pthread -I"$here/tests/stubs" -I"$here/../../core/abi" -I"$here/../../core/src" \
    -I"$here/../../plugins/flame/include" -o "$out/creative_hook_test" "$here/creative_hook_test.cpp" "$out/game_functions_core.o"
"$out/creative_hook_test"
"$cxx" -std=c++20 -O2 -Wall -Wextra -Wno-unused-function -pthread -I"$here/tests/stubs" -I"$here/../../core/abi" -I"$here/../../core/src" \
    -o "$out/base_count_test" "$here/base_count_test.cpp" "$out/game_functions_core.o"
"$out/base_count_test"
"$cxx" -std=c++20 -O2 -Wall -Wextra -pthread -I"$here/tests/stubs" -I"$here/../../core/abi" \
    -o "$out/pide_test" "$here/../items/tests/pide_test.cpp"
"$out/pide_test"

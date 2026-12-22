#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Host policy tests only (and prop_scale.h, since 0.2.0-dev.32.17). Windows engine-boundary tests: CMake targets build-block-ops/build-block-engine.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:?set KILN_OUT to the assigned output directory}/build-blocks
mkdir -p "$out"
"${CXX:-g++}" -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/../../../core/abi" "$here/block_ops_test.cpp" "$here/../block_ops.cpp" -o "$out/block-ops"
"$out/block-ops"
"${CXX:-g++}" -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/../../../core/abi" "$here/drop_fields_test.cpp" -o "$out/drop-fields"
"$out/drop-fields"
"${CXX:-g++}" -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/../../../core/abi" "$here/block_drops_test.cpp" "$here/../block_ops.cpp" -o "$out/block-drops"
"$out/block-drops"
"${CXX:-g++}" -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/../../../core/abi" "$here/block_policy_test.cpp" "$here/../policy.cpp" -o "$out/block-policy"
"$out/block-policy"
# RespectZones' box check over kiln.gameplay's own zones.cpp (the cases Kiln.Terrain.Tests' water check runs too)
"${CXX:-g++}" -std=c++20 -O1 -g -pthread -Wall -Wextra -Werror -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/../../../core/abi" "$here/zone_box_test.cpp" "$here/zone_box_table.cpp" "$here/../policy.cpp" -o "$out/zone-box"
"$out/zone-box" "$here/zone_box_cases.txt"
"${CXX:-g++}" -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/../../../core/abi" "$here/prop_scale_test.cpp" -o "$out/prop-scale"
"$out/prop-scale"
"${CXX:-g++}" -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/../../../core/abi" -I"$here/../../../core/src" -I"$here/../../../core/src/services" -I"$here/../../../third_party" \
    "$here/placement_test.cpp" "$here/../placement.cpp" "$here/../../../core/src/services/game_functions_core.cpp" -pthread -o "$out/placement"
"$out/placement"

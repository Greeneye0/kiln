#!/usr/bin/env bash
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:?set KILN_OUT}/world-placement-find
mkdir -p "$out"
g++ -std=c++20 -O1 -g -pthread -Wall -Wextra -Werror -fsanitize=address,undefined -D__fastcall= \
    -I"$here/../../../core/abi" -I"$here/../../../core/src" -I"$here/../../../core/src/services" -I"$here/../../../third_party" \
    "$here/placement_find_test.cpp" "$here/../../../core/src/services/game_functions_core.cpp" -o "$out/placement_find_test"
"$out/placement_find_test"

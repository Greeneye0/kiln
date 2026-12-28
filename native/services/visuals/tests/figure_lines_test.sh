#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# The figure's swinging lines in the inventory, at the barber and in character creation (visuals.figure_lines): the rules
# and the game's pool rebuilt with guard bytes (figure_lines_test.cpp), then the service part against fake core services
# (figure_lines_service_test.cpp). No game. The names on the real clients: figure_lines_sigdb_test.py.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
abi=$here/../../../core/abi
out=${KILN_OUT:-$here/../../../build}/visuals-tests/figure-lines
mkdir -p "$out"
cxx=${CXX:-$(command -v g++ || command -v clang++)}
flags=(-std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -fno-sanitize-recover=undefined -I"$abi" -I"$here/..")
"$cxx" "${flags[@]}" "$here/figure_lines_test.cpp" -o "$out/core" &
core=$!
"$cxx" "${flags[@]}" -D__fastcall= -I"$here/stubs" "$here/figure_lines_service_test.cpp" "$here/../figure_lines.cpp" -o "$out/service"
wait "$core"
"$out/core"
for scenario in server held unknown missing applied room_taken conflict no_writer no_mods full; do
    "$out/service" "$scenario"
done
echo "figure-lines-tests: PASS"

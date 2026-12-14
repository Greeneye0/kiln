#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.content: a game entry's own texts (registry_game_text_test.cpp: nc_registry_game_texts and the client world's sync over
# newcontent.cpp's loca hook, a fake item registry, reflection and content store; 0.2.0-dev.33.3 F), on the host.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:?set KILN_OUT to the build directory}"
out=$KILN_OUT/content-tests
mkdir -p "$out"
echo "== registry-game-text-test (host)"
g++ -std=c++20 -O1 -g -Wall -Wextra -Wno-unused-function -Wno-unused-parameter -Wno-unused-variable \
    -Wno-unused-but-set-variable -Wno-type-limits -D__fastcall= -ffunction-sections \
    -fdata-sections -fsanitize=address,undefined -fno-sanitize-recover=undefined -I"$here/host" -I"$here/.." \
    -I"$here/../../../core/abi" -I"$here/../../../third_party" "$here/registry_game_text_test.cpp" -Wl,--gc-sections \
    -o "$out/registry-game-text-test"
ASAN_OPTIONS=detect_leaks=0 "$out/registry-game-text-test"

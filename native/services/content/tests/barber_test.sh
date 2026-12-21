#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.content barber.cpp: a mod's hair style listed after the game's in the UI bundle's list, the moved list noted for the bundle's
# header (barber_test.cpp), on the host with ASan/UBSan. No game.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:?set KILN_OUT to the build directory}"
out=$KILN_OUT/content-tests
mkdir -p "$out"
echo "== barber-test (host)"
g++ -std=c++20 -O1 -g -Wall -Wextra -Wno-unused-function -Wno-unused-parameter -Wno-missing-field-initializers -D__fastcall= \
    -ffunction-sections -fdata-sections -fsanitize=address,undefined -fno-sanitize-recover=undefined -I"$here/host" -I"$here/.." \
    -I"$here/../../../core/abi" -I"$here/../../../third_party" "$here/barber_test.cpp" -Wl,--gc-sections -o "$out/barber-test"
ASAN_OPTIONS=detect_leaks=0 "$out/barber-test"

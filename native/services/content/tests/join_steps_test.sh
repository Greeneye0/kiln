#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.content: a joined world's content-ready callbacks wait one step after a long ready check, a server world's never do
# (join_steps_test.cpp: content.cpp's Pre over packreload_test.cpp's fake game, a made-up clock), on the host.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:?set KILN_OUT to the build directory}"
out=$KILN_OUT/content-tests
mkdir -p "$out"
echo "== join-steps-test (host)"
g++ -std=c++20 -O1 -g -Wall -Wextra -Wno-unused-function -Wno-unused-parameter -Wno-unused-variable \
    -Wno-unused-but-set-variable -Wno-type-limits -Wno-missing-field-initializers -D__fastcall= -ffunction-sections \
    -fdata-sections -fsanitize=address,undefined -fno-sanitize-recover=undefined -I"$here/host" -I"$here/.." \
    -I"$here/../../../core/abi" -I"$here/../../../third_party" "$here/join_steps_test.cpp" "$here/../packs.cpp" "$here/../pack_lowering.cpp" \
    "$here/../store.cpp" "$here/../refl.cpp" "$here/../gear.cpp" -Wl,--gc-sections -pthread -o "$out/join-steps-test"
ASAN_OPTIONS=detect_leaks=0 "$out/join-steps-test"

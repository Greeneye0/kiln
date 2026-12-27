#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Real terrain observer over synthetic worker and renderer calls, no game or device.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../../build}/terrain-region-test
mkdir -p "$out"
imgui="$here/../../../third_party/imgui"
for san in -fsanitize=address,undefined -fsanitize=thread; do
    echo "== terrain region ($san)"
    "${CXX:-g++}" -std=c++20 -O1 -g -Wall -Wextra -pthread "$san" -fno-sanitize-recover=all \
        -I"$here/stubs" -I"$here/../../../core/abi" -I"$imgui" -I"$imgui/vulkan-headers/include" \
        "$here/terrain_region_test.cpp" -o "$out/terrain_region_test"
    TSAN_OPTIONS=halt_on_error=1:exitcode=66 "$out/terrain_region_test"
done

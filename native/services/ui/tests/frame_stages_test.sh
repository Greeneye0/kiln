#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Production GF wrappers and stage router, no game or device.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../../build}/frame-stages-test
mkdir -p "$out"
imgui="$here/../../../third_party/imgui"
"${CXX:-g++}" -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/stubs" -I"$here/../../../core/abi" -I"$imgui" -I"$imgui/vulkan-headers/include" \
    "$here/frame_stages_test.cpp" -o "$out/frame_stages_test"
"$out/frame_stages_test"

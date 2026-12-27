#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Real mesh recorder and owner lifecycle over fake graphics, no game or device.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../../build}/mesh-draw-test
mkdir -p "$out"
imgui="$here/../../../third_party/imgui"
"${CXX:-g++}" -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/stubs" -I"$here/../../../core/abi" -I"$imgui" -I"$imgui/vulkan-headers/include" \
    "$here/mesh_draw_test.cpp" -o "$out/mesh_draw_test"
"$out/mesh_draw_test"

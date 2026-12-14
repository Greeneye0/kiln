#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# faces_depth.cpp's PassRecord and CmdExecute links over a real GameFunctionsCore (fake game memory and calls):
#  - the depth command is taken and cancelled;
#  - the CmdExecute gate;
#  - the idle drop and the re-subscribe;
#  - a world stop between record and execute;
#  - a retiring owner and a failed write;
#  - two threads on the link.
#  - world captures: the colour declared and copied at Kiln's command in pass order; refusals; a copy fault.
# ASan/UBSan. Host only, no game, GPU or Wine.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:=$here/../../../build}"
out=$KILN_OUT/faces-depth-gate-test
mkdir -p "$out"
cxx=${CXX:-$(command -v g++ || command -v clang++)}
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/game_host" \
    -I"$here/stubs" \
    -I"$here/../../../core/abi" \
    -I"$here/../../../core/src" \
    -I"$here/../../../core/src/services" \
    -I"$here/../../../third_party" \
    -I"$here/../../../third_party/imgui/vulkan-headers/include" \
    "$here/faces_depth_gate_test.cpp" \
    "$here/../../../core/src/services/game_functions_core.cpp" \
    -o "$out/faces_depth_gate_test"
timeout 120 "$out/faces_depth_gate_test"

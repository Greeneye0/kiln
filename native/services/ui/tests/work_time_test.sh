#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# What a frame costs (work_time_core.h, work_time.cpp) over a fake graphics device, no game.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:=$here/../../../build}"
out=$KILN_OUT/work-time-test
mkdir -p "$out"
for mode in address,undefined thread; do
    g++ -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=$mode -I"$here/stubs" -I"$here/../../../core/abi" \
        -I"$here/../../../third_party/imgui/vulkan-headers/include" "$here/work_time_test.cpp" -o "$out/work_time_test"
    "$out/work_time_test"
done

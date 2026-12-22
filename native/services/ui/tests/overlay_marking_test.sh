#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Host test of the overlay's marking of model instances (overlay.cpp over a fake client world), with ASan/UBSan.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:=$here/../../../build}"
out=$KILN_OUT/overlay-marking-test
mkdir -p "$out"
ui=$here/..

g++ -std=c++20 -O1 -g -Wall -Wextra -Werror -pthread -fsanitize=address,undefined -fno-sanitize-recover=all \
    -DVK_NO_PROTOTYPES '-D__declspec(x)=' \
    -I"$here/fog_host" -I"$ui" -I"$here/../../../core/abi" -I"$here/../../../third_party" \
    -I"$here/../../../third_party/imgui/vulkan-headers/include" \
    "$here/overlay_marking_test.cpp" "$ui/overlay_store_core.cpp" -o "$out/overlay_marking_test"
"$out/overlay_marking_test"

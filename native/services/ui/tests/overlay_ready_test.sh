#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Host test of the overlay store's start (overlay_store.cpp over a fake KilnApi), with ASan/UBSan.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:=$here/../../../build}"
out=$KILN_OUT/overlay-ready-test
mkdir -p "$out"
ui=$here/..

g++ -std=c++20 -O1 -g -Wall -Wextra -Werror -Wno-format-truncation -pthread -fsanitize=address,undefined -fno-sanitize-recover=all \
    -DVK_NO_PROTOTYPES '-D__declspec(x)=' \
    -I"$here/stubs" -I"$ui" -I"$here/../../../core/abi" -I"$here/../../../third_party" \
    -I"$here/../../../third_party/imgui/vulkan-headers/include" \
    "$here/overlay_ready_test.cpp" "$ui/overlay_store_core.cpp" -o "$out/overlay_ready_test"
"$out/overlay_ready_test"

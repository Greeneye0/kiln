#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Host tests for the whole-character overlay's linker (overlay_patch.cpp): ASan/UBSan, then spirv-val on what it linked.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:=$here/../../../build}"
out=$KILN_OUT/overlay-patch-test
mkdir -p "$out"
ui=$here/..

g++ -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -fno-sanitize-recover=all \
    -I"$ui" -I"$here" \
    "$here/overlay_patch_test.cpp" "$ui/overlay_patch.cpp" "$ui/mesh_glow_patch.cpp" -o "$out/overlay_patch_test"
"$out/overlay_patch_test" "$out"

if command -v spirv-val >/dev/null 2>&1; then
    for m in fixture linked glow glow_linked linked_rgb linked_alias; do
        spirv-val --target-env vulkan1.2 --scalar-block-layout "$out/$m.spv"
    done
    echo "overlay_patch_test: spirv-val PASSED"
else
    echo "overlay_patch_test: spirv-val not on PATH (skipped validator step)"
fi

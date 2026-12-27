#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# The fog shader patch's Vulkan hooks (fog_shader.cpp) over a fake driver, on the host: the patch itself, the fallbacks when the
# driver refuses the patched module or pipeline, the crash marker and the off list, the switches. No game, GPU or Wine.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:=$here/../../../build}"
out=$KILN_OUT/fog-shader-test
mkdir -p "$out"
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -DVK_NO_PROTOTYPES '-D__declspec(x)=' \
    -I"$here/fog_host" -I"$here/../../../core/abi" -I"$here/../../../third_party" -I"$here/../../../third_party/imgui/vulkan-headers/include" \
    "$here/fog_shader_test.cpp" "$here/../fog_patch.cpp" -o "$out/fog_shader_test"
"$out/fog_shader_test" "$here/fixtures" "$here/../../vfx/shaders/build" "$out"
if command -v spirv-val >/dev/null; then
    spirv-val --target-env vulkan1.3 --scalar-block-layout "$out/fog-shader-state/brick/patched.spv"
    spirv-val --target-env vulkan1.3 --scalar-block-layout "$out/fog-shader-state/shape/material.spv"
    echo "spirv-val: both patched synthetic voxel shaders are valid (Vulkan 1.3)"
else
    echo "SKIP spirv-val: not installed"
fi

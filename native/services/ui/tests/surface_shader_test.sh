#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Host test of transparent materials' Vulkan hooks (surface_shader.cpp over shader_swap.h) with a fake driver and a fake
# kiln.internal.vfx.surface table: the switch, the graft's verdicts, the driver's refusals, the crash marker and the off list,
# handle reuse and device ends. No game, GPU or Wine. kiln.vfx's real graft is tested by tools/vfxcook/tests/test_surface.py.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:=$here/../../../build}"
out=$KILN_OUT/surface-shader-test
mkdir -p "$out"
g++ -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -DVK_NO_PROTOTYPES '-D__declspec(x)=' \
    -I"$here/fog_host" -I"$here/../../../core/abi" -I"$here/../../../third_party" \
    -I"$here/../../../third_party/imgui/vulkan-headers/include" \
    "$here/surface_shader_test.cpp" "$here/../mesh_glow_shader.cpp" "$here/../mesh_glow_patch.cpp" \
    "$here/../overlay_patch.cpp" "$here/../subsurface_shader.cpp" "$here/../subsurface_lighting.cpp" "$here/../subsurface_mark.cpp" \
    -o "$out/surface_shader_test"
"$out/surface_shader_test" "$out"

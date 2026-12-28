#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Host tests for held-weapon mesh glow (kiln#325): mesh_glow_core.h + mesh_glow_patch.cpp + mesh_glow_shader.cpp (the
# swap, with the character overlay linked in) + TSan.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:=$here/../../../build}"
out=$KILN_OUT/mesh-glow-test
mkdir -p "$out"
ui=$here/..

g++ -std=c++20 -O1 -g -Wall -Wextra -Werror -pthread -fsanitize=address,undefined \
    -I"$ui" -I"$here/../../../core/abi" \
    "$here/mesh_glow_test.cpp" "$ui/mesh_glow_patch.cpp" -o "$out/mesh_glow_test"

"$out/mesh_glow_test" "$out/patched_fixture.spv" "$out/patched_collision.spv"

g++ -std=c++20 -O1 -g -Wall -Wextra -Werror -pthread -fsanitize=thread \
    -I"$ui" -I"$here/../../../core/abi" \
    "$here/mesh_glow_test.cpp" "$ui/mesh_glow_patch.cpp" -o "$out/mesh_glow_tsan_test"

"$out/mesh_glow_tsan_test" >/dev/null
echo "mesh_glow_test: TSan PASSED"

g++ -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -DVK_NO_PROTOTYPES '-D__declspec(x)=' \
    -I"$here/fog_host" -I"$here/../../../core/abi" -I"$here/../../../third_party" \
    -I"$here/../../../third_party/imgui/vulkan-headers/include" \
    "$here/mesh_glow_shader_test.cpp" "$ui/mesh_glow_patch.cpp" "$ui/overlay_patch.cpp" "$ui/subsurface_shader.cpp" \
    "$ui/subsurface_lighting.cpp" "$ui/subsurface_mark.cpp" -o "$out/mesh_glow_shader_test"

"$out/mesh_glow_shader_test" "$out"

if command -v spirv-val >/dev/null 2>&1; then
    spirv-val --target-env vulkan1.2 --scalar-block-layout "$out/patched_fixture.spv"
    spirv-val --target-env vulkan1.2 --scalar-block-layout "$out/patched_collision.spv"
    echo "mesh_glow_test: spirv-val PASSED on patched fixtures"
else
    echo "mesh_glow_test: spirv-val not on PATH (skipped validator step)"
fi

#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# No window or game. Like rings_gpu_test.sh this needs a real graphics chip.
# tools/run exec <worktree> --need gpu -- bash native/services/ui/tests/render_texture_gpu_test.sh
set -euo pipefail
cd "$(dirname "$0")"
if [[ ! -f $(g++ -print-file-name=libvulkan.so.1) ]]; then
    echo "render_texture_gpu: no Vulkan loader here: skipped"
    exit 77
fi
out=${KILN_OUT:-../../../build}/render-texture-gpu-test
mkdir -p "$out"
g++ -std=c++20 -O2 -Wall -Wextra -Wno-missing-field-initializers -ffunction-sections -fdata-sections \
    '-D__declspec(x)=' -Istubs -I.. -I../../../core/abi -I../../../third_party/imgui \
    -I../../../third_party/imgui/vulkan-headers/include render_texture_gpu_test.cpp ../scene_surface.cpp \
    -Wl,--gc-sections -l:libvulkan.so.1 -o "$out/render_texture_gpu_test"
"$out/render_texture_gpu_test"

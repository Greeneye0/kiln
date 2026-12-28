#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../../build}/subsurface-lighting-test
mkdir -p "$out"
spirv-as --target-env spv1.5 "$here/subsurface_lighting_min.spvasm" -o "$out/min.spv"
spirv-val --target-env vulkan1.3 --scalar-block-layout "$out/min.spv"
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -fno-sanitize-recover=all \
    "$here/subsurface_lighting_test.cpp" "$here/../subsurface_lighting.cpp" -o "$out/test"
"$out/test" "$out/min.spv" "$out/linked.spv"
spirv-val --target-env vulkan1.3 --scalar-block-layout "$out/linked.spv"
echo 'spirv-val passed for the original fixture and the linked shader'

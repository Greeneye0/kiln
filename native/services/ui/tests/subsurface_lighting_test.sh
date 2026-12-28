#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../../build}/subsurface-lighting-test
mkdir -p "$out"
# The synthetic fixture also runs on hosts without the Vulkan SDK.
src="$here/subsurface_lighting_min.spv"
if command -v spirv-as >/dev/null; then
    spirv-as --target-env spv1.5 "$here/subsurface_lighting_min.spvasm" -o "$out/min.spv"
    src="$out/min.spv"
fi
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -fno-sanitize-recover=all \
    "$here/subsurface_lighting_test.cpp" "$here/../subsurface_lighting.cpp" -o "$out/test"
"$out/test" "$src" "$out/linked.spv"
if command -v spirv-val >/dev/null; then
    for shader in "$src" "$out/linked.spv"; do
        spirv-val --target-env vulkan1.3 --scalar-block-layout "$shader"
    done
    echo 'spirv-val passed for the original fixture and the linked shader'
else
    echo 'SKIP validation of synthetic lighting modules (spirv-val unavailable)'
fi

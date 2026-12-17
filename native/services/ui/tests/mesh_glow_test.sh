#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Host tests for held-weapon mesh glow (kiln#325): mesh_glow_core.h + mesh_glow_patch.cpp + wiring checks.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:=$here/../../../build}"
out=$KILN_OUT/mesh-glow-test
mkdir -p "$out"
ui=$here/..

g++ -std=c++20 -O1 -g -Wall -Wextra -Werror -pthread -fsanitize=address,undefined \
    -I"$ui" -I"$here/../../../core/abi" \
    "$here/mesh_glow_test.cpp" "$ui/mesh_glow_patch.cpp" -o "$out/mesh_glow_test"

"$out/mesh_glow_test" "$out/patched_fixture.spv"

if command -v spirv-val >/dev/null 2>&1; then
    spirv-val --target-env vulkan1.2 --scalar-block-layout "$out/patched_fixture.spv"
    echo "mesh_glow_test: spirv-val PASSED on patched fixture"
else
    echo "mesh_glow_test: spirv-val not on PATH (skipped validator step)"
fi

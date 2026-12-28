#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../../build}/mesh-recorder-test
mkdir -p "$out"
alloc=()
if [[ $(uname -s) == Linux && $(getconf LONG_BIT) == 64 ]]; then
    alloc=(-DKILN_COUNT_NEW -Wl,--wrap=_Znwm)
fi
"${CXX:-g++}" -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=address,undefined -fno-sanitize-recover=undefined \
   "${alloc[@]}" -I"$here/../../../core/abi" "$here/mesh_recorder_test.cpp" -o "$out/mesh_recorder_test"
"$out/mesh_recorder_test"
"${CXX:-g++}" -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -fno-sanitize-recover=undefined \
   "$here/mesh_material_test.cpp" -o "$out/mesh_material_test"
"$out/mesh_material_test" "$out"
if command -v spirv-val >/dev/null; then
    for shader in "$out"/mesh-{0..5}.spv; do
        spirv-val --target-env vulkan1.1 "$shader"
    done
    echo "mesh material: spirv-val passed for all six cooked stages"
fi

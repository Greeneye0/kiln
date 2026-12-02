#!/usr/bin/env bash
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:?set KILN_OUT}/placement-voxels-test
mkdir -p "$out"
g++ -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined \
    -I"$here/../../../core/abi" "$here/placement_voxels_test.cpp" "$here/../placement_voxels.cpp" -o "$out/test"
"$out/test"

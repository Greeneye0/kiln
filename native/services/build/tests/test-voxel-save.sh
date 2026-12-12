#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../../build}/build-tests
mkdir -p "$out"
"${CXX:-$(command -v clang++ || command -v g++)}" -std=c++20 -O1 -g -Wall -Wextra -Werror \
    -fsanitize=address,undefined -fno-omit-frame-pointer -fno-sanitize-recover=undefined \
    "$here/voxel_save_test.cpp" -o "$out/voxel_save_test"
"$out/voxel_save_test"

native="$here/../../.."
"${CXX:-$(command -v clang++ || command -v g++)}" -std=c++20 -O1 -Wall -Wextra -pthread \
    -I"$native/core/abi" -I"$native/core/src" -I"$native/third_party" \
    "$here/voxel_save_hook_test.cpp" "$native/core/src/services/game_functions_core.cpp" -o "$out/voxel_save_hook_test"
config=$(mktemp -d "$out/voxel-save-config.XXXXXX")
trap 'rm -rf "$config"' EXIT
"$out/voxel_save_hook_test" "$config"

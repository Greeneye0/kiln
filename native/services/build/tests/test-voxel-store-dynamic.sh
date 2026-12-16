#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Host test of kiln.build's dynamic uncapped Solid VoxelStore core (voxel_store_dynamic.h):
# policy/sizing math, OS headroom profiles, HUD ratio, mip-aware vanilla envelope, synthetic
# multi-pool TLSF 3.1 mock + 5-slot vtable + multi-threaded OOM stress + destroy leak check.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../../build}/build-tests
mkdir -p "$out"
tmp=$(mktemp -d "$out/voxel-store-dynamic.XXXXXX")
trap 'rm -rf "$tmp"' EXIT
san=(-fsanitize=address,undefined -fno-sanitize-recover=undefined)
if [[ ${1:-} == --tsan ]]; then
    san=(-fsanitize=thread)
    export TSAN_OPTIONS=halt_on_error=1:exitcode=66
fi
"${CXX:-$(command -v clang++ || command -v g++)}" -std=c++20 -O1 -g -Wall -Wextra -Werror -pthread \
    "${san[@]}" -fno-omit-frame-pointer \
    "$here/voxel_store_dynamic_test.cpp" -o "$tmp/voxel_store_dynamic_test"
"$tmp/voxel_store_dynamic_test"

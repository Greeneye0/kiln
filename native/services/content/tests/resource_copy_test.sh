#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Boot resource copies (gamedata_bootpatch.cpp + resource_copy.hpp + vfx data_store/texture_pool accounting), on the host.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:?set KILN_OUT to the build directory}"
out=$KILN_OUT/content-tests
mkdir -p "$out"
g++ -std=c++20 -O1 -g -Wall -Wextra -Wno-unused-function -Wno-missing-field-initializers -D__fastcall= -ffunction-sections -fdata-sections \
    -fsanitize=address,undefined -I"$here/host" -I"$here/../../../core/abi" -I"$here/../../../third_party" \
    "$here/resource_copy_test.cpp" "$here/../gear.cpp" "$here/../registry/claims.cpp" \
    "$here/../../vfx/data_store.cpp" "$here/../../vfx/texture_pool.cpp" \
    -Wl,--gc-sections -o "$out/resource-copy-test"
"$out/resource-copy-test"

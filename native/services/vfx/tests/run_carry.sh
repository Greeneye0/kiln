#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln-vfx's carry-over index (test_carry.cpp): the same outputs as a start without it, and every invalidation builds what it must. Host only, no Wine.
#   native/services/vfx/tests/run_carry.sh [mod folder]   (a mod folder: also times every material of it; scratch under $TMPDIR)
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
cook=$here/../cook
: "${KILN_OUT:=$here/../../../build}"
out=$KILN_OUT/vfx-carry
mkdir -p "$out"
# every file of cook/, as cook/sources.cmake builds it: a named list went stale when bindings.cpp arrived
src=("$cook"/*.cpp "$here/../../../third_party/bc7enc/bc7enc.cpp" "$here/../../../third_party/bc7enc/rgbcx.cpp")
"${CXX:-g++}" -std=c++26 -O2 -ffp-contract=off -fno-fast-math -w -pthread -I"$cook" -I"$here/../../../third_party" \
  "$here/test_carry.cpp" "${src[@]}" -o "$out/test_carry"
"$out/test_carry" "$@"

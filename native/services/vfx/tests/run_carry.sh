#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln-vfx's carry-over index (test_carry.cpp): the same outputs as a start without it, and every invalidation builds what it must. Host only, no Wine.
#   native/services/vfx/tests/run_carry.sh [mod folder]   (a mod folder: also times every material of it; scratch under $TMPDIR)
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
root=$(cd "$here/../../../.." && pwd)
: "${KILN_OUT:=$here/../../../build}"
out=$KILN_OUT/vfx-carry
mkdir -p "$out"
# the cook as tools/vfxcook builds it (cook/sources.cmake, optimised): run_held.sh and run_model_particle.sh link the same objects
"$root/tools/vfxcook/native/build.sh" >/dev/null
mapfile -t objects < <(find "$KILN_OUT/vfxcook/CMakeFiles" -name '*.o' ! -name 'main.cpp.o' | sort)
"${CXX:-g++}" -std=c++23 -O2 -ffp-contract=off -fno-fast-math -w -pthread -I"$root/native/third_party" \
  "$here/test_carry.cpp" "${objects[@]}" -o "$out/test_carry"
"$out/test_carry" "$@"

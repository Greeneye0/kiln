#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln-vfx's material records (test_material_reuse.cpp): builds counted, reports the same as a cook without records. Host only, no Wine.
#   native/services/vfx/tests/run_material_reuse.sh [mod folder]   (a mod folder: also times every material of it; scratch under $TMPDIR)
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
root=$(cd "$here/../../../.." && pwd)
: "${KILN_OUT:=$here/../../../build}"
out=$KILN_OUT/vfx-material-reuse
mkdir -p "$out"
# the cook as tools/vfxcook builds it (cook/sources.cmake, optimised): run_held.sh and run_model_particle.sh link the same objects
"$root/tools/vfxcook/native/build.sh" >/dev/null
mapfile -t objects < <(find "$KILN_OUT/vfxcook/CMakeFiles" -name '*.o' ! -name 'main.cpp.o' | sort)
"${CXX:-g++}" -std=c++23 -O2 -ffp-contract=off -fno-fast-math -w -pthread -I"$root/native/third_party" \
  "$here/test_material_reuse.cpp" "${objects[@]}" -o "$out/test_material_reuse"
"$out/test_material_reuse" "$@"

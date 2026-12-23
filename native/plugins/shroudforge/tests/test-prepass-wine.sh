#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Builds kiln-shroudforge.dll and the Wine test harness, then runs prepass_wine_test.py under plain Wine.
#   KILN_OUT=<build dir> native/plugins/shroudforge/tests/test-prepass-wine.sh
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
repo=$(cd "$here/../../../.." && pwd)
export KILN_OUT=${KILN_OUT:-$repo/native/build}
"$repo/native/build.sh" kiln-shroudforge
tb=$KILN_OUT/sf-wine-tests
if [[ ! -f $tb/build.ninja ]]; then
  cmake -S "$here" -B "$tb" -G Ninja \
    -DCMAKE_TOOLCHAIN_FILE="$repo/native/cmake/clang-cl-xwin.cmake" \
    -DCMAKE_BUILD_TYPE=Release -Wno-author -Wno-deprecated
fi
cmake --build "$tb" --target sfhost prepass_holder unrelated_holder runtime good_kfc eml
prepass_exe=$KILN_OUT/prepass/win/bin/kiln-prepass.exe
[[ -f $prepass_exe ]] || "$repo/tools/prepass/native/build.sh" --windows >/dev/null
python3 -I "$here/prepass_wine_test.py" "$tb/bin" "$KILN_OUT/cmake/bin/plugins/kiln-shroudforge.dll" "$prepass_exe"

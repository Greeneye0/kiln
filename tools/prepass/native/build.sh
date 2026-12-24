#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Builds kiln-prepass.exe (the pre-start ShroudForge asset pass helper) for Windows x64 with clang-cl + xwin.
#   tools/prepass/native/build.sh [--windows] -> $KILN_OUT/prepass/win/bin/kiln-prepass.exe
# KILN_OUT defaults to <repo>/.out/prepass.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
root=$(cd "$here/../../.." && pwd)
out=${KILN_OUT:-$root/.out/prepass}/prepass/win
if [[ -f $out/CMakeCache.txt ]] && ! grep -qxF "CMAKE_HOME_DIRECTORY:INTERNAL=$here" "$out/CMakeCache.txt"; then
  rm -rf -- "$out"
fi
cmake -S "$here" -B "$out" -G Ninja -DCMAKE_TOOLCHAIN_FILE="$root/native/cmake/clang-cl-xwin.cmake" \
  -DCMAKE_BUILD_TYPE=Release -Wno-dev >/dev/null
cmake --build "$out"
echo "$out/bin/kiln-prepass.exe"

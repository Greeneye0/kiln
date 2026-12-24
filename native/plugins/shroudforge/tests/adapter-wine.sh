#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Builds kiln-shroudforge.dll and the fake ShroudForge and kiln-eml DLLs of this folder for Windows and runs run.py's cases
# under Wine (no game, no window). Not one of the native suites (it needs Wine and the Windows SDK):
#   tools/run exec <worktree> --need wine --need xwin -- bash native/plugins/shroudforge/tests/adapter-wine.sh
# KILN_SF_ONLY=<prefix> runs the cases whose name starts with it. Build output: $KILN_OUT/sf-adapter (KILN_OUT default native/build).
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
native=$here/../../..
out=${KILN_OUT:-$native/build}/sf-adapter
toolchain=$native/cmake/clang-cl-xwin.cmake
for part in "plugin:$native" "fakes:$here"; do
  dir=$out/${part%%:*}
  [[ -f $dir/build.ninja ]] || cmake -S "${part#*:}" -B "$dir" -G Ninja -DCMAKE_TOOLCHAIN_FILE="$toolchain" \
    -DCMAKE_BUILD_TYPE=Release -Wno-author -Wno-deprecated >/dev/null
done
cmake --build "$out/plugin" --target kiln-shroudforge
cmake --build "$out/fakes"
python3 -I "$here/run.py" "$out/fakes/bin" "$(find "$out/plugin" -name kiln-shroudforge.dll | head -1)"

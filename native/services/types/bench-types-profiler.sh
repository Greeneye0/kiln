#!/usr/bin/env bash
# kiln-suite: off (a measurement, not a test)
# Cost per call of kiln.types' runner callbacks, before and after (profiler_win_test.cpp): types.cpp of the released
# commit against this tree's, run under Wine. The two exes also run on Windows with `bench [GB] [seconds]`, where the
# numbers that matter come from: Wine answers VirtualQuery over a large block quickly, Windows does not.
#   KILN_OUT=<build dir> native/services/types/bench-types-profiler.sh [base commit] [GB] [seconds]
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
repo=$(cd "$here/../../.." && pwd)
: "${KILN_OUT:?set KILN_OUT to an isolated build directory}"
export KILN_OUT
base=${1:-0e4d325fd81} gigabytes=${2:-1} seconds=${3:-2}
old=$KILN_OUT/types-before
rm -rf "$old"
mkdir -p "$old"
git -C "$repo" archive "$base" native/services/types native/core/src native/plugins/set/src native/plugins/compat | tar -x -C "$old"
build() { local log; if ! log=$("$repo/native/build.sh" "$@" 2>&1); then printf '%s\n' "$log" >&2; exit 1; fi; }
build types-profiler-harness
cmake "$KILN_OUT/cmake" -DKILN_TYPES_BEFORE_DIR="$old/native/services/types" >/dev/null
build types-profiler-before
export WINEPREFIX=$KILN_OUT/types-harness-pfx WINEDEBUG=-all WINEDLLOVERRIDES="mscoree=;mshtml=;winedbg.exe=d"
unset DISPLAY
export WAYLAND_DISPLAY=kiln-no-display
mkdir -p "$WINEPREFIX"
wine=${KILN_WINE:-wine}
[[ -f $WINEPREFIX/system.reg ]] || "$wine" wineboot -i >/dev/null 2>&1
for exe in types-profiler-before types-profiler-harness; do
    echo "== $exe"
    timeout 600s "$wine" "$KILN_OUT/cmake/bin/$exe.exe" bench "$gigabytes" "$seconds" | tr -d '\r'
done

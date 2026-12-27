#!/usr/bin/env bash
# The systems profiler in a Windows process under plain Wine (profiler_win_test.cpp; no game, no display): the runner hook's
# two halves on 16 threads over 300 programs, bad pointers, profile on and off under load, a switched-off system, and the
# guard that switches the profiler off when it costs too much. Built with clang-cl and the xwin SDK (native/build.sh).
# Measuring, not testing: bench-types-profiler.sh.
#   KILN_OUT=<build dir> native/services/types/test-types-win.sh
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:?set KILN_OUT to an isolated build directory}"
export KILN_OUT
if ! log=$("$here/../../build.sh" types-profiler-harness part1b-guards-win 2>&1); then printf '%s\n' "$log" >&2; exit 1; fi
export WINEPREFIX=$KILN_OUT/types-harness-pfx WINEDEBUG=-all WINEDLLOVERRIDES="mscoree=;mshtml=;winedbg.exe=d"
unset DISPLAY
export WAYLAND_DISPLAY=kiln-no-display
mkdir -p "$WINEPREFIX"
wine=${KILN_WINE:-wine}
[[ -f $WINEPREFIX/system.reg ]] || "$wine" wineboot -i >/dev/null 2>&1
timeout 120s "$wine" "$KILN_OUT/cmake/bin/types-profiler-harness.exe" test | tr -d '\r'
timeout 120s "$wine" "$KILN_OUT/cmake/bin/tests/part1b-guards-win.exe" | tr -d '\r'

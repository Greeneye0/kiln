#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Real Windows/Wine hot-reload integration test: cross-compiles native-reload-win.exe and native-reload-mod.dll
# and runs them under headless Wine (real LoadLibraryExW shadow copies, real kiln.hooks v2 detours, real SRWLOCK
# leases, real SEH fault rollback, two mods on one function, forgotten hooks, multithreaded reloads).
#   KILN_OUT=<build dir> native/core/tests/test-native-reload-wine.sh
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
export KILN_OUT=${KILN_OUT:-$here/../../build}
"$here/../../build.sh" native-reload-win native-reload-mod >/dev/null
work=$(mktemp -d "$KILN_OUT/native-reload-wine.XXXXXX")
trap 'rm -rf "$work"' EXIT
export WINEPREFIX=$work/pfx WINEDEBUG=-all WINEDLLOVERRIDES="mscoree=;mshtml=;winedbg.exe=d"
# no window may reach the desktop: an unset WAYLAND_DISPLAY means the desktop's wayland-0
unset DISPLAY; export WAYLAND_DISPLAY=kiln-no-display
mkdir -p "$WINEPREFIX"
wine wineboot -i >/dev/null 2>&1
exe=$KILN_OUT/cmake/bin/tests/native-reload-win.exe
dll=$KILN_OUT/cmake/bin/tests/native-reload-mod.dll
timeout -k 10 180 wine "$exe" "$(winepath -w "$work/run")" "$(winepath -w "$dll")"

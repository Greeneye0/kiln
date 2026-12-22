#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# core/src/clr_apc.h under plain Wine, no game and no window: a loop on one thread must not stop a collection, and with it
# every managed thread. Three loops with the guard must keep running; then one without it, only reported: it freezes in
# every Wine seen up to 11.23 (a Wine where it does not needs no guard). Needs wine, dotnet and the xwin SDK (clang-cl).
#   KILN_OUT=<build dir> [KILN_TEST_WINE=<wine binary>] native/core/tests/test-clr-wine-apc.sh
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
export KILN_OUT=${KILN_OUT:-$here/../../build}
wine=${KILN_TEST_WINE:-wine}
"$here/../../build.sh" clr-wine-apc-host >/dev/null
run=$KILN_OUT/clr-wine-apc
rm -rf "$run/app"; mkdir -p "$run/pfx"
dotnet publish "$here/clr_wine_apc/ClrWineApc.csproj" -c Release -v q -nologo -o "$run/app" \
  -p:BaseIntermediateOutputPath="$run/obj/" -p:BaseOutputPath="$run/bin/"
cp "$KILN_OUT/cmake/bin/tests/clr-wine-apc-host.exe" "$run/app/"
export WINEPREFIX=$run/pfx WINEDEBUG=-all DOTNET_EnableWriteXorExecute=0 DOTNET_gcServer=0  # as clr.cpp
# no window may reach the desktop: an unset WAYLAND_DISPLAY means the desktop's wayland-0
unset DISPLAY; export WAYLAND_DISPLAY=kiln-no-display
trap '"$(dirname "$(command -v "$wine")")/wineserver" -k 2>/dev/null || true' EXIT
# mscoree is off only here (no Mono offer): .NET's own files need it to load
[[ -f $WINEPREFIX/system.reg ]] || WINEDLLOVERRIDES="mscoree=;mshtml=" "$wine" wineboot -i >/dev/null 2>&1
export WINEDLLOVERRIDES="winedbg.exe=d"
rc=0
timeout -k 10 120 "$wine" "$run/app/clr-wine-apc-host.exe" empty,mod calls,mod calls,default sleep,mod || rc=$?
echo "without the guard (reported only):"
KILN_TEST_NO_APC_GUARD=1 timeout -k 10 60 "$wine" "$run/app/clr-wine-apc-host.exe" calls,mod || true
((rc == 0)) && echo "PASS: no loop stopped a collection" || echo "FAIL: rc $rc"
exit "$rc"

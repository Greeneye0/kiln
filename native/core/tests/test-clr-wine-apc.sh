#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# core/src/clr_apc.h under plain Wine, no game and no window. With the guard: three loops on one thread must not stop a
# collection, and with it every managed thread; then loops whose results are checked run through many collections, since
# the registers of a stopped thread must come back whole. Last, one loop without the guard, only reported: it freezes in
# every Wine 11 seen up to 11.23 (where it does not, the guard is not needed). Fails when Wine, .NET or the build is missing.
#   KILN_OUT=<build dir> [KILN_TEST_WINE=<wine binary>] native/core/tests/test-clr-wine-apc.sh
# By hand, also with KILN_TEST_NO_APC_GUARD=1 (no guard) or KILN_TEST_KEEP_AVX512=1 (the guard without its AVX-512 part):
#   ... test-clr-wine-apc.sh <loop>,<context>...              cases of clr_wine_apc/Program.cs
#   ... test-clr-wine-apc.sh gc|hooks|stress|load <seconds>   one long run of clr_wine_apc/Stress.cs
# Needs wine, dotnet and the xwin SDK (clang-cl).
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
host() { timeout -k 10 "$1" "$wine" "$run/app/clr-wine-apc-host.exe" "${@:2}"; }
if (($#)); then host 600 "$@"; exit; fi
rc=0
host 300 empty,mod calls,mod calls,default sleep,mod || rc=$?
host 100 gc 10 || rc=$?
# clr_gc.h: under a virtual memory limit that refuses the 16 GB heap range, .NET still starts, with a smaller one. Not
# 12 GB: Wine 11 takes 8 GB of address space itself, and what is left starts no .NET (with 0.2.0-dev.33.28's settings neither)
echo "under ulimit -v 16 GB:"
(ulimit -v $((16 * 1024 * 1024)); host 100 sleep,mod) || rc=$?
echo "without the guard (reported only):"
KILN_TEST_NO_APC_GUARD=1 host 100 calls,mod || true
((rc == 0)) && echo "PASS: no loop stopped a collection, and none lost a register" || echo "FAIL: rc $rc"
exit "$rc"

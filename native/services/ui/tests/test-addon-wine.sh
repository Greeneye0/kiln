#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln-suite: off (run by services/ui/tests/run.sh)
# Integration test of foreign_scan.cpp and input.cpp against fixtures and, when you supply one, an unmodified shroudlink
# 0.8.0 client DLL. No game or display.
#   KILN_OUT=/build native/services/ui/tests/test-addon-wine.sh                                  (the two fixture modes)
#   SHROUDLINK_ADDON=/path/to/client/dinput8.dll KILN_OUT=/build native/services/ui/tests/test-addon-wine.sh   (all modes)
# Without SHROUDLINK_ADDON only the modes that need no real addon run: "timeout" (two inert DLLs, the shared boot budget)
# and "unrelated" (a forwarded export is not an addon). tests/run.sh runs it that way, so the harness is built and linked
# with every ui run and cannot rot unseen; the exe is opt-in (EXCLUDE_FROM_ALL), so nothing else builds it.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
repo=$(cd "$here/../../../.." && pwd)
: "${KILN_OUT:?set KILN_OUT to an isolated build directory}"
if [[ -n ${SHROUDLINK_ADDON:-} ]]; then [[ -f $SHROUDLINK_ADDON ]]; fi
export CMAKE_BUILD_PARALLEL_LEVEL=${CMAKE_BUILD_PARALLEL_LEVEL:-2}
out=$KILN_OUT/addon-wine
mkdir -p "$out"
# the build's output only when it fails: ninja prints the compiler's and linker's errors (an undefined symbol) there
if ! build_log=$("$repo/native/build.sh" ui-addon-harness ui-addon-inert ui-addon-forwarded 2>&1); then
    printf '%s\n' "$build_log" >&2
    exit 1
fi
# A fresh directory for every run: old addon logs, core DLLs and addon-created state cannot affect another test.
run=$(mktemp -d "$out/run-XXXXXX")
mkdir "$run/input"
if [[ -n ${SHROUDLINK_ADDON:-} ]]; then
    cp -- "$SHROUDLINK_ADDON" "$run/input/dinput8.dll"
    sha256sum "$SHROUDLINK_ADDON" "$run/input/dinput8.dll" > "$run/addon.sha256"
fi
export WINEPREFIX=$out/pfx WINEDEBUG=-all WINEDLLOVERRIDES="mscoree=;mshtml=;winedbg.exe=d"
unset DISPLAY
export WAYLAND_DISPLAY=kiln-no-display
wine=${KILN_WINE:-wine}
[[ -f $WINEPREFIX/system.reg ]] || "$wine" wineboot -i >/dev/null 2>&1
# No archive contents are a working directory or script path. Only this test's own synthetic exe runs.
modes=(timeout unrelated)
if [[ -n ${SHROUDLINK_ADDON:-} ]]; then
    modes=(race wait window window-late tabs tabs-late timeout unrelated)
    # Opt-in only for a privately prepared cooperating source build. Stock remains a negative API check.
    if [[ ${SHROUDLINK_BRIDGE_TEST:-0} == 1 ]]; then modes+=(bridge bridge-late); else modes+=(bridge-stock); fi
else
    echo "SKIP the real-addon modes: set SHROUDLINK_ADDON to a shroudlink 0.8.0 client dinput8.dll"
fi
for mode in "${modes[@]}"; do
    mkdir "$run/$mode"
    cp "$KILN_OUT/cmake/bin/ui-addon-harness.exe" "$run/$mode/"
    dll=$run/input/dinput8.dll
    if [[ $mode == timeout ]]; then dll=$KILN_OUT/cmake/bin/ui-addon-inert.dll; fi
    if [[ $mode == unrelated ]]; then dll=$KILN_OUT/cmake/bin/ui-addon-forwarded.dll; fi
    timeout 60s "$wine" "$run/$mode/ui-addon-harness.exe" "Z:$dll" "$mode" \
        > "$run/$mode/stdout.log" 2> "$run/$mode/wine.err" || { printf 'FAIL %s (see %s)\n' "$mode" "$run/$mode"; exit 1; }
    tr -d '\r' < "$run/$mode/stdout.log"
done
printf 'addon Wine evidence: %s\n' "$run"

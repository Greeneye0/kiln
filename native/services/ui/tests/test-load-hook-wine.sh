#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.ui's hook on LoadLibraryExW (load_hook.h) in a Windows process under plain Wine: no game, no display
# (tests/load_hook/harness.cpp and its six libraries, fixture.cpp). The check that matters most: a load in progress
# does not hold up another thread's load (GitHub PR 27; the game hung at its start).
# Also what decides the hooks for CrossOver (GitHub PR 413): that this Wine needs none of them, and that they work.
# And what decides them for a real Vulkan loader in the prefix (vk_resolvers.h), as ReShade's users set one up:
# KILN_TEST_VULKAN_LOADER=<a Khronos vulkan-1.dll, x64, from the Vulkan SDK's runtime> runs that check against it too,
# in a prefix of its own with the override that setup has. Nothing of the loader is in the repository.
# A device's functions are checked only where Wine has a Vulkan driver: it needs an X server for that, named by
# KILN_TEST_DISPLAY (Xvfb will do, with lavapipe as the driver); without one the run is headless and says so.
#   KILN_OUT=<build dir> native/services/ui/tests/test-load-hook-wine.sh
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:?set KILN_OUT to an isolated build directory}"
export KILN_OUT
"$here/../../../build.sh" ui-load-hook-test ui-load-hook-plain ui-load-hook-blocker ui-load-hook-nested \
    ui-load-hook-code ui-load-hook-forwarder ui-load-hook-loader >/dev/null
export WINEDEBUG=-all WINEDLLOVERRIDES="mscoree=;mshtml=;winedbg.exe=d"
if [[ -n ${KILN_TEST_DISPLAY:-} ]]; then export DISPLAY=$KILN_TEST_DISPLAY; else unset DISPLAY; fi
export WAYLAND_DISPLAY=kiln-no-display
prefix() {
    export WINEPREFIX=$1
    mkdir -p "$WINEPREFIX"
    [[ -f $WINEPREFIX/system.reg ]] || wine wineboot -i >/dev/null 2>&1
}
status=0
prefix "$KILN_OUT/ui-load-hook-pfx"
wine "$KILN_OUT/cmake/bin/ui-load-hook-test.exe" | tr -d '\r' || status=1
if [[ -n ${KILN_TEST_VULKAN_LOADER:-} ]]; then
    echo "--- a real Vulkan loader as the prefix's vulkan-1.dll"
    prefix "$KILN_OUT/ui-load-hook-loader-pfx"
    cp "$KILN_TEST_VULKAN_LOADER" "$WINEPREFIX/drive_c/windows/system32/vulkan-1.dll"
    WINEDLLOVERRIDES="$WINEDLLOVERRIDES;vulkan-1=n" \
        wine "$KILN_OUT/cmake/bin/ui-load-hook-test.exe" vulkan-loader | tr -d '\r' || status=1
else
    echo "INFO no KILN_TEST_VULKAN_LOADER: no real Vulkan loader is checked (the stand-in above is)"
fi
exit $status

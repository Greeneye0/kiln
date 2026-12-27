#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Builds relevance_link_test.exe (kiln.world.relevance's links on the game's two distance tests, with the real kiln.hooks and
# kiln.gate.functions) and runs it under plain Wine (a scratch prefix under $KILN_OUT; no game, no window). 0 = passed.
#   KILN_OUT=<build dir> native/services/world/tests/test-relevance-link-wine.sh
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
native=$here/../../..
export KILN_OUT=${KILN_OUT:-$native/build}
"$native/build.sh" relevance_link_test
export WINEPREFIX=$KILN_OUT/relevancelink-pfx WINEDEBUG=-all WINEDLLOVERRIDES="mscoree=;mshtml=;winedbg.exe=d"
# no window may reach the desktop: an unset WAYLAND_DISPLAY means the desktop's wayland-0
unset DISPLAY; export WAYLAND_DISPLAY=kiln-no-display
mkdir -p "$WINEPREFIX"
[[ -f $WINEPREFIX/system.reg ]] || wine wineboot -i >/dev/null 2>&1
timeout -k 10 "${KILN_HOOKS_TEST_LIMIT:-300}" wine "$KILN_OUT/cmake/bin/hooksv2/relevance_link_test.exe"

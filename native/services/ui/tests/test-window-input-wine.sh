#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.ui's window procedure and subscribe_window_input (kiln_ui.h v5) under plain Wine: a message-only window, no game,
# no display (tests/window_input/harness.cpp).
#   KILN_OUT=<build dir> native/services/ui/tests/test-window-input-wine.sh
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:?set KILN_OUT to an isolated build directory}"
export KILN_OUT
"$here/../../../build.sh" ui-window-input-test >/dev/null
export WINEPREFIX=$KILN_OUT/ui-input-pfx WINEDEBUG=-all WINEDLLOVERRIDES="mscoree=;mshtml=;winedbg.exe=d;xinput1_4=n"
unset DISPLAY
export WAYLAND_DISPLAY=kiln-no-display
mkdir -p "$WINEPREFIX"
[[ -f $WINEPREFIX/system.reg ]] || wine wineboot -i >/dev/null 2>&1
wine "$KILN_OUT/cmake/bin/ui-window-input-test.exe" | tr -d '\r'
# greeneye-pad-freeze: Kiln's XInput hook over one a Greeneye mod made during Kiln's start (a fresh process: the hooks
# are made once per process)
wine "$KILN_OUT/cmake/bin/ui-window-input-test.exe" pad-order | tr -d '\r'
# kiln#251: controller rumble through the XInput library the game polls (a fresh process: no XInput loaded at its start)
wine "$KILN_OUT/cmake/bin/ui-window-input-test.exe" pad-rumble | tr -d '\r'
# issue 401: the adaptive trigger effect the game requests (a fresh process: it uses a fake Kiln core from its start)
wine "$KILN_OUT/cmake/bin/ui-window-input-test.exe" game-triggers | tr -d '\r'
# issue 401: a wired DualSense as the game reads it through DirectInput (a fresh process: its slots start empty)
wine "$KILN_OUT/cmake/bin/ui-window-input-test.exe" pad-dinput | tr -d '\r'
wine "$KILN_OUT/cmake/bin/ui-window-input-test.exe" pad-dinput-off | tr -d '\r'
wine "$KILN_OUT/cmake/bin/ui-window-input-test.exe" pad-dinput-fail | tr -d '\r'
# and two threads at the controllers while a mod's press handler is busy: a hang ends its process with a FAIL
bad=0
for i in 1 2 3 4 5 6 7 8 9; do wine "$KILN_OUT/cmake/bin/ui-window-input-test.exe" pad-locks $i | tr -d '\r' || bad=1; done
exit $bad

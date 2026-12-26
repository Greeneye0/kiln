#!/usr/bin/env bash
# The AppImage of one launcher kind starts here and passes its own --selftest, on a display, a home and a data folder of its own.
# usage: check-appimage.sh linux direct | nexus/linux nexus
set -euo pipefail
source pipeline/run/runtime-version.sh
source pipeline/run/private-display.sh
mkdir "$TMPDIR"/{home,data,tmp}
app=$(launcher "$1" _amd64.AppImage)
code=0
env -i PATH=/usr/bin:/bin PIPE_MARK="$PIPE_MARK" HOME="$TMPDIR/home" TMPDIR="$TMPDIR/tmp" XDG_RUNTIME_DIR="$TMPDIR/tmp" DISPLAY="$DISPLAY" \
  KILN_DATA_DIR="$TMPDIR/data" KILN_STEAM_ROOTS="$TMPDIR/steam" \
  dbus-run-session -- "$app" --selftest --out "$TMPDIR/selftest.json" || code=$?
[[ -s $TMPDIR/selftest.json ]] || { echo "the AppImage ended $code and left no --selftest report"; exit 1; }
python3 -I pipeline/run/selftest-report.py "$TMPDIR/selftest.json" "$2" "$version"
((code == 0)) || { echo "the AppImage's --selftest ended $code"; exit 1; }

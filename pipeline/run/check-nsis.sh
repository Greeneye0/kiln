#!/usr/bin/env bash
# The setup of one launcher kind installs silently under Wine, in a prefix of its own, and the installed launcher passes its --selftest.
# usage: check-nsis.sh windows direct | nexus/windows nexus
# nexus: the installed launcher is this step's output; check-updater-absent-installed looks into it.
set -euo pipefail
source pipeline/run/runtime-version.sh
source pipeline/run/private-display.sh
setup=$(launcher "$1" _x64-setup.exe)
export WINEPREFIX=$TMPDIR/pfx WINEDEBUG=-all WINEDLLOVERRIDES="mscoree,mshtml=;winemenubuilder.exe=d"
mkdir "$WINEPREFIX"
wine wineboot -i >/dev/null 2>&1 || true
# tell the installer WebView2 is there, so it downloads nothing (the selftest does not use it). It looks under HKLM first and then here; under
# HKLM the key would sit where a 32-bit reg (Ubuntu's Wine) and the 32-bit setup do not agree
wine reg add 'HKCU\SOFTWARE\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}' /v pv /t REG_SZ /d 120.0.0.0 /f >/dev/null 2>&1 || true
wine "$setup" /S || echo "the setup ended $?"
wineserver -w
exe=$(find "$WINEPREFIX/drive_c" -iname kiln-launcher.exe -path '*Kiln*' | head -1)
[[ -n $exe ]] || { echo "the setup installed no kiln-launcher.exe"; exit 1; }
echo "installed: ${exe#"$TMPDIR"/}"
code=0
wine "$exe" --selftest --out "$(winepath -w "$TMPDIR/selftest.json")" || code=$?
wineserver -w
[[ $2 != nexus ]] || cp "$exe" "$PIPE_OUT/kiln-launcher.exe"
[[ -s $TMPDIR/selftest.json ]] || { echo "the installed launcher ended $code and left no --selftest report"; exit 1; }
python3 -I pipeline/run/selftest-report.py "$TMPDIR/selftest.json" "$2" "$version"
((code == 0)) || { echo "the installed launcher's --selftest ended $code"; exit 1; }

#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Headless Wine run of gate-priority-host.exe: the mod's real DLL, loaded with LoadLibrary, against the fake Kiln of
# tests/harness.h, whose compare-exchange writes run over kiln.engine's real Windows primitives (the SEH copies and
# writes, the Interlocked words, SetThreadPriority for the raise). Every scenario of tests/scenarios.h but slow-restore, one
# process each.
# Build first: native/build.sh gate-priority-test gate-priority-host. Needs a private absolute WINEPREFIX; never a game
# install or a lab prefix.
set -euo pipefail
: "${KILN_OUT:?set KILN_OUT to the build output}"
: "${WINEPREFIX:?use a private absolute Wine prefix}"
[[ $WINEPREFIX == /* ]] || { printf 'WINEPREFIX must be absolute\n' >&2; exit 2; }
here=$(cd "$(dirname "$0")" && pwd)
root=$(cd "$here/../../../.." && pwd)
host=$KILN_OUT/cmake/bin/tests/gate-priority-host.exe
dll=$KILN_OUT/cmake/bin/mods/gate-priority-test/gate-priority-test.dll
[[ -f $host && -f $dll ]] || { printf 'Build gate-priority-test and gate-priority-host first\n' >&2; exit 2; }
unset DISPLAY
export WAYLAND_DISPLAY=kiln-no-display WINEDLLOVERRIDES=winedbg.exe=d WINEDEBUG=-all
win() { printf 'Z:%s' "${1//\//\\}"; }
# slow-restore is host-only: it slows the priority restore through memory_host.cpp's hook (memory_win.cpp has none).
scenarios=(write steps-60hz tail-3ms hang raise-off v1-stats noop named named-offset named-field named-gap tracked no-padding other-world no-world no-file bad-config stop stop-warmup uncertain-change uncertain-restore)
log=$KILN_OUT/gate-priority-test-wine
mkdir -p "$log"
result=0
for s in "${scenarios[@]}"; do
  left=0
  slow=1
  ok=1
  [[ $s != steps-60hz ]] || left=2
  until GATE_PRIORITY_SLOW=$slow timeout 120s wine "$host" "$s" "$(win "$root/sigdb/types")" "$(win "$dll")" > "$log/$s.log" 2>&1; do
    bad=$(grep -a -E '^FAIL' "$log/$s.log" | tr -d '\r' | head -20) || true
    printf '%s\n' "$bad"
    timing_only=1
    [[ -n $bad ]] || timing_only=0
    while IFS= read -r line; do
      [[ -z $line ]] && continue
      case $line in
        'FAIL steps-60hz: at least 95% of the pairs'\'' first tries came between two updates '*|\
        'FAIL steps-60hz: at least 90 pairs changed the byte '*|\
        'FAIL steps-60hz: the steps were recorded '*) ;;
        *) timing_only=0; break ;;
      esac
    done <<< "$bad"
    if ((left-- > 0 && timing_only)); then
      if ((slow == 1)); then slow=2; else slow=5; fi
      printf 'gate-priority-test [wine] %s: once more, %s times slower\n' "$s" "$slow"
      continue
    fi
    printf 'gate-priority-test [wine] %s: FAILED (log: %s)\n' "$s" "$log/$s.log"
    result=1
    ok=0
    break
  done
  if ((ok)); then
    printf 'gate-priority-test [wine] %s\n' "$(grep -a -E '^[a-z0-9-]+: [0-9]+ checks' "$log/$s.log" | tail -1)"
  fi
done
wineserver -w
exit "$result"

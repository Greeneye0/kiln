#!/bin/sh
# SPDX-License-Identifier: MIT
# tools/control-live: the kilnctl the container run stages in /data/state/kiln/bin/kilnctl (the image runs that one
# before its own, updater.resolve_kilnctl_bin). The game is the stand-in (stub_game.py): `run`, `stop`, `status` and
# `preflight` are its; everything else, `control serve` first of all, is the image's real kilnctl.
real=/opt/kiln/bin/kilnctl
[ -x "$real" ] || real=/usr/local/bin/kilnctl
pidf=/data/state/stub-game/pid
case "$1" in
  run) exec python3 /data/state/control-live/stub_game.py "$@" ;;
  stop)
    pid=$(cat "$pidf" 2>/dev/null)
    [ -n "$pid" ] || exit 0
    kill -INT "$pid" 2>/dev/null || exit 0
    i=0
    # gone, or a zombie its parent (the manager) has not reaped yet
    while [ -e "/proc/$pid" ] && [ "$(sed -n 's/^State:[[:space:]]*\([A-Z]\).*/\1/p' "/proc/$pid/status" 2>/dev/null)" != Z ] && [ $i -lt 300 ]; do
      sleep 0.1; i=$((i + 1))
    done
    exit 0 ;;
  status)
    pid=$(cat "$pidf" 2>/dev/null)
    if [ -n "$pid" ] && kill -0 "$pid" 2>/dev/null; then echo "stub game running, pid $pid"; exit 0; fi
    echo "stub game stopped"; exit 3 ;;
  preflight) echo "stub game: preflight ok"; exit 0 ;;
  build-packs) echo "stub game: no build packs"; exit 0 ;;
  *) exec "$real" "$@" ;;
esac

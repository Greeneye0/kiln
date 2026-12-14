#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# tools/control-live/container.sh <up|ro-mods|down> <run dir>: the container run's one container (run.sh writes
# <run dir>/container.env first). `ro-mods` starts it again with /data/mods mounted read-only. The port is published
# twice on 127.0.0.1, so the test has three targets of one daemon (the full case).
set -euo pipefail
what=${1:?up, ro-mods or down}
dir=${2:-$(cd "$(dirname "$0")" && pwd)}
# shellcheck source=/dev/null
. "$dir/container.env"
case $what in
  down)
    docker rm -f "$CPL_NAME" >/dev/null 2>&1 || true
    exit 0 ;;
  up | ro-mods) ;;
  *) echo "container.sh: up, ro-mods or down" >&2; exit 2 ;;
esac
docker rm -f "$CPL_NAME" >/dev/null 2>&1 || true
mounts=(-v "$CPL_DATA:/data")
[ "$what" = ro-mods ] && mounts+=(-v "$CPL_DATA/mods:/data/mods:ro")
# rootless Podman: the caller's uid is PUID's inside too (keep-id), and the entrypoint still starts as the
# container's root to set up the account, as it does under Docker
[ "${CPL_ENGINE:-docker}" = podman ] && mounts+=(--userns=keep-id --user 0:0)
docker run -d --name "$CPL_NAME" --label kiln.test=cp-live \
  --health-interval=2s --health-timeout=10s --health-start-period=10s --health-retries=2 \
  -p "127.0.0.1:$CPL_HOST_PORT:15637/tcp" -p "127.0.0.1:$CPL_HOST_PORT2:15637/tcp" "${mounts[@]}" \
  -e KILN_CONTROL=on -e PUID="$CPL_UID" -e PGID="$CPL_GID" \
  -e UPDATE_ON_START=false -e PREFLIGHT_ON_START=false -e HEALTHCHECK_QUERY=false -e BACKUP_ON_STOP=false \
  -e STEAMCMD_PATH=/data/state/control-live/steamcmd/steamcmd.sh -e KILN_POLICY=any \
  -e KILN_MODPACK_URL=/data/state/control-live/pack.kilnpack \
  "$CPL_IMAGE" >/dev/null

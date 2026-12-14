#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# tools/control-live/run.sh --bundle <kiln-runtime-*.zip> --out <dir>: the control port end to end in the Kiln Docker
# image (lane E of the control port), in the shape of the SSH lane's tools/docker-host-test:
# 1. builds the image from this tree with local artifacts only (docker/server/build.sh --from-source: kilnctl from
#    this tree; --bundle: a Kiln runtime zip on disk). Never a registry, never a push;
# 2. a /data with a stand-in game (stub_game.py behind a kilnctl in /data/state/kiln/bin that runs the image's real
#    kilnctl for everything but the game), two folder mods, a modpack's recorded unit and a seeded Wine prefix (so no
#    Wine runs), then one container with KILN_CONTROL=on and the port published on 127.0.0.1;
# 3. kiln-manage's control_live test (docker_end_to_end) drives it with lane D's client;
# 4. removes the container, the image's tags and the /data it made; the container log is kept with the password
#    taken out.
# The PC's root disk holds Docker's images: it refuses to build while a release builds or with less than 20 GB free.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
root=$(cd "$here/../.." && pwd)
bundle="" out=""
while (($#)); do
  case $1 in
    --bundle) bundle=$(realpath "$2"); shift 2 ;;
    --out) out=$2; shift 2 ;;
    *) echo "run.sh: --bundle ZIP --out DIR" >&2; exit 2 ;;
  esac
done
[ -f "$bundle" ] && [ -n "$out" ] || { echo "run.sh: --bundle ZIP --out DIR" >&2; exit 2; }
if [ -n "$(systemctl --user list-units --state=active 'kiln-release-*' --no-legend 2>/dev/null)" ]; then
  echo "run.sh: a Kiln release builds now; not building an image" >&2; exit 3
fi
free_gb=$(df -BG --output=avail / | tail -1 | tr -dc 0-9)
[ "$free_gb" -ge 20 ] || { echo "run.sh: / has ${free_gb} GB free (20 needed for the image)" >&2; exit 3; }

mkdir -p "$out"
out=$(realpath "$out")
run=$out/run-$$
data=$run/data
tag=cp-live-$$
repo=kiln-cp-live
version=$(basename "$bundle" .zip)
version=${version#kiln-runtime-}
img=$repo:$tag
mkdir -p "$run"
cat >"$run/container.env" <<EOF
CPL_NAME=kiln-cp-live-$$
CPL_IMAGE=$img
CPL_DATA=$data
CPL_UID=$(id -u)
CPL_GID=$(id -g)
CPL_HOST_PORT=$(python3 -I -c 'import socket; s=socket.socket(); s.bind(("127.0.0.1", 0)); print(s.getsockname()[1])')
EOF
# shellcheck source=/dev/null
. "$run/container.env"
cp "$here/container.sh" "$run/container.sh"

pw=""
cleanup() {
  set +e
  if docker inspect "$CPL_NAME" >/dev/null 2>&1; then
    if [ -n "$pw" ]; then docker logs "$CPL_NAME" 2>&1 | sed "s/$pw/<password>/g" >"$out/docker-$$.log"; else docker logs "$CPL_NAME" >"$out/docker-$$.log" 2>&1; fi
  fi
  cp "$data/state/logs/manager.log" "$out/manager-$$.log" 2>/dev/null
  [ -n "$pw" ] && sed -i "s/$pw/<password>/g" "$out/manager-$$.log" 2>/dev/null
  cp -r "$data/state/stub-game" "$out/stub-game-$$" 2>/dev/null
  bash "$run/container.sh" down "$run"
  # files the container made as root go through a throwaway container of the same image
  if docker image inspect "$img" >/dev/null 2>&1; then
    docker run --rm --entrypoint /bin/sh -v "$run:/w" "$img" -c 'rm -rf /w/data' >/dev/null 2>&1
  fi
  rm -rf "$run"
  for t in "$tag" dev "$version"; do
    if docker image inspect "$repo:$t" >/dev/null 2>&1; then docker rmi "$repo:$t" >/dev/null; fi
  done
  echo "== cleanup: images left with repo $repo: $(docker images -q "$repo" | wc -l); docker disk:"
  docker system df
}
trap cleanup EXIT

echo "== podman: $(command -v podman || echo 'not installed on this runner')"
echo "== docker disk before"
docker system df
echo "== build $img ($version, kilnctl from this tree) $(date -u +%T)"
"$root/docker/server/build.sh" --from-source --bundle "$bundle" --registry "$repo" --no-latest --tag "$tag"
docker image inspect -f '{{.Id}} {{.Size}}' "$img"

echo "== /data $(date -u +%T)"
mkdir -p "$data"/{server/savegame,server/kiln/mods,mods,config,backups,prefix/drive_c/windows/system32,state/kiln/bin,state/control-live}
printf 'MZ control-live stand-in\n' >"$data/server/enshrouded_server.exe"
printf 'WINE REGISTRY Version 2\n' >"$data/prefix/system.reg"
cat >"$data/prefix/user.reg" <<'EOF'
WINE REGISTRY Version 2

[Software\\Valve\\Steam\\ActiveProcess] 1700000000
"SteamClientDll64"="Z:\\data\\server\\steamclient64.dll"

[Software\\Wine\\Drivers] 1700000000
"Graphics"="null"
EOF
install -m 755 "$here/kilnctl-stub.sh" "$data/state/kiln/bin/kilnctl"
install -m 644 "$here/stub_game.py" "$data/state/control-live/stub_game.py"
install -m 755 "$here/fake-steamcmd.sh" "$data/state/control-live/fake-steamcmd.sh"
python3 -I - "$data" "$run" <<'EOF'
import hashlib, json, sys, zipfile
data, run = sys.argv[1], sys.argv[2]
def pkg(path, mid):
    with zipfile.ZipFile(path, "w") as z:
        z.writestr("kiln.json", json.dumps({"id": mid, "name": mid, "version": "1.0.0", "side": "server"}))
        z.writestr("readme.txt", f"control-live test mod {mid}\n")
for n in ("alpha", "beta"):
    pkg(f"{data}/mods/{n}.kiln", f"cp-live-{n}")
for n in ("gamma", "delta"):
    pkg(f"{run}/{n}.kiln", f"cp-live-{n}")
pkg(f"{data}/server/kiln/mods/packmod.kiln", "cp-live-packmod")
pack = f"{data}/state/control-live/pack.kilnpack"
open(pack, "wb").write(b"control-live: a modpack the image applied already (its record below)\n")
sha = hashlib.sha256(open(pack, "rb").read()).hexdigest()
# the modpack sync's own record, as after `kilnctl pack server`: on_start sees it applied and changes nothing
json.dump({"format": 1, "appliedUrl": "/data/state/control-live/pack.kilnpack", "appliedKey": f"file:{sha}",
           "appliedOptions": {"optional": {}, "noSettings": False}, "sha256": sha, "units": ["kiln/mods/packmod.kiln"]},
          open(f"{data}/state/modpack-state.json", "w"))
EOF

echo "== container $CPL_NAME on 127.0.0.1:$CPL_HOST_PORT $(date -u +%T)"
bash "$run/container.sh" up "$run"
# the test calls `bash <containerSh> <up|ro-mods|down>`: this one passes the run's directory on
printf '#!/bin/sh\nexec bash %s "$1" %s\n' "$run/container.sh" "$run" >"$run/container-of-run.sh"
cat >"$run/live.json" <<EOF
{"mode": "docker", "host": "127.0.0.1", "port": $CPL_HOST_PORT, "container": "$CPL_NAME", "data": "$data",
 "queryPort": 15637, "controlPort": 15637, "containerSh": "$run/container-of-run.sh", "gamma": "$run/gamma.kiln",
 "delta": "$run/delta.kiln", "aliases": ["127.0.0.1", "localhost", "127.1"]}
EOF

echo "== docker_end_to_end $(date -u +%T)"
rc=0
pw_now() { docker logs "$CPL_NAME" 2>&1 | sed -n "s/.*Login 'owner', password: //p" | head -1 | tr -d '\r'; }
(cd "$root" && KILN_CONTROL_LIVE=$run/live.json cargo test -p kiln-manage --features control-client --test control_live -- --nocapture --test-threads 1 docker_end_to_end) || rc=$?
pw=$(pw_now)
echo "== container health at the end: $(docker inspect -f '{{if .State.Health}}{{.State.Health.Status}}{{end}}' "$CPL_NAME" 2>/dev/null)"
echo "== done rc=$rc $(date -u +%T)"
exit $rc

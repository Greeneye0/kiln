#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# tools/control-live/run.sh --bundle <kiln-runtime-*.zip> --out <dir> [--engine docker|podman]: the control port end
# to end in the Kiln Docker image (lane E of the control port), in the shape of the SSH lane's tools/docker-host-test:
# 1. builds the image from this tree with local artifacts only (docker/server/build.sh --from-source: kilnctl from
#    this tree; --bundle: a Kiln runtime zip on disk). Never a registry, never a push;
# 2. a /data with a stand-in game (stub_game.py behind a kilnctl in /data/state/kiln/bin that runs the image's real
#    kilnctl for everything but the game), two folder mods, a modpack's recorded unit and a seeded Wine prefix (so no
#    Wine runs), then one container with KILN_CONTROL=on and the port published on 127.0.0.1;
# 3. kiln-manage's control_live test (docker_end_to_end) drives it with lane D's client;
# 4. removes the container, the image's tags and the /data it made; the container log is kept with the password
#    taken out.
# --engine podman runs the same with rootless Podman (a `docker` on PATH that is podman, images in Docker format so
# the HEALTHCHECK stays, --userns=keep-id so /data stays the caller's), in a Podman store of its own under --out that
# is removed at the end.
# The PC's root disk holds Docker's images: it refuses to build while a release builds, or with Docker and less than
# 20 GiB free on / (Podman: 30 GiB under --out, which holds its store).
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
root=$(cd "$here/../.." && pwd)
bundle="" out="" engine=docker
usage() { echo "run.sh: --bundle ZIP --out DIR [--engine docker|podman]" >&2; exit 2; }
while (($#)); do
  case $1 in
    --bundle) bundle=$(realpath "$2"); shift 2 ;;
    --out) out=$2; shift 2 ;;
    --engine) engine=$2; shift 2 ;;
    *) usage ;;
  esac
done
[ -f "$bundle" ] && [ -n "$out" ] || usage
case $engine in docker | podman) ;; *) usage ;; esac
if [ -n "$(systemctl --user list-units --state=active 'kiln-release-*' --no-legend 2>/dev/null)" ]; then
  echo "run.sh: a Kiln release builds now; not building an image" >&2; exit 3
fi
mkdir -p "$out"
out=$(realpath "$out")
# Docker keeps its images on / (20 GB free, whole GiB); this run's Podman store and temporary files are under --out
gib_free() { df -B1 --output=avail "$1" | tail -1 | awk '{print int($1 / 1073741824)}'; }
if [ "$engine" = docker ]; then
  [ "$(gib_free /)" -ge 20 ] || { echo "run.sh: / has $(gib_free /) GiB free (20 needed for the image)" >&2; exit 3; }
else
  [ "$(gib_free "$out")" -ge 30 ] || { echo "run.sh: $out has $(gib_free "$out") GiB free (30 needed: the store and 15 to spare)" >&2; exit 3; }
fi
run=$out/run-$$
data=$run/data
tag=cp-live-$$
repo=kiln-cp-live
version=$(basename "$bundle" .zip)
version=${version#kiln-runtime-}
img=$repo:$tag
mkdir -p "$run"
# until the full cleanup below takes over (a check that refuses the run): what this run made so far
trap 'rm -rf "$run" ${store:+"$store" "$store-tmp"}' EXIT

if [ "$engine" = podman ]; then
  command -v podman >/dev/null || { echo "run.sh: podman is not installed on this runner" >&2; exit 3; }
  [ "$(podman info --format '{{.Host.Security.Rootless}}')" = true ] || { echo "run.sh: podman is not rootless here" >&2; exit 3; }
  store=$out/podman-store-$$
  runroot=${XDG_RUNTIME_DIR:-/tmp}/cp-live-podman-$$
  mkdir -p "$store" "$run/bin"
  printf '[storage]\ndriver = "overlay"\ngraphroot = "%s"\nrunroot = "%s"\n' "$store" "$runroot" >"$run/storage.conf"
  # the build's temporary files too (buildah uses TMPDIR, else /var/tmp on the root disk)
  mkdir -p "$store-tmp"
  export CONTAINERS_STORAGE_CONF=$run/storage.conf BUILDAH_FORMAT=docker TMPDIR=$store-tmp
  printf '#!/bin/sh\nexec podman "$@"\n' >"$run/bin/docker"
  chmod +x "$run/bin/docker"
  export PATH=$run/bin:$PATH
fi

cat >"$run/container.env" <<EOF
CPL_ENGINE=$engine
CPL_NAME=kiln-cp-live-$$
CPL_IMAGE=$img
CPL_DATA=$data
CPL_UID=$(id -u)
CPL_GID=$(id -g)
CPL_HOST_PORT=$(python3 -I -c 'import socket; s=socket.socket(); s.bind(("127.0.0.1", 0)); print(s.getsockname()[1])')
CPL_HOST_PORT2=$(python3 -I -c 'import socket; s=socket.socket(); s.bind(("127.0.0.1", 0)); print(s.getsockname()[1])')
EOF
# shellcheck source=/dev/null
. "$run/container.env"
cp "$here/container.sh" "$run/container.sh"

# the generated owner password, from the banner: taken out of every log this run keeps
pw_now() { docker logs "$CPL_NAME" 2>&1 | sed -n "s/.*Login 'owner', password: //p" | head -1 | tr -d '\r'; }
redact() { CPL_PW=$1 python3 -I -c 'import os, sys; p = os.environ["CPL_PW"]; d = sys.stdin.read(); sys.stdout.write(d.replace(p, "<password>") if p else d)'; }
cleanup() {
  set +e
  local pw=""
  if docker inspect "$CPL_NAME" >/dev/null 2>&1; then
    pw=$(pw_now)
    docker logs "$CPL_NAME" 2>&1 | redact "$pw" >"$out/$engine-$$.log"
  fi
  [ -f "$data/state/logs/manager.log" ] && redact "$pw" <"$data/state/logs/manager.log" >"$out/manager-$engine-$$.log"
  cp -r "$data/state/stub-game" "$out/stub-game-$engine-$$" 2>/dev/null
  bash "$run/container.sh" down "$run"
  # files the container made as its root go through a throwaway container of the same image
  if docker image inspect "$img" >/dev/null 2>&1; then
    docker run --rm --entrypoint /bin/sh -v "$run:/w" "$img" -c 'rm -rf /w/data' >/dev/null 2>&1
  fi
  for t in "$tag" dev "$version"; do
    if docker image inspect "$repo:$t" >/dev/null 2>&1; then docker rmi "$repo:$t" >/dev/null; fi
  done
  echo "== cleanup: images left with repo $repo: $(docker images -q "$repo" | wc -l); $engine disk:"
  docker system df
  if [ "$engine" = podman ]; then
    # the store is this run's own (CONTAINERS_STORAGE_CONF): nothing else is in it. Its files belong to the user
    # namespace's ids, so it goes from inside that namespace. No `podman system reset`: that reaches past this store.
    podman unshare rm -rf "$store" "$store-tmp" "$runroot" 2>/dev/null
    rm -rf "$store" "$store-tmp" "$runroot"
  fi
  rm -rf "$run"
  echo "== / free after: $(df -h --output=avail / | tail -1)"
}
trap cleanup EXIT

echo "== engine $engine: $("$engine" --version 2>&1 | head -1); podman on this runner: $(command -v podman || echo 'not installed')"
echo "== $engine disk before"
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
# kilnctl takes only a file named steamcmd.sh or steamcmd as SteamCMD
mkdir -p "$data/state/control-live/steamcmd"
install -m 755 "$here/fake-steamcmd.sh" "$data/state/control-live/steamcmd/steamcmd.sh"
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

echo "== container $CPL_NAME on 127.0.0.1:$CPL_HOST_PORT and :$CPL_HOST_PORT2 $(date -u +%T)"
bash "$run/container.sh" up "$run"
# the test calls `bash <containerSh> <up|ro-mods|down>`: this one passes the run's directory on
printf '#!/bin/sh\nexec bash %s "$1" %s\n' "$run/container.sh" "$run" >"$run/container-of-run.sh"
cat >"$run/live.json" <<EOF
{"mode": "docker", "engine": "$engine", "host": "127.0.0.1", "port": $CPL_HOST_PORT, "container": "$CPL_NAME",
 "data": "$data", "queryPort": 15637, "controlPort": 15637, "containerSh": "$run/container-of-run.sh", "uid": $CPL_UID,
 "gamma": "$run/gamma.kiln", "delta": "$run/delta.kiln", "aliases": ["127.0.0.1", "localhost", "127.0.0.1:$CPL_HOST_PORT2"]}
EOF

echo "== docker_end_to_end ($engine) $(date -u +%T)"
rc=0
(cd "$root" && KILN_CONTROL_LIVE=$run/live.json cargo test -p kiln-manage --features control-client --test control_live -- --nocapture --test-threads 1 docker_end_to_end) 2>&1 | tee "$run/test.log" || rc=$?
# a test that skipped itself, or a name that matched none, passes with no case run: only every case passing is a pass
if [ "$rc" = 0 ] && ! grep -q '^CASES failed 0:' "$run/test.log"; then
  echo "run.sh: docker_end_to_end ran no cases" >&2
  rc=1
fi
echo "== container health at the end: $(docker inspect -f '{{if .State.Health}}{{.State.Health.Status}}{{end}}' "$CPL_NAME" 2>/dev/null)"
echo "== done rc=$rc $(date -u +%T)"
exit $rc

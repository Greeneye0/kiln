#!/usr/bin/env bash
# Installs or updates the hosted Kiln MCP server (https://frostdev.io/kiln/mcp; docs/kiln/modding/mcp.md) on
# loothing-vps from a release folder that tools/release/release.sh built. Run by hand; it reaches the server.
#   tools/mcp-host/deploy.sh RELEASE_DIR [--host SSH_HOST] [--dry-run]
# RELEASE_DIR: ~/Kiln-release/kiln-<version> (built from a commit): its sdk/kiln (Linux) and sdk/kiln-mcp-data-<version>.zip.
# --host: the server as ssh knows it (default $KILN_MCP_HOST, else loothing-vps).
# --dry-run: the local checks, then every remote command printed instead of run.
#
# 1. Here: the folder was built from a commit, sdk/kiln is a Linux executable, and it loads the bundle offline and answers
#    kiln_versions with this release.
# 2. There (one deploy at a time, /var/lock/kiln-mcp-deploy.lock): builds the image kiln-mcp:<version> (Dockerfile:
#    ubuntu:22.04 plus that kiln), puts the bundle in /opt/frostdev-downloads/kiln/mcp/ and points current.zip at it when
#    there is none yet (later releases move it with tools/release/publish.sh), installs /opt/kiln-mcp/compose.yml and
#    .env (the image), starts it, and waits for /kiln/mcp/health and an MCP initialize on 127.0.0.1:8777. If it doesn't
#    come up (its start fails, or it never answers), the previous image comes back (.env.prev, compose.yml.prev) and
#    the script fails.
# nginx needs the locations of tools/mcp-host/nginx.conf and the zone of nginx.http.conf first (frostdev.io's
# ops/kiln-mcp.md is the runbook). Nothing here touches nginx, DNS or any other service.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
dir="" host=${KILN_MCP_HOST:-loothing-vps} dry=0
while (($#)); do
  case $1 in
    --host) host=$2; shift 2 ;;
    --dry-run) dry=1; shift ;;
    -h|--help) sed -n '2,17p' "$0"; exit 0 ;;
    -*) echo "unknown option $1" >&2; exit 2 ;;
    *) dir=$(realpath "$1"); shift ;;
  esac
done
[[ -d $dir ]] || { echo "usage: $0 RELEASE_DIR [--host SSH_HOST] [--dry-run]" >&2; exit 2; }
grep -Eq 'from commit [0-9a-f]{7,40}' "$dir/README.txt" 2>/dev/null ||
  { echo "$dir was not built from a commit (a test build of a working tree?): never deployed" >&2; exit 1; }
version=$(python3 -c 'import json,sys; print(json.load(open(sys.argv[1]))["version"].split("+")[0])' "$dir/updates/github/latest.json")
[[ $version =~ ^[0-9A-Za-z][0-9A-Za-z.-]{0,100}$ ]] || { echo "release version '$version' is not a valid image tag" >&2; exit 1; }
kiln=$dir/sdk/kiln zip=$dir/sdk/kiln-mcp-data-$version.zip
[[ -f $kiln && -f $zip ]] || { echo "$dir has no sdk/kiln or sdk/kiln-mcp-data-$version.zip (a launcher-only quick fix? use the release with the SDK)" >&2; exit 1; }
[[ $(head -c 4 "$kiln" | od -An -c | tr -d ' ') == 177ELF ]] || { echo "$kiln is not a Linux executable" >&2; exit 1; }

echo "== checking kiln $version and its MCP data here"
answer=$(env -u KILN_REPO -u KILN_MCP_DATA "$kiln" mcp --offline --data "$zip" call kiln_versions) ||
  { echo "sdk/kiln could not answer from sdk/kiln-mcp-data-$version.zip:" >&2; echo "$answer" >&2; exit 1; }
grep -q "This data: Kiln $version" <<<"$answer" || { echo "the bundle is not $version's:" >&2; echo "$answer" | head -3 >&2; exit 1; }
echo "ok: $(head -1 <<<"$answer")"

r() { if ((dry)); then printf 'would run:'; printf ' %q' "$@"; echo; else "$@"; fi; }

stage=$(mktemp -d -p "$(dirname "$dir")" .kiln-mcp-stage.XXXXXXXX)
remote_stage=""
cleanup() {
  local rc=$?
  trap - EXIT
  rm -rf -- "${stage:?}"
  if [[ $remote_stage =~ ^/opt/kiln-mcp\.[A-Za-z0-9]+$ ]] && ((!dry)); then ssh "$host" rm -rf -- "$remote_stage" || true; fi
  exit "$rc"
}
trap cleanup EXIT
install -m 644 "$here/Dockerfile" "$here/compose.yml" "$stage/"
install -m 755 "$kiln" "$stage/kiln"
install -m 644 "$zip" "$stage/"
printf '%s\n' "$version" >"$stage/VERSION"

echo "== $host"
if ((dry)); then
  remote_stage=/opt/kiln-mcp.DRYRUN
  echo "would check: docker and docker compose on $host; would make a staging folder /opt/kiln-mcp.XXXXXXXX"
else
  remote_stage=$(ssh "$host" 'command -v docker >/dev/null && docker compose version >/dev/null && mktemp -d /opt/kiln-mcp.XXXXXXXX') ||
    { echo "$host needs Docker with the compose plugin (docker compose version) and a writable /opt" >&2; exit 1; }
  [[ $remote_stage =~ ^/opt/kiln-mcp\.[A-Za-z0-9]+$ ]] || { echo "unexpected staging folder '$remote_stage'" >&2; exit 1; }
fi
r rsync -a "$stage/" "$host:$remote_stage/"

# shellcheck disable=SC2016 # expanded on the server
remote_script='
set -euo pipefail
stage=$1 version=$2
exec 9>/var/lock/kiln-mcp-deploy.lock
flock -n 9 || { echo "another kiln-mcp deploy is running" >&2; exit 1; }
cd "$stage"
[[ $(cat VERSION) == "$version" ]]
docker build -q -f Dockerfile --iidfile "$stage/image-id" -t "kiln-mcp:$version" . >/dev/null
image=$(cat "$stage/image-id")
[[ $image =~ ^sha256:[0-9a-f]{64}$ ]] || { echo "no image id" >&2; exit 1; }
data=/opt/frostdev-downloads/kiln/mcp
install -d -m 755 "$data"
z=kiln-mcp-data-$version.zip
[[ -f $data/$z ]] || { install -m 644 "$stage/$z" "$data/.$z.new" && mv -f "$data/.$z.new" "$data/$z"; }
if [[ ! -e $data/current.zip ]]; then ln -sfn "$z" "$data/.current.new" && mv -T "$data/.current.new" "$data/current.zip"; fi
# the image reads the bundle as uid 1000
[[ -r $data/current.zip ]] || { echo "$data/current.zip is not readable" >&2; exit 1; }
app=/opt/kiln-mcp
install -d -m 755 "$app"
[[ -f $app/.env ]] && cp -a "$app/.env" "$app/.env.prev"
[[ -f $app/compose.yml ]] && cp -a "$app/compose.yml" "$app/compose.yml.prev"
install -m 644 compose.yml "$app/compose.yml.next" && mv -f "$app/compose.yml.next" "$app/compose.yml"
printf "KILN_MCP_IMAGE=kiln-mcp:%s\n" "$version" >"$app/.env.next" && mv -f "$app/.env.next" "$app/.env"
up() { docker compose --project-directory "$app" -f "$app/compose.yml" up -d --force-recreate --remove-orphans; }
ok() {
  local i
  for ((i = 0; i < 60; i++)); do
    if curl -fsS --max-time 3 http://127.0.0.1:8777/kiln/mcp/health | grep -q "\"ok\":true" &&
       curl -fsS --max-time 10 -H "Content-Type: application/json" -H "Accept: application/json, text/event-stream" -H "Host: frostdev.io" \
         -d "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-06-18\",\"capabilities\":{},\"clientInfo\":{\"name\":\"deploy\",\"version\":\"1\"}}}" \
         http://127.0.0.1:8777/kiln/mcp | grep -q "\"serverInfo\""; then
      return 0
    fi
    sleep 1
  done
  return 1
}
# a failed up (set -e would end the script here) rolls back as a start that never answers does
if ! up || ! ok; then
  echo "kiln-mcp:$version did not come up; its log:" >&2
  docker logs --tail 40 kiln-mcp >&2 || true
  if [[ -f $app/.env.prev ]]; then
    mv -f "$app/.env.prev" "$app/.env"
    [[ -f $app/compose.yml.prev ]] && mv -f "$app/compose.yml.prev" "$app/compose.yml"
    up && ok && echo "the previous image is back: $(cat "$app/.env")" >&2
  else
    docker compose --project-directory "$app" -f "$app/compose.yml" down || true
  fi
  exit 1
fi
echo "kiln mcp $version is live on 127.0.0.1:8777 (image $image); health: $(curl -fsS http://127.0.0.1:8777/kiln/mcp/health)"
'
r ssh "$host" bash -s -- "$remote_stage" "$version" <<<"$remote_script"
((dry)) && { echo "(dry run: nothing was sent)"; exit 0; }
echo "Through nginx (once its locations are live): curl -fsS https://frostdev.io/kiln/mcp/health"

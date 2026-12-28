#!/usr/bin/env bash
# The server image as one archive, from the release's own kilnctl and runtime zip, as docker/server/build.sh makes it; then started once.
# No secret is needed: publish-image pushes it from elsewhere.
#
# Ubuntu, its packages and SteamCMD are those of the day: that is how a release gets their security fixes. ingredients.txt says which ones
# went in, and from the same ones the archive is the same bytes on every machine. PIPE_AGAIN names such a list of an earlier build
# (pipe run --cold --same-bytes gives the release's): then it is made of exactly those, or not at all.
set -euo pipefail
. pipeline/run/runtime-version.sh
. pipeline/run/release-time.sh
# moby/buildkit:buildx-stable-1 of 2026-12-27. It compresses the layers and writes the archive, so another one may make other bytes: a commit
# changes it, not the day. Its own buildctl gives the order, so that no machine's buildx has a say.
builder=moby/buildkit@sha256:806a47f64ca083ba5729962932a9a5221cce2caf09948e20e671161835091f0c
umask 022
cp -a docker "$TMPDIR/docker"
cd "$TMPDIR"
chmod -R u=rwX,go=rX docker/server   # build.sh stages into its own folder
# build.sh's own command line, with an archive as the output in place of image tags
line=$(bash docker/server/build.sh --dry-run --release-dir "$PIPE_IN/release"); echo "$line"
eval "cmd=(${line#+ })"
[[ ${cmd[0]} == docker && ${cmd[1]} == build ]]
opts=(--opt "build-arg:SOURCE_DATE_EPOCH=$SOURCE_DATE_EPOCH")
for ((i = 2; i < ${#cmd[@]} - 1; i += 2)); do   # the last word is the folder
  case ${cmd[i]} in
    -t) ;;
    --build-arg) opts+=(--opt "build-arg:${cmd[i + 1]}") ;;
    *) echo "server-image: build.sh gives docker build ${cmd[i]}, which buildctl must be told in its own words"; exit 1 ;;
  esac
done
# A missing base or a failed download can stop the build before there is even a list to compare.
unavailable() {
  if [[ -n ${PIPE_AGAIN:-} ]]; then
    echo '{"verdict":"INFRA","message":"could not reproduce the recorded image inputs. See the build log for the failed step or changed ingredients"}' >"$PIPE_REPORT"
  fi
  exit 1
}
from=$(sed -nE 's/^FROM ([^ ]+).*/\1/p' docker/server/Dockerfile | sort -u)   # every stage begins with the same one
if [[ -n ${PIPE_AGAIN:-} ]]; then
  base=$(sed -n 's/^base //p' "$PIPE_AGAIN") || unavailable
  [[ $base =~ ^"$from"@sha256:[0-9a-f]{64}$ ]] || unavailable
  opts+=(--opt "context:$from=docker-image://$base")
fi
art=docker/server/.artifacts
# As in the release's read-only input folder. fetch-artifacts.sh keeps the zip's mode in the image.
install -m 0555 "$PIPE_IN/release/runtime/kilnctl" "$art/"
install -m 0444 "$PIPE_IN/release/runtime/kiln-runtime-$version.zip" "$art/"
(cd "$art" && sha256sum kilnctl "kiln-runtime-$version.zip" | tee SHA256SUMS >"$PIPE_OUT/inputs.sha256")
# BuildKit turns times back to SOURCE_DATE_EPOCH, but none forward
find docker/server -exec touch -h -d "@$SOURCE_DATE_EPOCH" {} +
b=kiln-image-$$ tag=kiln-image-check:$$ mark=${PIPE_MARK:-}
trap 'docker rm -fv "$b" >/dev/null 2>&1 || true; docker image rm "$tag" >/dev/null 2>&1 || true' EXIT
# One build in the job's slice (tools/pipe/shims/docker). If the step's scope is killed, its EXIT trap never runs:
# execute.py removes the work folder, and the builder sees its Dockerfile go. Keep the binary archive out of Docker's logs.
docker run --rm --privileged --name "$b" --label "kiln.run=${mark%-*}" --log-driver none -v "$PWD/docker/server:/src:ro" \
  -e BUILDKITD_FLAGS=--oci-worker-snapshotter=overlayfs --entrypoint sh "$builder" -c '
    buildctl-daemonless.sh "$@" &
    pid=$!
    (while [ -f /src/Dockerfile ]; do sleep 1; done; kill -KILL "$pid") &
    wait "$pid"
  ' sh build --progress plain --frontend dockerfile.v0 --local context=/src --local dockerfile=/src "${opts[@]}" \
  --output type=oci,compression=gzip,rewrite-timestamp=true 2>&1 >"$PIPE_OUT/image.tar" | tee "$TMPDIR/build.log" || unavailable
# This very archive is started. A Docker that keeps its images the old way needs a manifest.json in front of it.
image=$(python3 -I - "$PIPE_OUT/image.tar" <<'P' | docker load | sed -nE 's/^Loaded image( ID)?: //p'
import json, shutil, sys, tarfile
with tarfile.open(sys.argv[1]) as t:
    read = lambda digest: json.load(t.extractfile("blobs/" + digest.replace(":", "/")))
    m = read(json.load(t.extractfile("index.json"))["manifests"][0]["digest"])
at = lambda x: "blobs/" + x["digest"].replace(":", "/")
body = json.dumps([{"Config": at(m["config"]), "RepoTags": None, "Layers": [at(x) for x in m["layers"]]}]).encode()
head = tarfile.TarInfo("manifest.json")
head.size = len(body)
sys.stdout.buffer.write(head.tobuf() + body + bytes(-len(body) % 512))
with open(sys.argv[1], "rb") as f:
    shutil.copyfileobj(f, sys.stdout.buffer, 1 << 20)
P
)
docker tag "$image" "$tag"   # by this name it goes again: the same bytes may be here under another one

# what went in. The image has no trace of the two archives: the build says their hashes
sha() { sed -nE "s|^#[0-9]+ [0-9.]+ ([0-9a-f]{64})  /tmp/$1\$|\1|p" "$TMPDIR/build.log"; }
base=$(grep -oE "$from@sha256:[0-9a-f]{64}" "$TMPDIR/build.log" | sort -u) || true
{
  echo "builder $builder"
  echo "base $base"
  echo "steamcmd $(sha steamcmd.tar.gz)"
  echo "ge-proton $(sha ge-proton.tar.gz)"
  docker run --rm --entrypoint dpkg-query "$tag" -W -f 'package ${Package}:${Architecture} ${Version}\n' | LC_ALL=C sort
} >"$PIPE_OUT/ingredients.txt"
for x in 'base [^ ]+@sha256:[0-9a-f]{64}' 'steamcmd [0-9a-f]{64}' 'ge-proton [0-9a-f]{64}' 'package dpkg:amd64 .+'; do
  [[ $(grep -cxE "$x" "$PIPE_OUT/ingredients.txt") == 1 ]] || { echo "server-image: the build's output does not say what went in: no line \"$x\""; exit 1; }
done
if [[ -n ${PIPE_AGAIN:-} ]]; then diff -U0 "$PIPE_AGAIN" "$PIPE_OUT/ingredients.txt" || unavailable; fi

docker run --rm --entrypoint /bin/bash "$tag" -ec 'cat /opt/kiln/version; kilnctl --version; sha256sum /opt/kiln/bin/kilnctl /opt/kiln/bundle/*.zip' |
  tee "$PIPE_OUT/image-check.txt"
(cd "$PIPE_OUT" && sha256sum image.tar >image.tar.sha256)

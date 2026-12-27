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
rel=$TMPDIR/rel; mkdir -p "$rel/runtime"
cp "$PIPE_IN/release/runtime/kilnctl" "$PIPE_IN/release/runtime/kiln-runtime-$version.zip" "$rel/runtime/"
cp -a docker "$TMPDIR/docker"; chmod -R u+w "$TMPDIR/docker"   # it stages into its own folder
cd "$TMPDIR"
# build.sh's own command line, with an archive as the output in place of image tags
line=$(bash docker/server/build.sh --dry-run --release-dir "$rel"); echo "$line"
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
from=$(sed -n 's/^FROM //p' docker/server/Dockerfile)
if [[ -n ${PIPE_AGAIN:-} ]]; then
  opts+=(--opt "context:$from=docker-image://$(sed -n 's/^base //p' "$PIPE_AGAIN")")
fi
art=docker/server/.artifacts; mkdir -p "$art"
cp "$rel"/runtime/* "$art/"
(cd "$art" && sha256sum kilnctl "kiln-runtime-$version.zip" | tee SHA256SUMS >"$PIPE_OUT/inputs.sha256")
# the modes and times of a checkout are the machine's. BuildKit turns times back to SOURCE_DATE_EPOCH, but none forward
chmod -R u=rwX,go=rX docker/server
find docker/server -exec touch -h -d "@$SOURCE_DATE_EPOCH" {} +
b=kiln-image-$$ tag=kiln-image-check:$$
trap 'docker rm -fv "$b" >/dev/null 2>&1 || true; docker image rm "$tag" >/dev/null 2>&1 || true' EXIT
# started here: a builder that buildx starts lies outside the job's slice (tools/pipe/shims/docker). The snapshotter is named because it falls back to
# another one without a word, and how the files of a layer are found out hangs on it
docker run -d --rm --privileged --name "$b" -v "$PWD/docker/server:/src:ro" "$builder" --oci-worker-snapshotter=overlayfs >/dev/null
for ((i = 0; ; i++)); do   # until it answers
  ! docker exec "$b" buildctl debug workers >/dev/null 2>&1 || break
  ((i < 120)) || { docker logs "$b"; echo "server-image: the builder does not answer"; exit 1; }
  sleep 0.5
done
docker exec "$b" buildctl build --progress plain --frontend dockerfile.v0 --local context=/src --local dockerfile=/src "${opts[@]}" \
  --output type=oci,compression=gzip,rewrite-timestamp=true 2>&1 >"$PIPE_OUT/image.tar" | tee "$TMPDIR/build.log"
docker rm -fv "$b" >/dev/null
# This very archive is started. A Docker that keeps its images the old way needs a manifest.json in front of it.
image=$(python3 -I - "$PIPE_OUT/image.tar" <<'P' | docker load | sed -nE 's/^Loaded image( ID)?: //p'
import io, json, shutil, sys, tarfile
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
docker run --rm --entrypoint /bin/bash "$tag" -c 'cat /opt/kiln/version; kilnctl --version; sha256sum /opt/kiln/bin/kilnctl /opt/kiln/bundle/*.zip' |
  tee "$PIPE_OUT/image-check.txt"
(cd "$PIPE_OUT" && sha256sum image.tar >image.tar.sha256)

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
if [[ -n ${PIPE_AGAIN:-} ]] && ! diff -U0 "$PIPE_AGAIN" "$PIPE_OUT/ingredients.txt"; then
  echo '{"verdict": "INFRA", "message": "Ubuntu or Valve give out something else now than went into that image, so it cannot be made again: the log says what"}' >"$PIPE_REPORT"
  exit 1
fi

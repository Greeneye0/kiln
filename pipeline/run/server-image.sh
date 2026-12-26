#!/usr/bin/env bash
# The server image as one archive, from the release's own kilnctl and runtime zip, as docker/server/build.sh makes it; then started once.
# No secret is needed: publish-image pushes it from elsewhere.
set -euo pipefail
. pipeline/run/runtime-version.sh
rel=$TMPDIR/rel; mkdir -p "$rel/runtime"
cp "$PIPE_IN/release/runtime/kilnctl" "$PIPE_IN/release/runtime/kiln-runtime-$version.zip" "$rel/runtime/"
cp -a docker "$TMPDIR/docker"; chmod -R u+w "$TMPDIR/docker"   # it stages into its own folder
cd "$TMPDIR"
# build.sh's own command line, with an archive as the output in place of image tags
line=$(bash docker/server/build.sh --dry-run --release-dir "$rel"); echo "$line"
eval "cmd=(${line#+ })"
[[ ${cmd[0]} == docker && ${cmd[1]} == build ]]
args=()
for ((i = 2; i < ${#cmd[@]}; i++)); do
  if [[ ${cmd[i]} == -t ]]; then i=$((i + 1)); else args+=("${cmd[i]}"); fi
done
art=docker/server/.artifacts; mkdir -p "$art"
cp "$rel"/runtime/* "$art/"
(cd "$art" && sha256sum kilnctl "kiln-runtime-$version.zip" | tee SHA256SUMS >"$PIPE_OUT/inputs.sha256")
b=kiln-image-$$ tag=kiln-image-check:$$
trap 'docker buildx rm "$b" >/dev/null 2>&1 || true; docker rm -fv "$b" >/dev/null 2>&1 || true; docker image rm "$tag" >/dev/null 2>&1 || true' EXIT
# buildx's own builder, started here: one that buildx starts lies outside the job's slice (tools/pipe/shims/docker)
docker run -d --rm --privileged --name "$b" moby/buildkit:buildx-stable-1 >/dev/null
docker buildx create --name "$b" --driver remote "docker-container://$b" >/dev/null
docker buildx inspect --bootstrap "$b" >/dev/null   # until it answers
docker buildx build --builder "$b" --progress plain --output "type=oci,dest=$PIPE_OUT/image.tar,compression=gzip" "${args[@]}"
docker buildx build --builder "$b" --progress quiet --load -t "$tag" "${args[@]}" >/dev/null
docker run --rm --entrypoint /bin/bash "$tag" -c 'cat /opt/kiln/version; kilnctl --version; sha256sum /opt/kiln/bin/kilnctl /opt/kiln/bundle/*.zip' |
  tee "$PIPE_OUT/image-check.txt"
(cd "$PIPE_OUT" && sha256sum image.tar >image.tar.sha256)

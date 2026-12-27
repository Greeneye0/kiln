#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# The images of start-test.sh --kept (start-image.Dockerfile: a bare Ubuntu 22.04, and one with a minimal desktop). Prints their two tags,
# bare first, and builds what is missing (a few minutes, once; it needs the network).
#   tools/release/linux-build/start-image.sh [--update]
# Two that miss the same image at once: the second waits for the first.
# --update: only the image of the release gate's self-update, and its tag.
# The tags are kiln-start-test:<first 12 hex of the Dockerfile's sha256>-{bare,desktop,update}, so an edit there makes new images.
set -euo pipefail
here=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
parts=(bare desktop)
for a in "$@"; do
  case $a in
    --update) parts=(update) ;;
    -h|--help) sed -n '3,/^set -euo/p' "$0" | sed '$d; s/^# \{0,1\}//'; exit 0 ;;
    *) echo "usage: $0 [--update]" >&2; exit 2 ;;
  esac
done
command -v docker >/dev/null || { echo "start-image.sh: docker is not installed" >&2; exit 1; }
docker info >/dev/null 2>&1 || { echo "start-image.sh: cannot reach the Docker daemon (is it running, are you in the docker group?)" >&2; exit 1; }
missing() { local part; for part in "${parts[@]}"; do docker image inspect "$tag-$part" >/dev/null 2>&1 || return 0; done; return 1; }
tag=kiln-start-test:$(sha256sum "$here/start-image.Dockerfile" | cut -c1-12)
if missing; then
  exec 9>"/tmp/kiln-start-image-$(id -u).lock"
  flock 9
fi
for part in "${parts[@]}"; do
  docker image inspect "$tag-$part" >/dev/null 2>&1 && continue
  echo "start-image.sh: building $tag-$part (first time: a few minutes)" >&2
  # no build context: the Dockerfile copies nothing in
  docker build --platform linux/amd64 --target "$part" --tag "$tag-$part" - <"$here/start-image.Dockerfile" >&2 9>&-
done
printf '%s\n' "${parts[@]/#/$tag-}"

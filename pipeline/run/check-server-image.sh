#!/usr/bin/env bash
# The server image (server-image makes it) arrived whole, and was made from this very release's kilnctl and runtime.
set -euo pipefail
. pipeline/run/release-version.sh
cd "$PIPE_IN/image"
sha256sum -c image.tar.sha256
for f in runtime/kilnctl "runtime/kiln-runtime-$version.zip"; do
  h=$(sha256sum <"$PIPE_IN/release/$f" | cut -d' ' -f1)
  grep -q "^$h  ${f##*/}$" inputs.sha256 || { echo "the image was not made from this release's $f"; exit 1; }
  grep -q "^$h " image-check.txt || { echo "the image, started once, does not hold this release's $f"; exit 1; }
done
grep -qx "$version" image-check.txt || { echo "the image, started once, does not say $version"; exit 1; }

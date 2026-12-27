#!/usr/bin/env bash
# The tripwire tests of a build with Nexus Mods off (tools/test-nexus-disabled.sh), compiled that way in the release's Linux container. In a
# build with Nexus on they return at once, so a plain cargo test proves nothing; a release with Nexus on has no such build to test.
# usage: check-nexus-off.sh manage | launcher
# KILN_GLIBC_DIR: the release's folder with cargo's downloads and compiled crates (else a cache of its own); KILN_LINUX_IMAGE: its image.
set -euo pipefail
if [[ ${KILN_NEXUS_ENABLED:-1} != 0 ]]; then
  echo "Nexus is on in this release: the disabled-build tests do not apply"
  exit 0
fi
here=$PWD src=$TMPDIR/src
cp -r . "$src"   # build scripts write beside their sources
chmod -R u+w "$src"
mkdir -p "$src/launcher/dist"
[[ -e $src/launcher/dist/index.html ]] || echo '<!doctype html>' >"$src/launcher/dist/index.html"   # the web page is not what is tested
[[ -n ${KILN_GLIBC_DIR:-} ]] || KILN_GLIBC_DIR=$(realpath "$PIPE_CACHE/linux-build")
export KILN_GLIBC_DIR CARGO_TARGET_DIR=$KILN_GLIBC_DIR/cargo
# the tests are small and nobody debugs them here: without debug information they compile in half the time
export CARGO_PROFILE_DEV_DEBUG=0 CARGO_INCREMENTAL=0 RUSTC_WORKSPACE_WRAPPER=$src/pipeline/run/rustc-threads.sh
cd "$src"
"$here/tools/release/linux-build/run.sh" --tied --mount "$src" --env KILN_NEXUS_ENABLED --env CARGO_TARGET_DIR --env CARGO_BUILD_JOBS \
  --env CARGO_PROFILE_DEV_DEBUG --env CARGO_INCREMENTAL --env RUSTC_WORKSPACE_WRAPPER -- "$src/tools/test-nexus-disabled.sh" "$1"

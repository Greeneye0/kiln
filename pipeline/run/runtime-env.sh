# shellcheck shell=bash
# SPDX-License-Identifier: MIT
# What the steps of the runtime share (native.sh, managed.sh, sfi.sh, third-party.sh, runtime-stage.sh): sourced, not run.
# The settings are tools/release/release.sh's ("2. environment" and its call of tools/package/stage.sh): the sources in
# $work/src, the build in $work/out, and the names /kiln, /build/work and /build for them in what is built. Labs and the
# release get the same files.
#   KILN_RELEASE_VERSION   the version of a release (0.2.0-dev.33.33), as release.sh writes it into its export's VERSION. Without
#                          it a build calls itself what tools/release/version.sh build says ("….local").
# In a step with `stamp` the build stamp is the commit's: PIPE_COMMIT and PIPE_DATE.
set -euo pipefail
work=${TMPDIR:?}/work src=$work/src
export KILN_OUT=$work/out CARGO_TARGET_DIR=$work/cargo
mkdir -p "$src" "$KILN_OUT"
cp -a "$PIPE_SRC/." "$src/"   # its scripts write beside their sources (VERSION, .cache), and $PIPE_SRC is read only
chmod -R u+w "$src"
if [[ -n ${KILN_RELEASE_VERSION:-} ]]; then printf '%s\n' "$KILN_RELEASE_VERSION" >"$src/VERSION"; fi
if [[ -n ${PIPE_COMMIT:-} ]]; then export KILN_GIT=${PIPE_COMMIT:0:7} SOURCE_DATE_EPOCH=$PIPE_DATE; fi

us=$'\x1f'
export CARGO_ENCODED_RUSTFLAGS="--remap-path-prefix=$work=/build/work$us--remap-path-prefix=$HOME=/build$us--remap-path-prefix=$src=/kiln"
export KILN_RELEASE_BUILD=1 ContinuousIntegrationBuild=true
prefixes="/clang:-ffile-prefix-map=\"$work=/build/work\" /clang:-ffile-prefix-map=\"$HOME=/build\" /clang:-ffile-prefix-map=\"$src=/kiln\""

windows_flags() { # for clang-cl and lld-link, also where a crate compiles C
  export CFLAGS=$prefixes CXXFLAGS=$prefixes LDFLAGS="/pdbaltpath:%_PDB%"
}

# cargo takes its crates from the tars that the fetch steps brought. They lie where cargo itself would unpack them, since
# that path is in the texts of their panics.
crates() { # crates.tar...
  python3 "$src/pipeline/run/unpack.py" crates "$HOME/.cargo/registry/src/index.crates.io-1949cf8c6b5b557f" "$@"
}

# rustc gives the linker a folder with a random name, which would get into every DLL: pipeline/run/rust-link.py. In the place of
# lld-link itself, so that no flag of rustc changes.
steady_links() {
  mkdir -p "$work/bin"
  printf '#!/bin/sh\nPATH=%s exec python3 %s "$@" /Brepro\n' "$PATH" "$src/pipeline/run/rust-link.py" >"$work/bin/lld-link"
  chmod +x "$work/bin/lld-link"
  export PATH=$work/bin:$PATH
}

keep() { # path below $KILN_OUT...: into the step's outputs, at the same path
  local p
  for p in "$@"; do
    mkdir -p "$PIPE_OUT/$(dirname "$p")"
    cp -a "$KILN_OUT/$p" "$PIPE_OUT/$p"
  done
}

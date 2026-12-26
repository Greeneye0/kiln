#!/usr/bin/env bash
# The runtime zip's manifest lists every plugin that the source tree has, in its component, installed by default on both sides.
set -euo pipefail
source pipeline/run/runtime-version.sh
src=$TMPDIR/src
mkdir "$src"
# what plugins.py reads the expected list from
cp --parents --no-preserve=mode native/plugins/*/CMakeLists.txt gpl/*/Cargo.toml tools/prepass/native/CMakeLists.txt crates/sfi/kiln-sfi/Cargo.toml \
  gpl/kiln-eml/kiln-eml/src/kiln_eml_inspect.rs "$src"
# ShroudForge is a submodule, which a step does not see: this file says that its runtime is expected
mkdir -p "$src/third_party/shroudforge/kiln"
: >"$src/third_party/shroudforge/kiln/build.sh"
python3 -I tools/release/lib/plugins.py check --src "$src" "$PIPE_IN/release/runtime/kiln-runtime-$version.zip"

#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# A separate tool, reusable across releases. Only the signed zip and the release name enter the pack.
set -euo pipefail
case $1 in
  tool)
    source pipeline/run/runtime-env.sh
    export KILN_RUST=linux CARGO_TERM_COLOR=never
    cd "$src"
    tar -xf "$PIPE_DEP/rust-sources/sources.tar"
    crates "$PIPE_DEP/fetch-rust-crates/crates.tar"
    python3 pipeline/run/rust-stubs.py only crates/kiln-cli/src/main.rs runner/kilnctl/src/main.rs launcher/src-tauri/src/main.rs launcher/src-tauri/build.rs
    cargo build --release --locked --offline -p kiln-runtime-fetch --features runtime-pack-mt --example runtime-pack
    install -m 755 "$CARGO_TARGET_DIR/release/examples/runtime-pack" "$PIPE_OUT/runtime-pack"
    ;;
  make)
    out=$PIPE_OUT/release/runtime
    "$PIPE_DEP/runtime-pack-tool/runtime-pack" make "$PIPE_DEP/runtime-zip/release/runtime/kiln-runtime-$KILN_RELEASE_VERSION.zip" \
      --release "$KILN_RELEASE_NAME" --out "$out"
    mv "$out/kiln-runtime-pin.json" "$PIPE_OUT/"
    ;;
  *) exit 2 ;;
esac

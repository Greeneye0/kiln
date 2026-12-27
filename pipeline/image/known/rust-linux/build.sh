#!/bin/bash
# SPDX-License-Identifier: MIT
# Known step: a Linux program, by the Rust of the part "linux" and Ubuntu 22.04's linker
set -euo pipefail
cd "$(dirname "$0")"
export KILN_RUST=linux CARGO_TARGET_DIR=$TMPDIR/t
cargo build --release --locked --offline --target x86_64-unknown-linux-gnu
"$TMPDIR/t/x86_64-unknown-linux-gnu/release/known-linux"
cp "$TMPDIR/t/x86_64-unknown-linux-gnu/release/known-linux" "$PIPE_OUT/"

#!/bin/bash
# SPDX-License-Identifier: MIT
# Known step: a Windows DLL, by the Rust of the part "windows" and cargo-xwin, with the CRT inside, and its PDB
set -euo pipefail
link=$PWD/pipeline/run/rust-link.py
cd "$(dirname "$0")"
export KILN_RUST=windows CARGO_TARGET_DIR=$TMPDIR/t RUSTFLAGS="-C target-feature=+crt-static -C link-arg=/Brepro -C linker=$link"
cargo xwin build --release --locked --offline --target x86_64-pc-windows-msvc
cp "$TMPDIR/t/x86_64-pc-windows-msvc/release/"known_windows.{dll,pdb} "$PIPE_OUT/"

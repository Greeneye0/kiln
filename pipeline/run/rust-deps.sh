#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Every crate of others that Kiln's Rust programs use, compiled for one system: cargo's folder without anything of ours.
# It sees Kiln's manifests and the lock file, not one source of ours, so no change of ours can be in it.
#   rust-deps.sh linux|windows
. pipeline/run/rust-env.sh
crates "$PIPE_DEP/fetch-rust-crates/crates.tar"
python3 pipeline/run/rust-stubs.py write
compile "${programs[@]}" --lib
compile "${direct[@]}"
compile "${nexus[@]}"
mapfile -t names < <(python3 pipeline/run/rust-stubs.py names)
"${cargo_clean[@]}" --release --offline "${names[@]/#/-p=}"
rm -f "$made"/*.{d,rlib,exe,pdb} "$made/kiln-launcher"
python3 pipeline/run/rust-stubs.py left "$CARGO_TARGET_DIR"
give
compiled

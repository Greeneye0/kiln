#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Kiln's Rust libraries for the CLI and both launcher feature sets. The release flag is a library input (usage_counts.rs).
#   rust.sh linux|windows
. pipeline/run/rust-env.sh
crates "$PIPE_DEP/fetch-rust-crates/crates.tar"
# what only the programs are made of comes with rust-stamped, so it is not here
python3 pipeline/run/rust-stubs.py only crates/kiln-cli/src/main.rs runner/kilnctl/src/main.rs launcher/src-tauri/src/main.rs launcher/src-tauri/build.rs
helper=$(brought '*/cook-helpers')
take "$PIPE_DEP/rust-deps-$system/target.tar.zst"
# kiln-manage carries the helper inside. It goes on with the libraries, so that the programs cannot be given another one: a
# release's libraries are made with the signed one, by a step of their own
mkdir "$KILN_COOK_HELPERS"
cp "$helper/kiln-soundcook$x" "$KILN_COOK_HELPERS/"
compile "${programs[@]}" --lib
compile "${direct[@]}"
compile "${nexus[@]}"
"${cargo_clean[@]}" --release --offline -p kiln-launcher   # made of empty files: rust-stamped makes the real ones
rm -f "$made"/*.{d,rlib,exe,pdb} "$made/kiln-launcher"
python3 pipeline/run/rust-stubs.py left "$CARGO_TARGET_DIR" kiln-launcher
give
mapfile -t names < <(python3 pipeline/run/rust-stubs.py names)
# Both programs must use the very same build of the launcher library.
compiled "${names[@]/%/=+}" kiln-launcher-lib=1

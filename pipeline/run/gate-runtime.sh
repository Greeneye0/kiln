#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# A test program linked to the direct launcher's real library. Only this entry point has a local transport.
# It never goes to a package or signer. It takes the independently recovered pin of a finished folder.
. pipeline/run/rust-env.sh linux
crates "$PIPE_DEP/fetch-rust-crates/crates.tar"
python3 pipeline/run/rust-stubs.py only crates/kiln-cli/src/main.rs runner/kilnctl/src/main.rs launcher/src-tauri/src/main.rs launcher/src-tauri/build.rs
take "$PIPE_DEP/rust-deps-linux/target.tar.zst" "$PIPE_DEP/rust-linux/target.tar.zst"
cp pipeline/run/gate-runtime.rs launcher/src-tauri/src/main.rs
compile "${direct[@]}"
install -m 755 "$made/kiln-launcher" "$PIPE_OUT/gate-runtime"
compiled kiln-launcher=1 kiln-launcher-lib=0 kiln-manage=0

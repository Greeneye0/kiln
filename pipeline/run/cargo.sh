#!/usr/bin/env bash
# Starts a command with cargo set up for a step: packages, registry and build folders are the object cache `cargo`.
#   cargo.sh COMMAND…
set -euo pipefail
home=$(getent passwd "$(id -u)" | cut -d: -f6)  # the step's own HOME is empty
export RUSTUP_HOME=${RUSTUP_HOME:-$home/.rustup}
export CARGO_HOME=$PIPE_CACHE/cargo/home CARGO_TARGET_DIR=$PIPE_CACHE/cargo/target CARGO_TERM_COLOR=never
mkdir -p "$CARGO_HOME" "$CARGO_TARGET_DIR"
exec "$@"

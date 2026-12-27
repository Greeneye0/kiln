#!/usr/bin/env bash
# Starts a command with cargo set up for a step: packages, registry and build folders are the object cache `cargo`.
#   cargo.sh COMMAND…
# Only checks come through here, never a build that ships, so it builds for a check: no debug information (nobody debugs
# these runs, and a panic still names its file and line), no incremental data (every run's tree has a new path, so none is
# ever read again), and rustc reads Kiln's two big crates with several threads (rustc-threads.sh, where the step has it).
set -euo pipefail
export CARGO_PROFILE_DEV_DEBUG=0 CARGO_PROFILE_TEST_DEBUG=0 CARGO_INCREMENTAL=0
threads=$(cd "$(dirname "$0")" && pwd)/rustc-threads.sh
[[ ! -x $threads ]] || export RUSTC_WORKSPACE_WRAPPER=$threads KILN_RUSTC_STABLE=1
home=$(getent passwd "$(id -u)" | cut -d: -f6)  # the step's own HOME is empty
export RUSTUP_HOME=${RUSTUP_HOME:-$home/.rustup}
export CARGO_HOME=$PIPE_CACHE/cargo/home CARGO_TARGET_DIR=$PIPE_CACHE/cargo/target CARGO_TERM_COLOR=never
mkdir -p "$CARGO_HOME" "$CARGO_TARGET_DIR"
exec "$@"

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
export CARGO_HOME=$PIPE_CACHE/cargo/home CARGO_TERM_COLOR=never
# A build folder belongs to one step while it runs. Cargo's own lock ends with the compiling, and the names in there say neither which
# tree a program is from nor with which settings: a second step, or the same one of another run, puts its programs and libraries in the
# place of those that the first is testing. So each takes the first folder that nobody has: the usual one is warm, the next only when
# two run at once. A workspace of its own has folders of its own, since each would compile the other's crates again.
if [[ -z ${KILN_CARGO_HELD:-} ]]; then
  at= of=
  [[ "$*" =~ --manifest-path[\ =]([^\ ]+)/Cargo\.toml ]] && at=${BASH_REMATCH[1]} of=-${BASH_REMATCH[1]//\//-}
  mkdir -p "$CARGO_HOME"
  for n in "" -2 -3 -4 -5 -6 -7 -8; do
    export CARGO_TARGET_DIR=$PIPE_CACHE/cargo/target$of$n
    exec {held}>"$CARGO_TARGET_DIR.held"   # stays open in the command and all that it starts: it is free when the last of them ends
    if [[ $n == -8 ]]; then flock "$held"; else flock -n "$held" || { exec {held}>&-; continue; }; fi
    break
  done
  # Every step has its tree at the same path, and cargo knows a crate of the tree by its path and by the times of its files. Those are
  # from when the run began: where another run has built here since, cargo takes that one's crates for this tree's. So what is there of
  # the crates that the lock file has without a source goes first. The packages stay: .fingerprint/NAME-HASH up to cargo 1.99, build/NAME since 1.100.
  shopt -s nullglob
  for name in $(cat Cargo.lock ${at:+"$at/Cargo.lock"} 2>/dev/null | awk -v RS= '$1 == "[[package]]" && !/\nsource = / { gsub(/"/, "", $4); print $4 }' | sort -u); do
    old=("$CARGO_TARGET_DIR"/{,*/}*/{.fingerprint/"$name"-????????????????,build/"$name"})
    ((! ${#old[@]})) || rm -rf "${old[@]}"
  done
  shopt -u nullglob
  export KILN_CARGO_HELD=1
fi
# All of it in that folder: a config.toml above the tree (a developer's own) may send the crates to another one, which nobody cleans here.
export CARGO_BUILD_BUILD_DIR=$CARGO_TARGET_DIR
mkdir -p "$CARGO_TARGET_DIR"
exec "$@"

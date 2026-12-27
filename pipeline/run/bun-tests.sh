#!/usr/bin/env bash
# bun's tests of a folder that needs no packages: bun-tests.sh FOLDER ARGS…
set -euo pipefail
export BUN_INSTALL_CACHE_DIR=$PIPE_CACHE/bun
cd "$1"
shift
exec bun test "$@"

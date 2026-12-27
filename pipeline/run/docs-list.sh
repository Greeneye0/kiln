#!/usr/bin/env bash
# Starts a docs script with the list of the repository's files that it otherwise asks git for: docs-list.sh COMMAND…
set -euo pipefail
export KILN_DOCS_TRACKED=$TMPDIR/tracked
find . -type f -printf '%P\0' | LC_ALL=C sort -z >"$KILN_DOCS_TRACKED"
exec "$@"

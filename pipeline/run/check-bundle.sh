#!/usr/bin/env bash
# The runtime zip is whole by its own manifest, as the shipped kilnctl sees it.
set -euo pipefail
source pipeline/run/runtime-version.sh
"$PIPE_IN/release/runtime/kilnctl" bundle verify "$PIPE_IN/release/runtime/kiln-runtime-$version.zip"

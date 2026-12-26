#!/usr/bin/env bash
# sdk/kiln finds its debug-inspect helper beside it, with the SHA-256 of the manifest.
set -euo pipefail
"$PIPE_IN/release/sdk/kiln" debug-inspect --verify-bundle

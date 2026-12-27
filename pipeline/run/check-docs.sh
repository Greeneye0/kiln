#!/usr/bin/env bash
# The API reference has its first page.
set -euo pipefail
[[ -s $PIPE_IN/release/sdk/api/index.html ]] || { echo "sdk/api/index.html is empty"; exit 1; }

#!/usr/bin/env bash
# Every file of the release folder is listed in SHA256SUMS with its hash, and nothing else is.
set -euo pipefail
python3 -I tools/release/lib/release.py sums "$PIPE_IN/release" --check

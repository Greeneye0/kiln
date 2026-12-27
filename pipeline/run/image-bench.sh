#!/usr/bin/env bash
# How fast this machine is: bench.sh inside the build image, with all of the machine's cores
set -euo pipefail
PYTHONDONTWRITEBYTECODE=1 exec python3 tools/pipe/seal.py --cores "$(nproc)" --report "$PIPE_REPORT" pipeline/run/bench.sh

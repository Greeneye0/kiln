#!/usr/bin/env bash
# One file of the engine's own tests: pipe-tests.sh test_graph
set -euo pipefail
cd tools/pipe
PYTHONDONTWRITEBYTECODE=1 exec python3 -m tests "$1"

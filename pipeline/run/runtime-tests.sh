#!/usr/bin/env bash
# One file of the tests of the runtime's step scripts: runtime-tests.sh test_fetch. The engine's own test runner counts what ran.
set -euo pipefail
PYTHONDONTWRITEBYTECODE=1 PYTHONPATH=pipeline/run exec python3 tools/pipe/tests/__main__.py "$1"

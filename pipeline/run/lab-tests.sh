#!/usr/bin/env bash
# One file of the lab runner's own tests: lab-tests.sh test_run
set -euo pipefail
PYTHONDONTWRITEBYTECODE=1 exec python3 -m unittest discover -s tools/pipe/lab/tests -p "$1.py"

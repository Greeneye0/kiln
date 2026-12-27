#!/usr/bin/env bash
# One file of the tests of the build image and the seal: image-tests.sh test_image. The engine's own test runner counts what ran.
set -euo pipefail
PYTHONDONTWRITEBYTECODE=1 PYTHONPATH=pipeline/image exec python3 tools/pipe/tests/__main__.py "$1"

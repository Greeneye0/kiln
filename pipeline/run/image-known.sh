#!/usr/bin/env bash
# The five known steps of the build image: does this machine make the bytes of pipeline/image/known/known.toml?
set -euo pipefail
PYTHONDONTWRITEBYTECODE=1 exec python3 pipeline/image/image.py known

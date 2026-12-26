#!/usr/bin/env bash
# All lab scenarios of the repository, read and not run.
set -euo pipefail
PYTHONDONTWRITEBYTECODE=1 exec python3 tools/pipe/pipe lab check

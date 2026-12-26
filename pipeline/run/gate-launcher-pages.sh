#!/usr/bin/env bash
# The launcher's pages before they go into its program: there they are compressed, and no later look at the finished files sees into them.
# No game data, home path, key, password or token.
set -euo pipefail
[[ -s $PIPE_DEP/launcher-web/dist/index.html ]] || { echo "launcher-web left no dist/index.html"; exit 1; }
HOME=${KILN_BUILD_HOME:-$(getent passwd "$(id -u)" | cut -d: -f6)} \
  python3 -I tools/release/lib/release.py scan "$PIPE_DEP/launcher-web/dist" --strict --tmp "$TMPDIR"

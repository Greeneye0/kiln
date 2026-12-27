#!/usr/bin/env bash
# The launcher's pages before they go into its program: there they are compressed, and no later look at the finished files sees into them.
# No game data, home path, key, password or token.
set -euo pipefail
for kind in direct nexus; do
  [[ -s $PIPE_DEP/launcher-web/$kind/index.html ]] || { echo "launcher-web left no $kind/index.html"; exit 1; }
done
HOME=${KILN_BUILD_HOME:-$(getent passwd "$(id -u)" | cut -d: -f6)} \
  python3 -I tools/release/lib/release.py scan "$PIPE_DEP/launcher-web" --strict --tmp "$TMPDIR"

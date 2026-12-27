#!/usr/bin/env bash
# The unit tests of the VS Code extension in a writable copy, with the packages of its lock file.
set -euo pipefail
cp -r . "$TMPDIR/tree" && chmod -R u+w "$TMPDIR/tree" && cd "$TMPDIR/tree/tools/vscode"
npm ci --ignore-scripts --cache "$PIPE_CACHE/npm" || { echo '{"verdict": "INFRA", "message": "the npm packages could not be fetched"}' >"$PIPE_REPORT"; exit 1; }
npm run sync
exec npm run test:unit

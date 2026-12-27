#!/usr/bin/env bash
# The VS Code extension lists its files, its manifest and its program among them.
set -euo pipefail
v=$(ls "$PIPE_IN"/release/sdk/*.vsix)
# the listing first: `unzip -l | grep -q` can end unzip with SIGPIPE, which pipefail takes for a failed check
listing=$(unzip -l "$v")
echo "$listing"
for f in extension/package.json extension/dist/extension.js; do
  grep -q "$f" <<<"$listing" || { echo "${v##*/} has no $f"; exit 1; }
done

#!/usr/bin/env bash
# cargo-each.sh with the npm packages that kiln-manage's lint tests compare with (ajv, from the launcher's lock file).
set -euo pipefail
mkdir "$TMPDIR/npm"
cp -r launcher "$TMPDIR/npm/launcher" && chmod -R u+w "$TMPDIR/npm"
run=$PWD/pipeline/run
(cd "$TMPDIR/npm" && "$run/launcher.sh" --install-only)
export KILN_AJV_MODULES=$TMPDIR/npm/launcher/node_modules
exec pipeline/run/cargo-each.sh "$@"

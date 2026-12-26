#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# registrygen.py --check for a step, which sees only its declared files and no release tags: from 1.0 on the registry
# freeze needs the previous release, so it is held against the sources of the last one (fetch-last-source), as
# tools/check.sh holds it against that release's tag.
set -euo pipefail
last=("$PIPE_DEP"/fetch-last-source/kiln-*-src.tar.gz)
mkdir -p "$TMPDIR/last"
tar -xzf "${last[0]}" --no-same-owner --strip-components=1 -C "$TMPDIR/last" --wildcards '*/schema/*' || exit 2
exec python3 -I -B tools/registrygen/registrygen.py --check --baseline-dir "$TMPDIR/last"

#!/usr/bin/env bash
# check-release-data.sh data|places: the release's data file and its notes; the places that must name the version and the API number.
set -euo pipefail
if [[ $1 == places ]]; then exec python3 -I tools/pipe/release.py check places; fi   # needs the commit alone, so it can run before the build
. pipeline/run/release-version.sh
python3 -I tools/pipe/release.py check data "$name"
# the notes in the folder may be older than the ones that are published, never another version's
head -1 "$PIPE_IN/release/RELEASE-NOTES.md" | grep -qxF "# Kiln $name" || { echo "RELEASE-NOTES.md in the folder is not $name's"; exit 1; }

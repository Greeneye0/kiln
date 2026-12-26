#!/usr/bin/env bash
# What the launcher checks before it installs an update: the signature, made with Kiln's updater key and for this very build. A build that
# was signed with another key, or for another number, would be offered to everybody and installed by nobody.
set -euo pipefail
source pipeline/run/release-version.sh
rel=$PIPE_IN/release
python3 -I -c 'import json, sys; print(json.load(open(sys.argv[1]))["plugins"]["updater"]["pubkey"])' launcher/src-tauri/tauri.conf.json >"$TMPDIR/key"
mapfile -t signed < <(find "$rel/linux" "$rel/windows" -name '*.sig' | sed 's/\.sig$//' | sort)
((${#signed[@]})) || { echo "no launcher in the folder is signed"; exit 1; }
python3 -I tools/release/lib/release.py verify --pubkey "$TMPDIR/key" --version "${name/-beta./+beta.}" "${signed[@]}"
python3 -I tools/pipe/release.py check updates "$name"

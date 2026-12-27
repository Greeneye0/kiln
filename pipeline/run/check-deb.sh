#!/usr/bin/env bash
# The deb of one launcher kind: its control fields, this release's version, and the launcher in it.
# usage: check-deb.sh linux | nexus/linux
set -euo pipefail
source pipeline/run/runtime-version.sh
deb=$(launcher "$1" _amd64.deb)
python3 -I tools/release/lib/release.py deb "$deb" --version "$version" --need usr/bin/kiln-launcher

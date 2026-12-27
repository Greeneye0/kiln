#!/usr/bin/env bash
# The shipped Windows programs start under Wine and say who they are; each with this release's version.
set -euo pipefail
source pipeline/run/release-version.sh
# kiln too, since 33.35; up to 33.34 it printed its crate's number (check-library-check proves that it was built for this release)
says() { [[ $1 == "kiln $version" || ( $1 == "kiln 0.2.0-dev" && $version =~ ^0\.2\.0-dev\.33\.([0-9]|[12][0-9]|3[0-4])$ ) ]]; }
source pipeline/run/private-display.sh
export WINEPREFIX=$TMPDIR/pfx WINEDEBUG=-all WINEDLLOVERRIDES="mscoree,mshtml=;winemenubuilder.exe=d"
mkdir "$WINEPREFIX"
v1=$(wine "$PIPE_IN/release/runtime/kilnctl.exe" --version | tr -d '\r')
v2=$(wine "$PIPE_IN/release/sdk/kiln.exe" --version | tr -d '\r')
wineserver -w
echo "kilnctl.exe: $v1; kiln.exe: $v2"
[[ $v1 == "kilnctl $version" ]] && says "$v2" || { echo "expected 'kilnctl $version' and 'kiln $version'"; exit 1; }

#!/usr/bin/env bash
# The shipped Linux programs start and say who they are; each with this release's version.
set -euo pipefail
source pipeline/run/runtime-version.sh
# kiln too, since 33.35; up to 33.34 it printed its crate's number (check-library-check proves that it was built for this release)
says() { [[ $1 == "kiln $version" || ( $1 == "kiln 0.2.0-dev" && $version =~ ^0\.2\.0-dev\.33\.([0-9]|[12][0-9]|3[0-4])$ ) ]]; }
a=$("$PIPE_IN/release/runtime/kilnctl" --version)
b=$("$PIPE_IN/release/sdk/kiln" --version)
echo "kilnctl: $a; kiln: $b"
[[ $a == "kilnctl $version" ]] && says "$b" || { echo "expected 'kilnctl $version' and 'kiln $version'"; exit 1; }

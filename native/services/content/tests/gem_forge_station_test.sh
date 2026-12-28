#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# The station "gem-forge" of a recipe definition (gem_forge_station.h, used by newcontent.cpp), on the host.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:?set KILN_OUT to the build directory}"
out=$KILN_OUT/content-tests
mkdir -p "$out"
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -I"$here/../../../third_party" \
    "$here/gem_forge_station_test.cpp" -o "$out/gem-forge-station-test"
"$out/gem-forge-station-test"

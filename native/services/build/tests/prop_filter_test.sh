#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Prop filtering: living pets/farm animals/NPCs and transient non-props (projectiles, bait, expiring/unsaved entities)
# must not enter Build.Props / PropsOverlapping or be removed/placed/measured as props, while legitimate props stay.
# Run: bash native/services/build/tests/prop_filter_test.sh (KILN_OUT optional).
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-/tmp/kiln-prop-filter-test}/prop-filter
mkdir -p "$out"
"${CXX:-g++}" -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/../../../core/abi" -I"$here/../../../third_party" "$here/prop_filter_test.cpp" -o "$out/prop-filter"
"$out/prop-filter"
echo "prop-filter: PASS"

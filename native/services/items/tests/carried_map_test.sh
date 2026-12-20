#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Carried pairs' pure part (carried_map.h) on the host, no Wine, no game (tests/carried_map_test.cpp). Output:
# $KILN_OUT/items-host-tests.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
root=$(cd "$here/../../../.." && pwd)
out=${KILN_OUT:-$here/../../../build}/items-host-tests
mkdir -p "$out"
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$root/native/core/abi" -I"$root/native/third_party" "$here/carried_map_test.cpp" -o "$out/carried_map_test"
"$out/carried_map_test"

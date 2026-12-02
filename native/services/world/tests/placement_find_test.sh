#!/usr/bin/env bash
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:?set KILN_OUT}/world-placement-find
mkdir -p "$out"
g++ -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -D__fastcall= \
    -I"$here/../../../core/abi" "$here/placement_find_test.cpp" -o "$out/placement_find_test"
"$out/placement_find_test"

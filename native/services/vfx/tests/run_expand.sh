#!/usr/bin/env bash
# The writer of the game's VFX table size (expand.{h,cpp}) over the constructor's instructions of client 27410447. No game.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:=$here/../../../build}"
out=$KILN_OUT/vfx-expansion
mkdir -p "$out"
g++ -std=c++20 -O0 -g0 -Wall -Wextra -Werror -fsanitize=address,undefined -I"$here/.." -I"$here/../../../core/abi" \
    "$here/test_expand.cpp" "$here/../expand.cpp" -o "$out/test_expand"
"$out/test_expand"

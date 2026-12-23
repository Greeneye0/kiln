#!/usr/bin/env bash
# The effect texture pool's sizes and words (texture_pool.h). No game, no Wine.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:=$here/../../../build}"
out=$KILN_OUT/vfx-texture-pool
mkdir -p "$out"
g++ -std=c++20 -O0 -g0 -Wall -Wextra -fsanitize=address,undefined "$here/test_texture_pool.cpp" "$here/../texture_pool.cpp" -o "$out/test_texture_pool"
"$out/test_texture_pool" "$here/effect_texture_warnings.txt"

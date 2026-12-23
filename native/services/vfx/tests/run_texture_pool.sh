#!/usr/bin/env bash
# The effect texture pool: its sizes and words (texture_pool.h), and what Kiln does around the game's loader
# (texture_pool_hook.cpp) against a made-up one. No game, no Wine.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:=$here/../../../build}"
out=$KILN_OUT/vfx-texture-pool
mkdir -p "$out"
build() { g++ -std=c++20 -O0 -g0 -Wall -Wextra -fsanitize=address,undefined -pthread -I"$here/../../../core/abi" "$@"; }
build "$here/test_texture_pool.cpp" "$here/../texture_pool.cpp" -o "$out/test_texture_pool" & sizes=$!
build "$here/test_texture_pool_hook.cpp" "$here/../texture_pool.cpp" "$here/../texture_pool_hook.cpp" -o "$out/test_texture_pool_hook" & hook=$!
wait $sizes
wait $hook
"$out/test_texture_pool" "$here/effect_texture_warnings.txt"
"$out/test_texture_pool_hook"

#!/usr/bin/env bash
# The effect data store: its sizes, words and watch (data_store.h), and what Kiln does around the game's buffer and allocator
# (data_store_hook.cpp) against made-up ones. No game, no Wine.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:=$here/../../../build}"
out=$KILN_OUT/vfx-data-store
mkdir -p "$out"
build() { g++ -std=c++20 -O0 -g0 -Wall -Wextra -fsanitize=address,undefined -pthread -I"$here/../../../core/abi" "$@"; }
build "$here/test_data_store.cpp" "$here/../data_store.cpp" -o "$out/test_data_store" & sizes=$!
build "$here/test_data_store_hook.cpp" "$here/../data_store.cpp" "$here/../data_store_hook.cpp" -o "$out/test_data_store_hook" & hook=$!
wait $sizes
wait $hook
"$out/test_data_store" "$here/effect_data_warnings.txt"
"$out/test_data_store_hook"

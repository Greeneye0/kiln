#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.ui.theme's art cache (game_art.cpp): the real reader and its worker over the render harness's fake game and a fake
# image registry (game_art_cache_test.cpp says what it proves). No game, GPU or Wine.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
native=$(cd "$here/../../.." && pwd)
: "${KILN_OUT:=$native/build}"
out=$KILN_OUT/ui-host-test
mkdir -p "$out"
# the block decoders kiln.assets' texture_rgba (and the fake game's) links, as the render harness builds them
for f in bc7decomp rgbcx; do
    g++ -std=c++20 -O2 -w -c "$native/third_party/bc7enc/$f.cpp" -o "$out/game_art_cache_$f.o"
done
g++ -std=c++20 -O1 -g -pthread -Wall -Wextra -Wno-unused-parameter -Wno-unused-function -fsanitize=address,undefined \
    -I"$here/stubs" -I"$native/services/ui" -I"$native/core/abi" -I"$native/third_party/imgui" -I"$native/third_party" \
    -I"$native/services" -I"$here/render_harness" -I"$native/third_party/imgui/vulkan-headers/include" \
    "$here/game_art_cache_test.cpp" "$native/services/ui/game_art.cpp" "$out/game_art_cache_bc7decomp.o" \
    "$out/game_art_cache_rgbcx.o" -o "$out/game_art_cache_test"
rc=0
"$out/game_art_cache_test" || rc=1
"$out/game_art_cache_test" bundle || rc=1
"$out/game_art_cache_test" delayed || rc=1
"$out/game_art_cache_test" truncated || rc=1
"$out/game_art_cache_test" pressure || rc=1
"$out/game_art_cache_test" last || rc=1
"$out/game_art_cache_test" both || rc=1
"$out/game_art_cache_test" cancel || rc=1
"$out/game_art_cache_test" retire || rc=1
"$out/game_art_cache_test" publish || rc=1
"$out/game_art_cache_test" churn || rc=1
"$out/game_art_cache_test" oom || rc=1
exit "$rc"

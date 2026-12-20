#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.ui.theme's art cache (game_art.cpp): the real reader and its worker over the render harness's fake game and a fake
# image registry, then over kiln.ui's image registry itself (game_art_cache_test.cpp says what each proves). No game, GPU
# or Wine.  game_art_cache_test.sh [--tsan]: ASan/UBSan by default; --tsan for ThreadSanitizer. GAME_ART_SRC=<another
# game_art.cpp> tests that one instead (a red run against an older version).
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
native=$(cd "$here/../../.." && pwd)
: "${KILN_OUT:=$native/build}"
out=$KILN_OUT/ui-host-test
mkdir -p "$out"
san=(-fsanitize=address,undefined) name=game_art_cache_test
if [[ ${1:-} == --tsan ]]; then
    san=(-fsanitize=thread) name=game_art_cache_test_tsan
fi
# the block decoders kiln.assets' texture_rgba (and the fake game's) links, as the render harness builds them
for f in bc7decomp rgbcx; do
    g++ -std=c++20 -O2 -w -c "$native/third_party/bc7enc/$f.cpp" -o "$out/game_art_cache_$f.o"
done
build() {
    g++ -std=c++20 -O1 -g -pthread -Wall -Wextra -Wno-unused-parameter -Wno-unused-function "${san[@]}" "$@" \
        -I"$here/stubs" -I"$native/services/ui" -I"$native/core/abi" -I"$native/third_party/imgui" -I"$native/third_party" \
        -I"$native/services" -I"$here/render_harness" -I"$native/third_party/imgui/vulkan-headers/include" -I"$here" \
        "$here/game_art_cache_test.cpp" "${GAME_ART_SRC:-$native/services/ui/game_art.cpp}" "$out/game_art_cache_bc7decomp.o" \
        "$out/game_art_cache_rgbcx.o"
}
build -o "$out/$name" &
fake=$!
build -DKILN_ART_REAL_REGISTRY -o "$out/${name}_registry" &
registry=$!
wait "$fake"
wait "$registry"
echo "game_art_cache_test: built ($name, ${san[*]}, ${GAME_ART_SRC:-game_art.cpp})"
export TSAN_OPTIONS="halt_on_error=1 ${TSAN_OPTIONS:-}"
rc=0
"$out/$name" || rc=1
for mode in bundle delayed truncated keys pressure last both cancel retire exit exit-bundle exit-texture publish churn oom; do
    "$out/$name" "$mode" || rc=1
done
"$out/${name}_registry" residency || rc=1
"$out/${name}_registry" resident-pressure || rc=1
"$out/${name}_registry" turnover || rc=1
exit "$rc"

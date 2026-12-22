#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# The production icon writer with fake game services; no game or Wine.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:?set KILN_OUT to the build directory}"
out=$KILN_OUT/assets-texture-layout
mkdir -p "$out"
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -fno-sanitize-recover=undefined \
  -I"$here/../../../core/abi" "$here/texture_layout_runtime_test.cpp" -o "$out/test_layout"
"$out/test_layout"
g++ -std=c++20 -O1 -g -Wall -Wextra -DKILN_ASSETS_CATALOG_TEST -fsanitize=address,undefined -fno-sanitize-recover=undefined \
  -I"$here/platform" -I"$here/.." -I"$here/../../../core/abi" -I"$here/../../../third_party" \
  "$here/test_store.cpp" "$here/../store.cpp" "$here/../carry.cpp" "$here/../catalog.cpp" "$here/../util.cpp" "$here/../registry.cpp" "$here/../../vfx/cook/contenthash.cpp" -o "$out/test_store" -pthread
ASAN_OPTIONS=detect_leaks=0 "$out/test_store"

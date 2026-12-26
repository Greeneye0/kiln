#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Real resource-patch collector with fake boot/assets tables, on the host.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:?set KILN_OUT to the build directory}"
out=$KILN_OUT/content-tests
mkdir -p "$out"
. "$here/../../../core/tests/par.sh"  # the first test and the store's objects side by side
collector() {
g++ -std=c++20 -O1 -g -Wall -Wextra -Wno-unused-function -Wno-missing-field-initializers -D__fastcall= -ffunction-sections -fdata-sections \
    -fsanitize=address,undefined -I"$here/host" -I"$here/../../../core/abi" -I"$here/../../../third_party" \
    "$here/bootpatch_test.cpp" "$here/../gear.cpp" "$here/../registry/claims.cpp" -Wl,--gc-sections -o "$out/bootpatch-test"
"$out/bootpatch-test"
}
par bootpatch-test collector

# The same patch into the real kiln.assets store, over a mod's whole copy of the resource: what Kiln composed is what the game
# gets. The store is its own objects: it is built against its own host shim.
assets=$here/../../assets
flags=(-std=c++20 -O1 -g -Wall -Wextra -Wno-unused-function -Wno-missing-field-initializers -fsanitize=address,undefined)
store=()
for source in "$here/bootpatch_layers_assets.cpp" "$assets"/{store,carry,catalog,util,registry}.cpp "$here/../../vfx/cook/contenthash.cpp"; do
  object=$out/layers-$(basename "$source" .cpp).o
  par "${object##*/}" g++ "${flags[@]}" -DKILN_ASSETS_CATALOG_TEST -I"$assets/tests/platform" -I"$assets/tests" -I"$assets" -I"$here/../../../core/abi" \
      -I"$here/../../../third_party" -c "$source" -o "$object"
  store+=("$object")
done
par_wait
g++ "${flags[@]}" -D__fastcall= -ffunction-sections -fdata-sections -I"$here/host" -I"$here/../../../core/abi" -I"$here/../../../third_party" \
    "$here/bootpatch_layers_test.cpp" "$here/../gear.cpp" "$here/../registry/claims.cpp" "${store[@]}" -Wl,--gc-sections \
    -o "$out/bootpatch-layers-test" -pthread
ASAN_OPTIONS=detect_leaks=0 "$out/bootpatch-layers-test"

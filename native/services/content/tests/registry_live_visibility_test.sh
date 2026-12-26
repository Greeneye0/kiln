#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# dev.33.37: creatures.visibilityRange written live over real store, IR, composition and regmap (every build row ok),
# wired to a fake kiln.world.relevance v1 service, ASan/UBSan. No game process.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:?set KILN_OUT}"
out=$KILN_OUT/content-tests
mkdir -p "$out"
. "$here/regmap_fixture.sh"
regmap=$(regmap_fixture "$out")
echo '== registry-live-visibility-test (host)'
g++ -std=c++20 -O1 -g -Wall -Wextra -Wno-unused-function -Wno-missing-field-initializers -D__fastcall= -ffunction-sections -fdata-sections \
    -fsanitize=address,undefined -fno-sanitize-recover=all -I"$here/host" -I"$here/../../../core/abi" -I"$here/../../../third_party" \
    -DKILN_REGMAP_DIR="\"$regmap\"" \
    "$here/registry_live_visibility_test.cpp" "$here/../refl.cpp" "$here/../gear.cpp" "$here/../registry/ir.cpp" "$here/../registry/compose.cpp" "$here/../registry/saves.cpp" \
    "$here/../registry/formulas.cpp" "$here/../registry/regmap.cpp" "$here/../registry/report.cpp" "$here/../registry/live_table.cpp" \
    -Wl,--gc-sections -o "$out/registry-live-visibility-test"
ASAN_OPTIONS=detect_leaks=0 "$out/registry-live-visibility-test"

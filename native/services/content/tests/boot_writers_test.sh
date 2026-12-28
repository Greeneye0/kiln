#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# The registry's boot back-end's writers (registry/boot_bridge.cpp write, G4): array entries (an element of a resource's list),
# over synthetic resources, with the lab proof's sample (registry/proof.cpp) and the kept plan's elements (plan_cache.cpp). Host,
# ASan/UBSan.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:?set KILN_OUT to the build directory}"
out=$KILN_OUT/content-tests
mkdir -p "$out"
echo "== boot-writers-test (host)"
r=$here/../registry
g++ -std=c++20 -O1 -g -Wall -Wextra -Wno-unused-function -Wno-missing-field-initializers -D__fastcall= -ffunction-sections -fdata-sections \
    -fsanitize=address,undefined -I"$here/host" -I"$here/../../../core/abi" -I"$here/../../../third_party" \
    "$here/boot_writers_test.cpp" "$here/registry_model_fakes.cpp" "$r/proof.cpp" "$r/limits.cpp" "$r/scene_views.cpp" "$r/boot_bridge.cpp" "$r/model.cpp" "$r/regmap.cpp" \
    "$r/plan_cache.cpp" "$r/ir.cpp" "$r/compose.cpp" "$r/formulas.cpp" "$here/../gear.cpp" -Wl,--gc-sections -o "$out/boot-writers-test"
"$out/boot-writers-test"

#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Builds the offline client proof's host harness (client_offline_harness.cpp, client-only step 3) into $1: Kiln's registry
# model, REAL boot writer (registry/boot_bridge.cpp) and live conversions lifted out of their binders (registry/live_conv.h) with
# gamedata's walker on the host stand-in of the game's side
# (registry_model_fakes.cpp), ASan/UBSan on. kilnctl regproof (client_offline.rs) runs it; it never runs a game process.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${1:?usage: client_offline_harness.sh <output binary>}
mkdir -p "$(dirname "$out")"
r=$here/../registry
g++ -std=c++20 -O1 -g -Wall -Wextra -Wno-unused-function -Wno-missing-field-initializers -D__fastcall= -ffunction-sections -fdata-sections \
    -fsanitize=address,undefined -I"$here/host" -I"$here/../../../core/abi" -I"$here/../../../third_party" \
    "$here/client_offline_harness.cpp" "$here/client_offline_host.cpp" "$here/registry_model_fakes.cpp" "$r/proof.cpp" "$r/limits.cpp" "$r/scene_views.cpp" \
    "$r/boot_bridge.cpp" "$r/model.cpp" "$r/regmap.cpp" "$r/ir.cpp" "$r/compose.cpp" "$r/formulas.cpp" "$here/../gear.cpp" \
    -Wl,--gc-sections -o "$out"
echo "client-offline-harness: built $out"

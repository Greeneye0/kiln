#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# sync-over-edits: the server's exported values on a joined client that has the same mod (sync_over_edits_test.cpp), over the real
# export and pack code, store, registry and Gate front end. ASan/UBSan. No game process.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:?set KILN_OUT to the build directory}"
out=$KILN_OUT/content-tests
mkdir -p "$out"
. "$here/regmap_fixture.sh"
regmap=$(regmap_fixture "$out")
echo "== sync-over-edits-test (host)"
flags=(-std=c++20 -O1 -g -Wall -Wextra -Wno-unused-function -Wno-missing-field-initializers -D__fastcall= -ffunction-sections -fdata-sections
       -fsanitize=address,undefined -fno-sanitize-recover=all -I"$here/host" -I"$here/.." -I"$here/../../../core/abi" -I"$here/../../../third_party")
# this copy of packs.cpp gives apply_pack and export_changes_json; what the test's world has itself gets another name in it
g++ "${flags[@]}" -Dregistry_sections=sync_pack_registry_sections -Dregistry_schema=sync_pack_registry_schema -Ddata_dir=sync_pack_data_dir \
    -c "$here/../packs.cpp" -o "$out/sync-over-edits-packs.o" &
packs=$!
g++ "${flags[@]}" -DKILN_REGMAP_DIR="\"$regmap\"" -c "$here/sync_over_edits_test.cpp" -o "$out/sync-over-edits-test.o"
wait "$packs"
g++ "${flags[@]}" "$out/sync-over-edits-test.o" "$out/sync-over-edits-packs.o" "$here/gamedata_api_host.cpp" "$here/../refl.cpp" "$here/../gear.cpp" \
    "$here/../registry/ir.cpp" "$here/../registry/compose.cpp" "$here/../registry/saves.cpp" "$here/../registry/formulas.cpp" "$here/../registry/regmap.cpp" \
    "$here/../registry/report.cpp" "$here/../registry/live_table.cpp" "$here/../code_frontend.cpp" "$here/../registry_entries.cpp" \
    "$here/../registry/entry_compat.cpp" "$here/../pack_lowering.cpp" -Wl,--gc-sections -o "$out/sync-over-edits-test"
ASAN_OPTIONS=detect_leaks=0 "$out/sync-over-edits-test"

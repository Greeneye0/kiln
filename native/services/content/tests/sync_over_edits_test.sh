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
# the sources side by side (as many as the runner allows), then one link. This copy of packs.cpp gives apply_pack and
# export_changes_json; what the test's world has itself gets another name in it
objs=$out/sync-over-edits-objs
mkdir -p "$objs"
cc() { g++ "${flags[@]}" "${@:2}" -o "$objs/$1.o"; }
units=(sync_over_edits_test gamedata_api_host ../refl ../refs ../gear ../code_frontend ../registry_entries ../pack_lowering
       ../registry/ir ../registry/compose ../registry/saves ../registry/formulas ../registry/regmap ../registry/report
       ../registry/live_table ../registry/entry_compat)
cc packs -Dregistry_sections=sync_pack_registry_sections -Dregistry_schema=sync_pack_registry_schema -Ddata_dir=sync_pack_data_dir -c "$here/../packs.cpp" &
pids=($!)
link=("$objs/packs.o")
for u in "${units[@]}"; do
    while [ "$(jobs -rp | wc -l)" -ge "${CMAKE_BUILD_PARALLEL_LEVEL:-4}" ]; do sleep 0.2; done
    cc "$(basename "$u")" -DKILN_REGMAP_DIR="\"$regmap\"" -c "$here/$u.cpp" &
    pids+=($!)
    link+=("$objs/$(basename "$u").o")
done
for p in "${pids[@]}"; do wait "$p"; done
g++ "${flags[@]}" "${link[@]}" -Wl,--gc-sections -o "$out/sync-over-edits-test"
ASAN_OPTIONS=detect_leaks=0 "$out/sync-over-edits-test"

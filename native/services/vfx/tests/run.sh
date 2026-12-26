#!/usr/bin/env bash
# Builds and runs kiln.vfx's host test: the queue and the guard's logic against the simulated game. No game, no Wine.
#   native/services/vfx/tests/run.sh [real-guids.txt]     (a file of real VFX GUIDs is local data, never in the repo)
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:=$here/../../../build}"
out=$KILN_OUT/vfx-host-test
mkdir -p "$out"
g++ -std=c++20 -O0 -g0 -Wall -Wextra -fsanitize=address,undefined -pthread -I"$here/../../../core/abi" \
    "$here/test_core.cpp" "$here/../core.cpp" "$here/../data_store.cpp" "$here/../sim.cpp" -o "$out/test_core"
"$out/test_core" "$@"
# the resource budget and the result-bearing definitions (ledger.cpp; package 17a S2): no game, files in a temporary folder
g++ -std=c++20 -O0 -g0 -Wall -Wextra -fsanitize=address,undefined -pthread -I"$here/../../../core/abi" -I"$here/../../../third_party" \
    -DKILN_VFX_LEDGER_TEST "$here/test_ledger.cpp" "$here/../ledger.cpp" "$here/../pending_cleanup.cpp" -o "$out/test_ledger"
# realpath: a pending file whose folder is reached through a link is left alone (pending_cleanup.cpp), and $KILN_OUT may be one
"$out/test_ledger" "$(realpath "$out")/ledger-files"
# the limits of a mod's blocks/generated/*.json (generated.h)
g++ -std=c++20 -O0 -g0 -Wall -Wextra -fsanitize=address,undefined "$here/test_generated.cpp" -o "$out/test_generated"
"$out/test_generated"
bash "$here/run_lookup.sh"
bash "$here/run_held.sh"
bash "$here/run_expand.sh"
# the larger table's test mod (mods/tests/vfx-cap-test), as its generator writes it
python3 -I -B "$here/test_capacity_fixture.py"
bash "$here/run_model_particle.sh"

bash "$here/run_data_store.sh"
# its signatures on every stored client build (read-only; says so and passes where there are none)
python3 -I "$here/data_store_sigdb_test.py"

bash "$here/run_texture_pool.sh"
# its signatures on every stored client build (read-only; says so and passes where there are none)
python3 -I "$here/texture_pool_sigdb_test.py"

bash "$here/run_boot_build.sh"

bash "$here/run_observer.sh"
bash "$here/run_pending.sh"
bash "$here/run_asset_admission.sh"
# the cook's material records and carry-over index (they link the cook's objects run_held.sh built)
bash "$here/run_material_reuse.sh"
bash "$here/run_carry.sh"
# Vfx.Usage's offsets, on every archived client build (skips where none is archived)
python3 -I -B "$here/usage_sigdb_test.py"

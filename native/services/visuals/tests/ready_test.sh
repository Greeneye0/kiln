#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# The whole kiln.visuals service in a game's start order (ready_test.cpp), under ASan+UBSan; run.sh runs this too.
# Every source of the service but seh.cpp is built as it is, with stubs/windows.h and the SEH keywords as C++ ones.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
abi=$here/../../../core/abi
out=${KILN_OUT:-$here/../../../build}/visuals-tests/ready
mkdir -p "$out"
cxx=${CXX:-$(command -v g++ || command -v clang++)}

flags=(-std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=address,undefined -fno-sanitize-recover=undefined
       '-D__try=try' '-D__except(...)=catch (...)' -D__fastcall= -I"$here/stubs" -I"$abi" -I"$here/.."
       -I"$here/../../../third_party")
# The newest client build's offsets, as sigdb has them.
python3 -I - "$here/../../../../sigdb/builds/client" > "$out/chain_offsets.inc" <<'PY'
import json, pathlib, sys
builds = [json.loads(p.read_text()) for p in pathlib.Path(sys.argv[1]).glob("*.json")]
constants = max(builds, key=lambda b: int(b.get("steam_build") or 0))["constants"]
for name, value in sorted(constants.items()):
    if name.startswith("visuals/") or name == "outline/scene.renderer":
        print(f'    {{"{name}", {int(str(value), 0)}}},')
PY
objects=()
jobs=()
for source in "$here/ready_test.cpp" "$here"/../{visuals,visuals_core,model_ref,creature_attachments,body_scale,body_physics,body_attach,body_masks,creature_model,own_pose,line_wind,bone_layer,preview_shape,preview_subject,preview_parts,body_places,body_regions,figure_lines}.cpp; do
    object=$out/$(basename "$source" .cpp).o
    objects+=("$object")
    "$cxx" "${flags[@]}" -I"$out" -c "$source" -o "$object" &
    jobs+=($!)
done
for job in "${jobs[@]}"; do wait "$job"; done
"$cxx" "${flags[@]}" "${objects[@]}" -o "$out/ready-test"
for scenario in late early fault held symbols reorder midway server host joined rejoined busy unasked broken body_masks \
    once once_still once_unposed once_prop once_refused once_off once_early once_full once_returns once_bones once_crowd \
    once_slow once_blind piece piece_before piece_unposed piece_posed piece_off piece_blind piece_dynamic piece_removed piece_no_move; do
    "$out/ready-test" "$scenario"
done

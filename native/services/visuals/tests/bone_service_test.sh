#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# The two bone services as they ship in a made-up client laid out like the newest client build (bone_service_test.cpp), under
# ASan+UBSan and, with everything at once, TSan; and the readers of mods' bone files over the cook's own files and broken ones
# (bone_files_test.cpp; KILN_FUZZ_SECONDS, 3 unless given). run.sh runs this too. `bone_service_test.sh bench` prints the cost.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
abi=$here/../../../core/abi
out=${KILN_OUT:-$here/../../../build}/visuals-tests/bones
mkdir -p "$out"
cxx=${CXX:-$(command -v g++ || command -v clang++)}

python3 -I - "$here/../../../../sigdb" > "$out/bone_game.inc" <<'PY'
import json, pathlib, sys
sigdb = pathlib.Path(sys.argv[1])
builds = [json.loads(p.read_text()) for p in (sigdb / "builds/client").glob("*.json")]
new = max(builds, key=lambda b: int(b.get("steam_build") or 0))
print("#ifdef KILN_CONSTANTS")
for name, value in sorted(new["constants"].items()):
    if name.startswith(("anim/", "preview/", "ui/selection_preview.", "body/slot.", "body/color_map.")):
        print(f'{{"{name}", {int(str(value), 0)}}},')
print("#endif\n#ifdef KILN_TYPES")
types = {t["qualifiedName"]: t for t in json.loads((sigdb / "types/client" / f'{new["sha256"]}.json').read_text())["types"]}
for name in ("ecs::CharacterSetup", "ItemInstanceInfo", "VisualEquippedItems",
             "ecs::AnimationGraphComponent2", "ecs::RenderTransform", "WorldTransform", "ecs::NetworkActor", "ecs::ClientActor", "ecs::BaseActor",
             "actor::ActionSequence", "actor::ActionSequencePlaybackContext", "ecs::EntityAttachment", "actor::StateFlag", "actor::ActionSequenceFlags"):
    t = types["keen::" + name]
    members = [(f["name"], f["offset"], types.get(f["type"], {}).get("size", 0)) for f in t.get("fields", [])] + \
              [(v["name"], v["value"], 0) for v in t.get("values", [])]
    print(f'{{"keen::{name}", {t["kind"]}, {t["size"]}, {{' + ", ".join(f'{{"{n}", {a}, {s}}}' for n, a, s in members) + "}},")
print("#endif")
PY

# GetTickCount64 stands two hours from the steady clock here: whoever mixes the two up is seen
base=(-std=c++20 -g -Wall -Wextra -Werror -pthread '-D__try=try' '-D__except(...)=catch (...)' -D__fastcall= -DKILN_TEST_TICK_OFFSET=7200000
      -I"$out" -I"$here/stubs" -I"$abi" -I"$here/..")
sources=("$here/bone_service_test.cpp" "$here/../own_pose.cpp" "$here/../bone_layer.cpp" "$here/../preview_shape.cpp" "$here/../preview_subject.cpp" "$here/../preview_parts.cpp" "$here/../seh.cpp")
build() {  # name, flags...
    local name=$1; shift
    "$cxx" "${base[@]}" "$@" "${sources[@]}" -o "$out/$name"
}
if [[ ${1:-} == bench ]]; then
    build service-bench -O2
    "$out/service-bench" bench
    exit
fi
# side by side, each one's lines together: run NAME COMMAND.. starts it, all_done waits for all and fails with any
pids=(); names=()
run() {
    local name=$1; shift
    "$@" > "$out/$name.log" 2>&1 &
    pids+=($!); names+=("$name")
}
all_done() {
    local i rc=0
    for i in "${!pids[@]}"; do
        wait "${pids[$i]}" || { rc=1; echo "FAILED: ${names[$i]}" >> "$out/${names[$i]}.log"; }
        cat "$out/${names[$i]}.log"
    done
    pids=(); names=()
    return "$rc"
}
run build-asan build service-asan -O1 -fsanitize=address,undefined -fno-sanitize-recover=undefined
run build-tsan build service-tsan -O1 -fsanitize=thread
run build-files \
"$cxx" -std=c++20 -O2 -g -Wall -Wextra -Werror -fsanitize=address,undefined -fno-sanitize-recover=undefined -pthread \
    -I"$abi" -I"$here/.." "$here/bone_files_test.cpp" -o "$out/files-asan"
python3 -I "$here/cooked_bones.py" "$out/cooked"
all_done
run threads-tsan "$out/service-tsan" threads
run figure-tsan "$out/service-tsan" figure_threads
run parts-tsan "$out/service-tsan" parts_threads
run files "$out/files-asan" "$out/cooked/line.kbones" "$out/cooked/line.kbclip" "${KILN_FUZZ_SECONDS:-3}"
run hips "$out/service-asan" hips
all_done
for scenario in unused drawn lengths lengths_rejected lengths_wrong_pass lengths_unreached lengths_unavailable late stopped refused threads figure figure_identity figure_clear figure_threads parts_threads fault_create fault_submit fault_joints fault_instance fault_release fault_layer_instance; do
    run "$scenario" "$out/service-asan" "$scenario"
    [[ ${#pids[@]} -lt 4 ]] || all_done
done
all_done
# these two need the time of a step for themselves
"$out/service-asan" crowd
"$out/service-asan" many

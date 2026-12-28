#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Host unit tests for kiln.visuals (no game binary or Wine required):
# - C11 ABI layout check
# - Core composition, RCU snapshot, ResolveEquipmentVisuals and Glider simulation under ASan+UBSan
# - Concurrent snapshot reads vs writer mutations under ThreadSanitizer
# - The whole service against fake core services, ready in the order a game starts it
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
abi=$here/../../../core/abi
: "${KILN_OUT:?set KILN_OUT to a dedicated build directory}"
out=$KILN_OUT/visuals-tests
mkdir -p "$out"

cc=${CC:-$(command -v gcc || command -v clang)}
cxx=${CXX:-$(command -v g++ || command -v clang++)}

"$cc" -std=c11 -Wall -Wextra -Werror -pedantic -I"$abi" "$here/abi_test.c" -o "$out/abi-test"
"$out/abi-test"
"$cc" -std=c11 -Wall -Wextra -Werror -pedantic -I"$abi" "$here/model_ref_abi_test.c" -o "$out/model-ref-abi-test"
"$out/model-ref-abi-test"

# GameModelRef's native contract (kiln.internal.model_ref): RenderModel reads, refusals and the descriptor cache
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -pthread \
    -I"$abi" -I"$here/.." "$here/model_ref_test.cpp" -o "$out/model-ref-asan"
"$out/model-ref-asan"

"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -pthread \
    -I"$abi" -I"$here/.." "$here/model_ref_runtime_test.cpp" -o "$out/model-ref-runtime"
"$out/model-ref-runtime"

# Discover the layout from the repository's reflection fixture, including Vector3 padding.
"$cxx" -std=c++20 -O0 -Wall -Wextra -Werror -I"$abi" -I"$here/../../../third_party" \
    "$here/model_ref_layout_test.cpp" -o "$out/model-ref-layout"
for mode in padded packed swapped; do
    "$out/model-ref-layout" "$here/../../../../tools/modelcook/tests/fixtures/types-rendermodel.json" "$mode"
done

# Creature attachments (creature_attachments_core.h): fixtures, the typed slot catalog and the component hashes
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -pthread \
    -I"$abi" -I"$here/.." "$here/creature_attachments_test.cpp" -o "$out/creature-attachments-asan"
"$out/creature-attachments-asan"
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -pthread \
    -I"$abi" -I"$here/.." "$here/creature_attachments_runtime_test.cpp" -o "$out/attachment-runtime"
"$out/attachment-runtime"
for sanitizer in address,undefined thread; do
    "$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize="$sanitizer" -pthread \
        -I"$abi" -I"$here/.." "$here/attachment_visibility_test.cpp" -o "$out/attachment-visibility-$sanitizer"
    "$out/attachment-visibility-$sanitizer"
done

"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -pthread \
    -I"$abi" -I"$here/.." "$here/visuals_core_test.cpp" "$here/../visuals_core.cpp" -o "$out/visuals-core-asan"
"$out/visuals-core-asan"

"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=thread -pthread \
    -I"$abi" -I"$here/.." "$here/visuals_core_test.cpp" "$here/../visuals_core.cpp" -o "$out/visuals-core-tsan"
"$out/visuals-core-tsan" --threads-only

# Creature models (creature_model_core.h): the swap, the references taken and given back, hiding beside it
for sanitizer in address,undefined thread; do
    "$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize="$sanitizer" -pthread \
        -I"$abi" -I"$here/.." "$here/creature_model_test.cpp" -o "$out/creature-model-$sanitizer"
    "$out/creature-model-$sanitizer"
done

# Parts in mods' places (body_places_core.h): variants, the hidden rules, one step to the next, the references on models
for sanitizer in address,undefined thread; do
    "$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize="$sanitizer" -pthread \
        -I"$abi" -I"$here/.." "$here/body_places_test.cpp" -o "$out/body-places-$sanitizer"
    "$out/body-places-$sanitizer"
done

# Hidden body regions (body_regions_core.h): the cook's region files joined into one model (data/: a made-up head and two
# files tools/modelcook/cook/region.py wrote), every file cut short, what is left out, and the blend list an instance gets
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -pthread \
    -I"$abi" -I"$here/.." "$here/body_regions_test.cpp" -o "$out/body-regions-asan"
"$out/body-regions-asan" "$here/data"
# the service around it (body_regions.cpp) against fake core services: the mods' files, kiln.assets, the instance's list
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -pthread \
    -I"$abi" -I"$here/.." -I"$here/../../../third_party" "$here/body_regions_service_test.cpp" "$here/../body_regions.cpp" \
    -o "$out/body-regions-service"
"$out/body-regions-service" "$here/data" "$out/body-regions-mods" \
    "$here/../../../../tools/modelcook/tests/fixtures/types-rendermodel.json"
# the stage both share (body_places.cpp) with a game as strict as the real one: the slots rewritten each step, poses that
# keep their instances in a list, characters that come, go, change and wear a hood, first person, a world's end
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -pthread -I"$here/stubs" \
    -I"$abi" -I"$here/.." -I"$here/../../../third_party" "$here/body_places_stage_test.cpp" "$here/../body_places.cpp" \
    "$here/../body_regions.cpp" -o "$out/body-places-stage"
"$out/body-places-stage" "$here/data" "$out/body-places-mods"

# Mods' body parts on the figure of the game's character preview (preview_parts.cpp), with the newest client's offsets
python3 -I - "$here/../../../../sigdb/builds/client" > "$out/preview_parts_constants.inc" <<'PY'
import json, pathlib, sys
builds = [json.loads(p.read_text()) for p in pathlib.Path(sys.argv[1]).glob("*.json")]
constants = max(builds, key=lambda b: int(b.get("steam_build") or 0))["constants"]
for name, value in sorted(constants.items()):
    if name.startswith(("preview/", "ui/selection_preview.", "body/slot.", "body/color_map.")):
        print(f'{{"{name}", {int(str(value), 0)}}},')
PY
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -pthread -I"$here/stubs" -I"$out" \
    -I"$abi" -I"$here/.." "$here/preview_parts_test.cpp" "$here/../preview_parts.cpp" "$here/../preview_subject.cpp" -o "$out/preview-parts"
"$out/preview-parts"
"$out/preview-parts" prefix
"$out/preview-parts" update

# Body shapes (char-1b-body, body_scale_core.h): table, owner rows, drawn scale, label copies; lock-free reads under TSan
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -pthread \
    -I"$abi" -I"$here/.." "$here/body_scale_test.cpp" -o "$out/body-scale-asan"
"$out/body-scale-asan"
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=thread -pthread \
    -I"$abi" -I"$here/.." "$here/body_scale_test.cpp" -o "$out/body-scale-tsan"
"$out/body-scale-tsan" --threads-only

# The soles of a shaped body against the ground (body_feet_test.sh)
KILN_OUT=$KILN_OUT bash "$here/body_feet_test.sh"

# Body physics (char-1b2-body, kiln.internal.body_physics + body_physics_core.h): C11 ABI, colliders/step/camera math,
# reset-pending lifecycle, and proven-interleaving lock-free concurrency under ASan/UBSan and TSan
"$cc" -std=c11 -Wall -Wextra -Werror -pedantic -I"$abi" "$here/body_physics_abi_test.c" -o "$out/body-physics-abi-test"
"$out/body-physics-abi-test"
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -pthread \
    -I"$abi" -I"$here/.." "$here/body_physics_test.cpp" -o "$out/body-physics-asan"
"$out/body-physics-asan"
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=thread -pthread \
    -I"$abi" -I"$here/.." "$here/body_physics_test.cpp" -o "$out/body-physics-tsan"
"$out/body-physics-tsan" --threads-only

# Held items on an unevenly scaled body (body-width-attach, body_attach_core.h): the game's slot split rebuilt, its drift
# with unequal holder axes, Kiln's split (none), byte-identical uniform slots, the scan plan
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -pthread \
    -I"$abi" -I"$here/.." "$here/body_attach_test.cpp" -o "$out/body-attach-asan"
"$out/body-attach-asan"

# Body-slot head-shape masks (Jaw01..Jaw16 on EyeBrow and body slots 0..body_last, body_masks_core.h)
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -pthread \
    -I"$abi" -I"$here/.." "$here/body_masks_test.cpp" -o "$out/body-masks-asan"
"$out/body-masks-asan"

# Bone clips (bone_clip_core.h): the .kbclip reader against cut and lying files, sampling and blending
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -pthread \
    -I"$abi" -I"$here/.." "$here/bone_clip_test.cpp" -o "$out/bone-clip-asan"
"$out/bone-clip-asan"

# Bones of a mod's own (own_pose_core.h): sets, the extra pose's lifetime against a fake game, motion on top, where a
# bone is; the lookups of other threads against the pose stage under TSan
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -pthread \
    -I"$abi" -I"$here/.." "$here/own_pose_test.cpp" -o "$out/own-pose-asan"
"$out/own-pose-asan"
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=thread -pthread \
    -I"$abi" -I"$here/.." "$here/own_pose_test.cpp" -o "$out/own-pose-tsan"
"$out/own-pose-tsan" --threads-only
# The bone layer on the player's own bones (bone_layer_core.h, body_proportions_core.h): which evaluation it acts in, what it
# never touches, clips and turns by code, lengths and thickness; its published tables read while written under TSan
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -pthread \
    -I"$abi" -I"$here/.." "$here/bone_layer_test.cpp" -o "$out/bone-layer-asan"
"$out/bone-layer-asan"
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=thread -pthread \
    -I"$abi" -I"$here/.." "$here/bone_layer_test.cpp" -o "$out/bone-layer-tsan"
"$out/bone-layer-tsan" --threads-only
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -pthread \
    -I"$abi" -I"$here/.." "$here/body_proportions_test.cpp" -o "$out/body-proportions-asan"
"$out/body-proportions-asan"
# The rows the managed side hands over (data/bone_rows.txt) and those it is handed (bone_drawn_rows.txt), byte for byte: the
# managed tests BoneSeamTests.cs and BoneRowBytesTests.cs read the same two files
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -pthread \
    -I"$abi" -I"$here/.." "$here/bone_rows_test.cpp" -o "$out/bone-rows"
"$out/bone-rows" "$here/data/bone_rows.txt" "$here/data/bone_drawn_rows.txt"
# Both bone services as they ship in one made-up client, and the readers of mods' bone files over the cook's (bone_service_test.sh)
KILN_OUT=$KILN_OUT bash "$here/bone_service_test.sh"

# The breeze on swinging lines: the core against the game's step, the service against fake core services (line_wind_test.sh)
KILN_OUT=$KILN_OUT bash "$here/line_wind_test.sh"

# The whole service in a game's start order: what on_ready decides before kiln.world's has run (ready_test.sh)
KILN_OUT=$KILN_OUT bash "$here/ready_test.sh"

echo "visuals-tests: PASS (C11 ABI + model refs + attachments + body shapes + body physics + held items + body masks + start order + ASan/UBSan + TSan)"

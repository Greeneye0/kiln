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

# Body shapes (char-1b-body, body_scale_core.h): table, owner rows, drawn scale, label copies; lock-free reads under TSan
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -pthread \
    -I"$abi" -I"$here/.." "$here/body_scale_test.cpp" -o "$out/body-scale-asan"
"$out/body-scale-asan"
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=thread -pthread \
    -I"$abi" -I"$here/.." "$here/body_scale_test.cpp" -o "$out/body-scale-tsan"
"$out/body-scale-tsan" --threads-only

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

# The whole service in a game's start order: what on_ready decides before kiln.world's has run (ready_test.sh)
KILN_OUT=$KILN_OUT bash "$here/ready_test.sh"

echo "visuals-tests: PASS (C11 ABI + model refs + attachments + body shapes + body physics + held items + start order + ASan/UBSan + TSan)"

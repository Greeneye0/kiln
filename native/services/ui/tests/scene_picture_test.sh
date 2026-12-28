#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# A game picture kept for the game's own passes (scene_picture_core.h): the logic over a fake game, no engine.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:=$here/../../../build}"
out=$KILN_OUT/scene-picture-test
mkdir -p "$out"
g++ -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/../../../core/abi" "$here/scene_picture_test.cpp" -o "$out/scene_picture_test"
"$out/scene_picture_test"
# The same over the real scene_picture.cpp: its link to the game comes and goes.
g++ -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/stubs" -I"$here/../../../core/abi" -I"$here/../../../third_party/imgui/vulkan-headers/include" \
    "$here/scene_picture_glue_test.cpp" -o "$out/scene_picture_glue_test"
"$out/scene_picture_glue_test"

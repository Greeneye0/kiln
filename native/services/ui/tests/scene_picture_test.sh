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

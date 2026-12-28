#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../../build}/subsurface-mark-test
mkdir -p "$out"
g++ -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -fno-sanitize-recover=all \
    "$here/subsurface_mark_test.cpp" "$here/../subsurface_mark.cpp" -o "$out/mark"
"$out/mark" "$out/fixture.spv"
if command -v spirv-val >/dev/null; then
    spirv-val --target-env vulkan1.3 --scalar-block-layout "$out/fixture.spv"
    echo "subsurface_mark: spirv-val passed"
else
    echo "SKIP subsurface_mark validator (no spirv-val)"
fi
if [[ -n ${KILN_GAME:-} ]]; then
    python3 -I "$here/subsurface_mark_game_test.py"
else
    echo "SKIP subsurface mark on the game's shaders (set KILN_GAME)"
fi

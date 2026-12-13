#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# The appearance lane's native UI tests (api-appearance G and S, 0.2.0-dev.33), the part of run.sh they touch: kiln.preview's
# lifetime core, its engine backend over fakes with ui.character_preview's and ui.character_preview.entity's rows, invisible
# players' client side, and the local silhouette's rules. Linux host only: no game, GPU or Wine.
#   KILN_OUT=<dir> native/services/ui/tests/appearance_test.sh
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:=$here/../../../build}"
export KILN_OUT
out=$KILN_OUT/ui-host-test
mkdir -p "$out"
vkh=$here/../../../third_party/imgui/vulkan-headers/include
flags=(-std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=address,undefined '-D__declspec(x)=' -I"$here/../../../core/abi"
       -I"$here/../../../core/src" -I"$here/../../../third_party" -I"$here/stubs" -I"$vkh")
echo "== character_preview_test"
g++ "${flags[@]}" "$here/character_preview_test.cpp" "$here/../../../core/src/services/game_functions_core.cpp" -o "$out/character_preview_test"
"$out/character_preview_test"
echo "== character_preview_backend_test"
g++ "${flags[@]}" "$here/character_preview_backend_test.cpp" "$here/../../../core/src/services/game_functions_core.cpp" \
    -o "$out/character_preview_backend_test"
"$out/character_preview_backend_test"
echo "== self_invisible_test"
bash "$here/self_invisible_test.sh"
if [[ -f $here/local_silhouette_test.cpp ]]; then
    echo "== local_silhouette_test"
    g++ "${flags[@]}" "$here/local_silhouette_test.cpp" -o "$out/local_silhouette_test"
    "$out/local_silhouette_test"
fi
echo "appearance: all checks passed"

#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Focused outline/append-only render ABI suites: no game, GPU or Wine. --outline-only runs just the shape logic.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:?set KILN_OUT to an artifact directory}"
mkdir -p "$KILN_OUT"
flags=(-std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=address,undefined -fno-sanitize-recover=undefined)
g++ "${flags[@]}" -I"$here/../../../third_party" -I"$here/../../../core/abi" "$here/outline_test.cpp" -o "$KILN_OUT/outline_test"
"$KILN_OUT/outline_test"
# the outline service's stage against a stand-in game (outline_stage_test.cpp), one scenario per process
g++ -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=address,undefined -fno-sanitize-recover=undefined '-D__declspec(x)=' \
    -I"$here/../../../core/abi" -I"$here/stubs" -I"$here/.." -I"$here/../../../third_party" "$here/outline_stage_test.cpp" \
    -o "$KILN_OUT/outline_stage_test"
failed=()
mkdir -p "$KILN_OUT/outline-off"
echo '{"ui":{"outlines":"off"}}' > "$KILN_OUT/outline-off/kiln.json"
(cd "$KILN_OUT/outline-off" && "$KILN_OUT/outline_stage_test" off) || failed+=(off)
for scenario in drawn moved_only posed_only stopped colours other_tool prelit idle shared_none shared_first shared_late shared_four copy copy_dies copy_world_end copy_fault copy_reentry copy_bind_fault copy_remove_fault copy_health_fault; do
    "$KILN_OUT/outline_stage_test" "$scenario" 2>"$KILN_OUT/outline-$scenario.log" || { failed+=("$scenario"); tail -n 4 "$KILN_OUT/outline-$scenario.log"; }
done
if ((${#failed[@]})); then echo "outline stage: FAILED: ${failed[*]}"; exit 1; fi
[[ ${1:-} != --outline-only ]] || exit 0
# the signatures of the four colours and the living copies on the static client copies
PYTHONDONTWRITEBYTECODE=1 python3 -I "$here/outline_sigdb_test.py"
g++ "${flags[@]}" -I"$here/../../../core/abi" "$here/text_style_test.cpp" -o "$KILN_OUT/text_style_test"
"$KILN_OUT/text_style_test"
imgui=$here/../../../third_party/imgui
objs=()
for f in imgui imgui_draw imgui_tables imgui_widgets; do
    g++ "${flags[@]}" -w -I"$imgui" -c "$imgui/$f.cpp" -o "$KILN_OUT/$f.o"
    objs+=("$KILN_OUT/$f.o")
done
g++ "${flags[@]}" -I"$here/stubs" -I"$here/../../../core/abi" -I"$imgui" -I"$imgui/vulkan-headers/include" "$here/render_host_test.cpp" \
    "${objs[@]}" -o "$KILN_OUT/render_host_test"
"$KILN_OUT/render_host_test"

#!/usr/bin/env bash
# kiln.ui's window_state slot and the Dear ImGui behaviour Kiln.Ui's window docking relies on (GitHub issue 149):
# window_state_test.cpp on a headless ImGui context, ASan/UBSan. Also Kiln.Ui's table columns (0.2.0-dev.33, issue 276):
# window_table_test.cpp, the column flags UiDraw.BeginTable passes and kiln.ui.blocks' table_header_label.
# window_title_test.cpp covers dynamic caption clipping and the muted note boundary.
# window_placement_test.cpp checks the hidden first frame of a content-sized window.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:=$here/../../../build}"
out=$KILN_OUT/ui-host-test
mkdir -p "$out"
imgui=$here/../../../third_party/imgui
objs=()
for f in imgui imgui_draw imgui_tables imgui_widgets; do
    [[ $out/$f.o -nt $imgui/$f.cpp ]] || g++ -std=c++20 -O1 -g -w -fsanitize=address,undefined -I"$imgui" -c "$imgui/$f.cpp" -o "$out/$f.o"
    objs+=("$out/$f.o")
done
g++ -std=c++20 -O1 -g -Wall -Wextra -Wno-unused-function -fsanitize=address,undefined -I"$here/../../../core/abi" -I"$imgui" \
    "$here/window_state_test.cpp" "${objs[@]}" -o "$out/window_state_test"
"$out/window_state_test"
g++ -std=c++20 -O1 -g -Wall -Wextra -Wno-unused-function -fsanitize=address,undefined -I"$here/../../../core/abi" -I"$imgui" \
    "$here/window_table_test.cpp" "${objs[@]}" -o "$out/window_table_test"
"$out/window_table_test"
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -I"$here/../../../core/abi" \
    "$here/window_title_test.cpp" -o "$out/window_title_test"
"$out/window_title_test"
g++ -std=c++20 -O1 -g -Wall -Wextra -Wno-unused-function -fsanitize=address,undefined -I"$here/../../../core/abi" -I"$imgui" \
    "$here/window_placement_test.cpp" "${objs[@]}" -o "$out/window_placement_test"
"$out/window_placement_test"

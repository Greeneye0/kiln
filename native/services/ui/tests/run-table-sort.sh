#!/usr/bin/env bash
# kiln.ui's table_sort_specs slot, the sort Kiln.Ui's ui.TableSort() reads (sortable table headers, kiln#392):
# table_sort_test.cpp on a headless ImGui context with real header clicks, ASan/UBSan.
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
    "$here/table_sort_test.cpp" "${objs[@]}" -o "$out/table_sort_test"
"$out/table_sort_test"

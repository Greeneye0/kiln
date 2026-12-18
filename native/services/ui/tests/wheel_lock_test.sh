#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# A slider's mouse wheel against Dear ImGui's own wheel (slider_wheel.h, 0.2.0-dev.33.17): wheel_lock_test.cpp on a
# headless ImGui context, ASan/UBSan. Host only, no game, GPU or Wine.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:=$here/../../../build}"
out=$KILN_OUT/ui-wheel-lock-test
mkdir -p "$out"
imgui=$here/../../../third_party/imgui
objs=()
for f in imgui imgui_draw imgui_tables imgui_widgets; do
    [[ $out/$f.o -nt $imgui/$f.cpp ]] || g++ -std=c++20 -O1 -g -w -fsanitize=address,undefined -I"$imgui" -c "$imgui/$f.cpp" -o "$out/$f.o" &
done
wait
for f in imgui imgui_draw imgui_tables imgui_widgets; do objs+=("$out/$f.o"); done
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -fno-sanitize-recover=all -I"$here/../../../core/abi" -I"$imgui" \
    "$here/wheel_lock_test.cpp" "${objs[@]}" -o "$out/wheel_lock_test"
"$out/wheel_lock_test"

#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.ui's image calls in the real style.cpp on a headless ImGui context over the render harness's glue
# (style_image_test.cpp says what it proves). No game, GPU or Wine.
#   style_image_test.sh [--tsan] [residency|race]   ASan/UBSan by default; --tsan for ThreadSanitizer
#   style_image_test.sh --tsan --race-only --at REV race   the off-frame case alone over REV's style.cpp and game_art.cpp
#                                                           (git; the red run against the registry before this one)
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
native=$(cd "$here/../../.." && pwd)
: "${KILN_OUT:=$native/build}"
ui=$native/services/ui
imgui=$native/third_party/imgui
san=(-fsanitize=address,undefined -fno-sanitize-recover=undefined) tag=asan defs=() at=
while (($#)); do
  case $1 in
    --tsan) san=(-fsanitize=thread) tag=tsan; shift ;;
    --race-only) defs=(-DKILN_STYLE_RACE_ONLY); tag=$tag-race; shift ;;
    --at) at=$2; shift 2 ;;
    *) break ;;
  esac
done
b=$KILN_OUT/ui-style-image-test/$tag
mkdir -p "$b"
cxx=(g++ -std=c++20 -O1 -g -pthread "${san[@]}")
for f in imgui imgui_draw imgui_tables imgui_widgets; do
  "${cxx[@]}" -w -I"$imgui" -c "$imgui/$f.cpp" -o "$b/$f.o" &
done
for f in bc7decomp rgbcx; do
  "${cxx[@]}" -O2 -w -c "$native/third_party/bc7enc/$f.cpp" -o "$b/$f.o" &
done
wait
inc=(-I"$ui/tests/stubs" -I"$ui" -I"$native/core/abi" -I"$imgui" -I"$native/third_party" -I"$native/services"
     -I"$ui/tests/render_harness" -I"$imgui/vulkan-headers/include")
warn=(-Wall -Wextra -Wno-unused-parameter -Wno-unused-function)
# the same kiln.ui sources as the render harness; with --at, style.cpp and game_art.cpp as they were at REV
srcs=()
for f in style theme window_skin game_art ui_scale render widgets_core widgets_list; do srcs+=("$ui/$f.cpp"); done
if [[ -n $at ]]; then
  mkdir -p "$b/at"
  for f in style game_art; do git -C "$native" show "$at:native/services/ui/$f.cpp" > "$b/at/$f.cpp"; done
  srcs[0]=$b/at/style.cpp srcs[3]=$b/at/game_art.cpp
  tag="$tag at $(git -C "$native" rev-parse --short=12 "$at")"
fi
for s in "${srcs[@]}"; do
  "${cxx[@]}" "${warn[@]}" "${inc[@]}" -c "$s" -o "$b/$(basename "$s" .cpp).o" &
done
wait
"${cxx[@]}" "${warn[@]}" "${inc[@]}" "${defs[@]}" "$here/style_image_test.cpp" "$b"/*.o -o "$b/style_image_test"
echo "style_image_test: built ($tag)"
TSAN_OPTIONS="halt_on_error=1 ${TSAN_OPTIONS:-}" "$b/style_image_test" "$@"

#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# From a second view's settings to the game's records and back (second_view_scene.h), and the same through second_view.cpp's own
# links over a stand-in of the renderer (second_view_glue_test.cpp): no game or device.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../../build}/second-view-scene-test
mkdir -p "$out"
flags=(-std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=address,undefined -fno-sanitize-recover=undefined
    -I"$here/stubs" -I"$here/../../../core/abi" -I"$here/../../../third_party/imgui" -I"$here/../../../third_party/imgui/vulkan-headers/include")
for name in second_view_scene_test second_view_glue_test; do
    "${CXX:-g++}" "${flags[@]}" "$here/$name.cpp" -o "$out/$name"
    "$out/$name" || bad=1
done
for fault in viewCreate sceneBind sceneTick sceneReady sceneEnvironment viewUpdate terrainRequest viewQuiet viewDestroy content; do
    "$out/second_view_glue_test" "$fault" || bad=1
done
exit "${bad:-0}"

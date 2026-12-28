#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# From a second view's settings to the game's records and back (second_view_scene.h): no game or device.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../../build}/second-view-scene-test
mkdir -p "$out"
"${CXX:-g++}" -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/stubs" -I"$here/../../../core/abi" "$here/second_view_scene_test.cpp" -o "$out/second_view_scene_test"
"$out/second_view_scene_test"

#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Memory for a second view of the world (scene_memory.h): no game or device. Once more with the thread checker.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../../build}/scene-memory-test
mkdir -p "$out"
for kind in address,undefined thread; do
    "${CXX:-g++}" -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize="$kind" -fno-sanitize-recover=all \
        -I"$here/../../../core/abi" "$here/scene_memory_test.cpp" -o "$out/scene_memory_test-${kind%%,*}"
    "$out/scene_memory_test-${kind%%,*}"
done

#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# The life, lens, size and rate of a second view of the world (second_view_core.h): no game or device.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../../build}/second-view-test
mkdir -p "$out"
"${CXX:-g++}" -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/stubs" -I"$here/../../../core/abi" "$here/second_view_test.cpp" -o "$out/second_view_test"
"$out/second_view_test"

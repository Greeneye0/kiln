#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Room for a second view of the world, made while the game starts (view_reserve.h, scene_ledger.h): no game or device.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../../build}/view-reserve-test
mkdir -p "$out"
"${CXX:-g++}" -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/stubs" -I"$here/../../../core/abi" -I"$here/../../../third_party" "$here/view_reserve_test.cpp" -o "$out/view_reserve_test"
"$out/view_reserve_test"

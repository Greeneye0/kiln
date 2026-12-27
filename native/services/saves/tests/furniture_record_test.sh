#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Furniture that holds items in the game's save records: bytes only, on the host; no Wine or game.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../../build}/saves-host-tests
mkdir -p "$out"
g++ -std=c++20 -O1 -g -fsanitize=address,undefined -fno-sanitize-recover=undefined -Wall -Wextra -Werror \
    "$here/furniture_record_test.cpp" -o "$out/furniture_record_test"
"$out/furniture_record_test"

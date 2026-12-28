#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# What a second view is drawn into (view_target_core.h): the logic over a fake game, no engine.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:=$here/../../../build}"
out=$KILN_OUT/view-target-test
mkdir -p "$out"
g++ -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/../../../core/abi" "$here/view_target_test.cpp" -o "$out/view_target_test"
"$out/view_target_test"

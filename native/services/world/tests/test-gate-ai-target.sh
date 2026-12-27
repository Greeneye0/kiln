#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln-suite: off (run by services/world/tests/world_host_test.sh)
# Owned ai.target backend over the real codec and pair executor, without Wine or game memory.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../../build}/world-host-test
mkdir -p "$out"
cxx=${CXX:-$(command -v clang++ || command -v g++)}
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -pthread -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/../../../core/abi" -I"$here/../../../core/src" -I"$here/../../../third_party" \
    "$here/gate_ai_target_test.cpp" -o "$out/gate_ai_target_test"
"$out/gate_ai_target_test"

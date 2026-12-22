#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Synthetic, process-local actions only. No executable lookup, patches or catalog publication.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../build}/core-tests
mkdir -p "$out"
# clang, not the runners' CXX=g++. With either, a std::latch wait that ends inside libstdc++ 16 is invisible to ThreadSanitizer,
# so these tests wait through latch_wait.h
cxx=${KILN_CLANGXX:-clang++}
for mode in address,undefined thread; do
    echo "== community observation test ($mode)"
    "$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -pthread -fsanitize="$mode" -fno-sanitize-recover=undefined \
        -I"$here/../abi" -I"$here/../src" -I"$here/../../third_party" \
        "$here/community_observations_test.cpp" "$here/community_actions_test.cpp" \
        "$here/../src/services/game_functions_core.cpp" -o "$out/observation-test-$mode"
    TSAN_OPTIONS="halt_on_error=1 second_deadlock_stack=1 ${TSAN_OPTIONS:-}" "$out/observation-test-$mode"
done

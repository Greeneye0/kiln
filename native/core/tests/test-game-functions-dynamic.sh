#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Host test of unified dynamic community functions in GameFunctionsCore (ASan+UBSan and TSan).
#   native/core/tests/test-game-functions-dynamic.sh
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../build}/core-tests
mkdir -p "$out"
cxx=${CXX:-$(command -v clang++ || command -v g++)}
srcs=(
    "$here/game_functions_dynamic_test.cpp"
    "$here/../src/services/game_functions_core.cpp"
)
inc=(
    -I"$here/../abi"
    -I"$here/../src"
    -I"$here/../../third_party"
)

echo "== game-functions-dynamic-test (ASan + UBSan)"
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -pthread -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    "${inc[@]}" -o "$out/game_functions_dynamic_test_asan" "${srcs[@]}"
"$out/game_functions_dynamic_test_asan"

echo "== game-functions-dynamic-test (TSan)"
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -pthread -fsanitize=thread \
    "${inc[@]}" -o "$out/game_functions_dynamic_test_tsan" "${srcs[@]}"
TSAN_OPTIONS="halt_on_error=1 second_deadlock_stack=1 ${TSAN_OPTIONS:-}" "$out/game_functions_dynamic_test_tsan"

#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Host + ThreadSanitizer test suite for native mod hot reload (native/core/src/native_reload.h, hot_reload_core.h).
# Runs native_reload_test under ASan+UBSan and under ThreadSanitizer (halt_on_error=1 second_deadlock_stack=1).
#   native/core/tests/test-native-reload.sh
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../build}/core-tests
mkdir -p "$out"
cxx=${CXX:-$(command -v clang++ || command -v g++)}

echo "== native_reload_test (ASan+UBSan)"
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -pthread -fsanitize=address,undefined \
    -I"$here/../abi" -I"$here/../src" -o "$out/native_reload_asan" "$here/native_reload_test.cpp"
"$out/native_reload_asan"

echo "== native_reload_test (TSan)"
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -pthread -fsanitize=thread \
    -I"$here/../abi" -I"$here/../src" -o "$out/native_reload_tsan" "$here/native_reload_test.cpp"
TSAN_OPTIONS="halt_on_error=1 second_deadlock_stack=1 ${TSAN_OPTIONS:-}" "$out/native_reload_tsan"

#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Host tests for kiln.ui.native (native_pass_core.h): ASan/UBSan + TSan + native callback vs recorded-list benchmark.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:=$here/../../../build}"
out=$KILN_OUT/native-pass-test
mkdir -p "$out"

g++ -std=c++20 -O2 -g -Wall -Wextra -Werror -pthread -fsanitize=address,undefined \
    -I"$here/../../../core/abi" -I"$here/.." \
    "$here/native_pass_test.cpp" -o "$out/native_pass_test"
"$out/native_pass_test"

g++ -std=c++20 -O1 -g -Wall -Wextra -Werror -pthread -fsanitize=thread \
    -I"$here/../../../core/abi" -I"$here/.." \
    "$here/native_pass_test.cpp" -o "$out/native_pass_tsan_test"
TSAN_OPTIONS=halt_on_error=1 "$out/native_pass_tsan_test"

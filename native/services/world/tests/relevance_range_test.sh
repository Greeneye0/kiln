#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.world.relevance's portable core (relevance_range_core.h) on the host under ASan/UBSan and ThreadSanitizer.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../../build}/world-host-test
mkdir -p "$out"
cxx=${CXX:-$(command -v g++ || command -v clang++)}

echo "== relevance-range-test (ASan/UBSan)"
"$cxx" -std=c++20 -O1 -g -pthread -Wall -Wextra -Werror -DKILN_RELEVANCE_TEST_HOOKS -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/../../../core/abi" -o "$out/relevance_range_test_asan" "$here/relevance_range_test.cpp"
"$out/relevance_range_test_asan"

echo "== relevance-range-test (TSan)"
"$cxx" -std=c++20 -O1 -g -pthread -Wall -Wextra -Werror -DKILN_RELEVANCE_TEST_HOOKS -fsanitize=thread \
    -I"$here/../../../core/abi" -o "$out/relevance_range_test_tsan" "$here/relevance_range_test.cpp"
TSAN_OPTIONS=halt_on_error=1:exitcode=66 "$out/relevance_range_test_tsan"

#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Host tests for 33.10 Lane C structural tick perf (PostGates, ImpactControlWatcher, tick.cpp/api.cpp wiring)
# under ASan/UBSan and TSan:
#   native/core/tests/test-tick-structural.sh
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../build}/core-tests
mkdir -p "$out"
cxx=${CXX:-$(command -v clang++ || command -v g++)}
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -pthread -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/../abi" -I"$here/../src" -o "$out/tick_structural_test" "$here/tick_structural_test.cpp"
"$out/tick_structural_test" "$here/../src/tick.cpp" "$here/../src/api.cpp"
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -pthread -fsanitize=thread \
    -I"$here/../abi" -I"$here/../src" -o "$out/tick_structural_tsan_test" "$here/tick_structural_test.cpp"
TSAN_OPTIONS=halt_on_error=1 "$out/tick_structural_tsan_test" "$here/../src/tick.cpp" "$here/../src/api.cpp"

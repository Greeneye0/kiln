#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Host unit + TSan test for core off-tick control-file polling (src/tick_control.h) and lazy WaitWorldJobs
# gating (src/tick_post.h, src/tick_post_internal.h):
#   native/core/tests/test-tick-structural.sh
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../build}/core-tests
mkdir -p "$out" "$out/tick-ctl-asan" "$out/tick-ctl-tsan"
cxx=${CXX:-$(command -v clang++ || command -v g++)}

# Headers must compile standalone.
for h in tick_control.h tick_post_internal.h tick_post.h; do
    echo "#include \"$h\"" | "$cxx" -std=c++20 -Wall -Wextra -I"$here/../abi" -I"$here/../src" -fsyntax-only -x c++ -
done

# ASan/UBSan run
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/../abi" -I"$here/../src" -o "$out/tick_structural_test" "$here/tick_structural_test.cpp"
ASAN_OPTIONS=detect_leaks=0 "$out/tick_structural_test" "$out/tick-ctl-asan" "$here/../src/tick.cpp" "$here/../src/api.cpp"

# TSan run (thread teardown, concurrent readers, concurrent PostGates updates)
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=thread \
    -I"$here/../abi" -I"$here/../src" -o "$out/tick_structural_test_tsan" "$here/tick_structural_test.cpp"
TSAN_OPTIONS=halt_on_error=1 "$out/tick_structural_test_tsan" "$out/tick-ctl-tsan" "$here/../src/tick.cpp" "$here/../src/api.cpp"

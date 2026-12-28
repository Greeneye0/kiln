#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.gather's portable core (gather_core.h, gather_mark.h) on the host under ASan/UBSan and ThreadSanitizer.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../../build}/items-host-test
mkdir -p "$out"
cxx=${CXX:-$(command -v g++ || command -v clang++)}

echo "== gather-core-test (ASan/UBSan)"
"$cxx" -std=c++20 -O1 -g -pthread -Wall -Wextra -Werror -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/../../../core/abi" -o "$out/gather_core_test_asan" "$here/gather_core_test.cpp"
"$out/gather_core_test_asan"

echo "== gather-core-test (TSan)"
"$cxx" -std=c++20 -O1 -g -pthread -Wall -Wextra -Werror -fsanitize=thread \
    -I"$here/../../../core/abi" -o "$out/gather_core_test_tsan" "$here/gather_core_test.cpp"
TSAN_OPTIONS=halt_on_error=1:exitcode=66 setarch "$(uname -m)" -R "$out/gather_core_test_tsan"

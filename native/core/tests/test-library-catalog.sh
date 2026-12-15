#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../build}/core-tests
mkdir -p "$out"
cxx=${CXX:-$(command -v clang++ || command -v g++)}
for mode in address,undefined thread; do
    echo "== library catalog test ($mode)"
    "$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -pthread -fsanitize="$mode" -fno-sanitize-recover=undefined \
        -I"$here/../abi" -I"$here/../src" -I"$here/../../third_party" \
        "$here/library_catalog_test.cpp" "$here/../src/services/game_functions_core.cpp" -o "$out/library-catalog-$mode"
    TSAN_OPTIONS="halt_on_error=1 second_deadlock_stack=1 ${TSAN_OPTIONS:-}" "$out/library-catalog-$mode"
done
echo "== library catalog test (warmed locks)"
"$cxx" -std=c++20 -O2 -Wall -Wextra -Werror -pthread -DKILN_CATALOG_LOCKS -Wl,--wrap=pthread_mutex_lock \
    -I"$here/../abi" -I"$here/../src" -I"$here/../../third_party" \
    "$here/library_catalog_test.cpp" "$here/../src/services/game_functions_core.cpp" -o "$out/library-catalog-locks"
"$out/library-catalog-locks"

#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Host test of tick-stats.jsonl's line and the parts of Pre and Post it reports (src/tick_stats.h, since 0.2.0-dev.29),
# native hold attribution / last_slow (src/tick_hold.h, src/tickstats_internal.h v2), and tick.cpp's use of them, with
# ASan/UBSan and ThreadSanitizer:
#   native/core/tests/test-tick-stats.sh
# Build output: $KILN_OUT/core-tests (KILN_OUT default native/build).
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../build}/core-tests
mkdir -p "$out"
cxx=${CXX:-$(command -v clang++ || command -v g++)}
# Headers must compile standalone.
for h in tick_hold.h tick_corrections.h tickstats_internal.h; do
    echo "#include \"$h\"" | "$cxx" -std=c++20 -Wall -Wextra -Werror -I"$here/../abi" -I"$here/../src" -fsyntax-only -x c++ -
done
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/../abi" -I"$here/../src" -o "$out/tick_stats_test" "$here/tick_stats_test.cpp" "$here/../src/tasks_stats.cpp"
"$out/tick_stats_test" "$here/../src/tick.cpp"
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=thread \
    -I"$here/../abi" -I"$here/../src" -o "$out/tick_stats_tsan_test" "$here/tick_stats_test.cpp" "$here/../src/tasks_stats.cpp"
TSAN_OPTIONS="halt_on_error=1 ${TSAN_OPTIONS:-}" "$out/tick_stats_tsan_test" "$here/../src/tick.cpp"

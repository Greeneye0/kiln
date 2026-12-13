#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Streaming cell coverage (33.x, api-geometry): cell_coverage_core.h on the host (no game, no Wine), plus the
# kiln_queries.h records in C11. Run: bash native/services/queries/tests/cell_coverage_test.sh (KILN_OUT optional).
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-/tmp/kiln-cell-coverage-test}/cell-coverage
mkdir -p "$out"
"${CXX:-g++}" -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/../../../core/abi" -I"$here/.." "$here/cell_coverage_test.cpp" -o "$out/cell-coverage"
"$out/cell-coverage"
printf '#include "services/kiln_queries.h"\n_Static_assert(sizeof(KilnQueryCoverage) == 32, "coverage");\nint main(void){return 0;}\n' >"$out/abi.c"
"${CC:-gcc}" -std=c11 -Wall -Wextra -Werror -I"$here/../../../core/abi" "$out/abi.c" -o "$out/abi-c"
echo "cell coverage: PASS"

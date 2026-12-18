#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.build's growth of the water heaps, the world's and a player's display (water_store_dynamic.h over the shared
# engine, voxel_store_dynamic.h) on the host: no game, no Wine; ASan+UBSan, then TSan. The sigdb halves are
# water_store_dynamic_sigdb_test.py and water_display_dynamic_sigdb_test.py (they need the exes).
#   native/services/build/tests/water_store_dynamic_test.sh   Output: $KILN_OUT/build-water-store (default /tmp/kiln-build-tests).
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:=/tmp/kiln-build-tests}"
out=$KILN_OUT/build-water-store
mkdir -p "$out"
cxx=${CXX:-g++}
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -pthread -fsanitize=address,undefined -fno-sanitize-recover=all \
    "$here/water_store_dynamic_test.cpp" -o "$out/water-store-test"
"$out/water-store-test"
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -pthread -fsanitize=thread \
    "$here/water_store_dynamic_test.cpp" -o "$out/water-store-test-tsan"
TSAN_OPTIONS=halt_on_error=1:exitcode=66 setarch "$(uname -m)" -R "$out/water-store-test-tsan"

#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.build's view of the water simulation's sleeping chunks (water_wake.h) on the host: no game, no Wine; ASan+UBSan.
# The sigdb half is water_wake_sigdb_test.py (it needs the exes).
#   native/services/build/tests/water_wake_test.sh   Output: $KILN_OUT/build-water-wake (default /tmp/kiln-build-tests).
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:=/tmp/kiln-build-tests}"
out=$KILN_OUT/build-water-wake
mkdir -p "$out"
"${CXX:-g++}" -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -fno-sanitize-recover=all \
    "$here/water_wake_test.cpp" -o "$out/water-wake-test"
"$out/water-wake-test"

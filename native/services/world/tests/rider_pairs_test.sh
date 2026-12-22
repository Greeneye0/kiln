#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-/tmp/kiln-rider-pairs-test}
mkdir -p "$out"
${CXX:-g++} -std=c++20 -Wall -Wextra -Werror -fsanitize=address,undefined \
    -I"$here/../../../core/abi" "$here/rider_pairs_test.cpp" "$here/../rider_pairs.cpp" -o "$out/rider-pairs-test"
"$out/rider-pairs-test"

#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-/tmp/kiln-rider-fall-test}
mkdir -p "$out"
${CXX:-g++} -std=c++20 -Wall -Wextra -Werror -pthread -fsanitize=address,undefined \
    -I"$here/../../../core/abi" "$here/rider_fall_test.cpp" "$here/../rider_fall.cpp" -o "$out/rider-fall-test"
"$out/rider-fall-test"
"$out/rider-fall-test" hosted

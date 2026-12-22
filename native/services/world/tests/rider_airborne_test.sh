#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-/tmp/kiln-rider-airborne-test}
mkdir -p "$out"
${CXX:-g++} -std=c++20 -Wall -Wextra -Werror -fsanitize=address,undefined \
    -I"$here/../../../core/abi" "$here/rider_airborne_test.cpp" "$here/../rider_airborne.cpp" -o "$out/rider-airborne-test"
"$out/rider-airborne-test"

#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-/tmp/kiln-rider-departures-test}
mkdir -p "$out"
${CXX:-g++} -std=c++20 -Wall -Wextra -Werror -pthread -fsanitize=address,undefined \
    -I"$here/../../../core/abi" "$here/rider_departures_test.cpp" "$here/../rider_departures.cpp" -o "$out/rider-departures-test"
"$out/rider-departures-test"

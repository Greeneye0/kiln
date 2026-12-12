#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../../build}/emf-host-test
mkdir -p "$out"
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread -ffunction-sections -fdata-sections \
    -I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" \
    -I"$here/../../../third_party" -I"$here/../../../services/players" \
    "$here/program_component_test.cpp" -Wl,--gc-sections -o "$out/program_component_test"
"$out/program_component_test"

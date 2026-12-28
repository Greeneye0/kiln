#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.internal.entry's list (src/entry.h), with ASan/UBSan: tests/entry_test.cpp. Build output: $KILN_OUT/core-tests.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../build}/core-tests
mkdir -p "$out"
"${CXX:-g++}" -std=c++20 -O1 -g -Wall -Wextra -Werror -pthread -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/../abi" -I"$here/../src" -o "$out/entry_test" "$here/entry_test.cpp"
"$out/entry_test"

#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.content: differential proof of incremental front-end adoption (registry_entries_adopt / compose_adopt) vs full
# registry::compose(), field by field including refusals and their order, on the host with ASan/UBSan.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:?set KILN_OUT}"
out=$KILN_OUT/content-tests
mkdir -p "$out"
echo "== registry-entries-adopt-test (host, sanitizers)"
g++ -std=c++20 -O1 -g -Wall -Wextra -Wno-unused-function -Wno-missing-field-initializers -D__fastcall= \
    -ffunction-sections -fdata-sections -fsanitize=address,undefined -fno-sanitize-recover=all \
    -I"$here/host" -I"$here/../../../core/abi" -I"$here/../../../third_party" \
    "$here/registry_entries_adopt_test.cpp" "$here/../registry_entries.cpp" "$here/../registry/compose.cpp" \
    "$here/../registry/ir.cpp" "$here/../registry/regmap.cpp" \
    -Wl,--gc-sections -o "$out/registry-entries-adopt-test"
ASAN_OPTIONS=detect_leaks=0 "$out/registry-entries-adopt-test"

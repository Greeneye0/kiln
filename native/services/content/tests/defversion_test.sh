#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.content: item_definition_version, what Kiln's item names ask (defversion_test.cpp: newcontent.cpp's definitions, packs and owners
# and registry_entries.cpp's registry add, no world), on the host.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:?set KILN_OUT to the build directory}"
out=$KILN_OUT/content-tests
mkdir -p "$out"
echo "== defversion-test (host)"
g++ -std=c++20 -O1 -g -Wall -Wextra -Wno-unused-function -Wno-unused-parameter -Wno-unused-variable \
    -Wno-unused-but-set-variable -Wno-type-limits -Wno-missing-field-initializers -D__fastcall= -ffunction-sections \
    -fdata-sections -fsanitize=address,undefined -fno-sanitize-recover=undefined -I"$here/host" -I"$here/.." \
    -I"$here/../../../core/abi" -I"$here/../../../third_party" "$here/defversion_test.cpp" "$here/../registry_entries.cpp" \
    "$here/../registry/ir.cpp" "$here/../registry/compose.cpp" "$here/../registry/saves.cpp" "$here/../registry/formulas.cpp" \
    "$here/../registry/regmap.cpp" "$here/../registry/report.cpp" \
    -Wl,--gc-sections -o "$out/defversion-test"
ASAN_OPTIONS=detect_leaks=0 "$out/defversion-test"

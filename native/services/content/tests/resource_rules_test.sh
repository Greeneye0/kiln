#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.content: field edits of a resource composed with the data rules (resource_rules_test.cpp), on the host: built plain and
# under AddressSanitizer/UBSan (a reader that holds an old block). RR_TODAY=1 builds the same cases over Kiln.Api's Overrides as it
# was before (the red run: it fails the cases a player can notice).
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:?set KILN_OUT to the build directory}"
out=$KILN_OUT/content-tests
mkdir -p "$out"
flags=(-std=c++20 -g -pthread -Wall -Wextra -Wno-unused-function -D__fastcall= -ffunction-sections -fdata-sections
       -I"$here/host" -I"$here/../../../core/abi" -I"$here/../../../third_party")
if [[ -n ${RR_TODAY:-} ]]; then
  g++ "${flags[@]}" -O1 -DRR_TODAY "$here/resource_rules_test.cpp" -Wl,--gc-sections -o "$out/resource-rules-today"
  "$out/resource-rules-today"
  exit
fi
g++ "${flags[@]}" -O2 "$here/resource_rules_test.cpp" -Wl,--gc-sections -o "$out/resource-rules-test"
"$out/resource-rules-test"
g++ "${flags[@]}" -O1 -fsanitize=address,undefined -fno-sanitize-recover=undefined "$here/resource_rules_test.cpp" -Wl,--gc-sections \
    -o "$out/resource-rules-test-asan"
"$out/resource-rules-test-asan"

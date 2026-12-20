#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.content's localTexts binder (../localtexts_gate.cpp) under the real Gate core, over a fake kiln.types and kiln.assets
# (localtexts_gate_test.cpp), on the host, with ASan/UBSan. localtexts_test.sh covers the table and page rules of localtexts.h.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
native=$(cd "$here/../../.." && pwd)
out=${KILN_OUT:-/tmp/kiln-content-tests}/content-tests
mkdir -p "$out"
cxx=${CXX:-$(command -v clang++ || command -v g++)}
echo "== localtexts-gate-test (host)"
"$cxx" -std=c++20 -O1 -g -fsanitize=address,undefined -fno-sanitize-recover=undefined -Wall -Wextra -Werror -pthread \
    -I"$here/host" -I"$native/core/abi" -I"$native/core/src" -I"$native/third_party" -o "$out/localtexts-gate-test" \
    "$here/localtexts_gate_test.cpp" "$native/core/src/services/gate_core.cpp" "$native/core/src/services/gate_actions_store.cpp"
"$out/localtexts-gate-test"

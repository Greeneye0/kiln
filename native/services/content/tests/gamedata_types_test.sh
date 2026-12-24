#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.content gamedata_types.cpp: lock-free TField::type(), TType::inner(), TType::resolved(), type_hash(),
# type_named(), and type_at() over hand-made reflection records, on the host (ASan/UBSan and ThreadSanitizer).
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:?set KILN_OUT to the build directory}"
out=$KILN_OUT/content-tests
mkdir -p "$out"
echo "== gamedata-types-test (host, ASan/UBSan)"
g++ -std=c++20 -O1 -g -Wall -Wextra -Wno-unused-function -Wno-missing-field-initializers -D__fastcall= \
    -ffunction-sections -fdata-sections -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/host" -I"$here/.." -I"$here/../../../core/abi" -I"$here/../../../third_party" \
    "$here/gamedata_types_test.cpp" -Wl,--gc-sections -pthread -o "$out/gamedata-types-test"
ASAN_OPTIONS=detect_leaks=0 "$out/gamedata-types-test"
echo "== gamedata-types-tsan (host, ThreadSanitizer)"
g++ -std=c++20 -O1 -g -Wall -Wextra -Wno-unused-function -Wno-missing-field-initializers -D__fastcall= \
    -ffunction-sections -fdata-sections -fsanitize=thread \
    -I"$here/host" -I"$here/.." -I"$here/../../../core/abi" -I"$here/../../../third_party" \
    "$here/gamedata_types_test.cpp" -Wl,--gc-sections -pthread -o "$out/gamedata-types-tsan"
TSAN_OPTIONS="halt_on_error=1 exitcode=66" "$out/gamedata-types-tsan"
echo "== gamedata-types-tsan-growth (host, ThreadSanitizer, initial 32 slots -> live growth)"
g++ -std=c++20 -O1 -g -Wall -Wextra -Wno-unused-function -Wno-missing-field-initializers -D__fastcall= \
    -DKC_GD_INITIAL_FAST_SLOTS=32 -ffunction-sections -fdata-sections -fsanitize=thread \
    -I"$here/host" -I"$here/.." -I"$here/../../../core/abi" -I"$here/../../../third_party" \
    "$here/gamedata_types_test.cpp" -Wl,--gc-sections -pthread -o "$out/gamedata-types-tsan-growth"
TSAN_OPTIONS="halt_on_error=1 exitcode=66" "$out/gamedata-types-tsan-growth"

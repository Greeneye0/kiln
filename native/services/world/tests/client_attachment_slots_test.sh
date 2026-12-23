#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
if [[ -n ${KILN_OUT:-} ]]; then
  out=$KILN_OUT/client-attachment-slots
else
  out=$(mktemp -d)
  trap 'rm -rf "$out"' EXIT
fi
mkdir -p "$out"
"${CXX:-g++}" -std=c++20 -O1 -g -pthread -Wall -Wextra -Werror -D__fastcall= \
    -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/../../../core/abi" -I"$here/../../../core/src" -I"$here/../../../core/src/services" -I"$here/../../../third_party" \
    "$here/client_attachment_slots_test.cpp" "$here/../client_attachment_slots.cpp" "$here/../rider_view.cpp" \
    "$here/../../../core/src/services/game_functions_core.cpp" \
    -o "$out/test_asan"
"$out/test_asan" "$here/../../../../sigdb/types"

"${CXX:-g++}" -std=c++20 -O1 -g -pthread -Wall -Wextra -Werror -D__fastcall= \
    -fsanitize=thread \
    -I"$here/../../../core/abi" -I"$here/../../../core/src" -I"$here/../../../core/src/services" -I"$here/../../../third_party" \
    "$here/client_attachment_slots_test.cpp" "$here/../client_attachment_slots.cpp" "$here/../rider_view.cpp" \
    "$here/../../../core/src/services/game_functions_core.cpp" \
    -o "$out/test_tsan"
TSAN_OPTIONS=halt_on_error=1:exitcode=66 "$out/test_tsan" "$here/../../../../sigdb/types"

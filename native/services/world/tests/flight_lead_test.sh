#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# How a flying mount leans ahead of the server on its rider's screen: the maths, then the wrap in a made-up client world, under
# ASan/UBSan and TSan.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
if [[ -n ${KILN_OUT:-} ]]; then
  out=$KILN_OUT/flight-lead
else
  out=$(mktemp -d)
  trap 'rm -rf "$out"' EXIT
fi
mkdir -p "$out"
wrap() {
  "${CXX:-g++}" -std=c++20 -O1 -g -pthread -Wall -Wextra -Werror -D__fastcall= -fsanitize="$1" -fno-sanitize-recover=all \
      -I"$here/../../../core/abi" -I"$here/../../../core/src" -I"$here/../../../core/src/services" -I"$here/../../../third_party" \
      "$here/flight_lead_wrap_test.cpp" "$here/../flight_lead.cpp" "$here/../../../core/src/services/game_functions_core.cpp" \
      -o "$out/wrap_${1%%,*}"
  TSAN_OPTIONS=halt_on_error=1:exitcode=66 "$out/wrap_${1%%,*}" "$here/../../../../sigdb/types"
}
math() {
  "${CXX:-g++}" -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -fno-sanitize-recover=all \
      "$here/flight_lead_test.cpp" -o "$out/math"
  "$out/math"
}
# Side by side: none of them needs another.
math & jobs=($!)
wrap address,undefined & jobs+=($!)
wrap thread & jobs+=($!)
failed=0
for job in "${jobs[@]}"; do wait "$job" || failed=1; done
exit "$failed"

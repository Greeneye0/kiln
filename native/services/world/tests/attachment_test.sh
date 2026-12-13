#!/usr/bin/env bash
set -euo pipefail
root=$(cd "$(dirname "$0")/../../.." && pwd)
if [[ -n ${KILN_OUT:-} ]]; then
  out=$KILN_OUT
else
  out=$(mktemp -d)
  trap 'rm -rf "$out"' EXIT
fi
mkdir -p "$out"
"${CXX:-c++}" -std=c++20 -Wall -Wextra -Werror -pedantic -pthread -I"$root/core/abi" \
  "$root/services/world/attachment_core.cpp" "$root/services/world/tests/attachment_test.cpp" -o "$out/attachment_test"
"$out/attachment_test"
"${CXX:-c++}" -std=c++20 -Wall -Wextra -Werror -pedantic -pthread -I"$root/core/abi" \
  "$root/services/world/tests/creature_visual_test.cpp" -o "$out/creature_visual_test"
"$out/creature_visual_test"
# Exercise the two tables across the worker / tick boundary.
tsan_runner=(timeout 120)
if command -v setarch >/dev/null && setarch "$(uname -m)" -R true 2>/dev/null; then
  tsan_runner+=(setarch "$(uname -m)" -R)
fi
tsan_flags=(-std=c++20 -O1 -g -Wall -Wextra -Werror -pedantic -pthread -fsanitize=thread -I"$root/core/abi")
"${CXX:-c++}" "${tsan_flags[@]}" "$root/services/world/attachment_core.cpp" \
  "$root/services/world/tests/attachment_test.cpp" -o "$out/attachment_tsan_test"
"${tsan_runner[@]}" "$out/attachment_tsan_test"
"${CXX:-c++}" "${tsan_flags[@]}" "$root/services/world/tests/creature_visual_test.cpp" -o "$out/creature_visual_tsan_test"
"${tsan_runner[@]}" "$out/creature_visual_tsan_test"

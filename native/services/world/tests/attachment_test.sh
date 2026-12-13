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
"${CXX:-c++}" -std=c++20 -Wall -Wextra -Werror -pedantic -I"$root/core/abi" \
  "$root/services/world/attachment_core.cpp" "$root/services/world/tests/attachment_test.cpp" -o "$out/attachment_test"
"$out/attachment_test"
"${CXX:-c++}" -std=c++20 -Wall -Wextra -Werror -pedantic -I"$root/core/abi" \
  "$root/services/world/tests/creature_visual_test.cpp" -o "$out/creature_visual_test"
"$out/creature_visual_test"

#!/usr/bin/env bash
# kiln.build's shape check (shapes.cpp shape_valid), cut out of the source so the test needs no game.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-/tmp/kiln-build-shapes}
mkdir -p "$out"
sed -n '/^bool shape_valid(const KilnBuildShape\* s) {/,/^}/p' "$here/../shapes.cpp" > "$out/shape_valid.inc"
[[ -s $out/shape_valid.inc ]] || { echo "shape_valid not found in shapes.cpp" >&2; exit 1; }
${CXX:-g++} -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -I"$out" -I"$here/../../../core/abi" \
  "$here/shape_valid_test.cpp" -o "$out/shape_valid_test"
"$out/shape_valid_test"

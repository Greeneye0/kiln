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

# Place a prop by GUID with the engine stubbed. Keep the real world-state note and its JSON encoding.
{
  sed -n '/^inline std::string_view sv(KilnStr/p' "$here/../internal.h"
  sed -n '/^void noted(/,/^}/p; /^nlohmann::json v3(/p; /^KilnResult place_for(/,/^}/p' "$here/../build.cpp"
} > "$out/prop_note.inc"
${CXX:-g++} -std=c++20 -O0 -g0 -Wall -Wextra -fsanitize=address,undefined -I"$out" -I"$here/../../../core/abi" \
  -I"$here/../../../third_party" "$here/prop_note_test.cpp" -o "$out/prop_note_test"
"$out/prop_note_test"

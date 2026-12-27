#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../build}/plugin-text
mkdir -p "$out"
sed -n '/^bool plugin_text(/,/^}/p; /^bool plugin_identity(/,/^}/p' "$here/../src/api.cpp" > "$out/plugin_text.inc"
# The early plugins read their identity with the same function, so a long id or version cannot refuse one there either.
grep -q 'plugin_identity(e\.info, ' "$here/../src/early_plugins.cpp" || { echo "early_plugins.cpp does not use plugin_identity" >&2; exit 1; }
"${CXX:-c++}" -std=c++20 -O1 -Wall -Wextra -I"$here/../abi" -I"$out" "$here/plugin_text_test.cpp" -o "$out/test"
"$out/test"

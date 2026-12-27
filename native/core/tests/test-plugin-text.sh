#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../build}/plugin-text
mkdir -p "$out"
sed -n '/^bool plugin_text(/,/^}/p' "$here/../src/api.cpp" > "$out/plugin_text.inc"
"${CXX:-c++}" -std=c++20 -O1 -Wall -Wextra -I"$here/../abi" -I"$out" "$here/plugin_text_test.cpp" -o "$out/test"
"$out/test"

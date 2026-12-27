#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Test the real hooks writer with a protection failure on the last committed page.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../build}/write-pages
mkdir -p "$out"
sed -n '/^bool poke(/,/^}/p' "$here/../src/services/hooks.cpp" > "$out/poke.inc"
"${CXX:-c++}" -std=c++20 -O1 -Wall -Wextra -I"$out" "$here/write_pages_test.cpp" -o "$out/write-pages"
"$out/write-pages"

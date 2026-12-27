#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../../build}/shroud-retry
mkdir -p "$out"
sed -n '/^struct FileStamp {/,/^};/p; /^FileStamp file_stamp(/,/^}/p' "$here/../src/plugin.cpp" > "$out/stamp.inc"
"${CXX:-c++}" -std=c++20 -O1 -Wall -Wextra -I"$out" "$here/retry_test.cpp" -o "$out/test"
"$out/test"

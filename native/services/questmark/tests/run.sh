#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:?}/questmark
mkdir -p "$out"
g++ -std=c++20 -Wall -Wextra -Werror -pthread -fsanitize=address,undefined -I"$here/../../../core/abi" \
    "$here/questmark_test.cpp" -o "$out/questmark_test"
"$out/questmark_test"

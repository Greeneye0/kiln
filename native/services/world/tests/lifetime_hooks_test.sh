#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
root=$here/../../..
out=${KILN_OUT:?}/lifetime-hooks
mkdir -p "$out"
printf '%s\n' '#pragma once' 'inline unsigned long long GetTickCount64() { return 123; }' > "$out/windows.h"
g++ -std=c++20 -O1 -g -Wall -Wextra -Wno-missing-field-initializers -pthread -fsanitize=address,undefined \
    -I"$out" -I"$root/core/abi" -I"$root/core/src" -I"$root/core/src/services" -I"$root/third_party" \
    "$here/lifetime_hooks_test.cpp" "$here/../lifetime_ledger.cpp" "$root/core/src/services/game_functions_core.cpp" \
    -o "$out/lifetime-hooks"
"$out/lifetime-hooks"
"$out/lifetime-hooks" hosted

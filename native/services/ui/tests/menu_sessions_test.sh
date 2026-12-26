#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out="${KILN_OUT:-$here/../../../build}/menu-sessions"
mkdir -p "$out"
g++ -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -fno-sanitize-recover=all -pthread \
    -I"$here/stubs" '-D__declspec(x)=' -I"$here/../../../core/abi" -I"$here/.." "$here/menu_sessions_test.cpp" -o "$out/test"
"$out/test"

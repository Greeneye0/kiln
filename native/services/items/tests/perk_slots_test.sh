#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../../build}/items-perks
mkdir -p "$out"
g++ -std=c++20 -O1 -g -pthread -Wall -Wextra -Werror -fsanitize=address,undefined -fno-sanitize-recover=all \
    -I"$here/../../../core/abi" "$here/perk_slots_test.cpp" "$here/../perks.cpp" -o "$out/slots"
"$out/slots"
"$out/slots" hosted

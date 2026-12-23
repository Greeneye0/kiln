#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Where a mod reads a body's slots on its own screen (../drawn_slots.h), under ASan/UBSan.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
if [[ -n ${KILN_OUT:-} ]]; then
  out=$KILN_OUT/drawn-slots
else
  out=$(mktemp -d)
  trap 'rm -rf "$out"' EXIT
fi
mkdir -p "$out"
"${CXX:-g++}" -std=c++20 -O1 -g -pthread -Wall -Wextra -Werror -D__fastcall= \
    -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/../../../core/abi" -I"$here/../../../core/src" -I"$here/../../../core/src/services" -I"$here/../../../third_party" \
    "$here/drawn_slots_test.cpp" -o "$out/drawn_slots_test"
"$out/drawn_slots_test"

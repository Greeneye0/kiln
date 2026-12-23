#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# How a rider's way is drawn, under ASan/UBSan and TSan. The swap around the game's program: client_attachment_slots_test.sh.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
if [[ -n ${KILN_OUT:-} ]]; then
  out=$KILN_OUT/rider-view
else
  out=$(mktemp -d)
  trap 'rm -rf "$out"' EXIT
fi
mkdir -p "$out"
for kind in address,undefined thread; do
  "${CXX:-g++}" -std=c++20 -O1 -g -pthread -Wall -Wextra -Werror -fsanitize="$kind" -fno-sanitize-recover=all \
      -I"$here/../../../core/abi" "$here/rider_view_test.cpp" -o "$out/test_${kind%%,*}"
  "$out/test_${kind%%,*}"
done

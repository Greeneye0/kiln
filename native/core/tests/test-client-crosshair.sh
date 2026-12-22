#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Host tests of kiln.client.crosshair (services/client_crosshair.cpp):
#   native/core/tests/test-client-crosshair.sh asan    (ASan/UBSan; default)
#   native/core/tests/test-client-crosshair.sh tsan    (ThreadSanitizer)
# Build output: $KILN_OUT/core-tests.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:?}/core-tests
mkdir -p "$out"
mode=${1:-asan}
case "$mode" in
  asan) sanitizer=address,undefined ;;
  tsan) sanitizer=thread ;;
  *) printf 'expected asan or tsan\n' >&2; exit 2 ;;
esac
# clang, not the runners' CXX=g++: the allocation hooks come from <sanitizer/allocator_interface.h>, which hz1's g++ 16 does not ship
"${KILN_CLANGXX:-clang++}" -std=c++20 -O1 -g -Wall -Wextra -Werror -pthread \
  -fsanitize="$sanitizer" -fno-sanitize-recover=all \
  -I"$here/../abi" -I"$here/../src" "$here/client_crosshair_test.cpp" "$here/../src/services/client_crosshair.cpp" \
  -o "$out/client_crosshair_test-$mode"
timeout 300 "$out/client_crosshair_test-$mode"

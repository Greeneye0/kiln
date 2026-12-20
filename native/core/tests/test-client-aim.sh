#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Host tests of kiln.client's aim mailbox (services/client_aim.cpp, kiln.internal.client.aim):
#   native/core/tests/test-client-aim.sh asan    (ASan/UBSan; default)
#   native/core/tests/test-client-aim.sh tsan    (ThreadSanitizer)
# Build output: $KILN_OUT/core-tests when KILN_OUT is set, else a private temporary directory removed on exit.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
if [[ -n ${KILN_OUT:-} ]]; then
  out=$KILN_OUT/core-tests
  mkdir -p "$out"
else
  out=$(mktemp -d "${TMPDIR:-/tmp}/kiln-client-aim.XXXXXX")
  trap 'rm -rf "$out"' EXIT
fi
mode=${1:-asan}
case "$mode" in
  asan) sanitizer=address,undefined ;;
  tsan) sanitizer=thread ;;
  *) printf 'expected asan or tsan\n' >&2; exit 2 ;;
esac
"${CXX:-clang++}" -std=c++20 -O1 -g -Wall -Wextra -Werror -pthread \
  -fsanitize="$sanitizer" -fno-sanitize-recover=all \
  -I"$here/../abi" -I"$here/../src" "$here/client_aim_test.cpp" "$here/../src/services/client_aim.cpp" \
  -o "$out/client_aim_test-$mode"
# a visit that waits for the publisher deadlocks the test: the time limit turns that into a failure
timeout 300 "$out/client_aim_test-$mode"

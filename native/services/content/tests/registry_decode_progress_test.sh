#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.content registry stage: decode progress way-out (KilnRegistryApi::decode_progress & base_progress_view.h)
# host tests under ASan/UBSan and ThreadSanitizer.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:?set KILN_OUT to the build directory}"
out=$KILN_OUT/content-tests
mkdir -p "$out"

run_one() {
  local tag="$1" san="$2"
  echo "== registry-decode-progress-test ($tag)"
  g++ -std=c++20 -pthread -O1 -g -Wall -Wextra -fsanitize=$san \
      -I"$here/../../../core/abi" -I"$here/../../../third_party" \
      "$here/registry_decode_progress_test.cpp" -o "$out/registry-decode-progress-test-$tag"
  if [[ "$tag" == asan ]]; then
    ASAN_OPTIONS=detect_leaks=0 "$out/registry-decode-progress-test-$tag"
  else
    "$out/registry-decode-progress-test-$tag"
  fi
}

run_one asan "address,undefined"
run_one tsan "thread"

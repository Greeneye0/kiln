#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Host test of ksf::prepass_guard (src/prepass_guard.h) with ASan/UBSan:
#   native/plugins/shroudforge/tests/test-prepass-guard.sh
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../../build}/sf-tests
mkdir -p "$out"
cxx=${KILN_CLANGXX:-clang++}
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -fno-sanitize-recover=undefined \
  -I"$here/../src" -I"$here/../../../third_party" -o "$out/sf_prepass_guard_test" "$here/prepass_guard_test.cpp"
"$out/sf_prepass_guard_test"

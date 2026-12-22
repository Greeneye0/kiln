#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Host test of what kiln-shroudforge says about a start's ShroudForge startup asset pass, ran or reused (src/startup_pass.h),
# with ASan/UBSan:
#   native/plugins/shroudforge/tests/test-startup-pass.sh
# Build output: $KILN_OUT/sf-tests (KILN_OUT default native/build).
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../../build}/sf-tests
mkdir -p "$out"
# clang, not the runners' CXX=g++: g++ makes an error of a date buffer that only an absurd year would overflow
cxx=${KILN_CLANGXX:-clang++}
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -fno-sanitize-recover=undefined \
  -I"$here/../src" -I"$here/../../../third_party" -o "$out/sf_startup_pass_test" "$here/startup_pass_test.cpp"
"$out/sf_startup_pass_test"

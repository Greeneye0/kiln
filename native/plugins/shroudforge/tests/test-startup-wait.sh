#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Host test of what Kiln's progress window says during ShroudForge's startup preparation (src/startup_wait.h), with
# ASan/UBSan:
#   native/plugins/shroudforge/tests/test-startup-wait.sh
# Build output: $KILN_OUT/sf-tests (KILN_OUT default native/build).
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../../build}/sf-tests
mkdir -p "$out"
cxx=${CXX:-$(command -v clang++ || command -v g++)}
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -fno-sanitize-recover=undefined \
  -I"$here/../src" -o "$out/sf_startup_wait_test" "$here/startup_wait_test.cpp"
"$out/sf_startup_wait_test"

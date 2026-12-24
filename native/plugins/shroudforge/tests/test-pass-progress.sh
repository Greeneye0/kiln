#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Host test of ksf::pass_progress (src/pass_progress.h) with ASan/UBSan:
#   native/plugins/shroudforge/tests/test-pass-progress.sh
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../../build}/sf-tests
mkdir -p "$out"
cxx=${KILN_CLANGXX:-clang++}
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -pthread -fsanitize=address,undefined -fno-sanitize-recover=undefined \
  -I"$here/../src" -I"$here/../../../third_party" -o "$out/sf_pass_progress_test" "$here/pass_progress_test.cpp"
"$out/sf_pass_progress_test"

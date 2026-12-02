#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-/tmp/kiln-residency-test}
mkdir -p "$out"
${CXX:-g++} -std=c++20 -Wall -Wextra -Werror -fsanitize=address,undefined \
    -I"$here/../../../core/abi" "$here/residency_test.cpp" -o "$out/collider-residency-test"
"$out/collider-residency-test"

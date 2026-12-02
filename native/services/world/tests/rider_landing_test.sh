#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-/tmp/kiln-rider-landing-test}
mkdir -p "$out"
${CXX:-g++} -std=c++20 -Wall -Wextra -Werror -fsanitize=address,undefined \
    -I"$here/../../../core/abi" "$here/rider_landing_test.cpp" -o "$out/rider-landing-test"
"$out/rider-landing-test"

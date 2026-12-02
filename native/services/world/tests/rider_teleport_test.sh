#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-/tmp/kiln-rider-teleport-test}
mkdir -p "$out"
${CXX:-g++} -std=c++20 -Wall -Wextra -Werror -pthread -fsanitize=address,undefined \
    "$here/rider_teleport_test.cpp" -o "$out/rider-teleport-test"
"$out/rider-teleport-test"

#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-/tmp/kiln-rider-recovery-test}
mkdir -p "$out"
${CXX:-g++} -std=c++20 -Wall -Wextra -Werror -pthread -fsanitize=address,undefined \
    -I"$here/../../../core/abi" "$here/rider_recovery_test.cpp" "$here/../rider_recovery.cpp" "$here/../rider_airborne.cpp" -o "$out/rider-recovery-test"
"$out/rider-recovery-test"

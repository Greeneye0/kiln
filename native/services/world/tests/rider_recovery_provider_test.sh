#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-/tmp/kiln-rider-recovery-provider-test}
mkdir -p "$out"
${CXX:-g++} -std=c++20 -Wall -Wextra -Werror -fsanitize=address,undefined -I"$here/../../../core/abi" -I"$here/../../../third_party" \
    "$here/rider_recovery_provider_test.cpp" "$here/../rider_recovery_provider.cpp" -o "$out/rider-recovery-provider-test"
"$out/rider-recovery-provider-test"

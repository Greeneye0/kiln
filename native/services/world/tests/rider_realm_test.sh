#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-/tmp/kiln-rider-realm-test}
mkdir -p "$out"
${CXX:-g++} -std=c++20 -Wall -Wextra -Werror -fsanitize=address,undefined \
    -I"$here/../../../core/abi" "$here/rider_realm_test.cpp" "$here/../rider_realm.cpp" -o "$out/rider-realm-test"
"$out/rider-realm-test"
"$out/rider-realm-test" hosted

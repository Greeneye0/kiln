#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
core=$here/../../../core
out=${KILN_OUT:-/tmp/kiln-rider-mount-contact-test}
mkdir -p "$out"
cxx=${CXX:-$(command -v clang++ || command -v g++)}
inc=(-I"$core/abi" -I"$core/src" -I"$core/../third_party")
"$cxx" -std=c++20 -O1 -Wall -Wextra -Wno-unused-function -pthread "${inc[@]}" \
    -c "$core/src/services/game_functions_core.cpp" -o "$out/game_functions_core.o"
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Wno-unused-function -pthread "${inc[@]}" \
    "$here/rider_mount_contact_test.cpp" "$here/../rider_mount_contact.cpp" "$here/../rider_pairs.cpp" \
    "$out/game_functions_core.o" -o "$out/rider-mount-contact-test"
"$out/rider-mount-contact-test"

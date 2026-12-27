#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.items' containers that take only some items (containers_logic.h, entity_template.h) on the host, no Wine, no
# game: tests/containers_logic_test.cpp. Output: $KILN_OUT/items-host-tests.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../../build}/items-host-tests
mkdir -p "$out"
g++ -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/../../../core/abi" "$here/containers_logic_test.cpp" -o "$out/containers_logic_test"
"$out/containers_logic_test"

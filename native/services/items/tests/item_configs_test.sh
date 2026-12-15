#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../../build}/items-configs
mkdir -p "$out"
g++ -std=c++20 -O1 -g -pthread -Wall -Wextra -Werror -fsanitize=address,undefined -fno-sanitize-recover=all \
    -D__fastcall= -I"$here/../../../core/abi" "$here/item_configs_test.cpp" "$here/../item_configs.cpp" -o "$out/configs"
"$out/configs"
"$out/configs" hosted

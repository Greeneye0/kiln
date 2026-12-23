#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Host tests for model colours (model_colors_core.h), then the sigdb check on the static client copies.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:=$here/../../../build}"
out=$KILN_OUT/model-colors-test
mkdir -p "$out"

for san in address,undefined thread; do
    g++ -std=c++20 -O1 -g -Wall -Wextra -Werror -pthread -fsanitize="$san" -I"$here/.." -I"$here/../../../core/abi" \
        "$here/model_colors_test.cpp" -o "$out/model_colors_test_${san%%,*}"
    "$out/model_colors_test_${san%%,*}"
done

PYTHONDONTWRITEBYTECODE=1 python3 -I "$here/model_colors_sigdb_test.py"

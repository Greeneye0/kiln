#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Host tests for the overlay's GPU store (overlay_store_core.cpp): ASan/UBSan, then TSan.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:=$here/../../../build}"
out=$KILN_OUT/overlay-store-test
mkdir -p "$out"
ui=$here/..

for san in address,undefined thread; do
    g++ -std=c++20 -O1 -g -Wall -Wextra -Werror -pthread -fsanitize=$san -fno-sanitize-recover=all \
        -I"$ui" -I"$here/../../../core/abi" \
        "$here/overlay_store_test.cpp" "$ui/overlay_store_core.cpp" -o "$out/overlay_store_test-${san%,*}"
    "$out/overlay_store_test-${san%,*}"
done

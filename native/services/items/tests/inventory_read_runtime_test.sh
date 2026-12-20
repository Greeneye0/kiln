#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Production table and engine with host guards. No game or hooks.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:?set KILN_OUT}/items-host-tests
mkdir -p "$out"
g++ -std=c++20 -O1 -pthread -Wall -Wextra -Wno-unused-function -Wno-unused-parameter -Wno-missing-field-initializers \
    -include "$here/respec_sources_host.h" -I"$here/../../content/tests/host" -I"$here/../../../core/abi" \
    -I"$here/../../../third_party" -ffunction-sections -fdata-sections "$here/inventory_read_runtime_test.cpp" \
    "$here/../engine.cpp" -Wl,--gc-sections -o "$out/inventory_read_runtime_test"
"$out/inventory_read_runtime_test"

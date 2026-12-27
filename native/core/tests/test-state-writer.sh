#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../build}/state-writer
mkdir -p "$out"
"${CXX:-c++}" -std=c++20 -O1 -Wall -Wextra -pthread "$here/state_writer_test.cpp" -o "$out/test"
timeout 20 "$out/test"

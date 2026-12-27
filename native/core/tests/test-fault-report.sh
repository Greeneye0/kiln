#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Production filter and report placement with a counted stack walker and a fake file system.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../build}/fault-report
mkdir -p "$out"
sed -n '/^constexpr int kMaxReports/p; /^int filter(/,/^}/p; /^static bool place_report(/,/^}/p' "$here/../src/crash.cpp" > "$out/crash.inc"
"${CXX:-c++}" -std=c++20 -O1 -Wall -Wextra -I"$out" "$here/fault_report_test.cpp" -o "$out/fault-report"
"$out/fault-report"

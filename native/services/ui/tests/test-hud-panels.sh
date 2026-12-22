#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln-suite: off (run by services/ui/tests/run.sh)
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out="${KILN_OUT:?}/hud-panels"
mkdir -p "$out"
"${CXX:-g++}" -std=c++20 -Wall -Wextra -Werror -pthread -I"$here/stubs" -I"$here/../../../core/abi" \
    "$here/hud_panels_test.cpp" "$here/../owner_retire.cpp" -o "$out/test"
"$out/test"

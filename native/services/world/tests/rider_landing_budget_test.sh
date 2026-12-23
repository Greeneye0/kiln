#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# End-to-end host test of rider_landing.cpp + placement_origins.cpp + queries.cpp + gate_core.cpp under strict Gate
# frame budgets (owner decision A2).
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-/tmp/kiln-rider-landing-budget-test}/rider-landing-budget-test
mkdir -p "$out/stubs"
cat >"$out/stubs/windows.h" <<'HEADER'
#pragma once
struct LARGE_INTEGER { long long QuadPart; };
inline int QueryPerformanceFrequency(LARGE_INTEGER* out) { out->QuadPart = 1000000000; return 1; }
inline int QueryPerformanceCounter(LARGE_INTEGER* out) { static long long now = 0; out->QuadPart = ++now; return 1; }
inline unsigned long GetCurrentThreadId() { return 1; }
HEADER
core=$here/../../../core
queries=$here/../../queries
${CXX:-g++} -std=c++20 -O1 -g -Wall -Wextra -Werror -Wno-missing-field-initializers -pthread -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -DKILN_WORLD_ORIGIN_BUDGET_MS=250 \
    -I"$out/stubs" -I"$core/abi" -I"$core/src" -I"$core/src/services" -I"$here/../../../third_party" -I"$queries" \
    "$here/rider_landing_budget_test.cpp" \
    "$here/../rider_landing.cpp" \
    "$here/../placement_origins.cpp" \
    "$queries/queries.cpp" \
    "$queries/cells.cpp" \
    "$queries/placement_voxels.cpp" \
    "$core/src/services/gate_core.cpp" \
    "$core/src/services/gate_actions_store.cpp" \
    "$core/src/services/game_functions_core.cpp" \
    -o "$out/rider-landing-budget-test"
"$out/rider-landing-budget-test"

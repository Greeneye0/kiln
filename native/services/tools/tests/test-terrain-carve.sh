#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Run through the project's build limiter. No game execution; binaries go in the caller's scratch directory.
set -euo pipefail
# with no argument (a native runner job) the output goes under $KILN_OUT
out=${1:-${KILN_OUT:?usage: test-terrain-carve.sh OUTPUT_DIRECTORY, or set KILN_OUT}/tools-terrain-carve}
root=$(cd "$(dirname "$0")/../../.." && pwd)
mkdir -p "$out"
${CXX:-c++} -std=c++20 -Wall -Wextra -Werror -I "$root/core/abi" \
    "$root/services/tools/tests/terrain_carve_test.cpp" -o "$out/terrain-carve-test"
"$out/terrain-carve-test"
${CXX:-c++} -std=c++20 -Wall -Wextra -Werror -pthread -I "$root/core/abi" \
    "$root/services/tools/tests/terrain_carve_hooks_test.cpp" -o "$out/terrain-carve-hooks-test"
for scenario in client client-27410447 server server-27054986 client-27054986-hash server-27094742 client-27094742-hash server-27410843 client-27410843-hash bad-kernel bad-buildings missing-kernel missing-buildings unknown-build unqualified no-feature unverified safe-idle no-hooks refuse-kernel refuse-buildings retry-buildings managed-code foreign-kernel foreign-buildings unknown-code state-error original-error no-original short-hooks no-code-state owner-failure parent-owner no-owner-create no-owner-revoke no-revoke-owner bad-dispatch missing-dispatch refuse-dispatch foreign-dispatch no-report-layout bad-report-layout; do
    "$out/terrain-carve-hooks-test" "$scenario"
done

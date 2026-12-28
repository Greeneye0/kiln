#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# The offline client proof's host harness (client_offline_host.cpp, client-only step 3) on a small fixture resource, on the host
# with ASan/UBSan: the real boot writer's probe, read-back and write-back, the bytes it may change, the identities; and the
# harness binary itself builds (client_offline_harness.sh) and refuses a request it cannot tie to its inputs.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:?set KILN_OUT to the build directory}"
out=$KILN_OUT/content-tests
mkdir -p "$out"
echo "== client-offline-harness-test (host)"
r=$here/../registry
g++ -std=c++20 -O1 -g -Wall -Wextra -Wno-unused-function -Wno-missing-field-initializers -D__fastcall= -ffunction-sections -fdata-sections \
    -fsanitize=address,undefined -I"$here/host" -I"$here/../../../core/abi" -I"$here/../../../third_party" \
    "$here/client_offline_harness_test.cpp" "$here/client_offline_host.cpp" "$here/registry_model_fakes.cpp" "$r/proof.cpp" "$r/limits.cpp" "$r/scene_views.cpp" \
    "$r/boot_bridge.cpp" "$r/model.cpp" "$r/regmap.cpp" "$r/ir.cpp" "$r/compose.cpp" "$r/formulas.cpp" "$here/../gear.cpp" \
    -Wl,--gc-sections -o "$out/client-offline-harness-test"
KILN_OUT=$out "$out/client-offline-harness-test"
bash "$here/client_offline_harness.sh" "$out/client-offline-harness"
echo '{"format": 1, "kind": "registry-client-offline-request", "side": "server"}' >"$out/client-offline-request.json"
rm -f "$out/client-offline-proof.json"
rc=0
"$out/client-offline-harness" "$out/client-offline-request.json" "$out/client-offline-proof.json" 2>"$out/client-offline-harness.err" || rc=$?
grep -q "refused" "$out/client-offline-harness.err" && [ "$rc" = 1 ] && [ ! -e "$out/client-offline-proof.json" ] ||
    { echo "client-offline-harness: a request it cannot tie to its inputs was not refused (exit $rc)"; cat "$out/client-offline-harness.err"; exit 1; }
"$out/client-offline-harness" >/dev/null 2>&1 && { echo "client-offline-harness: usage not refused"; exit 1; }
echo "client-offline-harness: the binary refuses an untied request and its usage"

#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.content registry: the fog render back-end (registry/fog_render.cpp) on the host: ASan/UBSan for the logic, then its
# publish/update/ack stress under ThreadSanitizer. Simulated memory only; no game, no hook.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:?set KILN_OUT to the build directory}"
out=$KILN_OUT/content-tests
mkdir -p "$out"
src=("$here/fog_render_test.cpp" "$here/../registry/fog_render.cpp" "$here/../registry/ir.cpp" "$here/../registry/compose.cpp")
echo "== fog-render-test (host)"
g++ -std=c++20 -O1 -g -Wall -Wextra -Wno-unused-function -fsanitize=address,undefined -fno-sanitize-recover=all -pthread \
    -D__fastcall= -I"$here/host" -I"$here/../../../core/abi" -I"$here/../../../third_party" "${src[@]}" -o "$out/fog-render-test"
"$out/fog-render-test" --fail-link
"$out/fog-render-test"
echo "== fog-render-test (ThreadSanitizer)"
g++ -std=c++20 -O1 -g -Wall -Wextra -Wno-unused-function -fsanitize=thread -pthread \
    -D__fastcall= -I"$here/host" -I"$here/../../../core/abi" -I"$here/../../../third_party" "${src[@]}" -o "$out/fog-render-test-tsan"
TSAN_OPTIONS="halt_on_error=1 ${TSAN_OPTIONS:-}" "$out/fog-render-test-tsan" --stress

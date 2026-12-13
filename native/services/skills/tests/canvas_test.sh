#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.skills.canvas (0.2.0-dev.32.14): its pure part (canvas_logic.h) on the host, then its sigdb names on read-only
# client exe copies (canvas_sigdb_test.py; skipped without them). No game. With it, the SKILLS page overflow (kiln#274):
# page_overflow_logic.h against an emulation of the game's page (test_page_overflow.cpp; --vanilla, the game alone, must
# fail its kiln#274 checks) and its sigdb names (page_overflow_sigdb_test.py).
#   native/services/skills/tests/canvas_test.sh
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:=$here/../../../build}"
out=$KILN_OUT/skills-canvas-test
mkdir -p "$out"
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -fno-sanitize-recover=undefined \
  -I"$here/.." -I"$here/../../../core/abi" "$here/test_canvas.cpp" -o "$out/test_canvas"
"$out/test_canvas"
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -fno-sanitize-recover=undefined \
  -I"$here/.." -I"$here/../../../core/abi" "$here/test_page_overflow.cpp" -o "$out/test_page_overflow"
"$out/test_page_overflow"
if "$out/test_page_overflow" --vanilla >"$out/test_page_overflow.vanilla.txt" 2>&1; then
  echo "FAIL test_page_overflow --vanilla passed: the kiln#274 checks do not see the game's 256-node page"
  exit 1
fi
echo "ok: test_page_overflow --vanilla fails as the game alone does ($(tail -n 1 "$out/test_page_overflow.vanilla.txt"))"
python3 -I "$here/canvas_sigdb_test.py" ${KILN_CLIENT_EXE:+"$KILN_CLIENT_EXE"} | tail -n 1
python3 -I "$here/page_overflow_sigdb_test.py" ${KILN_CLIENT_EXE:+"$KILN_CLIENT_EXE"} | tail -n 1

#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.skills look (kiln#283, kiln#289): the SKILLS page's labels, node colours, incoming link tints and tooltip
# descriptions, their pure part (look_logic.h, with tree.cpp's "color" and "linkColor" fields) on the host
# (test_look.cpp; --vanilla, the game alone, must fail the checks a mod's labels need), then their sigdb names on
# read-only client exe copies (look_sigdb_test.py; skipped without them). No game.
#   native/services/skills/tests/look_test.sh
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:=$here/../../../build}"
out=$KILN_OUT/skills-look-test
mkdir -p "$out"
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -fno-sanitize-recover=undefined \
  -I"$here/.." -I"$here/../../../core/abi" -I"$here/../../../third_party" \
  "$here/test_look.cpp" "$here/../tree.cpp" "$here/../../content/nearmem.cpp" \
  -o "$out/test_look"
"$out/test_look"
if "$out/test_look" --vanilla >"$out/test_look.vanilla.txt" 2>&1; then
  echo "FAIL test_look --vanilla passed: the checks do not see that the game alone has no mod labels"
  exit 1
fi
echo "ok: test_look --vanilla fails as the game alone does ($(tail -n 1 "$out/test_look.vanilla.txt"))"
python3 -I "$here/look_sigdb_test.py" ${KILN_CLIENT_EXE:+"$KILN_CLIENT_EXE"} | tail -n 1

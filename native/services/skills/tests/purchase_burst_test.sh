#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.skills.purchase_burst (KR-G3ZC, 0.2.0-dev.33.17): the SKILLS page's purchase burst drawn on the node bought.
# purchase_burst_logic.h against a fake of the game's code bytes (test_purchase_burst.cpp: applied, Flameborn Skills
# first, another shape refused, restore; --vanilla, the game's bytes alone, must fail its burst-on-node check), then the
# sigdb names on read-only client exe copies (purchase_burst_sigdb_test.py; skipped without them). No game.
#   native/services/skills/tests/purchase_burst_test.sh
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:=$here/../../../build}"
out=$KILN_OUT/skills-purchase-burst-test
mkdir -p "$out"
g++ -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -fno-sanitize-recover=undefined \
  -I"$here/.." -I"$here/../../../core/abi" "$here/test_purchase_burst.cpp" -o "$out/test_purchase_burst"
"$out/test_purchase_burst"
if "$out/test_purchase_burst" --vanilla >"$out/test_purchase_burst.vanilla.txt" 2>&1; then
  echo "FAIL test_purchase_burst --vanilla passed: the check does not see the game's burst off the node"
  exit 1
fi
echo "ok: test_purchase_burst --vanilla fails as the game alone does ($(tail -n 1 "$out/test_purchase_burst.vanilla.txt"))"
python3 -I "$here/purchase_burst_sigdb_test.py" ${KILN_CLIENT_EXE:+"$KILN_CLIENT_EXE"} | tail -n 1

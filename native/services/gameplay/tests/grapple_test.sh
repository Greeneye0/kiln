#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.gameplay.grapple on the host: the core (grapple_core.h) under ASan/UBSan and TSan, then the link's sites on the
# pinned executables when the read-only cache is here (tools/run exec --need game-exes runs that part on every runner
# that has it; without it this script says SKIP for that part and still fails on any core failure).
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$(mktemp -d)}/gameplay-grapple
mkdir -p "$out"
inc=(-I"$here/../../../core/abi" -I"$here/..")
g++ -std=c++20 -O1 -g -pthread -Wall -Wextra -Werror -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    "${inc[@]}" "$here/grapple_test.cpp" -o "$out/grapple_test"
"$out/grapple_test"
g++ -std=c++20 -O1 -g -pthread -Wall -Wextra -Werror -fsanitize=thread "${inc[@]}" "$here/grapple_test.cpp" -o "$out/grapple_test-tsan"
"$out/grapple_test-tsan"
if [ -f /mnt/Dongus/kiln-wave/sfi/out/binaries/server-27235125/enshrouded_server.exe ] && python3 -c 'import capstone' 2>/dev/null; then
    python3 -I "$here/grapple_sigdb_test.py"
else
    echo "SKIP grapple_sigdb_test.py: no read-only game exe cache or Capstone here (run it with --need game-exes)"
fi

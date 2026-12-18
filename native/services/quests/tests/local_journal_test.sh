#!/usr/bin/env bash
# kiln.knowledge's joined-client journal book (local_journal_core.h, 0.2.0-dev.33.17, kiln#329) on the host, with
# ASan/UBSan and with TSan. native/services/quests/tests/local_journal_test.sh   (no game, no Wine)
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:=/tmp/kiln-quests-tests}"
out=$KILN_OUT/quests-local-journal
mkdir -p "$out"
${CXX:-g++} -std=c++20 -O1 -g -pthread -Wall -Wextra -Werror -fsanitize=address,undefined \
    -I"$here/.." -I"$here/../../../core/abi" "$here/local_journal_test.cpp" -o "$out/local_journal_test"
ASAN_OPTIONS=detect_leaks=1 "$out/local_journal_test"
${CXX:-g++} -std=c++20 -O1 -g -pthread -Wall -Wextra -Werror -fsanitize=thread \
    -I"$here/.." -I"$here/../../../core/abi" "$here/local_journal_test.cpp" -o "$out/local_journal_test_tsan"
"$out/local_journal_test_tsan"

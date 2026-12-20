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

# Link the journal entry point from the service table with the real book. Keep only the paths used
# here so unrelated game services need no stubs. Each process gets a fresh retirement subscription.
${CXX:-g++} -std=c++23 -O1 -pthread -Wall -Wextra -Wno-unused-function -Wno-missing-field-initializers \
    -ffunction-sections -fdata-sections -Wl,--gc-sections \
    -I"$here/host" -I"$here/.." -I"$here/../../../core/abi" -I"$here/../../../third_party" \
    -I"$here/../../../third_party/safetyhook" "$here/local_journal_owner_test.cpp" "$here/../local_journal.cpp" \
    -o "$out/local_journal_owner_test"
"$out/local_journal_owner_test"
"$out/local_journal_owner_test" failed-subscription

# Start the real client step against a synthetic Gate and core, including failed lifecycle registration.
${CXX:-g++} -std=c++23 -O1 -g -pthread -Wall -Wextra -fsanitize=address,undefined \
    -I"$here/host" -I"$here/.." -I"$here/../../../core/abi" "$here/local_journal_client_test.cpp" \
    "$here/../local_journal.cpp" "$here/../questbuild.cpp" -o "$out/local_journal_client_test"
for scenario in events no-events throw-events throw-tick events-only missed-stop tick-fault lost-confirmation; do
    ASAN_OPTIONS=detect_leaks=1 "$out/local_journal_client_test" "$scenario"
done

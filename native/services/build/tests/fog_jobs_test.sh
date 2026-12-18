#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.build's fog job overflow core (fog_jobs.h: the Shroud-removal jobs the fog VoxelWorld's 16-slot queue drops with
# more than 16 Flame Altar bases, docs/re/build.md §19) on the host: no game, no Wine; ASan+UBSan, then TSan. The sigdb
# half is fog_jobs_sigdb_test.py (it needs the exes).
#   native/services/build/tests/fog_jobs_test.sh      Output: $KILN_OUT/build-fog-jobs (default /tmp/kiln-build-tests).
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:=/tmp/kiln-build-tests}"
out=$KILN_OUT/build-fog-jobs
mkdir -p "$out"
cxx=${CXX:-g++}
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -pthread -fsanitize=address,undefined -fno-sanitize-recover=all \
    "$here/fog_jobs_test.cpp" -o "$out/fog-jobs-test"
"$out/fog-jobs-test"
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -pthread -fsanitize=thread \
    "$here/fog_jobs_test.cpp" -o "$out/fog-jobs-test-tsan"
setarch "$(uname -m)" -R "$out/fog-jobs-test-tsan"

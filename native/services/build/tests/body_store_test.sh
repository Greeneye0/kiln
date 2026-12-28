#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.build's room for animated bodies (body_store.h over the shared engine, voxel_store_dynamic.h) on the host: no game,
# no Wine; ASan+UBSan, then TSan. The sigdb half is body_store_sigdb_test.py (it needs the exes).
#   native/services/build/tests/body_store_test.sh   Output: $KILN_OUT/build-body-store (default /tmp/kiln-build-tests).
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:=/tmp/kiln-build-tests}"
out=$KILN_OUT/build-body-store
mkdir -p "$out"
cxx=${CXX:-g++}
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -pthread -fsanitize=address,undefined -fno-sanitize-recover=all \
    "$here/body_store_test.cpp" -o "$out/body-store-test"
"$out/body-store-test"
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -pthread -fsanitize=thread \
    "$here/body_store_test.cpp" -o "$out/body-store-test-tsan"
TSAN_OPTIONS=halt_on_error=1:exitcode=66 setarch "$(uname -m)" -R "$out/body-store-test-tsan"

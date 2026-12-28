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
# Compile the production callbacks against the host heap. The test supplies the OS and Gate boundaries.
sed -n -e '/^constexpr uint64_t kFullLogIntervalMs/,/^\/\/ ---- install:/ { /^bool is_client(/d; p; }' \
    -e '/^void ensure_on(/,/^}/p' -e '/^int32_t KILN_CALL api_state(/,/^$/p' \
    -e '/^KilnResult KILN_CALL api_want(/,/^}/p' -e '/^KilnResult KILN_CALL api_ask(/,/^}/p' \
    -e '/^void\* body_store_alloc(/,/^}/p' -e '/^void body_store_free(/,/^}/p' \
    -e '/^BodyStoreNotes body_store_closing(/,/^}/p' "$here/../body_store.cpp" > "$out/body_store_hooks.inc"
# Exercise the actual registry and routing decisions, substituting probes for the individual engines.
sed -n -e '/^InstanceSlot\* pin_slot(/,/^}/p' -e '/^StoreAttach attach_store(/,/^}/p' \
    -e '/^void\* KILN_VSTORE_VCALL kiln_dyn_tlsf_alloc(/,/return body_store_alloc/{p; /return body_store_alloc/a\
    return route(*st, self, st->kind); }
    }' -e '/^void KILN_VSTORE_VCALL kiln_dyn_tlsf_free(/,/return body_store_free/{p; /return body_store_free/a\
    (void)route(*st, self, st->kind); }
    }' "$here/../voxel_store_dynamic.cpp" > "$out/body_store_dispatch.inc"
export CPLUS_INCLUDE_PATH="$out${CPLUS_INCLUDE_PATH:+:$CPLUS_INCLUDE_PATH}"
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -pthread -fsanitize=address,undefined -fno-sanitize-recover=all \
    "$here/body_store_test.cpp" -o "$out/body-store-test"
"$out/body-store-test"
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -pthread -fsanitize=thread \
    "$here/body_store_test.cpp" -o "$out/body-store-test-tsan"
TSAN_OPTIONS=halt_on_error=1:exitcode=66 setarch "$(uname -m)" -R "$out/body-store-test-tsan"

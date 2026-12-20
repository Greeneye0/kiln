#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.ui's image registry (image_registry_core.h) over a fake GPU backend (image_registry_test.cpp says what it proves).
# No game, GPU or Wine.  image_registry_test.sh [--tsan] [case]: ASan/UBSan by default; --tsan for ThreadSanitizer.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
native=$(cd "$here/../../.." && pwd)
: "${KILN_OUT:=$native/build}"
out=$KILN_OUT/ui-host-test
mkdir -p "$out"
san=(-fsanitize=address,undefined -fno-sanitize-recover=undefined) name=image_registry_test
if [[ ${1:-} == --tsan ]]; then
    san=(-fsanitize=thread) name=image_registry_test_tsan
    shift
fi
g++ -std=c++20 -O1 -g -pthread -Wall -Wextra -Werror "${san[@]}" -I"$native/services/ui" -I"$native/core/abi" \
    -I"$native/third_party/imgui/vulkan-headers/include" "$here/image_registry_test.cpp" -o "$out/$name"
echo "image_registry_test: built ($name, ${san[*]})"
TSAN_OPTIONS="halt_on_error=1 ${TSAN_OPTIONS:-}" "$out/$name" "$@"

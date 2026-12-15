#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Prop extents (33.x, api-geometry): prop_bounds_core.h on the host (no game, no Wine), plus the kiln_build.h layout in
# C and C++. Run: bash native/services/build/tests/prop_bounds_test.sh (KILN_OUT optional).
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-/tmp/kiln-prop-bounds-test}/prop-bounds
mkdir -p "$out"
"${CXX:-g++}" -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/../../../core/abi" "$here/prop_bounds_test.cpp" -o "$out/prop-bounds"
"$out/prop-bounds"
"${CXX:-g++}" -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/../../../core/abi" -I"$here/../../../third_party" "$here/prop_bounds_runtime_test.cpp" -o "$out/prop-bounds-runtime"
"$out/prop-bounds-runtime"
# the ABI records in C11 and C++ (static_asserts in kiln_build.h)
printf '#include "services/kiln_build.h"\nint main(void){return 0;}\n' >"$out/abi.c"
"${CC:-gcc}" -std=c11 -Wall -Wextra -Werror -I"$here/../../../core/abi" "$out/abi.c" -o "$out/abi-c"
cp "$out/abi.c" "$out/abi.cpp"
"${CXX:-g++}" -std=c++20 -Wall -Wextra -Werror -I"$here/../../../core/abi" "$out/abi.cpp" -o "$out/abi-cpp"
echo "prop-bounds: PASS"

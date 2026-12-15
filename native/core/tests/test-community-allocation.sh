#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Linux host control. The linked allocation wrappers cover the C++ and C entry points
# in these translation units. They do not measure a game, the CLR or shared libraries.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../build}/core-tests
mkdir -p "$out"
cxx=${CXX:-$(command -v clang++ || command -v g++)}
"$cxx" -std=c++20 -O3 -DNDEBUG -Wall -Wextra -Werror -pthread \
    -I"$here/../abi" -I"$here/../src" -I"$here/../../third_party" \
    "$here/community_allocation_test.cpp" "$here/../src/services/game_functions_core.cpp" \
    -Wl,--wrap=malloc,--wrap=calloc,--wrap=realloc,--wrap=aligned_alloc,--wrap=posix_memalign \
    -o "$out/community-allocation"
"$out/community-allocation"

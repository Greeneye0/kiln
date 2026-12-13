#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Host test of the core's world-stop drain per world kind (src/tick_drain.h) and of hk_world_destroy's use of it, with
# ASan/UBSan:
#   native/core/tests/test-tick-drain.sh
# Build output: $KILN_OUT/core-tests (KILN_OUT default native/build).
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../build}/core-tests
mkdir -p "$out"
cxx=${CXX:-$(command -v clang++ || command -v g++)}
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/../abi" -o "$out/tick_drain_test" "$here/tick_drain_test.cpp"
"$out/tick_drain_test" "$here/../src/tick.cpp"

# Exercise the real dispatch and destroy code with a simulated engine and subscribers.
sed -n -e '/^struct Published {/,/^std::vector<Published> g_published/p' -e '/^std::vector<KilnOwner> g_service_owners/p' \
    -e '/^KilnOwner world_service_owner(/,/^}/p' "$here/../src/api.cpp" > "$out/world_owner.inc"
sed -n -e '/^struct Sub {/,/^KilnHandle g_next_sub/p' -e '/^struct EventCall {/,/^\/\/ First step of a world/p' \
    -e '/^void __fastcall hk_world_destroy(/,/^}/p' "$here/../src/tick.cpp" > "$out/tick_destroy.inc"
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/../abi" -I"$out" -o "$out/tick_destroy_test" "$here/tick_destroy_test.cpp"
"$out/tick_destroy_test"

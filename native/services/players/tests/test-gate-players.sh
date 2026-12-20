#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Host test of the Gate's playerState binder (native/services/players/gate_players.cpp, lane G8) on the real Gate core and
# G10's action store, over a fake game, with ASan/UBSan. Build output: $KILN_OUT/players-tests.
#   gate_players_test          keys, values, lists, actions, the old APIs' notes, claims
#   gate_players_putback_test  what a removed mod's list changes leave behind: each case, then random sequences against a model
#   native/services/players/tests/test-gate-players.sh
# More random sequences: <out>/gate_players_putback_test <first seed> <seeds>
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
native=$here/../../..
out=${KILN_OUT:-$native/build}/players-tests
mkdir -p "$out"
cxx=${CXX:-$(command -v clang++ || command -v g++)}
for t in gate_players_test gate_players_putback_test; do
    "$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -pthread -fsanitize=address,undefined -fno-sanitize-recover=undefined \
        -I"$native/core/abi" -I"$native/core/src" -I"$native/third_party" -I"$here/.." -o "$out/$t" \
        "$here/$t.cpp" "$here/../gate_players.cpp" "$native/core/src/services/gate_core.cpp" \
        "$native/core/src/services/gate_actions_store.cpp"
    "$out/$t"
done

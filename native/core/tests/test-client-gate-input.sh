#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Host test of localPlayer.input on the Gate (v1-gate-local), with ASan/UBSan: client_gate_input_test on the real Gate core
# (src/services/gate_core.cpp), the real actions store (src/services/gate_actions_store.cpp) and the real kiln.client.game_input
# (src/services/client_game_input.cpp), with the binder the client registers (src/services/client_gate_input.h).
#   native/core/tests/test-client-gate-input.sh
# Build output: $KILN_OUT/core-tests (KILN_OUT default native/build).
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../build}/core-tests
mkdir -p "$out"
cxx=${CXX:-$(command -v clang++ || command -v g++)}
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -pthread -fsanitize=address,undefined -fno-sanitize-recover=undefined \
  -I"$here/stubs" -I"$here/../abi" -I"$here/../src" -I"$here/../src/services" -I"$here/../../third_party" \
  -o "$out/client_gate_input_test" "$here/client_gate_input_test.cpp" "$here/../src/services/gate_core.cpp" \
  "$here/../src/services/gate_actions_store.cpp" "$here/../src/services/client_game_input.cpp"
"$out/client_gate_input_test"

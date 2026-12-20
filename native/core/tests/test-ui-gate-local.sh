#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Host test of v1-gate-local's localUi (provider, gemForge) and localRender (gameUi) actions, with ASan/UBSan:
# ui_gate_local_test on the real Gate core (src/services/gate_core.cpp) and the real actions store
# (src/services/gate_actions_store.cpp), with the handlers the services register (src/services/ui_gate_actions.h,
# services/ui/gate_game_ui.h).
#   native/core/tests/test-ui-gate-local.sh
# Build output: $KILN_OUT/core-tests (KILN_OUT default native/build).
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../build}/core-tests
mkdir -p "$out"
cxx=${CXX:-$(command -v clang++ || command -v g++)}
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -pthread -fsanitize=address,undefined -fno-sanitize-recover=undefined \
  -I"$here/stubs" -I"$here/../abi" -I"$here/../src" -I"$here/../src/services" -I"$here/../../third_party" \
  -o "$out/ui_gate_local_test" "$here/ui_gate_local_test.cpp" "$here/../src/services/gate_core.cpp" \
  "$here/../src/services/gate_actions_store.cpp"
"$out/ui_gate_local_test"

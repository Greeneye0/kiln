#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.ui.gamehud (0.2.0-dev.32.13): its public header as C11, the key-hint bar's rules without the game
# (src/services/ui_gamehud_core.h) and the HUD parts' rules without the game (src/services/ui_gamehud_parts_core.h, 0.2.0-dev.33.1)
# with ASan/UBSan, and the HUD parts' sigdb definitions against every client build's exe at hand (the wave's read-only copies
# and the exe cache, or only KILN_CLIENT_EXE when it is set):
#   native/core/tests/test-ui-gamehud.sh
# Build output: $KILN_OUT/core-tests (KILN_OUT default native/build).
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../build}/core-tests
mkdir -p "$out"
cxx=${CXX:-$(command -v clang++ || command -v g++)}
cc=${CC:-$(command -v clang || command -v gcc)}
printf '#include "services/kiln_ui_gamehud.h"\n' |
  "$cc" -std=c11 -Wall -Wextra -Werror -pedantic -fsyntax-only -I"$here/../abi" -x c -
echo "kiln_ui_gamehud.h: compiles as C11"
flags=(-std=c++20 -O1 -g -Wall -Wextra -Werror -pthread -fsanitize=address,undefined -fno-sanitize-recover=undefined
       -I"$here/stubs" -I"$here/../abi" -I"$here/../src/services")
"$cxx" "${flags[@]}" -o "$out/ui_gamehud_test" "$here/ui_gamehud_test.cpp"
timeout 60 "$out/ui_gamehud_test"
"$cxx" "${flags[@]}" -o "$out/ui_gamehud_parts_test" "$here/ui_gamehud_parts_test.cpp"
timeout 120 "$out/ui_gamehud_parts_test"
PYTHONDONTWRITEBYTECODE=1 python3 -I "$here/ui_game_hud_parts_sigdb_test.py"
PYTHONDONTWRITEBYTECODE=1 python3 -I "$here/ui_game_hints_sigdb_test.py"

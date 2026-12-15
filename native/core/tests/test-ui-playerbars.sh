#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.ui.playerbars (GitHub #259): C11 ABI header check + pure core rules under ASan/UBSan, then under TSan (the
# overrides set from mod threads while the UI thread reads them, the committed snapshots, the cue); the bar edits' rules
# without the game (src/services/ui_playerbar_edits_core.h, 0.2.0-dev.33.5) the same way (the edits set from another thread
# while the detours read the snapshot):
#   native/core/tests/test-ui-playerbars.sh
# Build output: $KILN_OUT/core-tests (KILN_OUT default native/build).
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../build}/core-tests
mkdir -p "$out"
cxx=${CXX:-$(command -v clang++ || command -v g++)}
cc=${CC:-$(command -v clang || command -v gcc)}
printf '#include "services/kiln_ui_playerbars.h"\n' |
  "$cc" -std=c11 -Wall -Wextra -Werror -pedantic -fsyntax-only -I"$here/../abi" -x c -
echo "kiln_ui_playerbars.h: compiles as C11"
flags=(-std=c++20 -O1 -g -Wall -Wextra -Werror -pthread -fsanitize=address,undefined -fno-sanitize-recover=undefined
       -I"$here/../abi" -I"$here/../src/services")
"$cxx" "${flags[@]}" -o "$out/ui_playerbars_test" "$here/ui_playerbars_test.cpp"
timeout 60 "$out/ui_playerbars_test"
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -pthread -fsanitize=thread -I"$here/../abi" -I"$here/../src/services" \
  -o "$out/ui_playerbars_test-tsan" "$here/ui_playerbars_test.cpp"
if command -v setarch >/dev/null && setarch "$(uname -m)" -R true 2>/dev/null; then
  timeout 120 setarch "$(uname -m)" -R "$out/ui_playerbars_test-tsan"
else
  timeout 120 "$out/ui_playerbars_test-tsan"
fi
"$cxx" "${flags[@]}" -o "$out/ui_playerbar_edits_test" "$here/ui_playerbar_edits_test.cpp"
timeout 120 "$out/ui_playerbar_edits_test"
"$cxx" -std=c++20 -O1 -g -Wall -Wextra -Werror -pthread -fsanitize=thread -I"$here/../abi" -I"$here/../src/services"   -o "$out/ui_playerbar_edits_test-tsan" "$here/ui_playerbar_edits_test.cpp"
if command -v setarch >/dev/null && setarch "$(uname -m)" -R true 2>/dev/null; then
  timeout 120 setarch "$(uname -m)" -R "$out/ui_playerbar_edits_test-tsan"
else
  timeout 120 "$out/ui_playerbar_edits_test-tsan"
fi
# the bar edits' sigdb definitions against the exe of client 27234833 where it is at hand (KILN_CLIENT_EXE, or the launcher's exe cache)
PYTHONDONTWRITEBYTECODE=1 python3 -I "$here/ui_player_bar_edits_sigdb_test.py"

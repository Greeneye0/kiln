#!/usr/bin/env bash
# Builds and runs kiln.skills' host tests: player_scan.h, which entities the shadow table maps every server step (the
# players' records every step, the entity-map walk only when the entity count moved or now and then), against a fake
# world: the same set as a walk every step would give, and how many walks it takes; game_request.h, where
# GameTree.GameRequest writes on each build (from its reflection). No game; client_view.cpp's own test runs under Wine.
# The tree builder's host tests run here too (tree_links_test.sh, tree_edit_test.sh: made-up trees); on the game's own resource:
# tools/kfc/tests/test_skilltree_slots.py and test_skilltree_edits.py.
#   native/services/skills/tests/run.sh
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:=$here/../../../build}"
out=$KILN_OUT/skills-host-test
mkdir -p "$out"
KILN_OUT="$KILN_OUT" bash "$here/login_diagnostic_test.sh"
# Kiln's own unlock pays what the game's unlock pays under PlayerRules.SkillCost (cost_unlock, 0.2.0-dev.32.11)
KILN_OUT="$KILN_OUT" bash "$here/unlock_cost_test.sh"
# links between game nodes (G6b) and kiln#236's edits of game nodes, mod sections, the save repair and the layout checks
KILN_OUT="$KILN_OUT" bash "$here/tree_links_test.sh"
KILN_OUT="$KILN_OUT" bash "$here/tree_edit_test.sh"
# kiln#283: the SKILLS page's labels and node colours (look_logic.h, tree.cpp's "color") and their sigdb names
KILN_OUT="$KILN_OUT" bash "$here/look_test.sh"
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -fno-sanitize-recover=undefined \
  -I"$here/.." -I"$here/../../../core/abi" "$here/test_player_scan.cpp" -o "$out/test_player_scan"
# what skill unlocks cost under a factor (cost_ledger.h, PlayerRules.SkillCost, 0.2.0-dev.31.33)
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -fno-sanitize-recover=undefined \
  -I"$here/.." -I"$here/../../../core/abi" "$here/test_cost_ledger.cpp" -o "$out/test_cost_ledger"
"$out/test_cost_ledger"
"$out/test_player_scan"
# where GameTree.GameRequest writes, per build, from the game's reflection (game_request.h, kiln#175: PlayerInput 1472 ->
# 1480 on server 27054986 / client 27054636 / 27063612): a fake kiln.types of both layouts, then the five builds' own type
# tables (sigdb/types)
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -fno-sanitize-recover=undefined \
  -I"$here/.." -I"$here/../../../core/abi" -I"$here/../../items/tests" -I"$here/../../../third_party" \
  "$here/test_game_request.cpp" -o "$out/test_game_request"
"$out/test_game_request" "$here/../../../.."
# kiln.skills.client's pure part (client_view_logic.h, 0.2.0-dev.31.13), and its sigdb rows on read-only exe copies
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -fno-sanitize-recover=undefined \
  -I"$here/.." -I"$here/../../../core/abi" "$here/test_client_view.cpp" -o "$out/test_client_view"
"$out/test_client_view"
# client_view.cpp itself against a fake client world (review 31.13): cross-built (native/build.sh), run under plain Wine
"$here/../../../build.sh" skills-client-view-native-test skills-look-native-test >/dev/null
export WINEPREFIX=$KILN_OUT/skills-tests-pfx WINEDEBUG=-all WINEDLLOVERRIDES="mscoree=;mshtml=;winedbg.exe=d"
# no window may reach the desktop: an unset WAYLAND_DISPLAY means the desktop's wayland-0
unset DISPLAY; export WAYLAND_DISPLAY=kiln-no-display
mkdir -p "$WINEPREFIX"
[[ -f $WINEPREFIX/system.reg ]] || wine wineboot -i >/dev/null 2>&1
wine "$KILN_OUT/cmake/bin/skills-tests/skills-client-view-native-test.exe"
wine "$KILN_OUT/cmake/bin/skills-tests/skills-look-native-test.exe"
if [[ -n ${KILN_CLIENT_EXE:-} && -n ${KILN_SERVER_EXE:-} ]]; then
  python3 -I "$here/client_view_sigdb_test.py" --client "$KILN_CLIENT_EXE" --server "$KILN_SERVER_EXE"
else
  echo "SKIP client skill view signatures: supply KILN_CLIENT_EXE and KILN_SERVER_EXE static copies"
fi

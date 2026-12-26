#!/usr/bin/env bash
# Builds and runs kiln.playeranim's host test: the type layouts, the codec, the definition reader and the merge in C++, against
# the Python reference (tools/animcook/anicook/playergraph.py, playerstates.py, tools/kfc) on the same inputs. No game process, no Wine.
#   native/services/playeranim/tests/run.sh
# gen_cases.py runs the Python side and writes its inputs and outputs to $KILN_OUT/playeranim-host-test/cases (nothing generated is in
# the repository). With the game's player graph (set KILN_PLAYER_GRAPH to its file) the real-graph cases run too; with the
# game folder copy (KILN_GAME; no default) the clips' facts come from it and the exe's type table is checked against the bundled layouts (the exe is
# only read as a file). Without them those parts print SKIP.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:=$here/../../../build}"
out=$KILN_OUT/playeranim-host-test
mkdir -p "$out"
graph=${KILN_PLAYER_GRAPH-}
if [[ -z $graph ]]; then
  printf '%s\n' 'SKIP real-graph cases: KILN_PLAYER_GRAPH is unset'
fi
# a game folder only when KILN_GAME names one (a copy): never a default into the installed game
game=${KILN_GAME-}
exe=${game:+$game/enshrouded.exe}
[[ -n $exe && -f $exe ]] || exe=""
if [[ -z $game ]]; then
  printf '%s\n' 'SKIP game-folder cases: KILN_GAME is unset'
fi

# The service's header is C: it compiles as C11, and its structs have the sizes x64 gives them.
printf '#include "services/kiln_playeranim.h"\n_Static_assert(sizeof(KilnPaGameState) == 48, "KilnPaGameState");\n_Static_assert(sizeof(KilnPaState) == 160, "KilnPaState");\n_Static_assert(sizeof(KilnPaGraphInfo) == 40, "KilnPaGraphInfo");\n' |
  gcc -std=c11 -Wall -Wextra -pedantic -fsyntax-only -I"$here/../../../core/abi" -x c -
echo "PASS kiln_playeranim.h compiles as C11"

rm -rf "$out/cases"
python3 -I "$here/gen_cases.py" --out "$out/cases" ${graph:+--graph "$graph"} ${game:+--game "$game"}

# The villager merge (villager.cpp) against villagergraph.py: the synthetic cases, and the game's two graphs when KILN_VILLAGER_GRAPH and
# KILN_PLAYER_GRAPH name them (game data, read by path; the bundled layouts decode them).
vgraph=${KILN_VILLAGER_GRAPH-}
if [[ -z $vgraph || -z $graph ]]; then
  printf '%s\n' 'SKIP villager real-graph case: KILN_VILLAGER_GRAPH or KILN_PLAYER_GRAPH is unset'
fi
rm -rf "$out/villager-cases"
python3 -I "$here/gen_villager_cases.py" --out "$out/villager-cases" ${vgraph:+${graph:+--villager "$vgraph" --player "$graph"}}

src=("$here/test_playeranim.cpp" "$here/../typedb.cpp" "$here/../blob.cpp" "$here/../states.cpp" "$here/../merge.cpp" "$here/../villager.cpp")
inc=(-I"$here/.." -I"$here/../../../third_party")
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -fno-sanitize-recover=undefined "${inc[@]}" "${src[@]}" -o "$out/test_playeranim"
"$out/test_playeranim" "$out/cases" ${exe:+"$exe"}

# the villager merge's cases (above), byte for byte
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -fno-sanitize-recover=undefined "${inc[@]}" "$here/test_villager.cpp" "${src[@]:1}" \
  -o "$out/test_villager"
if [[ -n $game && -n $vgraph && -n $graph ]]; then
  python3 -I "$here/crafter_cases.py" prepare "$out/villager-cases" "$game"
fi
"$out/test_villager" "$out/villager-cases"
if [[ -n $game && -n $vgraph && -n $graph ]]; then
  python3 -I "$here/crafter_cases.py" check "$out/villager-cases"
fi

# The service lifecycle with an assets table that calls ready synchronously (a lock regression fails within the timeout), the
# villager merge's lifecycle on the synthetic graphs, and PlayerAnimStates.Define's OnBoot states through the boot merge of the
# synthetic player graph (gen_cases.py's synth4.bin).
g++ -std=c++20 -O1 -g -Wall -Wextra "${inc[@]}" -I"$here/platform" -I"$here/../../../core/abi" \
  "$here/test_service.cpp" "$here/../playback.cpp" "$here/../numbers.cpp" "${src[@]:1}" -o "$out/test_service"
timeout 20 "$out/test_service" "$out/service-fixtures" "$out/villager-cases" "$here/../../../../tools/animcook/types/anim-types.json" "$out/cases"

# A pose's own numbers (numbers.cpp) through a copy of the game's animation step.
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -fno-sanitize-recover=undefined "${inc[@]}" -I"$here/platform" \
  -I"$here/../../../core/abi" "$here/test_numbers.cpp" "$here/../typedb.cpp" "$here/../blob.cpp" -o "$out/test_numbers"
"$out/test_numbers"

# Corrupt reflected typedef chains fail closed, including through the merge. Never let a regression hang the runner.
g++ -std=c++20 -O1 -g -Wall -Wextra "${inc[@]}" "$here/test_typedef.cpp" "${src[@]:1}" -o "$out/test_typedef"
for mode in decode encode merge; do
  (ulimit -c 0; timeout 5 "$out/test_typedef" "$mode" "$here/../../../../tools/animcook/types/anim-types.json")
done

# The times on the game's graph, from an optimized build without sanitizers.
g++ -std=c++20 -O2 -Wall -Wextra "${inc[@]}" "${src[@]}" -o "$out/time_playeranim"
"$out/time_playeranim" --time "$out/cases" ${exe:+"$exe"}

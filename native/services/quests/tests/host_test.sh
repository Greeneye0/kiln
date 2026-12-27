#!/usr/bin/env bash
# The quest service's other host tests: NPC motion, the flame, the roster, the quest layouts, the boot texts' undo,
# the survivors and the order of clones. Its programs run side by side (core/tests/par.sh).
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
. "$here/../../../core/tests/par.sh"
out=${KILN_OUT:?set KILN_OUT}/flame-host
mkdir -p "$out"
# Pure NPC motion phase retiming (16f), with no game memory or resource files.
par motionpack "$here/run-motionpack.sh"
t_flame() {
${CXX:-g++} -std=c++20 -O1 -g -pthread -Wall -Wextra -fsanitize=address,undefined \
  -I"$here/host" -I"$here/../../../core/abi" "$here/flame_test.cpp" -o "$out/flame_test"
ASAN_OPTIONS=detect_leaks=0 "$out/flame_test"
}
par flame t_flame
t_roster() {
# the roster (package 17c): roster_core.h and the builder's admission, with the sanitizers and with threads
${CXX:-g++} -std=c++20 -O1 -g -pthread -Wall -Wextra -fsanitize=address,undefined \
  -I"$here/.." -I"$here/../../../core/abi" "$here/roster_test.cpp" "$here/../questbuild.cpp" -o "$out/roster_test"
ASAN_OPTIONS=detect_leaks=0 "$out/roster_test" "$here/../roster.cpp"
}
par roster t_roster
t_roster_tsan() {
${CXX:-g++} -std=c++20 -O1 -g -pthread -Wall -Wextra -fsanitize=thread \
  -I"$here/.." -I"$here/../../../core/abi" "$here/roster_test.cpp" "$here/../questbuild.cpp" -o "$out/roster_test_tsan"
"$out/roster_test_tsan" "$here/../roster.cpp"
}
par roster_tsan t_roster_tsan
t_quest_layout() {
# the game's quest layouts by name (0.2.0-dev.32.15): a part that does not read is off with its reason; numbers by name
${CXX:-g++} -std=c++20 -O1 -g -pthread -Wall -Wextra -fsanitize=address,undefined \
  -I"$here/.." "$here/quest_layout_test.cpp" "$here/../questbuild.cpp" -o "$out/quest_layout_test"
ASAN_OPTIONS=detect_leaks=0 "$out/quest_layout_test"
}
par quest_layout t_quest_layout
t_quest_clone_order() {
python3 -I "$here/quest_clone_order_test.py"
}
par quest_clone_order t_quest_clone_order
t_boot_text_undo() {
${CXX:-g++} -std=c++20 -O1 -g -pthread -Wall -Wextra -fsanitize=address,undefined \
  "$here/../../content/tests/boot_text_undo_test.cpp" -o "$out/boot_text_undo_test"
ASAN_OPTIONS=detect_leaks=0 "$out/boot_text_undo_test"
}
par boot_text_undo t_boot_text_undo
t_survivors() {
# kiln.survivors' game-free core (dev.31 package 18): request shapes, outcome and authorization rules, result cache, events
${CXX:-g++} -std=c++20 -O1 -g -pthread -Wall -Wextra -fsanitize=address,undefined \
  -I"$here/.." -I"$here/../../../core/abi" "$here/survivors_test.cpp" -o "$out/survivors_test"
ASAN_OPTIONS=detect_leaks=0 "$out/survivors_test"
}
par survivors t_survivors
t_survivors_tsan() {
${CXX:-g++} -std=c++20 -O1 -g -pthread -Wall -Wextra -fsanitize=thread \
  -I"$here/.." -I"$here/../../../core/abi" "$here/survivors_test.cpp" -o "$out/survivors_test_tsan"
"$out/survivors_test_tsan"
}
par survivors_tsan t_survivors_tsan
t_survivors_flow() {
# kiln.survivors' request handling (survivors.cpp) with fake services: review findings S1-S3
${CXX:-g++} -std=c++20 -O1 -g -pthread -Wall -Wextra -Wno-unused-function -Wno-missing-field-initializers -fsanitize=address,undefined \
  -I"$here/host" -I"$here/.." -I"$here/../../../core/abi" -I"$here/../../../third_party" "$here/survivors_flow_test.cpp" -o "$out/survivors_flow_test"
ASAN_OPTIONS=detect_leaks=0 "$out/survivors_flow_test"
}
par survivors_flow t_survivors_flow
t_summon_room_sigdb() {
# ... and its signatures on every client build at hand, with who in the game reaches the hooked grow (skips an absent exe)
python3 -I "$here/summon_room_sigdb_test.py"
}
par summon_room_sigdb t_summon_room_sigdb
# ... and the journal's list grow (64 NPCs), the same way
par directory_room_sigdb python3 -I "$here/directory_room_sigdb_test.py"
par local_journal_sigdb python3 -I "$here/local_journal_sigdb_test.py"
par_wait

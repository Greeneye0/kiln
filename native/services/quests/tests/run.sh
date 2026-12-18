#!/usr/bin/env bash
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
# Pure NPC motion phase retiming (16f), with no game memory or resource files.
"$here/run-motionpack.sh"
out=${KILN_OUT:?set KILN_OUT}/flame-host
mkdir -p "$out"
${CXX:-g++} -std=c++20 -O1 -g -pthread -Wall -Wextra -fsanitize=address,undefined \
  -I"$here/host" -I"$here/../../../core/abi" "$here/flame_test.cpp" -o "$out/flame_test"
ASAN_OPTIONS=detect_leaks=0 "$out/flame_test"
# the roster (package 17c): roster_core.h and the builder's admission, with the sanitizers and with threads
${CXX:-g++} -std=c++20 -O1 -g -pthread -Wall -Wextra -fsanitize=address,undefined \
  -I"$here/.." -I"$here/../../../core/abi" "$here/roster_test.cpp" "$here/../questbuild.cpp" -o "$out/roster_test"
ASAN_OPTIONS=detect_leaks=0 "$out/roster_test" "$here/../roster.cpp"
${CXX:-g++} -std=c++20 -O1 -g -pthread -Wall -Wextra -fsanitize=thread \
  -I"$here/.." -I"$here/../../../core/abi" "$here/roster_test.cpp" "$here/../questbuild.cpp" -o "$out/roster_test_tsan"
"$out/roster_test_tsan" "$here/../roster.cpp"
# the game's quest layouts by name (0.2.0-dev.32.15): a part that does not read is off with its reason; numbers by name
${CXX:-g++} -std=c++20 -O1 -g -pthread -Wall -Wextra -fsanitize=address,undefined \
  -I"$here/.." "$here/quest_layout_test.cpp" "$here/../questbuild.cpp" -o "$out/quest_layout_test"
ASAN_OPTIONS=detect_leaks=0 "$out/quest_layout_test"
# the boot build's stops (0.2.0-dev.29, contentstop): native_pack.cpp with fake Kiln services and a fake build; the texts
${CXX:-g++} -std=c++20 -O1 -g -pthread -Wall -Wextra -Wno-missing-field-initializers -fsanitize=address,undefined \
  -I"$here/host" -I"$here/.." -I"$here/../../../core/abi" -I"$here/../../../third_party" \
  "$here/native_pack_test.cpp" "$here/../bootpack.cpp" "$here/../bodyadmit.cpp" "$here/../bodypack.cpp" "$here/../questbuild.cpp" -o "$out/native_pack_test"
ASAN_OPTIONS=detect_leaks=0 "$out/native_pack_test" "$out"
# Fisher's portable body serializer: argument and finite-value boundaries (full roundtrips in tools/kfc/tests).
${CXX:-g++} -std=c++20 -O1 -g -Wall -Wextra -Wno-missing-field-initializers -fsanitize=address,undefined \
  -I"$here/.." -I"$here/../../../third_party" "$here/bodypack_test.cpp" "$here/../bodypack.cpp" "$here/../questbuild.cpp" -o "$out/bodypack_test"
ASAN_OPTIONS=detect_leaks=0 "$out/bodypack_test"
${CXX:-g++} -std=c++20 -O1 -g -Wall -Wextra -Wno-missing-field-initializers -fsanitize=address,undefined \
  -I"$here/.." -I"$here/../../../third_party" "$here/body_material_test.cpp" "$here/../bodypack.cpp" "$here/../questbuild.cpp" -o "$out/body_material_test"
ASAN_OPTIONS=detect_leaks=0 "$out/body_material_test"
# per-mod native boot rollback (16f): the real publisher with failure injection and isolated owners
${CXX:-g++} -std=c++20 -O1 -g -pthread -Wall -Wextra -Wno-missing-field-initializers -fsanitize=address,undefined \
  -I"$here/host" -I"$here/.." -I"$here/../../../core/abi" -I"$here/../../../third_party" \
  "$here/bootpack_native_test.cpp" "$here/../bootpack.cpp" "$here/../bodyadmit.cpp" "$here/../bodypack.cpp" "$here/../questbuild.cpp" -o "$out/bootpack_native_test"
ASAN_OPTIONS=detect_leaks=0 "$out/bootpack_native_test" "$out"
# The real compiler over synthetic knowledge maps: bounded per-pack resources and compact rollback records.
${CXX:-g++} -std=c++20 -O1 -g -pthread -Wall -Wextra -Wno-missing-field-initializers -fsanitize=address,undefined \
  -I"$here/.." -I"$here/../../../third_party" \
  "$here/bootpack_memory_test.cpp" "$here/../bootpack.cpp" "$here/../questpack.cpp" "$here/../bodypack.cpp" "$here/../motionclose.cpp" "$here/../motionpack.cpp" "$here/../questbuild.cpp" -o "$out/bootpack_memory_test"
ASAN_OPTIONS=detect_leaks=0 "$out/bootpack_memory_test"
${CXX:-g++} -std=c++20 -O1 -g -pthread -Wall -Wextra -Wno-missing-field-initializers -fsanitize=address,undefined \
  -I"$here/.." -I"$here/../../../third_party" \
  "$here/bootpack_compile_test.cpp" "$here/../bootpack.cpp" "$here/../questpack.cpp" "$here/../bodypack.cpp" "$here/../motionclose.cpp" "$here/../motionpack.cpp" "$here/../questbuild.cpp" -o "$out/bootpack_compile_test"
ASAN_OPTIONS=detect_leaks=0 "$out/bootpack_compile_test"
python3 -I "$here/quest_clone_order_test.py"
# The mods' recipes' knowledge (0.2.0-dev.32.3, the crafting menu's "new" mark): the one-pass build and the per-mod build's last layer
${CXX:-g++} -std=c++20 -O1 -g -pthread -Wall -Wextra -Wno-missing-field-initializers -fsanitize=address,undefined \
  -I"$here/.." -I"$here/../../../third_party" \
  "$here/auto_knowledge_test.cpp" "$here/../bootpack.cpp" "$here/../questpack.cpp" "$here/../bodypack.cpp" "$here/../motionclose.cpp" "$here/../motionpack.cpp" "$here/../questbuild.cpp" -o "$out/auto_knowledge_test"
ASAN_OPTIONS=detect_leaks=0 "$out/auto_knowledge_test"
# authored roster bodies (16f S3): the real compiler/publisher over a synthetic Fisher, and the local cook cache's admission
${CXX:-g++} -std=c++20 -O1 -g -pthread -Wall -Wextra -Wno-missing-field-initializers -fsanitize=address,undefined \
  -I"$here/.." -I"$here/../../../third_party" \
  "$here/body_runtime_test.cpp" "$here/../bootpack.cpp" "$here/../bodyadmit.cpp" "$here/../questpack.cpp" "$here/../bodypack.cpp" "$here/../motionclose.cpp" "$here/../motionpack.cpp" "$here/../questbuild.cpp" -o "$out/body_runtime_test"
ASAN_OPTIONS=detect_leaks=0 "$out/body_runtime_test"
${CXX:-g++} -std=c++20 -O1 -g -pthread -Wall -Wextra -Wno-missing-field-initializers -Wno-unused-function -fsanitize=address,undefined \
  -I"$here/host" -I"$here/.." -I"$here/../../../core/abi" -I"$here/../../../third_party" \
  "$here/body_native_test.cpp" "$here/../bootpack.cpp" "$here/../bodyadmit.cpp" "$here/../bodypack.cpp" "$here/../questbuild.cpp" -o "$out/body_native_test"
ASAN_OPTIONS=detect_leaks=0 "$out/body_native_test" "$out"
${CXX:-g++} -std=c++20 -O1 -g -pthread -Wall -Wextra -fsanitize=address,undefined \
  "$here/../../content/tests/boot_text_undo_test.cpp" -o "$out/boot_text_undo_test"
ASAN_OPTIONS=detect_leaks=0 "$out/boot_text_undo_test"
# kiln.survivors' game-free core (dev.31 package 18): request shapes, outcome and authorization rules, result cache, events
${CXX:-g++} -std=c++20 -O1 -g -pthread -Wall -Wextra -fsanitize=address,undefined \
  -I"$here/.." -I"$here/../../../core/abi" "$here/survivors_test.cpp" -o "$out/survivors_test"
ASAN_OPTIONS=detect_leaks=0 "$out/survivors_test"
${CXX:-g++} -std=c++20 -O1 -g -pthread -Wall -Wextra -fsanitize=thread \
  -I"$here/.." -I"$here/../../../core/abi" "$here/survivors_test.cpp" -o "$out/survivors_test_tsan"
"$out/survivors_test_tsan"
# kiln.survivors' request handling (survivors.cpp) with fake services: review findings S1-S3
${CXX:-g++} -std=c++20 -O1 -g -pthread -Wall -Wextra -Wno-unused-function -Wno-missing-field-initializers -fsanitize=address,undefined \
  -I"$here/host" -I"$here/.." -I"$here/../../../core/abi" -I"$here/../../../third_party" "$here/survivors_flow_test.cpp" -o "$out/survivors_flow_test"
ASAN_OPTIONS=detect_leaks=0 "$out/survivors_flow_test"
# shared progression (0.2.0-dev.32.13, knowledge-share): share_core.h's budget, plans, catch-ups and book
"$here/share_test.sh"
# the summoning menu's lists (b335): the game's 16-entry lists with no allocator, and summon_room_core.h giving one that must grow Kiln's allocator
"$here/summon_room_test.sh"
"$here/summon_staff_test.sh"
# ... and its signatures on every client build at hand, with who in the game reaches the hooked grow (skips an absent exe)
python3 -I "$here/summon_room_sigdb_test.py"
# the joined client's journal (0.2.0-dev.33.18, kiln#329): the watch book, then the client's journal symbols on every
# client build at hand (skips an absent exe)
"$here/local_journal_test.sh"
python3 -I "$here/local_journal_sigdb_test.py"

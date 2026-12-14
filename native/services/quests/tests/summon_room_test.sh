#!/usr/bin/env bash
# The game's summoning menu on the host (b335, requiredfield's crash): the lists of villagers the menu builds on its stack have
# room for 16 entries and no allocator; summon_room_core.h gives a list that must grow Kiln's allocator.
# native/services/quests/tests/summon_room_test.sh   (no game, no Wine)
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:=/tmp/kiln-quests-tests}"
out=$KILN_OUT/quests-summon-room
mkdir -p "$out"
${CXX:-g++} -std=c++20 -O1 -g -pthread -Wall -Wextra -fsanitize=address,undefined \
    -I"$here/.." "$here/summon_room_test.cpp" -o "$out/summon_room_test"
ASAN_OPTIONS=detect_leaks=1 "$out/summon_room_test"

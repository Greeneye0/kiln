#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.content gamedata: the template room, a world's template table of 16,384 places (gamedata_template_room.h), over a
# made-up copy of the game's storage, map and teardown: ASan/UBSan + TSan.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:?set KILN_OUT to the build directory}"
out=$KILN_OUT/content-tests
mkdir -p "$out"
echo "== gamedata-template-room-test (host)"
"${CXX:-c++}" -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=address,undefined -fno-sanitize-recover=all \
    -I"$here/host" -I"$here/../../../core/abi" "$here/gamedata_template_room_test.cpp" -o "$out/gamedata-template-room-test"
"$out/gamedata-template-room-test"
"${CXX:-c++}" -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=thread \
    -I"$here/host" -I"$here/../../../core/abi" "$here/gamedata_template_room_test.cpp" -o "$out/gamedata-template-room-tsan"
"$out/gamedata-template-room-tsan"

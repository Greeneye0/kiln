#!/usr/bin/env bash
# kiln.spawn's host checks: the mid-step gate for create and destroy (midstep.h) and that spawn.cpp's entry points use
# it. No game or Wine.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:=/tmp/kiln-spawn-tests}"
mkdir -p "$KILN_OUT/spawn-tests"
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined \
    -I"$here/../../../core/abi" -I"$here/.." "$here/midstep_test.cpp" -o "$KILN_OUT/spawn-tests/midstep-test"
"$KILN_OUT/spawn-tests/midstep-test" "$here/../spawn.cpp"
# The tracker sidecar on a slow disk (0.2.0-dev.29.17): the tick's calls never wait for it (tests/host/windows.h).
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread \
    -I"$here/host" -I"$here/../../../core/abi" -I"$here/../../../third_party" -I"$here/.." \
    "$here/tracker_test.cpp" "$here/../tracker.cpp" -o "$KILN_OUT/spawn-tests/tracker-test"
"$KILN_OUT/spawn-tests/tracker-test" "$KILN_OUT/spawn-tests/tracker-files"
# The template catalog at the engine's size: find() answers as before, a name lookup costs microseconds (review of G9).
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined \
    -I"$here/../../../core/abi" -I"$here/.." "$here/catalog_test.cpp" "$here/../catalog.cpp" -o "$KILN_OUT/spawn-tests/catalog-test"
"$KILN_OUT/spawn-tests/catalog-test"
# The loot node a spawn gets (loot_node.h, since 0.2.0-dev.33.17): the layout through kiln.types, the game's node rule,
# the nearest pick and the value the game's spawners pass. The spawn path itself: gate_spawn_test's test_loot_node.
g++ -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/../../../core/abi" -I"$here/.." "$here/loot_node_test.cpp" -o "$KILN_OUT/spawn-tests/loot-node-test"
"$KILN_OUT/spawn-tests/loot-node-test"
# kiln.spawn's part of the Gate's worldState kind: the real spawn.cpp over a fake engine, core and hub (review of G9).
g++ -std=c++20 -O1 -g -pthread -Wall -Wextra -fsanitize=address,undefined \
    -I"$here/host" -I"$here/../../../core/abi" -I"$here/../../../third_party" -I"$here/.." \
    "$here/gate_spawn_test.cpp" "$here/../catalog.cpp" "$here/../tracker.cpp" -o "$KILN_OUT/spawn-tests/gate-spawn-test"
ASAN_OPTIONS=detect_leaks=0 "$KILN_OUT/spawn-tests/gate-spawn-test"
# origin(): who made an entity, checked against the entity under the id now (since 0.2.0-dev.32.12).
KILN_OUT=$KILN_OUT "$here/origin_test.sh"
# deterministic game-spawn ownership (spawn_owner.h + real spawn.cpp): multi-hop chains, Fire vs Ice totem, co-op tag, ECS fallback.
g++ -std=c++20 -O1 -g -pthread -Wall -Wextra -Werror -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/host" -I"$here/../../../core/abi" -I"$here/../../../third_party" -I"$here/.." \
    "$here/spawn_owner_test.cpp" "$here/../catalog.cpp" "$here/../tracker.cpp" -o "$KILN_OUT/spawn-tests/spawn-owner-test"
ASAN_OPTIONS=detect_leaks=0 "$KILN_OUT/spawn-tests/spawn-owner-test"
# pure bitset entity-map scanner (entity_scan.h): scan_all and scan_by_template parity, mismatch detection, short buffers.
g++ -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/.." "$here/entity_scan_test.cpp" -o "$KILN_OUT/spawn-tests/entity-scan-test"
"$KILN_OUT/spawn-tests/entity-scan-test"

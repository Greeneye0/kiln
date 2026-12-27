#!/usr/bin/env bash
# The real service with fake game leaves, plus its pure parts. No game or Wine.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:=/tmp/kiln-queries-tests}"
mkdir -p "$KILN_OUT/queries-tests"
mkdir -p "$KILN_OUT/queries-tests/stubs"
cat >"$KILN_OUT/queries-tests/stubs/windows.h" <<'HEADER'
#pragma once
struct LARGE_INTEGER { long long QuadPart; };
inline int QueryPerformanceFrequency(LARGE_INTEGER* out) { out->QuadPart = 1000000000; return 1; }
inline int QueryPerformanceCounter(LARGE_INTEGER* out) { static long long now = 0; out->QuadPart = ++now; return 1; }
inline unsigned long g_stub_thread_id = 1;
inline unsigned long GetCurrentThreadId() { return g_stub_thread_id; }
HEADER
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -c \
    -I"$here/../../../core/abi" -I"$here/../../../core/src" -I"$here/../../../core/src/services" \
    -I"$here/../../../third_party" "$here/../../../core/src/services/game_functions_core.cpp" \
    -o "$KILN_OUT/queries-tests/game_functions_core.o"
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined \
    -I"$KILN_OUT/queries-tests/stubs" -I"$here/../../../core/abi" -I"$here/../../../core/src" \
    -I"$here/.." -I"$here/../../../third_party" "$here/queries_test.cpp" "$here/../path.cpp" "$here/../water.cpp" "$here/../ground.cpp" "$here/../shroud.cpp" "$here/../doors.cpp" "$here/../placement_voxels.cpp" "$here/../cells.cpp" "$KILN_OUT/queries-tests/game_functions_core.o" -pthread -o "$KILN_OUT/queries-tests/queries-test"
"$KILN_OUT/queries-tests/queries-test"
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined "$here/shroud_test.cpp" -o "$KILN_OUT/queries-tests/shroud-test"
"$KILN_OUT/queries-tests/shroud-test"
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -I"$here/../../../core/abi" -I"$here/../../../core/src" -I"$here/../../../third_party" "$here/shroud_service_test.cpp" -o "$KILN_OUT/queries-tests/shroud-service-test"
"$KILN_OUT/queries-tests/shroud-service-test"
# The playable area and the shroud (kiln#142 G2): production ground.cpp over fake hooks, kiln.types, singletons and FogSample.
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined \
    -I"$KILN_OUT/queries-tests/stubs" -I"$here/../../../core/abi" -I"$here/../../../core/src" \
    -I"$here/.." -I"$here/../../../third_party" "$here/ground_test.cpp" "$KILN_OUT/queries-tests/game_functions_core.o" -pthread -o "$KILN_OUT/queries-tests/ground-test"
"$KILN_OUT/queries-tests/ground-test"
# Which of the game's colliders stand in a body's way: production placement_colliders.cpp over a fake overlap call.
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined \
    -I"$KILN_OUT/queries-tests/stubs" -I"$here/../../../core/abi" -I"$here/../../../core/src" \
    -I"$here/.." -I"$here/../../../third_party" "$here/placement_colliders_test.cpp" "$KILN_OUT/queries-tests/game_functions_core.o" -pthread -o "$KILN_OUT/queries-tests/placement-colliders-test"
"$KILN_OUT/queries-tests/placement-colliders-test"
# kiln.queries.cells (dev.33.28): the ground under a point, a ball and a box on their way, on made up worlds.
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -I"$here/.." "$here/cells_test.cpp" -o "$KILN_OUT/queries-tests/cells-test"
"$KILN_OUT/queries-tests/cells-test"
# The service round it: the production cells.cpp over a fake voxel reader, two fake worlds and a fake core.
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined \
    -I"$KILN_OUT/queries-tests/stubs" -I"$here/../../../core/abi" -I"$here/../../../core/src" \
    -I"$here/.." -I"$here/../../../third_party" "$here/cells_service_test.cpp" "$KILN_OUT/queries-tests/game_functions_core.o" -pthread -o "$KILN_OUT/queries-tests/cells-service-test"
"$KILN_OUT/queries-tests/cells-service-test"
# path.cpp's admission (path_submit) against kiln.world's in_program, with the service's globals faked.
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined \
    -I"$KILN_OUT/queries-tests/stubs" -I"$here/../../../core/abi" \
    -I"$here/.." -I"$here/../../../third_party" "$here/path_submit_test.cpp" -o "$KILN_OUT/queries-tests/path-submit-test"
"$KILN_OUT/queries-tests/path-submit-test"
# Full production path glue; each scenario has fresh process-latched fault/owner state. Engine leaves are fakes.
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined \
    -I"$KILN_OUT/queries-tests/stubs" -I"$here/../../../core/abi" -I"$here/../../../core/src" \
    -I"$here/.." -I"$here/../../../third_party" "$here/path_lifecycle_test.cpp" "$KILN_OUT/queries-tests/game_functions_core.o" -pthread -o "$KILN_OUT/queries-tests/path-lifecycle-test"
# "-new": the same scenario on server 27054986's GetPathQueryResult record (counter u16 +0x20, result +0x22)
for scenario in extended extended-new lost-stamp feature layout result-layout result-missing gates found partial unsupported empty truncated copy nonfinite no-path \
    cancel-before cancel identity retire world world-result realm grid program fault-defaults fault-create fault-result fault-destroy \
    found-new partial-new no-path-new unsupported-new; do
    "$KILN_OUT/queries-tests/path-lifecycle-test" "$scenario"
done

# Extended records and runtime-reflected creature profiles (shifted layouts).
for test in extended_abi path_profile; do
    g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -I"$here/../../../core/abi" \
        "$here/${test}_test.cpp" -o "$KILN_OUT/queries-tests/${test}-test"
    "$KILN_OUT/queries-tests/${test}-test"
done

# Directional doors: real production glue and persisted sidecar I/O over fake world leaves.
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread \
    -I"$here/../../../core/abi" -I"$here/../../../third_party" "$here/doors_test.cpp" -o "$KILN_OUT/queries-tests/doors-test"
"$KILN_OUT/queries-tests/doors-test" "$KILN_OUT/queries-tests" \
    "$here/../../../../sigdb/types/server/f0d824be7fcd48ebfe2458ff5c28da26060c2074e3ec1fcac587e5a1d508aeb2.json"

#!/usr/bin/env bash
# kiln.world on the host, part of what run.sh starts: the AI target backend, frame generations, the entity lifetime's
# signature data, the placement scans, boot declarations, programs in a client's worlds, writes, budgets and wraps.
# Its programs run side by side (core/tests/par.sh).
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:?set KILN_OUT}/world-host-test
mkdir -p "$out"
. "$here/../../../core/tests/par.sh"
par gate_ai_target "$here/test-gate-ai-target.sh"
t_frame_generation() {
# Retain only the production frame generation path and its host leaves.
g++ -std=c++20 -O1 -g -pthread -Wall -Wextra -ffunction-sections -fdata-sections -Wl,--gc-sections \
    -D__fastcall= -I"$here/../../../core/abi" -I"$here/../../../third_party" \
    "$here/frame_generation_test.cpp" "$here/../lifetime_ledger.cpp" -o "$out/frame_generation_test"
"$out/frame_generation_test"
}
par frame_generation t_frame_generation
par entity_lifetime_sigdb python3 -I "$here/entity_lifetime_sigdb_test.py" Definitions Dependents
t_placement_origins() {
# Placement scans read both ordinary and colliderless CurrentTransform rows in bounded typed columns.
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -I"$here/../../../core/abi" \
    "$here/placement_origins_test.cpp" -o "$out/placement_origins_test"
"$out/placement_origins_test"
# The trusted transport uses the real provider with fake world/clock leaves.
mkdir -p "$out/origin-stubs"
printf '%s\n' '#pragma once' 'inline unsigned long GetCurrentThreadId() { return 1; }' > "$out/origin-stubs/windows.h"
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -I"$out/origin-stubs" -I"$here/../../../core/abi" \
    -DKILN_WORLD_ORIGIN_BUDGET_MS=250 "$here/placement_origins_boundary_test.cpp" "$here/../placement_origins.cpp" -o "$out/placement_origins_boundary_test"
"$out/placement_origins_boundary_test"
"$out/placement_origins_boundary_test" hosted
# Every product build targets Windows (clang-cl defines _WIN32) and keeps the provider's 3 ms deadline: there the host
# tests' longer deadline is a compile error, whatever CXXFLAGS a build inherits. Preprocessed only, as for Windows.
origin_pp=(g++ -std=c++20 -E -D_WIN32 -I"$out/origin-stubs" -I"$here/../../../core/abi" "$here/../placement_origins.cpp")
"${origin_pp[@]}" -o "$out/origin-win.ii"
grep -qF 'constexpr auto kOriginBudget = std::chrono::milliseconds(3);' "$out/origin-win.ii" ||
    { echo "placement_origins.cpp: a Windows build's origin scan deadline is not 3 ms" >&2; exit 1; }
grep -qF 'constexpr auto kPositionBudget = std::chrono::milliseconds(8);' "$out/origin-win.ii" ||
    { echo "placement_origins.cpp: a Windows build's combat batch deadline is not 8 ms" >&2; exit 1; }
if "${origin_pp[@]}" -DKILN_WORLD_ORIGIN_BUDGET_MS=250 -o /dev/null 2>"$out/origin-win-budget.log" ||
    ! grep -qF 'KILN_WORLD_ORIGIN_BUDGET_MS is for host tests only' "$out/origin-win-budget.log"; then
    echo "placement_origins.cpp: a Windows build accepted the host tests' origin scan deadline" >&2; exit 1
fi
echo "private origin scan: Windows builds keep the 3 ms deadline and refuse the test deadline"
}
par placement_origins t_placement_origins
t_boot() {
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -I"$here/../../../third_party" -I"$here/../../../core/abi" "$here/boot_test.cpp" -o "$out/boot_test"
"$out/boot_test"
}
par boot t_boot
t_client_world() {
# client_world_test: Kiln programs in a client's client world and prediction storage (0.2.0-dev.29, chapter 14) over a
# fake process with three worlds (a host's server world, its client world, the prediction storage).
g++ -std=c++20 -O1 -g -pthread -Wall -Wextra -fsanitize=address,undefined -D__fastcall= \
    -I"$here/host" -I"$here/../../../third_party" -I"$here/../../../core/abi" -I"$here/../../../core/src" \
    -I"$here/../../../core/src/services" "$here/client_world_test.cpp" "$here/../../../core/src/services/game_functions_core.cpp" \
    -o "$out/client_world_test"
"$out/client_world_test" "$here/abi.json"
}
par client_world t_client_world
t_writes() {
# writes_test links a consumer compiled against the v2 header 0.2.0-dev.26 shipped (tests/v2 comes first for it).
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -I"$here/v2" -I"$here/../../../core/abi/services" \
    -I"$here/../../../core/abi" -c "$here/v2_consumer.cpp" -o "$out/v2_consumer.o"
g++ -std=c++20 -O1 -g -pthread -Wall -Wextra -fsanitize=address,undefined -I"$here/../../../third_party" -I"$here/../../../core/abi" \
    "$here/writes_test.cpp" "$out/v2_consumer.o" -o "$out/writes_test"
"$out/writes_test" "$here/parity.json"
}
par writes t_writes
t_budget() {
# budget_test: kiln.world.budget (0.2.0-dev.29) over a fake session, directory and slot ledger.
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -D__fastcall= -I"$here/host" \
    -I"$here/../../../third_party" -I"$here/../../../core/abi" "$here/budget_test.cpp" -o "$out/budget_test"
"$out/budget_test"
}
par budget t_budget
t_wraps() {
# wraps_test: kiln.world v4 (the game's programs: directory, lab switch, wraps) over a fake world table.
g++ -std=c++20 -O1 -g -pthread -Wall -Wextra -fsanitize=address,undefined -D__fastcall= -I"$here/host" \
    -I"$here/../../../third_party" -I"$here/../../../core/abi" -I"$here/../../../core/src" \
    -I"$here/../../../core/src/services" "$here/wraps_test.cpp" "$here/../../../core/src/services/game_functions_core.cpp" \
    -o "$out/wraps_test"
"$out/wraps_test" "$here/abi.json"
}
par wraps t_wraps
par_wait

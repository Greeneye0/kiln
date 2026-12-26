#!/usr/bin/env bash
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:?set KILN_OUT}/world-host-test
mkdir -p "$out"
# AI target byte codec and its per-build layout (the game's reflection), under ASan/UBSan.
"$here/ai_target_codec_test.sh"
"$here/test-gate-ai-target.sh"
"$here/lifetime_hooks_test.sh"
# Retain only the production frame generation path and its host leaves.
g++ -std=c++20 -O1 -g -pthread -Wall -Wextra -ffunction-sections -fdata-sections -Wl,--gc-sections \
    -D__fastcall= -I"$here/../../../core/abi" -I"$here/../../../third_party" \
    "$here/frame_generation_test.cpp" "$here/../lifetime_ledger.cpp" -o "$out/frame_generation_test"
"$out/frame_generation_test"
# The engine and write integration cases already run below under both sanitizers.
"$here/lifetime_test.sh" --ledger-only
python3 -I "$here/entity_lifetime_sigdb_test.py" Definitions Dependents
"$here/attachment_test.sh"
"$here/drawn_slots_test.sh"
"$here/placement_find_test.sh"
"$here/template_read_test.sh"
"$here/rider_focus_test.sh"
"$here/relevance_range_test.sh"
if [[ -n ${KILN_CLIENT_EXE:-} && -n ${KILN_SERVER_EXE:-} ]]; then
  python3 -I "$here/relevance_range_sigdb_test.py" --client "$KILN_CLIENT_EXE" --server "$KILN_SERVER_EXE"
fi
"$here/rider_fall_test.sh"
"$here/rider_airborne_test.sh"
"$here/rider_pairs_test.sh"
"$here/rider_departures_test.sh"
"$here/rider_mount_contact_test.sh"
"$here/rider_rock_check_test.sh"
"$here/rider_landing_test.sh"
"$here/rider_realm_test.sh"
"$here/rider_recovery_test.sh"
"$here/rider_recovery_provider_test.sh"
"$here/rider_teleport_test.sh"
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
if "${origin_pp[@]}" -DKILN_WORLD_ORIGIN_BUDGET_MS=250 -o /dev/null 2>"$out/origin-win-budget.log" ||
    ! grep -qF 'KILN_WORLD_ORIGIN_BUDGET_MS is for host tests only' "$out/origin-win-budget.log"; then
    echo "placement_origins.cpp: a Windows build accepted the host tests' origin scan deadline" >&2; exit 1
fi
echo "private origin scan: Windows builds keep the 3 ms deadline and refuse the test deadline"
"$here/rider_landing_budget_test.sh"
"$here/client_attachment_slots_test.sh"
"$here/rider_view_test.sh"
"$here/rider_seat_test.sh"
"$here/flight_lead_test.sh"
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -I"$here/../../../third_party" -I"$here/../../../core/abi" "$here/boot_test.cpp" -o "$out/boot_test"
"$out/boot_test"
g++ -std=c++20 -O1 -g -pthread -Wall -Wextra -fsanitize=address,undefined -D__fastcall= \
    -I"$here/host" -I"$here/../../../core/abi" -I"$here/../../../core/src" -I"$here/../../../core/src/services" \
    -I"$here/../../../third_party" "$here/programs_test.cpp" "$here/../../../core/src/services/game_functions_core.cpp" \
    -o "$out/programs_test"
"$out/programs_test"
# client_world_test: Kiln programs in a client's client world and prediction storage (0.2.0-dev.29, chapter 14) over a
# fake process with three worlds (a host's server world, its client world, the prediction storage).
g++ -std=c++20 -O1 -g -pthread -Wall -Wextra -fsanitize=address,undefined -D__fastcall= \
    -I"$here/host" -I"$here/../../../third_party" -I"$here/../../../core/abi" -I"$here/../../../core/src" \
    -I"$here/../../../core/src/services" "$here/client_world_test.cpp" "$here/../../../core/src/services/game_functions_core.cpp" \
    -o "$out/client_world_test"
"$out/client_world_test" "$here/abi.json"

# writes_test links a consumer compiled against the v2 header 0.2.0-dev.26 shipped (tests/v2 comes first for it).
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -I"$here/v2" -I"$here/../../../core/abi/services" \
    -I"$here/../../../core/abi" -c "$here/v2_consumer.cpp" -o "$out/v2_consumer.o"
g++ -std=c++20 -O1 -g -pthread -Wall -Wextra -fsanitize=address,undefined -I"$here/../../../third_party" -I"$here/../../../core/abi" \
    "$here/writes_test.cpp" "$out/v2_consumer.o" -o "$out/writes_test"
"$out/writes_test" "$here/parity.json"

# budget_test: kiln.world.budget (0.2.0-dev.29) over a fake session, directory and slot ledger.
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -D__fastcall= -I"$here/host" \
    -I"$here/../../../third_party" -I"$here/../../../core/abi" "$here/budget_test.cpp" -o "$out/budget_test"
"$out/budget_test"

# ecs_reads_test: verified-copy ECS reads over a fake engine memory model (identity, snapshots, queries,
# concurrency), under ASan/UBSan and ThreadSanitizer.
g++ -std=c++20 -O1 -g -pthread -Wall -Wextra -fsanitize=address,undefined -I"$here/../../../core/abi" \
    "$here/ecs_reads_test.cpp" "$here/../ecs_reads.cpp" -o "$out/ecs_reads_test_asan"
"$out/ecs_reads_test_asan"
g++ -std=c++20 -O1 -g -pthread -Wall -Wextra -fsanitize=thread -I"$here/../../../core/abi" \
    "$here/ecs_reads_test.cpp" "$here/../ecs_reads.cpp" -o "$out/ecs_reads_test_tsan"
TSAN_OPTIONS=halt_on_error=1:exitcode=66 "$out/ecs_reads_test_tsan"

# ecs_engine_test: the engine backend of those reads (ecs_engine.cpp) under the same logic, over the real kiln.engine
# (booted through kiln_plugin_main with a fake core) and a fake engine laid out from both exact profiles, with an entity
# world in it; under ASan/UBSan and ThreadSanitizer.
engine="$here/../../engine"
for kind in asan tsan; do
  if [[ $kind == asan ]]; then san=(-fsanitize=address,undefined -fno-sanitize-recover=undefined); else san=(-fsanitize=thread); fi
  g++ -std=c++20 -O1 -g -pthread -Wall -Wextra -Werror "${san[@]}" -I"$engine" -I"$engine/../../third_party" -I"$engine/include" -I"$engine/tests" \
      -I"$here/../../../core/abi" "$here/ecs_engine_test.cpp" "$here/../ecs_engine.cpp" "$here/../ecs_lookup.cpp" "$here/../ecs_reads.cpp" "$here/../lifetime_ledger.cpp" \
      "$engine/engine.cpp" "$engine/profiles.cpp" "$engine/profile_image.cpp" "$engine/identity.cpp" "$engine/resolve.cpp" "$engine/gate.cpp" "$engine/resource_guard.cpp" \
      "$engine/invoke.cpp" "$engine/tests/host/memory_host.cpp" "$engine/tests/host/invoke_host.cpp" \
      -o "$out/ecs_engine_test_$kind"
  TSAN_OPTIONS=halt_on_error=1:exitcode=66 "$out/ecs_engine_test_$kind"
done

# ecs_writes_test: the compare-exchange writes (ecs_writes.cpp, ecs_write_hold.cpp, ecs_write_policy.cpp) over the same
# real kiln.engine (its write gate) and fake engine, every outcome forced, racing writers against a simulated frame,
# the policy against sigdb's reflection of both exact builds; under ASan/UBSan and ThreadSanitizer. lint_hold.py checks
# the code that runs inside the hold for waits, locks, allocations, logs, KilnApi calls and unbounded loops.
python3 -I "$here/lint_hold.py"
for kind in asan tsan; do
  if [[ $kind == asan ]]; then san=(-fsanitize=address,undefined -fno-sanitize-recover=undefined); else san=(-fsanitize=thread); fi
  g++ -std=c++20 -O1 -g -pthread -Wall -Wextra -Werror -Wno-mismatched-new-delete "${san[@]}" -DKILN_ENGINE_GATE_TEST_POINTS \
      -DKILN_WORLD_HOLD_TEST_POINTS -I"$engine" -I"$engine/../../third_party" -I"$engine/include" -I"$engine/tests" -I"$here/../../../core/abi" \
      -I"$here/../../../third_party" "$here/ecs_writes_test.cpp" "$here/../ecs_writes.cpp" "$here/../ecs_write_hold.cpp" \
      "$here/../ecs_write_policy.cpp" "$here/../ecs_engine.cpp" "$here/../ecs_lookup.cpp" "$here/../ecs_reads.cpp" "$here/../lifetime_ledger.cpp" \
      "$engine/engine.cpp" "$engine/profiles.cpp" "$engine/profile_image.cpp" "$engine/identity.cpp" "$engine/resolve.cpp" "$engine/gate.cpp" "$engine/resource_guard.cpp" \
      "$engine/invoke.cpp" "$engine/tests/host/memory_host.cpp" "$engine/tests/host/invoke_host.cpp" \
      -o "$out/ecs_writes_test_$kind"
  TSAN_OPTIONS=halt_on_error=1:exitcode=66 "$out/ecs_writes_test_$kind" "$here/../../../../sigdb/types"
done

# named_services_test: the named services (named_services.cpp, named_service_hold.cpp) over the same real kiln.engine
# (its write gate) and fake engine, with the game's named-service registry laid out from each profile's typed
# serviceLayout: every outcome, the gate hold, sessions, owners, the binding's checks, racing writers against a simulated
# frame; under ASan/UBSan and ThreadSanitizer (lint_hold.py above covers named_service_hold.cpp too).
for kind in asan tsan; do
  if [[ $kind == asan ]]; then san=(-fsanitize=address,undefined -fno-sanitize-recover=undefined); else san=(-fsanitize=thread); fi
  g++ -std=c++20 -O1 -g -pthread -Wall -Wextra -Werror -Wno-mismatched-new-delete "${san[@]}" -DKILN_ENGINE_GATE_TEST_POINTS \
      -DKILN_WORLD_HOLD_TEST_POINTS -I"$engine" -I"$engine/../../third_party" -I"$engine/include" -I"$engine/tests" -I"$here/../../../core/abi" \
      -I"$here/../../../third_party" "$here/named_services_test.cpp" "$here/../named_services.cpp" \
      "$here/../named_service_hold.cpp" "$engine/engine.cpp" "$engine/profiles.cpp" "$engine/profile_image.cpp" "$engine/identity.cpp" "$engine/resolve.cpp" "$engine/gate.cpp" \
      "$engine/resource_guard.cpp" "$engine/invoke.cpp" "$engine/tests/host/memory_host.cpp" \
      "$engine/tests/host/invoke_host.cpp" -o "$out/named_services_test_$kind"
  TSAN_OPTIONS=halt_on_error=1:exitcode=66 "$out/named_services_test_$kind"
done

# ecs_prod_test: the production wiring of the write events (ecs_prod.cpp) over a fake core with kiln.hooks' owner-retiring
# observer: a subscription before on_ready carries over, one of an owner revoked before on_ready ends.
for kind in asan tsan; do
  if [[ $kind == asan ]]; then san=(-fsanitize=address,undefined -fno-sanitize-recover=undefined); else san=(-fsanitize=thread); fi
  g++ -std=c++20 -O1 -g -pthread -Wall -Wextra -Werror "${san[@]}" -D__fastcall= -I"$engine" -I"$engine/../../third_party" -I"$engine/include" \
      -I"$here/../../../core/abi" -I"$here/../../../third_party" "$here/ecs_prod_test.cpp" "$here/../ecs_prod.cpp" \
      "$here/../ecs_writes.cpp" "$here/../ecs_write_hold.cpp" "$here/../ecs_write_policy.cpp" "$here/../ecs_engine.cpp" \
      "$here/../ecs_lookup.cpp" "$here/../ecs_reads.cpp" "$here/../lifetime_ledger.cpp" -o "$out/ecs_prod_test_$kind"
  TSAN_OPTIONS=halt_on_error=1:exitcode=66 "$out/ecs_prod_test_$kind"
done

# wraps_test: kiln.world v4 (the game's programs: directory, lab switch, wraps) over a fake world table.
g++ -std=c++20 -O1 -g -pthread -Wall -Wextra -fsanitize=address,undefined -D__fastcall= -I"$here/host" \
    -I"$here/../../../third_party" -I"$here/../../../core/abi" -I"$here/../../../core/src" \
    -I"$here/../../../core/src/services" "$here/wraps_test.cpp" "$here/../../../core/src/services/game_functions_core.cpp" \
    -o "$out/wraps_test"
"$out/wraps_test" "$here/abi.json"

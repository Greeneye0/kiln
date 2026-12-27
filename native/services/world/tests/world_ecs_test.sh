#!/usr/bin/env bash
# kiln.world's ECS reads, named services and write events on the host, part of what run.sh starts, under ASan/UBSan and
# ThreadSanitizer. The engine's reads and the compare-exchange writes are lifetime_test.sh. Side by side (core/tests/par.sh).
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:?set KILN_OUT}/world-host-test
mkdir -p "$out"
. "$here/../../../core/tests/par.sh"
t_ecs_reads_asan() {
# ecs_reads_test: verified-copy ECS reads over a fake engine memory model (identity, snapshots, queries,
# concurrency), under ASan/UBSan and ThreadSanitizer.
g++ -std=c++20 -O1 -g -pthread -Wall -Wextra -fsanitize=address,undefined -I"$here/../../../core/abi" \
    "$here/ecs_reads_test.cpp" "$here/../ecs_reads.cpp" -o "$out/ecs_reads_test_asan"
"$out/ecs_reads_test_asan"
}
par ecs_reads_asan t_ecs_reads_asan
t_ecs_reads_tsan() {
g++ -std=c++20 -O1 -g -pthread -Wall -Wextra -fsanitize=thread -I"$here/../../../core/abi" \
    "$here/ecs_reads_test.cpp" "$here/../ecs_reads.cpp" -o "$out/ecs_reads_test_tsan"
TSAN_OPTIONS=halt_on_error=1:exitcode=66 "$out/ecs_reads_test_tsan"
}
par ecs_reads_tsan t_ecs_reads_tsan
engine="$here/../../engine"
# named_services_test: the named services (named_services.cpp, named_service_hold.cpp) over the same real kiln.engine
# (its write gate) and fake engine, with the game's named-service registry laid out from each profile's typed
# serviceLayout: every outcome, the gate hold, sessions, owners, the binding's checks, racing writers against a simulated
# frame; under ASan/UBSan and ThreadSanitizer (lint_hold.py above covers named_service_hold.cpp too).
t_named_services() {
  local kind=$1 san
  if [[ $kind == asan ]]; then san=(-fsanitize=address,undefined -fno-sanitize-recover=undefined); else san=(-fsanitize=thread); fi
  g++ -std=c++20 -O1 -g -pthread -Wall -Wextra -Werror -Wno-mismatched-new-delete "${san[@]}" -DKILN_ENGINE_GATE_TEST_POINTS \
      -DKILN_WORLD_HOLD_TEST_POINTS -I"$engine" -I"$engine/../../third_party" -I"$engine/include" -I"$engine/tests" -I"$here/../../../core/abi" \
      -I"$here/../../../third_party" "$here/named_services_test.cpp" "$here/../named_services.cpp" \
      "$here/../named_service_hold.cpp" "$engine/engine.cpp" "$engine/profiles.cpp" "$engine/profile_image.cpp" "$engine/identity.cpp" "$engine/resolve.cpp" "$engine/gate.cpp" \
      "$engine/resource_guard.cpp" "$engine/invoke.cpp" "$engine/tests/host/memory_host.cpp" \
      "$engine/tests/host/invoke_host.cpp" -o "$out/named_services_test_$kind"
  TSAN_OPTIONS=halt_on_error=1:exitcode=66 "$out/named_services_test_$kind"
}
for kind in asan tsan; do par "named_services_$kind" t_named_services "$kind"; done
# ecs_prod_test: the production wiring of the write events (ecs_prod.cpp) over a fake core with kiln.hooks' owner-retiring
# observer: a subscription before on_ready carries over, one of an owner revoked before on_ready ends.
t_ecs_prod() {
  local kind=$1 san
  if [[ $kind == asan ]]; then san=(-fsanitize=address,undefined -fno-sanitize-recover=undefined); else san=(-fsanitize=thread); fi
  g++ -std=c++20 -O1 -g -pthread -Wall -Wextra -Werror "${san[@]}" -D__fastcall= -I"$engine" -I"$engine/../../third_party" -I"$engine/include" \
      -I"$here/../../../core/abi" -I"$here/../../../third_party" "$here/ecs_prod_test.cpp" "$here/../ecs_prod.cpp" \
      "$here/../ecs_writes.cpp" "$here/../ecs_write_hold.cpp" "$here/../ecs_write_policy.cpp" "$here/../ecs_engine.cpp" \
      "$here/../ecs_lookup.cpp" "$here/../ecs_reads.cpp" "$here/../lifetime_ledger.cpp" -o "$out/ecs_prod_test_$kind"
  TSAN_OPTIONS=halt_on_error=1:exitcode=66 "$out/ecs_prod_test_$kind"
}
for kind in asan tsan; do par "ecs_prod_$kind" t_ecs_prod "$kind"; done
par_wait

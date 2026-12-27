#!/usr/bin/env bash
# kiln.world's entity lifetime ledger (world.entity_incarnation, dev.33): the ledger alone (lifetime_test.cpp: ABA reuse,
# epoch invalidation, late enrollment, overflow, concurrent readers and writers), then as the generation of the entity
# reads over the real kiln.engine and a fake engine of each exact profile (ecs_engine_test.cpp "lifetime"), then the
# compare-exchange writes' refusals (ecs_writes_test.cpp "lifetime"); under ASan/UBSan and ThreadSanitizer. lint_hold.py
# checks the ledger's reader (lifetime_ledger.h) with the rest of the code that runs inside the engine's write gate hold.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:?set KILN_OUT}/world-lifetime-test
mkdir -p "$out"
python3 -I "$here/lint_hold.py"
engine="$here/../../engine"
. "$here/../../../core/tests/par.sh"  # the programs side by side
t_ledger() {
  local kind=$1 san
  if [[ $kind == asan ]]; then san=(-fsanitize=address,undefined -fno-sanitize-recover=undefined); else san=(-fsanitize=thread); fi
  g++ -std=c++20 -O1 -g -pthread -Wall -Wextra -Werror "${san[@]}" -DKILN_TEST_CALLOC -Wl,--wrap=calloc \
      -I"$here/.." "$here/lifetime_test.cpp" "$here/../lifetime_ledger.cpp" \
      -o "$out/lifetime_test_$kind"
  TSAN_OPTIONS=halt_on_error=1:exitcode=66 "$out/lifetime_test_$kind"
}
t_engine() {
  local kind=$1 san
  if [[ $kind == asan ]]; then san=(-fsanitize=address,undefined -fno-sanitize-recover=undefined); else san=(-fsanitize=thread); fi
  g++ -std=c++20 -O1 -g -pthread -Wall -Wextra -Werror "${san[@]}" -I"$engine" -I"$engine/../../third_party" -I"$engine/include" -I"$engine/tests" \
      -I"$here/../../../core/abi" "$here/ecs_engine_test.cpp" "$here/../ecs_engine.cpp" "$here/../ecs_lookup.cpp" "$here/../ecs_reads.cpp" \
      "$here/../lifetime_ledger.cpp" "$engine/engine.cpp" "$engine/profiles.cpp" "$engine/profile_image.cpp" "$engine/identity.cpp" "$engine/resolve.cpp" "$engine/gate.cpp" \
      "$engine/resource_guard.cpp" "$engine/invoke.cpp" "$engine/tests/host/memory_host.cpp" "$engine/tests/host/invoke_host.cpp" \
      -o "$out/ecs_engine_test_$kind"
  TSAN_OPTIONS=halt_on_error=1:exitcode=66 "$out/ecs_engine_test_$kind"
}
t_writes() {
  local kind=$1 san
  if [[ $kind == asan ]]; then san=(-fsanitize=address,undefined -fno-sanitize-recover=undefined); else san=(-fsanitize=thread); fi
  g++ -std=c++20 -O1 -g -pthread -Wall -Wextra -Werror -Wno-mismatched-new-delete "${san[@]}" -DKILN_ENGINE_GATE_TEST_POINTS \
      -DKILN_WORLD_HOLD_TEST_POINTS -I"$engine" -I"$engine/include" -I"$engine/tests" -I"$here/../../../core/abi" \
      -I"$here/../../../third_party" "$here/ecs_writes_test.cpp" "$here/../ecs_writes.cpp" "$here/../ecs_write_hold.cpp" \
      "$here/../ecs_write_policy.cpp" "$here/../ecs_engine.cpp" "$here/../ecs_lookup.cpp" "$here/../ecs_reads.cpp" \
      "$here/../lifetime_ledger.cpp" "$engine/engine.cpp" "$engine/profiles.cpp" "$engine/profile_image.cpp" "$engine/identity.cpp" "$engine/resolve.cpp" "$engine/gate.cpp" \
      "$engine/resource_guard.cpp" "$engine/invoke.cpp" "$engine/tests/host/memory_host.cpp" "$engine/tests/host/invoke_host.cpp" \
      -o "$out/ecs_writes_test_$kind"
  TSAN_OPTIONS=halt_on_error=1:exitcode=66 "$out/ecs_writes_test_$kind" "$here/../../../../sigdb/types"
}
for kind in asan tsan; do
  par "lifetime_$kind" t_ledger "$kind"
  [[ ${1:-} != --ledger-only ]] || continue
  par "ecs_engine_$kind" t_engine "$kind"
  par "ecs_writes_$kind" t_writes "$kind"
done
par_wait
echo "world lifetime: ok"

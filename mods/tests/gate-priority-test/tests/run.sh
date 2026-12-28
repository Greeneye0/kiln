#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Host tests of gate-priority-test: the mod's code against a fake Kiln whose kiln.world is the real compare-exchange
# code over the fake engine (tests/harness.h), every scenario under ASan/UBSan and ThreadSanitizer, one process each.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
root=$(cd "$here/../../../.." && pwd)
out=${KILN_OUT:?set KILN_OUT}/gate-priority-test
mkdir -p "$out"
engine=$root/native/services/engine
world=$root/native/services/world
scenarios=(padding write steps-60hz tail-3ms hang raise-off slow-restore v1-stats noop named named-offset named-field named-gap tracked no-padding other-world no-world no-file bad-config stop stop-warmup uncertain-change uncertain-restore)
for kind in asan tsan; do
  if [[ $kind == asan ]]; then san=(-fsanitize=address,undefined -fno-sanitize-recover=undefined); else san=(-fsanitize=thread); fi
  g++ -std=c++20 -O1 -g -pthread -Wall -Wextra -Werror "${san[@]}" -I"$here/.." -I"$here" -I"$engine" -I"$engine/include" \
      -I"$engine/tests" -I"$world" -I"$world/tests" -I"$root/native/core/abi" -I"$root/native/third_party" \
      "$here/kit_test.cpp" "$here/../kit.cpp" "$world/ecs_engine.cpp" "$world/ecs_lookup.cpp" "$world/ecs_reads.cpp" \
      "$world/ecs_writes.cpp" "$world/ecs_write_hold.cpp" "$world/ecs_write_policy.cpp" "$engine/resolve.cpp" \
      "$engine/gate.cpp" "$engine/tests/host/memory_host.cpp" -o "$out/kit_test_$kind"
  for s in "${scenarios[@]}"; do
    log=$out/$kind-$s.log
    # Whether a try comes between two updates (and the server's own step rate) is also up to the machine: one that is
    # short of time stretches calls past the 13.7 ms gap. A fault of the mod is there at every speed, so these timing
    # conditions, and only when nothing else is wrong, are retried with a 2x and 5x slower server (scenarios.h, slower()).
    # So is slow-restore's median hold, a time by the clock: once, 2x slower.
    left=0
    slow=1
    [[ $s != steps-60hz ]] || left=2
    [[ $s != slow-restore ]] || left=1
    until GATE_PRIORITY_SLOW=$slow TSAN_OPTIONS=halt_on_error=1:exitcode=66 "$out/kit_test_$kind" "$s" "$root/sigdb/types" > "$log" 2>&1; do
      bad=$(grep -E '^FAIL|ERROR|WARNING: ThreadSanitizer|runtime error' "$log" | head -20) || true
      printf '%s\n' "$bad"
      timing_only=1
      [[ -n $bad ]] || timing_only=0
      while IFS= read -r line; do
        [[ -z $line ]] && continue
        case $line in
          'FAIL steps-60hz: at least 95% of the pairs'\'' first tries came between two updates '*|\
          'FAIL steps-60hz: at least 90 pairs changed the byte '*|\
          'FAIL steps-60hz: the steps were recorded '*|\
          'FAIL slow-restore: run.json: hold p50 '*) ;;
          *) timing_only=0; break ;;
        esac
      done <<< "$bad"
      if ((left-- > 0 && timing_only)); then
        if ((slow == 1)); then slow=2; else slow=5; fi
        printf 'gate-priority-test [%s] %s: once more, %s times slower\n' "$kind" "$s" "$slow"
        continue
      fi
      printf 'gate-priority-test [%s] %s: FAILED (log: %s)\n' "$kind" "$s" "$log"
      exit 1
    done
    printf 'gate-priority-test [%s] %s\n' "$kind" "$(tail -1 "$log")"
  done
done

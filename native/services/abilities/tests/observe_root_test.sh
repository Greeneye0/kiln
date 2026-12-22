#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# 33.25: an observed native's ImpactRef.Root is read at the call (observe_root_test.cpp). abilities.cpp's own code: the
# event queue, the slots, resolve .. dispatch_wrapped and the ECS bridge, over a fake game; with ASan/UBSan, then once
# more at -O2 without a sanitizer for the read's cost per observed call (printed; it fails only on a wrong answer).
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:?set KILN_OUT}/abilities-observe-root
mkdir -p "$out"
python3 -I - "$here/../abilities.cpp" "$out" <<'PY'
from pathlib import Path
import sys
s = Path(sys.argv[1]).read_text()
out = Path(sys.argv[2])
def cut(start, end):
    i = s.index(start)
    return s[i:s.index(end, i)]
(out / 'observe_events_under_test.h').write_text(cut('bool push_event(', '\n// ---------------------------------------------------------------------------------------- natives (slots)'))
(out / 'observe_slot_under_test.h').write_text(cut('enum SlotKind', '\nstd::unordered_map<uint32_t, int> g_slot_of'))
(out / 'observe_under_test.h').write_text(cut('// Resolves an argument value', '\nstd::string format_value('))
(out / 'observe_ecs_under_test.h').write_text(cut('const EcsView* ecs_for(', '// ---- the watchdog'))
PY
inc=(-I"$here/.." -I"$here/../../../core/abi" -I"$here/../../../third_party" -I"$out")
g++ -std=c++20 -O1 -g -pthread -Wall -Wextra -fsanitize=address,undefined -fno-sanitize-recover=undefined -D__fastcall= \
    "${inc[@]}" "$here/observe_root_test.cpp" -o "$out/observe_root_test"
"$out/observe_root_test"
g++ -std=c++20 -O2 -pthread -DOBSERVE_BENCH -D__fastcall= "${inc[@]}" "$here/observe_root_test.cpp" -o "$out/observe_bench"
"$out/observe_bench"

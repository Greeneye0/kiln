#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:?set KILN_OUT}/abilities-sequence-layout
mkdir -p "$out"
python3 - "$here/../abilities.cpp" "$out/sequence_state_under_test.h" <<'PY'
from pathlib import Path
import sys
s = Path(sys.argv[1]).read_text(); start = s.index('KilnResult KILN_CALL t_sequence_state(')
out = Path(sys.argv[2]); out.write_text(s[start:s.index('\n}\n', start) + 3])
start = s.index('struct SeqHold {'); end = s.index('\n};', start) + 3
(out.parent / 'sequence_hold_struct_under_test.h').write_text(s[start:end])
parts = [s[s.index("void holds_clear() {"):s.index("KilnResult KILN_CALL t_sequence_play(")]]
for name in ['void holds_pre(uintptr_t world) {', 'KilnResult KILN_CALL t_sequence_play(']:
    start = s.index(name); parts.append(s[start:s.index('\n}\n', start) + 3])
(out.parent / 'sequence_hold_under_test.h').write_text('\n'.join(parts))
PY
g++ -std=c++20 -D__fastcall= -O1 -g -Wall -Wextra -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/.." -I"$here/../../../core/abi" -I"$here/../../items/tests" -I"$here/../../../third_party" -I"$out" "$here/sequence_layout_test.cpp" -o "$out/test"
"$out/test" "$here/../../../.."

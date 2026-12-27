#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:?set KILN_OUT}/skills-shadow-list
mkdir -p "$out"
python3 - "$here/../shadow.cpp" "$out/shadow_list_under_test.h" <<'PY'
from pathlib import Path
import sys
source = Path(sys.argv[1]).read_text()
parts = []
for name in ['int list_level(', 'bool copy_list(', 'void record_locked(', 'KilnResult t_changes(']:
    start = source.index(name)
    end = source.index('\n}\n', start) + 3
    parts.append(source[start:end])
Path(sys.argv[2]).write_text('\n'.join(parts).replace('__try', 'try').replace('__except (EXCEPTION_EXECUTE_HANDLER)', 'catch (...)'))
PY
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/.." -I"$here/../../../core/abi" -I"$here/../../items/tests" -I"$here/../../../third_party" \
    -I"$out" "$here/shadow_list_test.cpp" -o "$out/test"
"$out/test" "$here/../../../.."

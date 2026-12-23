#!/usr/bin/env bash
# What a definition from code reads of its mod's other files: lookup.h, and cook_code's own use of it cut out of boot.cpp.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
root=$(cd "$here/../../../.." && pwd)
: "${KILN_OUT:?set KILN_OUT}"
out=$KILN_OUT/vfx-lookup
mkdir -p "$out"
python3 - "${VFX_BOOT_SOURCE:-$root/native/services/vfx/boot.cpp}" "$out/lookup_glue.inc" <<'PY'
import sys
from pathlib import Path
s = Path(sys.argv[1]).read_text()
code = s.index('kvb::CookResult cook_code(')
start = s.find('std::mutex g_lookup_mu;')
start = code if start < 0 else start
end = s.index('    kvb::CookOptions opt;', code)
Path(sys.argv[2]).write_text(s[start:end] + '    return m;\n}\n')
PY
g++ -std=c++20 -O0 -g0 -Wall -Wextra -fsanitize=address,undefined ${LOOKUP_TEST_FLAGS:-} -I"$root/native/third_party" -I"$out" \
    "$here/test_lookup.cpp" -o "$out/test_lookup"
"$out/test_lookup" "$out/files"

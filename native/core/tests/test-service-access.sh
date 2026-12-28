#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Kiln-internal service tables (kiln.internal.*): the real api.cpp lookup/registration block with host stubs, ASan/UBSan,
# built with the production build identity stamped and without build metadata:
#   native/core/tests/test-service-access.sh
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../build}/service-access-test
mkdir -p "$out"
python3 -I - "$here/../src/api.cpp" "$out" <<'PY'
import pathlib, sys
api = pathlib.Path(sys.argv[1]).read_text()
begin, end = '// ---- service lookup (begin)', '// ---- service lookup (end)'
if begin not in api or end not in api:
    sys.exit('api.cpp has no service lookup markers')
(pathlib.Path(sys.argv[2]) / 'service_access.inc').write_text(api[api.index(begin):api.index(end)])
PY
# Every Kiln-internal name Kiln's managed code asks for (service_access_test.cpp managed_names_resolve): the
# "kiln.internal.*" literals under managed/, tests left out. The kiln.saves relays are not asked of the host: Kiln.Saves
# and Kiln.Network get them through kiln.saves' gate_table (Kiln.Saves/Native.cs GateTable).
python3 -I - "$here/../../../managed" "$out" <<'PY'
import pathlib, re, sys
root, out = pathlib.Path(sys.argv[1]), pathlib.Path(sys.argv[2])
relayed = {'kiln.internal.gate.net', 'kiln.internal.gate.records', 'kiln.internal.saves.io',
           'kiln.internal.saves.loading', 'kiln.internal.saves.furniture', 'kiln.internal.world.lifetime'}
names = {}
for f in sorted(root.rglob('*.cs')):
    rel = f.relative_to(root)
    if rel.parts[0] == 'tests' or any(p in ('bin', 'obj') for p in rel.parts):
        continue
    for no, line in enumerate(f.read_text(encoding='utf-8', errors='replace').splitlines(), 1):
        if line.lstrip().startswith(('//', '///', '*')):
            continue
        for m in re.finditer(r'"(kiln\.internal\.[A-Za-z0-9_.\-]+)"', line):
            names.setdefault(m.group(1), f'managed/{rel.as_posix()}:{no}')
direct = len(names.keys() - relayed)
if direct < 10:
    sys.exit(f'test-service-access: only {direct} direct Kiln-internal names under {root}: wrong path?')
(out / 'managed_internal_names.inc').write_text(''.join(f'{{"{n}", "{w}", {str(n in relayed).lower()}}},\n' for n, w in sorted(names.items())))
print(f'managed Kiln-internal names: {direct} direct, {len(names) - direct} through kiln.saves')
PY
# The production build identity (KILN_VERSION + KILN_BUILD), stamped and without build metadata.
for variant in stamped unstamped; do
  build='"+20261115.ddb9bd4"'
  extra=()
  if [[ $variant == unstamped ]]; then build='""'; extra=(-DKILN_TEST_UNSTAMPED); fi
  "${CXX:-clang++}" -std=c++20 -O1 -g -Wall -Wextra -Werror -Wno-unused-function -fsanitize=address,undefined \
    -fno-sanitize-recover=undefined -DKILN_VERSION='"0.2.0-dev"' -DKILN_BUILD="$build" "${extra[@]}" -I "$out" \
    -I "$here/../abi" "$here/service_access_test.cpp" -o "$out/service_access_test_$variant"
  printf '%s: ' "$variant"
  "$out/service_access_test_$variant"
done

# A cold positive control and steady-state lock count on the actual lookup block.
if [[ $(uname -s) == Linux ]]; then
  "${CXX:-clang++}" -std=c++20 -O2 -Wall -Wextra -Werror -Wno-unused-function -pthread \
    -DKILN_VERSION='"0.2.0-dev"' -DKILN_BUILD='"+20261115.ddb9bd4"' -I "$out" \
    -DKILN_READER_LOCKS -Wl,--wrap=pthread_mutex_lock -I "$here/../abi" "$here/service_access_test.cpp" \
    -o "$out/service_access_reader_locks"
  "$out/service_access_reader_locks"
fi

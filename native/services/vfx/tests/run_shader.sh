#!/usr/bin/env bash
# Runs the cook policy tests using the portable cooker's objects. All output stays under KILN_OUT (default /tmp).
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
root=$(cd "$here/../../../.." && pwd)
export KILN_OUT=${KILN_OUT:-/tmp/kiln-vfx-shader-test}
"$root/tools/vfxcook/native/build.sh" >/dev/null
mapfile -t objects < <(find "$KILN_OUT/vfxcook/CMakeFiles" -name '*.o' ! -name 'main.cpp.o' | LC_ALL=C sort)
out=$KILN_OUT/vfx-shader-test
mkdir -p "$out"
"${CXX:-c++}" -std=c++23 -O1 -Wall -Wextra -pthread -I"$root/native/third_party" \
    "$here/test_shader.cpp" "${objects[@]}" -o "$out/test_shader"
"$out/test_shader" "$out" "$root"
# The actual surface table and its capability against fake services.
"${CXX:-c++}" -std=c++23 -O1 -Wall -Wextra -pthread -I"$root/native/third_party" -I"$root/native/core/abi" \
    "$here/test_surface_state.cpp" "$here/../surface.cpp" "${objects[@]}" -o "$out/test_surface_state"
"$out/test_surface_state"
# Compile the actual boot reskin state machine and KFC-key reader with mock APIs. Windows/game boot code is excluded, not reimplemented.
python3 - "$root" "$out" <<'PY'
import sys
from pathlib import Path
root, out = map(Path, sys.argv[1:])
s = (root / 'native/services/vfx/boot.cpp').read_text()
def between(first, last):
    # each marker must be in boot.cpp: a missing one took the rest of the file (counts_from_game's api_path, 32.10)
    for marker in (first, last):
        if marker not in s:
            sys.exit(f'run_shader.sh: {marker!r} is not in native/services/vfx/boot.cpp; update the slice markers')
    return first + s.split(first, 1)[1].split(last, 1)[0]
(out / 'reskin_impl.inc').write_text(
    between('struct Reskin {', 'kvb::GameCounts g_game;') +
    between('bool read_game_materials(', 'kvb::GameCounts counts_from_game(') +
    between('KilnOwner reskin_owner_locked(', 'void declare_vfx_ref('))
PY
"${CXX:-c++}" -std=c++23 -O1 -Wall -Wextra -pthread -I"$root/native/third_party" -I"$root/native/core/abi" -I"$out" \
    "$here/test_reskins.cpp" "${objects[@]}" -o "$out/test_reskins"
"$out/test_reskins" "$out"

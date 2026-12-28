#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Host tests of kiln.map v1 (services/ui_map.cpp; GitHub issue 154) with ASan/UBSan, a C compile of its public header,
# and the offline checks of its sigdb definitions against the client exe (skipped without one):
#   native/core/tests/test-ui-map.sh
# the static proofs of kiln.map v2's control on the measured clients (map_control_sigdb_test.py) and of its read of the
# game's marker under the cursor (map_hover_sigdb_test.py; both skipped without them); kiln.map v4's layers: the pure
# parts (map_layers_test.cpp, also under TSan) and the static proofs of their sites (map_layers_sigdb_test.py).
# kiln.map v5's canvases and pan limits: the host tests in ui_map_test.cpp (with kiln-emf's canvas adapter as their user) and
# the static proofs of their sites (map_canvas_pan_sigdb_test.py). Kiln 1.0's held map, selected marker, look, filters and
# player arrows (kiln#453): ui_map_hold_test.inc in ui_map_test.cpp and map_hold_look_sigdb_test.py.
# Build output: $KILN_OUT/core-tests (KILN_OUT default native/build).
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../build}/core-tests
mkdir -p "$out"
cxx=${CXX:-$(command -v clang++ || command -v g++)}
cc=${CC:-$(command -v clang || command -v gcc)}
printf '#include "services/kiln_map.h"\nint kiln_map_header_ok;\n' |
  "$cc" -std=c11 -Wall -Wextra -Werror -pedantic -fsyntax-only -I"$here/../abi" -x c -
echo "kiln_map.h: compiles as C11"
flags=(-std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=address,undefined -fno-sanitize-recover=undefined
       -I"$here/stubs" -I"$here/../abi" -I"$here/../src/services")
# the EMF canvas contract (ui_map_emf_contract_test.inc) runs kiln-emf's own canvas adapter over the producer
emf=$here/../../plugins/emf
emf_flags=(-std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=address,undefined -fno-sanitize-recover=undefined
           -I"$emf/tests/host" -I"$emf/include" -I"$emf/src" -I"$here/../abi" -I"$here/../../services/players")
# The programs below depend on nothing of one another: each is a job of its own, up to PIPE_CORES at once (par.sh), and
# what each says is printed in this order.
. "$here/par.sh"
t_ui_map() {
  "$cxx" "${emf_flags[@]}" -I"$here" -c -o "$out/ui_map_emf_adapter.o" "$here/ui_map_emf_adapter.cpp"
  "$cxx" "${emf_flags[@]}" -c -o "$out/ui_map_emf_host.o" "$emf/src/canvas_host.cpp"
  "$cxx" "${emf_flags[@]}" -c -o "$out/ui_map_emf_model.o" "$emf/src/canvas_model.cpp"
  "$cxx" "${flags[@]}" -o "$out/ui_map_test" "$here/ui_map_test.cpp" "$out/ui_map_emf_adapter.o" "$out/ui_map_emf_host.o" \
    "$out/ui_map_emf_model.o"
  timeout 300 "$out/ui_map_test"
}
# kiln.map v3's pure parts (the explored map's texels, the zoom steps' window; lane gel-native-map)
t_map_native() {
  "$cxx" "${flags[@]}" -o "$out/map_native_test" "$here/map_native_test.cpp"
  timeout 60 "$out/map_native_test"
}
# kiln.map v4's pure parts (map layers, kiln#184 lane b): with ASan/UBSan, and again under TSan (the slots from four
# threads while the main thread draws)
t_map_layers() {
  "$cxx" "${flags[@]}" -o "$out/map_layers_test" "$here/map_layers_test.cpp"
  timeout 120 "$out/map_layers_test"
}
t_map_layers_tsan() {
  "$cxx" -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=thread -I"$here/stubs" -I"$here/../abi" -I"$here/../src/services" \
    -o "$out/map_layers_test-tsan" "$here/map_layers_test.cpp"
  timeout 300 "$out/map_layers_test-tsan"
}
par ui_map_test t_ui_map
for s in map_view map_control map_hover map_native map_layers map_canvas_pan map_hold_look; do
  par "${s}_sigdb" python3 -I "$here/${s}_sigdb_test.py"
done
par map_native_test t_map_native
par map_layers_test t_map_layers
par map_layers_test-tsan t_map_layers_tsan
par_wait

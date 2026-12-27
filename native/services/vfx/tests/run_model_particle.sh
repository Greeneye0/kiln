#!/usr/bin/env bash
# Model particles (api-appearance D) on the host: the learned table, then the real cooker's model fields, bytes and patch points.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:?set KILN_OUT}"
out=$KILN_OUT/vfx-host-test
mkdir -p "$out"
root=$(cd "$here/../../../.." && pwd)
inc=(-I"$root/native/core/abi" -I"$root/native/third_party" -I"$root/native/services/vfx")
g++ -std=c++20 -O0 -g0 -Wall -Wextra -fsanitize=address,undefined "${inc[@]}" "$here/test_model_particle.cpp" -o "$out/test_model_particle"
"$out/test_model_particle"
"$root/tools/vfxcook/native/build.sh" >/dev/null
mapfile -t objects < <(find "$KILN_OUT/vfxcook/CMakeFiles" -name '*.o' ! -name 'main.cpp.o' | sort)
g++ -std=c++23 -O0 -g0 -Wall -Wextra -DMODEL_COOK_TEST "${inc[@]}" "$here/test_model_particle.cpp" "${objects[@]}" -o "$out/test_model_particle_cook"
VFX_MODEL_SAMPLE="$root/mods/samples/VfxSample" "$out/test_model_particle_cook"
# a model that nobody has when the game's resources start (model_missing.h), on the same cook's effects
g++ -std=c++23 -O0 -g0 -Wall -Wextra "${inc[@]}" "$here/test_model_missing.cpp" "$here/../model_missing.cpp" "${objects[@]}" -o "$out/test_model_missing"
"$out/test_model_missing"

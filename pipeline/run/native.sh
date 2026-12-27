#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Kiln's native DLLs and their PDBs, in one CMake build: the core, the proxy, every service and plugin, EMF's Lua host.
# The targets are tools/package/stage.sh's. kiln-shroudlink is Rust and a step of its own (third-party.sh shroudlink).
#   native.sh          the build
#   native.sh proof    the build, then cc-proof.py: does the object cache compile again exactly what a changed header reaches?
. pipeline/run/runtime-env.sh
windows_flags
if [[ ${1:-} == proof ]]; then export KILN_GIT=0000000 SOURCE_DATE_EPOCH=0; fi   # without a commit each configure would write another stamp
targets=(kiln-core kiln-proxy kiln-native-hello)
for dir in "$src"/native/services/*/ "$src"/native/plugins/*/; do
  name=$(basename "$dir")
  [[ -f $dir/CMakeLists.txt && $name != shroudlink ]] && targets+=("kiln-$name")
done
[[ -f $src/native/plugins/emf/lua/CMakeLists.txt ]] && targets+=(emf-lua)
# Objects of earlier builds, for what this change does not touch: tools/pipe/cc.py. /opt is the image, and the cache lies under its digest.
if [[ -d ${PIPE_CACHE:-/none}/cc-native ]]; then
  export CC_CACHE=$PIPE_CACHE/cc-native CC_FIXED=/opt CC_LOG=$work/cc.log
  export CMAKE_C_COMPILER_LAUNCHER="python3;-IS;$src/tools/pipe/cc.py" CMAKE_CXX_COMPILER_LAUNCHER="python3;-IS;$src/tools/pipe/cc.py"
fi
"$src/native/build.sh" "${targets[@]}"
if [[ -n ${CC_CACHE:-} ]]; then
  printf '{"facts": {"compiler": %s}}\n' "$(python3 -IS "$src/tools/pipe/cc.py" --sum "$CC_LOG")" >"$PIPE_REPORT"
  python3 -IS "$src/tools/pipe/cc.py" --trim 6
fi
if [[ ${1:-} == proof ]]; then
  cd "$src"
  CC_PROOF_TARGETS=$(python3 -c 'import json, sys; print(json.dumps(sys.argv[1:]))' "${targets[@]}") python3 pipeline/run/cc-proof.py "$KILN_OUT/cmake" "$PIPE_OUT/cc-proof.json"
  exit
fi
cd "$KILN_OUT"
mapfile -t made < <(find cmake/bin -type f \( -name '*.dll' -o -name '*.pdb' -o -name mod.json \) | LC_ALL=C sort)
keep "${made[@]}" cmake/generated/kiln_build.h cmake/generated/kiln_version.h
